using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 12: multi-page sites and navigation. A real site is a folder: index.html, about.html,
/// blog/post.html, a shared stylesheet in css/site.css, pictures in img/, the same nav and footer on every page.
/// The canvas is opened on one page of such a folder; links are followed by mouse (Use and Shape modes), the shared
/// parts and the shared stylesheet are changed, and scripted agents edit one or several files, create, rename or delete
/// pages. For each: what the user sees, is the request truthful, is the check after the turn right, does undo put the
/// site back, does nothing leak across pages. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel12Sites
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    // ---------- the site ----------

    const string SiteCss = """
body{font-family:Segoe UI,sans-serif;margin:0;color:#1f2937;background:#fff}
.nav{display:flex;gap:16px;padding:12px 24px;background:#0f172a}
.nav a{color:#e2e8f0;text-decoration:none}
.hero{padding:32px 24px}
.hero h1{color:#1d4ed8;font-size:32px;margin:0 0 12px}
.btn{background:#2563eb;color:#fff;padding:8px 16px;border-radius:6px;display:inline-block;text-decoration:none}
footer{padding:16px 24px;background:#f1f5f9;color:#475569}
""";
    const string Logo = """<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64"><circle cx="32" cy="32" r="28" fill="#f59e0b"/></svg>""";

    static string Nav(string up) =>
        $"""<nav class="nav" data-t="nav"><a href="{up}index.html" data-t="l-home">Home</a><a href="{up}about.html" data-t="l-about">About</a><a href="{up}blog/post.html" data-t="l-post">Blog</a><a href="{up}about.html#team" data-t="l-team">Team</a><a href="#contact" data-t="l-contact">Contact</a><a href="{up}missing.html" data-t="l-missing">Careers</a><a href="https://example.com/" data-t="l-ext">Example</a><a href="{up}index.html?lang=fr" data-t="l-q">FR</a></nav>""";
    static string Foot(string up) => $"""<footer data-t="foot">© 2026 Acme · <a href="{up}about.html">About</a></footer>""";

    static string Page(string title, string up, string h1, string body, string head = "") => $"""
<!doctype html>
<html><head><meta charset="utf-8"><title>{title}</title>{head}<link rel="stylesheet" href="{up}css/site.css"></head><body>
{Nav(up)}
<main class="hero" data-t="main"><h1 data-t="h1">{h1}</h1><img src="{up}img/logo.svg" data-t="logo" width="64" height="64" alt="logo">
<p data-t="p">{body}</p><a class="btn" href="{up}about.html" data-t="cta">Learn more</a></main>
<section id="contact" style="margin-top:1400px" data-t="contact"><h2>Contact</h2><p>Write to us.</p></section>
<section id="team" data-t="team"><h2>Team</h2><p>Ada and Linus.</p></section>
{Foot(up)}
</body></html>
""";

    static Dictionary<string, string> Site() => new()
    {
        ["index.html"] = Page("Acme · Home", "", "Welcome to Acme", "We build things."),
        ["about.html"] = Page("Acme · About", "", "About Acme", "Founded in 2001."),
        ["blog/post.html"] = Page("Acme · First post", "../", "Our first post", "Hello from the blog."),
        ["css/site.css"] = SiteCss,
        ["img/logo.svg"] = Logo,
    };

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "", Root = "";
        /// the agent: request number, the request, the site folder → edits files itself (any of them)
        public Action<int, string, string> Do = (_, _, _) => { };
        public string Reply = "Done.";
        public int Delay = 300;
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public string F(string rel) => Path.Combine(Root, rel.Replace('/', '\\'));
        public string Read(string rel) => File.Exists(F(rel)) ? File.ReadAllText(F(rel)) : "(no file)";
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add((text, ctx)); n = a.Prompts.Count; }
            a.Note($"  [request #{n}] summary \"{text}\"\n{ctx}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                try
                {
                    await Task.Delay(a.Delay);
                    a.Do(n, ctx, a.Root);
                    await Task.Delay(250);
                    reply(a.Reply);
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    /// The site written to its own folder, the canvas opened on one of its pages (off-screen), the script run, all removed.
    static Ag Scenario(string name, Dictionary<string, string> files, string page, Func<Ag, Task> act, string? folder = null, int w = 1000, int h = 700)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var root = Path.Combine(Path.GetTempPath(), "cz-r12-" + Guid.NewGuid().ToString("N")[..6], folder ?? "site");
        foreach (var (rel, body) in files) { var p = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, body); }
        var path = Path.Combine(root, page.Replace('/', '\\'));
        Ag? a = null; string error = "";
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r12", Title = "Acme site", Path = path })
            { Left = -4000, Top = -4000, Width = w, Height = h, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Go()
            {
                try
                {
                    win.Show();
                    for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    await Task.Delay(500);
                    var m = (CanvasMouse)Activator.CreateInstance(typeof(CanvasMouse), BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { win, path }, null)!;
                    a = new Ag { M = m, Name = name, Root = root };
                    var aa = a;
                    Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { aa.Fails.Add("UI ERROR: " + e.Exception.Message); aa.Note("UI ERROR " + e.Exception); e.Handled = true; };
                    Wire(a);
                    await m.Js(WatchJs);
                    try { await act(a); }
                    catch (Exception ex) { a.Fails.Add("TEST ERROR " + ex.Message); a.Note("TEST ERROR " + ex); }
                    for (int i = 0; i < 40 && Volatile.Read(ref a.Busy) > 0; i++) await Task.Delay(150);
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { win.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(240_000);
        try { Directory.Delete(Path.GetDirectoryName(root)!, true); } catch { }
        Assert.True(error == "", error);
        Assert.NotNull(a);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // every status line and chip, in order (re-armed after a page load)
    const string WatchJs = "(() => { if (window.__r12) return 'had'; const W = window.__r12 = { said: [] }; let cur = {};" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; if (cur[id] !== t) { cur[id] = t; if (t) W.said.push(id.slice(5) + ': ' + t); } } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r12.said = [], 'ok')"); }
    static async Task<List<string>> Said(Ag a) => JsonSerializer.Deserialize<List<string>>(await a.M.Js("JSON.stringify(window.__r12 ? window.__r12.said : [])")) ?? new();
    static bool Miss(List<string> said) => said.Any(s => s.StartsWith("again:") || s.Contains("Not as asked") || s.Contains("not as asked") || s.Contains("didn't change"));
    static Task<string> Css(Ag a, string sel, string prop) => a.M.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? getComputedStyle(n).getPropertyValue({JsonSerializer.Serialize(prop)}) : 'gone'; }})()");
    static Task<string> Where(Ag a) => a.M.Js("location.href + ' | ' + document.title + ' | y=' + Math.round(scrollY)");

    static async Task Idle(Ag a, int extra = 1500)
    {
        await Task.Delay(1900);
        for (int i = 0; i < 120; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    static List<string> Lines(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();
    static string Req(Ag a, int k) => a.Prompts.Count > k ? string.Join(" | ", Lines(a.Prompts[k].prompt)) : "(no request)";

    // ---------- the hand ----------

    static async Task ClickOn(CanvasMouse m, string sel, string mods = "") { await m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); const r = n.getBoundingClientRect(); if (r.top < 0 || r.bottom > innerHeight) n.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()"); var b = await m.Box(sel); await m.Click(b.x + Math.Min(10, b.w / 2), b.y + b.h / 2, mods); }
    static async Task Pick(CanvasMouse m, string sel) { await ClickOn(m, sel); await Task.Delay(150); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static async Task Undo(CanvasMouse m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400); }
    static async Task Redo(CanvasMouse m) { await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(400); }
    static async Task UseMode(CanvasMouse m, bool use)
    {
        var now = await m.Js("document.body.classList.contains('__cz_use')") == "true";
        if (now != use) { await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(250); }
    }
    static async Task OpenPanel(CanvasMouse m) { if (await m.Js("!!document.getElementById('__cz_insp')") != "true") { await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250); } }
    static async Task Field(CanvasMouse m, string prop, string value)
    {
        await OpenPanel(m);
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; }})()");
        await Task.Delay(200);
    }
    static async Task<(double x, double y)> At(CanvasMouse m, string sel, string word)
    {
        var r = await m.Js($"(() => {{ const el = document.querySelector({JsonSerializer.Serialize(sel)}); const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT); for (let n; (n = w.nextNode());) {{ const i = n.nodeValue.indexOf({JsonSerializer.Serialize(word)}); if (i >= 0) {{ const r = document.createRange(); r.setStart(n, i); r.setEnd(n, i + {word.Length}); const b = r.getClientRects()[0]; return [b.left + b.width / 2, b.top + b.height / 2].join(','); }} }} return ''; }})()");
        if (r == "") throw new Exception($"no \"{word}\" in {sel}");
        var p = r.Split(',').Select(double.Parse).ToArray(); return (p[0], p[1]);
    }
    /// double-click a word of the element, replace it, Enter
    static async Task EditWords(CanvasMouse m, string sel, string word, string with)
    {
        var p = await At(m, sel, word);
        await m.DoubleClick(p.x, p.y); await Task.Delay(150);
        await m.Js($"(() => {{ const el = document.querySelector({JsonSerializer.Serialize(sel)}); const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT); for (let n; (n = w.nextNode());) {{ const i = n.nodeValue.indexOf({JsonSerializer.Serialize(word)}); if (i >= 0) {{ const r = document.createRange(); r.setStart(n, i); r.setEnd(n, i + {word.Length}); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }} }} return 'no'; }})()");
        await m.Type(with); await Task.Delay(60);
        await m.Key("Enter", vk: 13); await Task.Delay(150);
    }

    static string Rep(string s, string a, string b) => s.Contains(a) ? s.Replace(a, b) : s;

    // =====================================================================================================================
    // A. Following links inside the canvas (Use mode, then Shape mode)
    // =====================================================================================================================

    [Fact]
    public void A_links()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-links", Site(), "index.html", async a =>
        {
            var m = a.M;
            var start = await Where(a); a.Note("start: " + start + " charset " + await m.Js("document.characterSet") + " footer: " + await m.Js("document.querySelector('[data-t=foot]').textContent"));
            a.Expect(await m.Js("document.querySelector('[data-t=logo]').naturalWidth") == "64", "the logo in img/ shows (served from the folder)");
            a.Expect(await Css(a, "[data-t=nav]", "background-color") == "rgb(15, 23, 42)", "css/site.css applies");
            await m.Shot("A-0-start");
            await UseMode(m, true);
            async Task Follow(string t, string label)
            {
                await m.Js("scrollTo(0,0)"); await Clear(a);
                await ClickOn(m, $"[data-t={t}]"); await Task.Delay(1500);
                await m.Js(WatchJs);
                var at = await Where(a); var said = await Said(a);
                a.Note($"{label} ({t}): now {at}; said: {string.Join(" / ", said)}");
                await m.Shot("A-" + t);
            }
            // other pages of the site open in the canvas (round 12 fix); the rest is said. Each link from index.html.
            async Task Home()
            {
                if ((await Where(a)).Contains("/index.html")) return;
                await UseMode(m, true); await ClickOn(m, "[data-t=l-home]"); await Task.Delay(1500); await m.Js(WatchJs);
            }
            foreach (var (t, label, want) in new[] { ("l-about", "a page beside it", "/about.html"), ("l-post", "a page in a subfolder", "/blog/post.html"),
                                                     ("l-team", "an anchor on another page", "/about.html#team"), ("l-missing", "a missing page", "isn't in the site"),
                                                     ("l-ext", "an external site", "other sites"), ("l-q", "this page with ?lang=fr", "isn't applied") })
            {
                await Home(); await UseMode(m, true);
                await Follow(t, label);
                var at = await Where(a); var said = await Said(a);
                bool ok = want.StartsWith("/") ? at.Contains(want) : said.Any(s => s.StartsWith("status:") && s.Contains(want));
                a.Expect(ok, $"Use mode, {label}: {want} (now {at}; said: {string.Join(" / ", said)})");
                if (t == "l-post") a.Expect(await Css(a, "[data-t=nav]", "background-color") == "rgb(15, 23, 42)", "blog/post.html opened by its link is styled by ../css/site.css");
                if (t == "l-team") a.Expect(!at.EndsWith("y=0"), "about.html#team scrolls to the team: " + at);
            }
            await Home(); await UseMode(m, true);
            // an anchor on this page scrolls; the back button comes back to the top
            await Follow("l-contact", "an anchor on this page");
            var y = await m.Js("Math.round(scrollY)");
            a.Expect(int.Parse(y) > 1000, "Use mode, #contact scrolls to the section: y=" + y);
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mousePressed", x = 500, y = 300, button = "back", buttons = 8, clickCount = 1 }));
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseReleased", x = 500, y = 300, button = "back", buttons = 0, clickCount = 1 }));
            await Task.Delay(1000);
            a.Note("after the mouse's back button: " + await Where(a));
            await m.Js("history.back()"); await Task.Delay(1000);
            a.Note("after history.back(): " + await Where(a));
            // the Home link (this very page) in Use mode: a reload; the page is the same file again
            await Follow("l-home", "this page itself");
            a.Expect(await m.Js("typeof __czApi") == "object" && (await Where(a)).Contains("index.html"), "Home (this page) leaves the canvas working on index.html: " + await Where(a));

            // Shape mode: a click selects a link (it never runs it); # links still scroll
            await UseMode(m, false); await Clear(a);
            await ClickOn(m, "[data-t=l-about]"); await Task.Delay(800);
            a.Note("Shape mode, About clicked: " + await Where(a) + " selected=" + await m.Js("(document.querySelector('.__cz_sel')||{}).textContent||'none'"));
            await m.Shot("A-shape-about");
        });
        Done(a);
    }

    // =====================================================================================================================
    // B. A page in a subfolder (blog/post.html) using ../css/site.css and ../img/logo.svg
    // =====================================================================================================================

    [Fact]
    public void B_subfolder_page()
    {
        if (!CanvasMouse.Live) return;
        var files = Site();
        // the same post without a stylesheet link (opened as a file, not served)
        files["blog/plain.html"] = """<!doctype html><html><head><meta charset="utf-8"><title>Plain</title><style>.nav{background:#0f172a}</style></head><body><nav class="nav" data-t="nav"><a href="../index.html">Home</a></nav><img src="../img/logo.svg" data-t="logo" width="64" height="64"></body></html>""";
        // root-relative paths, the way many sites link their assets
        files["blog/rooted.html"] = files["blog/post.html"].Replace("\"../css/", "\"/css/").Replace("\"../img/", "\"/img/");
        var a = Scenario("B-subfolder", files, "blog/post.html", async a =>
        {
            var m = a.M;
            a.Note("post: " + await Where(a) + " charset " + await m.Js("document.characterSet") + " footer: " + await m.Js("document.querySelector('[data-t=foot]').textContent"));
            var bg = await Css(a, "[data-t=nav]", "background-color"); var logo = await m.Js("document.querySelector('[data-t=logo]').naturalWidth");
            await m.Shot("B-1-post");
            a.Note($"post: nav {bg}, logo width {logo}, sheets: " + await m.Js("[...document.styleSheets].map(s => s.href + ':' + (()=>{try{return s.cssRules.length}catch(e){return 'x'}})()).join(' ; ')"));
            a.Expect(bg == "rgb(15, 23, 42)", "blog/post.html: ../css/site.css applies (as in any browser): nav background " + bg);
            a.Expect(logo == "64", "blog/post.html: ../img/logo.svg shows: natural width " + logo);
        });
        var b = Scenario("B-subfolder-plain", files, "blog/plain.html", async a =>
        {
            var m = a.M;
            var logo = await m.Js("document.querySelector('[data-t=logo]').naturalWidth");
            await m.Shot("B-2-plain");
            a.Note("plain: " + await Where(a) + " logo " + logo);
            a.Expect(logo == "64", "blog/plain.html (no stylesheet link): ../img/logo.svg shows: " + logo);
        });
        var c = Scenario("B-subfolder-rooted", files, "blog/rooted.html", async a =>
        {
            var m = a.M;
            var bg = await Css(a, "[data-t=nav]", "background-color"); var logo = await m.Js("document.querySelector('[data-t=logo]').naturalWidth");
            await m.Shot("B-3-rooted");
            a.Note($"rooted: {await Where(a)} nav {bg} logo {logo}");
            a.Note("(root-relative /css/ is the site root on a server; the canvas serves blog/ as the root: informational)");
        });
        Assert.True(a.Fails.Count + b.Fails.Count == 0, string.Join("\n", a.Fails.Concat(b.Fails)));
    }

    // =====================================================================================================================
    // C. The shared stylesheet in css/site.css: a style request, an agent that edits only the stylesheet, undo/redo
    // =====================================================================================================================

    [Fact]
    public void C_shared_stylesheet_in_subfolder()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-css-subfolder", Site(), "index.html", async a =>
        {
            var m = a.M; int k;
            // the agent edits the rule the request names, in the file that has it
            a.Do = (n, p, root) =>
            {
                var css = a.Read("css/site.css");
                if (p.Contains("#dc2626")) File.WriteAllText(a.F("css/site.css"), Rep(css, ".hero h1{color:#1d4ed8", ".hero h1{color:#dc2626"));
            };
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=h1]"); await Field(m, "color", "#dc2626");
            a.Expect(await Css(a, "[data-t=h1]", "color") == "rgb(220, 38, 38)", "preview red");
            await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("request: " + req);
            a.Expect(req.Contains("css/site.css") || req.Contains(@"css\site.css"), "the request says which stylesheet: css/site.css (not a bare site.css the agent won't find beside the page): " + req);
            a.Expect(Regex.IsMatch(req, @"site\.css \(line \d+\)"), "the request gives the rule's line in css/site.css (as it does for a stylesheet beside the page): " + req);
            var said = await Said(a); a.Note("said: " + string.Join(" / ", said));
            await m.Shot("C-1-after");
            a.Expect(a.Read("css/site.css").Contains("#dc2626") && await Css(a, "[data-t=h1]", "color") == "rgb(220, 38, 38)", "the agent's stylesheet edit is shown");
            a.Expect(!Miss(said) && said.Any(s => s.Contains("Done")), "a turn that changed only css/site.css is Done (not 'didn't change the file'): " + string.Join(" / ", said));
            // undo takes the agent's stylesheet edit back
            await Clear(a); await Undo(m); await Task.Delay(1200);
            said = await Said(a); a.Note("undo said: " + string.Join(" / ", said));
            var css = a.Read("css/site.css"); var col = await Css(a, "[data-t=h1]", "color");
            await m.Shot("C-2-undo");
            a.Expect(css.Contains(".hero h1{color:#1d4ed8") && col == "rgb(29, 78, 216)", $"Ctrl+Z takes the agent's css/site.css edit back (file has {(css.Contains("#dc2626") ? "#dc2626" : "#1d4ed8")}, shown {col})");
            await Redo(m); await Task.Delay(1200);
            a.Note("redo: css " + (a.Read("css/site.css").Contains("#dc2626") ? "red" : "blue") + ", shown " + await Css(a, "[data-t=h1]", "color") + " said " + string.Join(" / ", await Said(a)));
        });
        Done(a);
    }

    // a regression check: the same with site.css beside the page (round 11's case)
    [Fact]
    public void C2_stylesheet_beside_page()
    {
        if (!CanvasMouse.Live) return;
        var files = Site();
        files["site.css"] = SiteCss; files.Remove("css/site.css");
        files["index.html"] = files["index.html"].Replace("href=\"css/site.css\"", "href=\"site.css\"");
        var a = Scenario("C2-css-beside", files, "index.html", async a =>
        {
            var m = a.M; int k;
            a.Do = (n, p, root) => { var css = a.Read("site.css"); if (p.Contains("#dc2626")) File.WriteAllText(a.F("site.css"), Rep(css, ".hero h1{color:#1d4ed8", ".hero h1{color:#dc2626")); };
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=h1]"); await Field(m, "color", "#dc2626"); await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("request: " + req);
            a.Expect(Regex.IsMatch(req, @"site\.css \(line \d+\)"), "site.css beside the page: file and line: " + req);
            var said = await Said(a); a.Note("said: " + string.Join(" / ", said));
            a.Expect(!Miss(said), "Done: " + string.Join(" / ", said));
            await Undo(m); await Task.Delay(1200);
            a.Expect(a.Read("site.css").Contains("#1d4ed8") && await Css(a, "[data-t=h1]", "color") == "rgb(29, 78, 216)", "undo takes site.css back");
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. A part shared by every page (the nav): the request, an agent that edits every page, undo
    // =====================================================================================================================

    [Fact]
    public void D_shared_nav()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-shared-nav", Site(), "index.html", async a =>
        {
            var m = a.M; int k;
            var pages = new[] { "index.html", "about.html", "blog/post.html" };
            // a thorough agent: the nav is the site's, so it changes it on every page
            a.Do = (n, p, root) =>
            {
                if (p.Contains("About us"))
                    foreach (var f in pages) File.WriteAllText(a.F(f), Rep(a.Read(f), "data-t=\"l-about\">About<", "data-t=\"l-about\">About us<"));
            };
            await Clear(a); k = a.Prompts.Count;
            await EditWords(m, "[data-t=l-about]", "About", "About us");
            await Esc(m); await Idle(a);
            var req = a.Prompts.Count > k ? a.Prompts[k].prompt : "(no request)"; a.Note("request: " + Req(a, k));
            a.Expect(Regex.IsMatch(req, @"about\.html|post\.html|every page|other pages|each page", RegexOptions.IgnoreCase),
                "the request says the nav is on the other pages too (about.html, blog/post.html), so the agent can keep the site consistent: " + Req(a, k));
            var said = await Said(a); a.Note("said: " + string.Join(" / ", said));
            a.Expect(!Miss(said), "the agent edited every page: Done here, no false miss: " + string.Join(" / ", said));
            await m.Shot("D-1-after");
            a.Note("files: " + string.Join(", ", pages.Select(f => f + (a.Read(f).Contains(">About us<") ? "=About us" : "=About"))));
            // undo: the turn is taken back on every page it changed, or the user is told the others keep it
            await Clear(a); await Undo(m); await Task.Delay(1200);
            said = await Said(a); a.Note("undo said: " + string.Join(" / ", said));
            var states = pages.Select(f => f + (a.Read(f).Contains(">About us<") ? "=About us" : "=About")).ToList();
            a.Note("after undo: " + string.Join(", ", states));
            await m.Shot("D-2-undo");
            a.Expect(await m.Js("document.querySelector('[data-t=l-about]').textContent") == "About", "undo shows About again here");
            a.Expect(states.All(s => s.EndsWith("=About")) || said.Any(s => Regex.IsMatch(s, "about\\.html|post\\.html|other page", RegexOptions.IgnoreCase)),
                "Ctrl+Z after a turn that changed the nav on every page: the other pages go back too (or the user is told they keep it): " + string.Join(", ", states) + " / " + string.Join(" / ", said));
        });
        Done(a);
    }

    // a lazier agent: edits only the page shown — the site's nav now differs between pages; is anything said?
    [Fact]
    public void D2_shared_nav_one_page()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D2-shared-nav-one", Site(), "index.html", async a =>
        {
            var m = a.M; int k;
            a.Do = (n, p, root) => { if (p.Contains("#16a34a")) File.WriteAllText(a.F("index.html"), Rep(a.Read("index.html"), "<footer data-t=\"foot\">", "<footer data-t=\"foot\" style=\"background:#16a34a\">")); };
            // the footer (on every page): its fill only
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=foot]"); await Field(m, "background-color", "#16a34a"); await m.Shot("D2-1-preview"); await Esc(m); await Idle(a); await m.Shot("D2-2-after");
            var req = Req(a, k); a.Note("request: " + req);
            var said = await Said(a); a.Note("said: " + string.Join(" / ", said));
            a.Note("about.html footer: " + Regex.Match(a.Read("about.html"), "<footer[^>]*>").Value);
            a.Expect(Regex.IsMatch(req, @"about\.html|post\.html|every page|other pages|only this page", RegexOptions.IgnoreCase),
                "the footer is on every page: the request says whether it's for this page only or the site's footer: " + req);
        });
        Done(a);
    }

    // =====================================================================================================================
    // E. The agent creates a page and links to it; renames, then deletes the page shown
    // =====================================================================================================================

    [Fact]
    public void E_new_rename_delete()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-pages", Site(), "index.html", async a =>
        {
            var m = a.M; int k;
            a.Do = (n, p, root) =>
            {
                var src = a.Read("index.html");
                if (n == 1)
                {
                    // a new page and a link to it
                    File.WriteAllText(a.F("pricing.html"), Page("Acme · Pricing", "", "Pricing", "Plans for everyone."));
                    File.WriteAllText(a.F("index.html"), Rep(src, "data-t=\"l-home\">Home</a>", "data-t=\"l-home\">Home</a><a href=\"pricing.html\" data-t=\"l-pricing\">Pricing</a>").Replace(">Welcome to Acme<", ">Welcome to Acme Pricing<"));
                }
                else if (n == 2)
                {
                    // renamed: index.html becomes home.html (with the change)
                    File.WriteAllText(a.F("home.html"), src.Replace("Welcome to Acme Pricing", "Hello Acme"));
                    File.Delete(a.F("index.html"));
                }
            };
            // 1. a request; the agent also makes pricing.html and links it
            await Clear(a); k = a.Prompts.Count;
            await EditWords(m, "[data-t=h1]", "Acme", "Acme Pricing"); await Esc(m); await Idle(a);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            a.Expect(await m.Js("!!document.querySelector('[data-t=l-pricing]')") == "true", "the new link is shown");
            await UseMode(m, true); await Clear(a);
            await ClickOn(m, "[data-t=l-pricing]"); await Task.Delay(1500); await m.Js(WatchJs);
            a.Note("clicked the new Pricing link: " + await Where(a) + " said " + string.Join(" / ", await Said(a)));
            await m.Shot("E-1-pricing");
            a.Expect((await Where(a)).Contains("/pricing.html"), "the agent's new page opens by its link: " + await Where(a));
            await UseMode(m, true); await ClickOn(m, "[data-t=l-home]"); await Task.Delay(1500); await m.Js(WatchJs);
            a.Expect((await Where(a)).Contains("/index.html"), "Home goes back to index.html: " + await Where(a));
            await UseMode(m, false);

            // 2. the agent renames the page (index.html → home.html)
            await Clear(a); k = a.Prompts.Count;
            await EditWords(m, "[data-t=h1]", "Welcome to Acme Pricing", "Hello Acme"); await Esc(m); await Idle(a, 2500);
            said = await Said(a); said.Add("status: " + await m.Js("(document.getElementById('__cz_status')||{}).textContent||''"));   // the page changed: what's on screen now
            a.Note("2 rename said: " + string.Join(" / ", said));
            a.Note("2 files: index " + File.Exists(a.F("index.html")) + ", home " + File.Exists(a.F("home.html")) + "; shown h1: " + await m.Js("document.querySelector('[data-t=h1]').textContent") + "; " + await Where(a));
            await m.Shot("E-2-renamed");
            a.Expect(said.Any(s => Regex.IsMatch(s, "home\\.html|renamed|moved|deleted|gone|no longer|isn't there|missing", RegexOptions.IgnoreCase)),
                "the agent renamed the page shown to home.html: the user is told (the canvas's file is gone), not a plain verdict: " + string.Join(" / ", said));
            // a further change on this canvas: where does it go?
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=p]"); await Field(m, "color", "#b91c1c"); await Esc(m); await Idle(a, 2500);
            said = await Said(a); a.Note("3 after rename said: " + string.Join(" / ", said) + " ; request: " + (a.Prompts.Count > k ? a.Prompts[k].prompt.Split('\n')[0] : "(none)"));
            a.Note("3 files: index " + File.Exists(a.F("index.html")) + ", home " + File.Exists(a.F("home.html")));
            var stuck = await m.Js("document.querySelectorAll('[data-cz-pending]').length");
            a.Expect(!said.Any(s => s.Contains("Done")), "a request sent for a file that no longer exists (the agent did nothing) is not called Done: " + string.Join(" / ", said));
            a.Expect(stuck == "0", "after the turns, no violet preview is left stuck on the page: " + stuck + " pending");
            await m.Shot("E-3-after-rename");
            // Ctrl+Z after the rename
            await Clear(a); await Undo(m); await Task.Delay(1500);
            a.Note("4 undo said: " + string.Join(" / ", await Said(a)) + "; files: index " + File.Exists(a.F("index.html")) + ", home " + File.Exists(a.F("home.html")));
        });
        Done(a);
    }

    [Fact]
    public void E2_page_deleted()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E2-deleted", Site(), "index.html", async a =>
        {
            var m = a.M;
            a.Do = (n, p, root) => File.Delete(a.F("index.html"));
            await Clear(a);
            await EditWords(m, "[data-t=h1]", "Welcome", "Bye"); await Esc(m); await Idle(a, 2500);
            var said = await Said(a); a.Note("said: " + string.Join(" / ", said));
            a.Note("file exists: " + File.Exists(a.F("index.html")) + "; shown: " + await m.Js("document.querySelector('[data-t=h1]') ? document.querySelector('[data-t=h1]').textContent : 'none'"));
            await m.Shot("E2-1-deleted");
            var stuck = await m.Js("document.querySelectorAll('[data-cz-pending]').length");
            a.Expect(stuck == "0", "no violet preview left stuck on the page after the turn: " + stuck + " pending");
            a.Expect(said.Any(s => Regex.IsMatch(s, "deleted|gone|no longer|isn't there|missing|removed the file", RegexOptions.IgnoreCase)) && !said.Any(s => s.Contains("Done")),
                "the agent deleted the page shown: the user is told the file is gone (no Done / plain verdict): " + string.Join(" / ", said));
            await Clear(a); await Undo(m); await Task.Delay(1500);
            a.Note("undo said: " + string.Join(" / ", await Said(a)) + "; file exists: " + File.Exists(a.F("index.html")));
            a.Expect(File.Exists(a.F("index.html")), "Ctrl+Z brings the deleted page back");
        });
        Done(a);
    }

    // =====================================================================================================================
    // F. A site folder with spaces and accents (served and file pages), and #anchors there
    // =====================================================================================================================

    [Fact]
    public void F_unicode_folder()
    {
        if (!CanvasMouse.Live) return;
        var files = Site();
        files["à propos.html"] = files["about.html"];
        files["plain é.html"] = """<!doctype html><html><head><meta charset="utf-8"><title>Plain</title></head><body><a href="#bas" data-t="l-down">Bas</a><img src="img/logo.svg" data-t="logo" width="64" height="64"><div style="height:1500px"></div><p id="bas">Fin</p></body></html>""";
        foreach (var (page, served) in new[] { ("à propos.html", true), ("plain é.html", false) })
        {
            var a = Scenario("F-unicode-" + (served ? "served" : "file"), files, page, async a =>
            {
                var m = a.M;
                var at = await Where(a); a.Note("loaded: " + at + " api " + await m.Js("typeof __czApi"));
                a.Expect(await m.Js("document.querySelector('[data-t=logo]') ? document.querySelector('[data-t=logo]').naturalWidth : -1") == "64", page + ": the page and its logo load");
                await UseMode(m, true);
                var link = served ? "[data-t=l-contact]" : "[data-t=l-down]";
                await ClickOn(m, link); await Task.Delay(1000);
                var y = await m.Js("Math.round(scrollY)");
                a.Note("after the # link: " + await Where(a));
                a.Expect(int.Parse(y) > 800, page + ": an in-page # link scrolls: y=" + y);
                await m.Shot("F-" + (served ? "served" : "file"));
            }, folder: "Mon site é");
            Done(a);
        }
    }
    // =====================================================================================================================
    // G. Following this page's own link (a reload) while a change waits, and while it is with the agent
    // =====================================================================================================================

    [Fact]
    public void G_reload_by_link_mid_request()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("G-reload-link", Site(), "index.html", async a =>
        {
            var m = a.M;
            a.Do = (n, p, root) =>
            {
                var src = a.Read("index.html");
                if (n == 1) File.WriteAllText(a.F("index.html"), src.Replace(">Welcome to Acme<", ">Hi to Acme<"));
                if (n == 2) File.WriteAllText(a.F("index.html"), src.Replace(">We build things.<", ">We make things.<"));
            };
            // 1. in the pause before sending: Ctrl+E, the Home link (this page) reloads it
            await Clear(a);
            await EditWords(m, "[data-t=h1]", "Welcome", "Hi"); await Esc(m);
            await UseMode(m, true); await ClickOn(m, "[data-t=l-home]"); await Task.Delay(800);
            await m.Js(WatchJs);
            a.Note("1 right after the reload: h1 " + await m.Js("document.querySelector('[data-t=h1]').textContent") + " pending " + await m.Js("document.querySelectorAll('[data-cz-pending]').length"));
            await m.Shot("G-1-reloaded");
            await Idle(a);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said) + " ; requests " + a.Prompts.Count);
            var h1s = await m.Js("[...document.querySelectorAll('h1')].map(h => h.textContent).join(' | ')");
            a.Expect(h1s == "Hi to Acme" && a.Read("index.html").Contains(">Hi to Acme<"), "1 a change waiting when the page's Home link reloaded it is still sent and shown once: " + h1s);
            a.Expect(await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0", "1 no stuck preview");
            // 2. while the agent works: the Home link again
            a.Delay = 2500; await UseMode(m, false); await Clear(a);
            await EditWords(m, "[data-t=p]", "build", "make"); await Esc(m);
            await Task.Delay(2200);   // sent
            await UseMode(m, true); await ClickOn(m, "[data-t=l-home]"); await Task.Delay(800); await m.Js(WatchJs);
            a.Note("2 reloaded in flight: p " + await m.Js("document.querySelector('[data-t=p]').textContent") + " status " + await m.Js("(document.getElementById('__cz_status')||{}).textContent||''"));
            var p2 = await m.Js("document.querySelector('[data-t=p]').textContent"); var st2 = await m.Js("(document.getElementById('__cz_status')||{}).textContent||''");
            await m.Shot("G-2-inflight-reload");
            a.Expect(p2 == "We make things." || st2.Contains("asking"), "2 after a reload while the agent works, the user still sees their change or that the agent is on it (shown: \"" + p2 + "\", status: \"" + st2 + "\")");
            await Idle(a);
            said = await Said(a); a.Note("2 said: " + string.Join(" / ", said));
            var ps = await m.Js("[...document.querySelectorAll('[data-t=p]')].map(h => h.textContent).join(' | ')");
            a.Expect(ps == "We make things." && !Miss(said), "2 reloaded by its own link while the agent worked: the agent's change shows once, the verdict is right: " + ps + " / " + string.Join(" / ", said));
            a.Expect(await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0", "2 no stuck preview");
            // the mouse's back button after those reloads: still this page, still working
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mousePressed", x = 500, y = 300, button = "back", buttons = 8, clickCount = 1 }));
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseReleased", x = 500, y = 300, button = "back", buttons = 0, clickCount = 1 }));
            await Task.Delay(1500);
            var at = await Where(a); a.Note("after back: " + at + " p " + await m.Js("document.querySelector('[data-t=p]') ? document.querySelector('[data-t=p]').textContent : 'none'") + " api " + await m.Js("typeof __czApi"));
            a.Expect(at.Contains("index.html") && await m.Js("typeof __czApi") == "object" && await m.Js("document.querySelector('[data-t=p]').textContent") == "We make things.", "back after the reloads: the canvas still shows the file as it is: " + at);
        });
        Done(a);
    }
}
