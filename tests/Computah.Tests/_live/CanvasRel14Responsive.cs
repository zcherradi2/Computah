using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 14: responsive layouts, window size, zoom and display scaling. Real pages change their layout with
/// the width (a grid of 3 that becomes 1 column, a nav that collapses into a hamburger, a sidebar that drops below,
/// container queries, clamp() sizes, a sticky header). The canvas window is narrow, medium or wide, and is resized in the
/// middle of things (a drag, a pending preview, Keep my spot, the style panel, a text edit). For each: what the user sees,
/// whether the request is truthful about widths, whether the check after the turn is right, and whether anything drifts.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel14Responsive
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness (as round 13's) ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "", Root = "";
        public Func<int, string, Task>? Do;
        public string Reply = "Done.";
        public int Delay = 300;
        public Func<Task>? During;   // runs while the agent "works" (before it edits): a window resize mid-turn
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Info(bool ok, string what) => Note((ok ? "   ok: " : "   info (not counted): ") + what);
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public string Read() => File.ReadAllText(M.Path);
    }

    static async Task Literal(Ag a, int n, string ctx)
    {
        var src = File.ReadAllText(a.M.Path);
        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
        using var jd = JsonDocument.Parse(raw);
        foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) a.Note($"  [agent #{n}] hit {h.GetString()}");
        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n}] {l.GetString()}");
        var now = jd.RootElement.GetProperty("src").GetString()!;
        if (now != src) File.WriteAllText(a.M.Path, now);
    }

    /// an agent that edits the CSS rule the request names (by selector; inside the @media block when it says one)
    static Task RuleAgent(Ag a, int n, string ctx)
    {
        var src = File.ReadAllText(a.M.Path);
        foreach (var line in Lines(ctx))
        {
            var m = Regex.Match(line, @"^Set ([a-z-]+) to (\S+?) (?:on|in the rule) [\s\S]*?`([^`]+)`(?: \(line (\d+)\))?(?: inside @media ([^.:,]+?))?[.:;,]");
            if (!m.Success) { a.Note($"  [rule agent #{n}] can't read: {line}"); continue; }
            string prop = m.Groups[1].Value, val = m.Groups[2].Value, sel = m.Groups[3].Value, media = m.Groups[5].Value.Trim();
            int from = 0;
            if (media.Length > 0) { var mi = src.IndexOf("@media " + media.Replace(" ", ""), StringComparison.Ordinal); if (mi < 0) mi = src.IndexOf("@media " + media, StringComparison.Ordinal); from = Math.Max(0, mi); }
            else if (m.Groups[4].Success) { var ln = int.Parse(m.Groups[4].Value); for (int i = 0, l = 1; i < src.Length; i++) { if (l == ln) { from = i; break; } if (src[i] == '\n') l++; } }
            var rm = new Regex(Regex.Escape(sel) + @"\s*\{[^}]*\}").Match(src, from);
            if (!rm.Success) { a.Note($"  [rule agent #{n}] no rule {sel} from {from}"); continue; }
            var body = rm.Value; var nb = Regex.IsMatch(body, prop + @"\s*:") ? Regex.Replace(body, prop + @"\s*:\s*[^;}]+", prop + ":" + val) : body.Replace("}", ";" + prop + ":" + val + "}");
            src = src[..rm.Index] + nb + src[(rm.Index + rm.Length)..];
            a.Note($"  [rule agent #{n}] {sel}{(media.Length > 0 ? " @media " + media : "")}: `{body}` → `{nb}`");
        }
        if (src != File.ReadAllText(a.M.Path)) File.WriteAllText(a.M.Path, src);
        return Task.CompletedTask;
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
                    if (a.During is { } d) { a.During = null; await d(); }
                    if (a.Do != null) await a.Do(n, ctx); else await Literal(a, n, ctx);
                    await Task.Delay(250);
                    reply(a.Reply);
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static Ag Scenario(string name, string page, Func<Ag, Task> act, int w = 1316, int h = 800)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var root = Path.Combine(Path.GetTempPath(), "cz-r14-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "index.html");
        File.WriteAllText(path, page);
        Ag? a = null; string error = "";
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r14", Title = "Shop", Path = path })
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
        t.Join(300_000);
        try { Directory.Delete(root, true); } catch { }
        Assert.True(error == "", error);
        Assert.NotNull(a);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    const string WatchJs = "(() => { if (window.__r14) return 'had'; const W = window.__r14 = { said: [] }; let cur = {};" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; if (cur[id] !== t) { cur[id] = t; if (t) W.said.push(id.slice(5) + ': ' + t); } } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r14.said = [], 'ok')"); }
    static async Task<List<string>> Said(Ag a) { try { return JsonSerializer.Deserialize<List<string>>(await a.M.Js("JSON.stringify(window.__r14 ? window.__r14.said : [])")) ?? new(); } catch { return new(); } }
    static bool Miss(List<string> said) => said.Any(s => s.StartsWith("again:") || s.Contains("Not as asked") || s.Contains("not as asked") || s.Contains("didn't change") || s.Contains("Not done"));
    static bool Chip(List<string> said) => said.Any(s => s.StartsWith("spotchip:"));
    static string J(List<string> said) => string.Join(" / ", said);
    static Task<string> Css(Ag a, string sel, string prop) => a.M.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? getComputedStyle(n).getPropertyValue({JsonSerializer.Serialize(prop)}) : 'gone'; }})()");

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
    static string Req(Ag a, int k) => a.Prompts.Count > k ? string.Join(" | ", a.Prompts.Skip(k).SelectMany(p => Lines(p.prompt))) : "(no request)";

    /// the window resized so the page's viewport is this wide (CSS px); returns the width it got
    static async Task<int> Width(Ag a, int inner)
    {
        for (int i = 0; i < 4; i++)
        {
            var now = int.Parse(await a.M.Js("String(innerWidth)"));
            if (Math.Abs(now - inner) <= 1) break;
            a.M.W.Width += inner - now; await Task.Delay(350);
        }
        await Task.Delay(450);
        var got = int.Parse(await a.M.Js("String(innerWidth)"));
        a.Note($"  [window] viewport now {got}px wide");
        return got;
    }

    const string RectJs = "(n => { if (!n) return 'none'; const r = n.getBoundingClientRect(); return [Math.round(r.left + scrollX), Math.round(r.top + scrollY), Math.round(r.width), Math.round(r.height)].join(','); })";
    static Task<string> PageRect(CanvasMouse m, string sel) => m.Js($"{RectJs}(document.querySelector({JsonSerializer.Serialize(sel)}))");
    static int[] P(string r) => r == "none" || r == "" ? Array.Empty<int>() : r.Split(',').Select(int.Parse).ToArray();
    static Task<string> Order(CanvasMouse m) => m.Js("[...document.querySelectorAll('.grid > *')].filter(n => !n.closest('#__cz_layer')).map(n => n.getAttribute('data-t') || n.tagName).join(',')");
    static Task<string> FileOrder(Ag a) => a.M.Js($"[...new DOMParser().parseFromString({JsonSerializer.Serialize(a.Read())}, 'text/html').querySelectorAll('.grid > *')].map(n => n.getAttribute('data-t')).join(',')");
    static Task<string> Overflow(CanvasMouse m) => m.Js("document.documentElement.scrollWidth + '/' + innerWidth");

    // ---------- the hand ----------

    static async Task Hold(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task Scroll(CanvasMouse m, string sel) => await m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); const r = n.getBoundingClientRect(); if (r.top < 60 || r.bottom > innerHeight - 20) n.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()");
    /// a card press-dragged by its padding with Ctrl so its centre lands at (cx, cy) of the view (the canvas places by
    /// the dragged part's centre): placed at once
    static async Task MoveCard(CanvasMouse m, string sel, double cx, double cy)
    {
        var b = await m.Box(sel);
        double tx = cx - b.w / 2 + 5, ty = cy - b.h / 2 + 5;
        await Hold(m, (b.x + 5, b.y + 5), tx, ty);
        await m.Up(tx, ty, "ctrl"); await Task.Delay(300);
    }
    static async Task PickBox(CanvasMouse m, string sel) { await Scroll(m, sel); var b = await m.Box(sel); await m.Click(b.x + b.w - 6, b.y + 4); await Task.Delay(150); }
    static async Task Pick(CanvasMouse m, string sel) { await Scroll(m, sel); var b = await m.Box(sel); await m.Click(b.x + Math.Min(10, b.w / 2), b.y + b.h / 2); await Task.Delay(150); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static async Task Tab(CanvasMouse m) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(200); }
    static async Task OpenPanel(CanvasMouse m) { if (await m.Js("!!document.getElementById('__cz_insp')") != "true") { await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250); } }
    static async Task Field(CanvasMouse m, string prop, string value)
    {
        await OpenPanel(m);
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; }})()");
        await Task.Delay(200);
    }
    static Task<string> PanelBox(CanvasMouse m) => m.Js("(() => { const p = document.getElementById('__cz_insp'); if (!p || !p.isConnected) return 'closed'; const r = p.getBoundingClientRect(); return [Math.round(r.left), Math.round(r.top), Math.round(r.width), Math.round(r.height)].join(','); })()");
    static Task<string> Selected(CanvasMouse m) => m.Js("(() => { const n = [...document.querySelectorAll('.__cz_sel')].filter(x => !x.closest('#__cz_layer'))[0] || document.querySelector('#__cz_layer > .__cz_sel'); return n ? (n.getAttribute('data-t') || n.getAttribute('data-cz-id') || n.tagName.toLowerCase()) : 'none'; })()");

    /// a sketch made and Ctrl+dragged so its top-left lands at (tx, ty) of the view: baked there
    static async Task<string> Bake(Ag a, string id, string html, double tx, double ty, int w = 120, int h = 32)
    {
        var m = a.M;
        var sy0 = int.Parse(await m.Js("String(Math.round(scrollY))"));
        var iw = int.Parse(await m.Js("String(innerWidth)"));
        var ih = int.Parse(await m.Js("String(innerHeight)"));
        m.W.Add(id, html, Math.Max(10, iw - w - 40), sy0 + Math.Min(500, ih - h - 70), w, h, false);
        await Task.Delay(400);
        var b = await m.Box($"[data-cz-id={id}]");
        await Hold(m, (b.x + 8, b.y + 8), tx + 8, ty + 8);
        await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(250);
        var prev = await m.Js(RectJs + "(document.querySelector('[data-cz-pending=add]'))");
        a.Note($"  [bake {id}] top-left to ({tx},{ty}); preview {prev}");
        return prev;
    }

    // ---------- the page ----------

    static string Card(string t, string h, string p) => $"<div class=\"card\" data-t=\"{t}\"><h3 data-t=\"{t}h\">{h}</h3><p>{p}</p></div>\n";

    /// a shop page: sticky header with a nav that collapses into a hamburger under 600px, a fluid clamp() title, a 3-column
    /// grid of cards that becomes one column under 700px, a sidebar that drops below under 800px, a footer. The page
    /// is centred (max 900px): a wide window has empty margins. Cards are size containers (container queries).
    static readonly string ShopPage = """
<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Shop</title><style>
*{box-sizing:border-box}
body{margin:0;font-family:Segoe UI,sans-serif;color:#1f2937}
header{position:sticky;top:0;z-index:5;background:#0f172a;color:#fff;display:flex;align-items:center;justify-content:space-between;padding:12px 20px}
nav a{color:#fff;margin-left:16px;text-decoration:none}
.burger{display:none;background:none;border:1px solid #fff;color:#fff;border-radius:6px;padding:4px 10px}
.page{max-width:900px;margin:0 auto;padding:0 20px}
h1{font-size:clamp(28px,6vw,56px);margin:24px 0 8px}
.wrap{display:flex;gap:20px}
main{flex:1;min-width:0}
aside{width:220px;flex:none;background:#f1f5f9;padding:12px;border-radius:8px}
.grid{display:grid;grid-template-columns:repeat(3,1fr);gap:16px}
.card{background:#e0e7ff;border-radius:10px;padding:14px;container-type:inline-size}
.card h3{margin:0 0 6px;font-size:18px}
.card p{margin:0}
footer{padding:20px;margin-top:40px;background:#f8fafc}
@container (min-width: 260px) {
.card > h3{font-size:24px}
}
@media (max-width:800px){
.wrap{flex-direction:column}
aside{width:auto}
}
@media (max-width:700px){
.grid{grid-template-columns:1fr}
h1{font-size:32px}
}
@media (max-width:600px){
nav{display:none}
.burger{display:block}
}
</style></head><body>
<header data-t="hdr"><b data-t="logo">Shop</b><nav data-t="nav"><a href="#a">Home</a><a href="#b">Deals</a><a href="#c">Help</a></nav><button class="burger" data-t="burger">☰</button></header>
<div class="page" data-t="page">
<h1 data-t="h1">Fresh picks</h1>
<div class="wrap" data-t="wrap"><main data-t="main"><div class="grid" data-t="grid">
""" + Card("c1", "Apples", "Crisp and sweet.") + Card("c2", "Pears", "Soft and juicy.") + Card("c3", "Plums", "Dark and tart.") +
        Card("c4", "Figs", "Rich and honeyed.") + Card("c5", "Kiwis", "Green and bright.") + """
</div>
<p data-t="more">More fruit every week.</p>
<p data-t="more2">Delivery on Fridays.</p>
<p data-t="more3">Ask us about boxes.</p>
</main>
<aside data-t="side"><h4>Filters</h4><p>Price</p><p>Origin</p></aside></div>
</div>
<footer data-t="foot">© Shop</footer>
</body></html>
""";

    // =====================================================================================================================
    // A. A move in the 3-column grid, at a wide window, then the window becomes phone-wide while the preview waits; then a
    //    sloppy agent and Keep my spot at phone width (is the outline where the user's spot is in this layout?).
    // =====================================================================================================================

    [Fact]
    public void A_grid_move_across_widths()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-A-grid-move", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            await m.Shot("R14-A-0-wide");
            // 1. Kiwis (row 2) dragged onto the left edge of Pears (row 1): between Apples and Pears
            await Clear(a); int k = a.Prompts.Count;
            var c2 = await m.Box("[data-t=c2]");
            await MoveCard(m, "[data-t=c5]", c2.x + c2.w * 0.25, c2.y + c2.h / 2);
            var orderPrev = await Order(m);
            a.Note("1 preview order at 1300: " + orderPrev);
            await m.Shot("R14-A-1a-preview-wide");
            // the window becomes phone-wide while the preview waits for the pause
            await Width(a, 390);
            var orderNarrow = await Order(m);
            await m.Shot("R14-A-1b-preview-phone");
            a.Expect(orderNarrow == orderPrev, $"1 the preview keeps its place in the order when the layout reflows ({orderPrev} → {orderNarrow})");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note("1 request: " + req); a.Note("1 said: " + J(said));
            a.Expect(Regex.IsMatch(req, "right (before <div class=\"card\"> containing \"Pears|after <div class=\"card\"> containing \"Apples)"), "1 the request says the order (before Pears / after Apples), which is true at every width: " + req);
            a.Expect(!Miss(said) && !Chip(said), "1 a faithful turn after the window changed width: no false chip: " + J(said));
            a.Expect(await FileOrder(a) == "c1,c5,c2,c3,c4", "1 the file has Apples, Kiwis, Pears: " + await FileOrder(a));
            await m.Shot("R14-A-1c-after-phone");

            // 2. back at the wide window; Figs dragged before Kiwis; a sloppy agent puts it at the end of the grid. The
            //    window becomes phone-wide while it works: where does Keep my spot show the user's spot?
            await Width(a, 1300);
            await Clear(a); k = a.Prompts.Count;
            a.Delay = 1500;
            a.During = async () => { await Width(a, 390); };
            a.Do = (n, ctx) =>
            {
                var f = a.Read();
                var line = Regex.Match(f, "<div class=\"card\" data-t=\"c4\">.*?</div>\n").Value;
                f = f.Replace(line, "").Replace("</div>\n<p data-t=\"more\">", line + "</div>\n<p data-t=\"more\">");
                File.WriteAllText(a.M.Path, f); a.Note($"  [sloppy agent #{n}] Figs put at the end of the grid"); return Task.CompletedTask;
            };
            var k5 = await m.Box("[data-t=c5]");
            await MoveCard(m, "[data-t=c4]", k5.x + k5.w * 0.25, k5.y + k5.h / 2);
            a.Note("2 preview order at 1300: " + await Order(m));
            await Idle(a, 900);
            said = await Said(a); a.Note("2 said: " + J(said)); a.Note("2 request: " + Req(a, k));
            var spot = await m.Js(RectJs + "(document.getElementById('__cz_spot'))");
            var chip = await m.Js(RectJs + "(document.getElementById('__cz_spotchip'))");
            var c1 = await PageRect(m, "[data-t=c1]"); var c5 = await PageRect(m, "[data-t=c5]"); var c2r = await PageRect(m, "[data-t=c2]");
            a.Note($"2 at 390: spot outline {spot}, chip {chip}; Apples {c1}, Kiwis {c5}, Pears {c2r}; order {await Order(m)}");
            await Scroll(m, "[data-t=c2]");
            await m.Shot("R14-A-2a-keepspot-phone");
            a.Expect(Chip(said), "2 the sloppy turn gets Keep my spot: " + J(said));
            var s = P(spot); var p2 = P(c2r); var p5 = P(c5);
            // in one column, the user's spot (after Apples, before Kiwis) is the gap between Apples and Kiwis
            var p1 = P(c1);
            a.Expect(s.Length == 4 && s[0] + s[2] <= int.Parse(await m.Js("String(innerWidth)")) + 2 && Math.Abs(s[1] - (p1[1] + p1[3])) <= 40,
                $"2 at phone width the Keep my spot outline is where the spot is in this layout (between Apples and Kiwis, inside the view), not where it was in the 3-column layout: outline {spot}, Apples {c1}, Kiwis {c5}");
            // 3. Keep my spot clicked at phone width: what does it ask?
            if (await m.Js("String(!!document.getElementById('__cz_spotchip'))") == "true")
            {
                await Clear(a); k = a.Prompts.Count;
                a.Do = null; a.Delay = 300;
                var cb = await m.Box("#__cz_spotchip"); await m.Click(cb.x + 10, cb.y + cb.h / 2);
                await Idle(a);
                req = Req(a, k); said = await Said(a);
                a.Note("3 Keep my spot request: " + req); a.Note("3 said: " + J(said));
                a.Info(!Regex.IsMatch(req, @"It ended up \d+px (left|right)"), "3 the offset said with Keep my spot at a narrower window isn't a sideways offset from the 3-column layout: " + req);
                a.Expect(await FileOrder(a) == "c1,c4,c5,c2,c3", "3 after Keep my spot Figs is before Kiwis: " + await FileOrder(a));
            }
        });
        Done(a);
    }

    // =====================================================================================================================
    // B. A pin in the wide window's empty margin; a sketch drawn on a card; a pointing badge; then the window becomes
    //    phone-wide. Is the pin said for one width? Do the sketch and the badge stay with what they were next to?
    // =====================================================================================================================

    [Fact]
    public void B_pins_sketches_badges_across_widths()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-B-pins", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            // 0. a "Sale!" sketch baked in the wide window's empty right margin, beside the sidebar (outside the page's box)
            await Clear(a); int k = a.Prompts.Count;
            var c3 = await m.Box("[data-t=c3]");
            var prev0 = P(await Bake(a, "sale0", "<div data-t=\"sale0\" style=\"background:#fde68a;padding:6px\">Sale!</div>", 1140, c3.y));
            await m.Shot("R14-B-0-margin-beside-sidebar");
            a.Expect(prev0.Length == 4 && prev0[2] >= 100 && prev0[3] <= 60,
                $"0 a 120×32 label let go in the empty margin right of the page (beside the sidebar row) isn't squeezed into the row as a {(prev0.Length == 4 ? prev0[2] + "×" + prev0[3] : "?")} column: preview {string.Join(',', prev0)}");
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(2200);
            a.Note("0 after Ctrl+Z: " + (a.Prompts.Count - k) + " requests; Sale! on page " + await m.Js("String(!!document.querySelector('[data-t=sale0]'))"));

            // the undone label is a sketch again: out of the way
            await m.Js("(() => { const n = document.querySelector('#__cz_layer > [data-cz-id=sale0]'); if (n) n.remove(); return 'ok'; })()");
            // 1. a "Sale!" sketch baked in the empty left margin beside the title: pinned
            await Clear(a); k = a.Prompts.Count;
            var h1 = await m.Box("[data-t=h1]");
            await Bake(a, "sale", "<div data-t=\"sale\" style=\"background:#fde68a;padding:6px\">Sale!</div>", 100, h1.y + 36, 80);
            await m.Shot("R14-B-1a-pin-preview-wide");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note("1 request: " + req); a.Note("1 said: " + J(said));
            a.Expect(req.Contains("pinned exactly"), "1 the drop in the margin is pinned: " + req);
            a.Expect(Regex.IsMatch(req, @"\b1300\s?px|window (is|was) \d+|at this width|this window width|wide window|viewport", RegexOptions.IgnoreCase),
                "1 the pin in page pixels is said for the width it was made at (the window is 1300px wide; in a phone-wide window left:100px top:106px lands on the title): " + req);
            await m.Shot("R14-B-1b-pinned-wide");
            await Width(a, 390);
            var sale = await PageRect(m, "[data-t=sale]");
            var ov = await Overflow(m);
            a.Note($"1 at 390: Sale! at {sale}; page scroll width / view {ov}");
            await m.Shot("R14-B-1c-pinned-phone");
            var hN = await PageRect(m, "[data-t=h1]");
            a.Info(P(sale).Length == 4 && P(sale)[0] < 390, $"1 at phone width the pinned part is at {sale}; the title is at {hN} (scroll width/view {ov})");

            // 2. a pin made while the preview waits, and the window narrowed before the request leaves
            await Width(a, 1300);
            await Clear(a); k = a.Prompts.Count;
            File.WriteAllText(a.M.Path, Regex.Replace(a.Read(), @"<div[^>]*data-t=""sale""[^>]*>Sale!</div>\s*", "")); await Task.Delay(1500);
            await m.Js("scrollTo(0,0)"); h1 = await m.Box("[data-t=h1]");
            var prev = await Bake(a, "new", "<div data-t=\"new\" style=\"background:#bbf7d0;padding:6px\">New!</div>", 100, h1.y + 36, 80);
            await Width(a, 390);
            var prevN = await m.Js(RectJs + "(document.querySelector('[data-cz-pending=add]'))");
            a.Note($"2 pin preview {prev} at 1300 → {prevN} at 390");
            await m.Shot("R14-B-2a-pin-preview-narrowed");
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("2 request: " + req); a.Note("2 said: " + J(said));
            a.Expect(!Miss(said) && !Chip(said), "2 the faithful pin, judged after the window narrowed: no false chip: " + J(said));

            // 3. a sketch drawn on the Plums card (a note "bigger photo?"), then phone width: is it still on Plums?
            await Width(a, 1300);
            var p3 = P(await PageRect(m, "[data-t=c3]"));
            m.W.Add("note", "<div style=\"background:#fef08a;padding:4px;font:13px Segoe UI\">bigger photo?</div>", p3[0] + 20, p3[1] + 30, 110, 26, false);
            await Task.Delay(400);
            var note = await PageRect(m, "#__cz_layer > [data-cz-id=note]");
            a.Note($"3 sketch at 1300: {note}; Plums {string.Join(',', p3)}");
            await m.Shot("R14-B-3a-sketch-wide");
            await Width(a, 390);
            var noteN = P(await PageRect(m, "#__cz_layer > [data-cz-id=note]")); var p3n = P(await PageRect(m, "[data-t=c3]"));
            var ovN = await Overflow(m);
            a.Note($"3 sketch at 390: {string.Join(',', noteN)}; Plums {string.Join(',', p3n)}; scroll width/view {ovN}");
            await m.Js("(scrollTo(0, " + Math.Max(0, p3n[1] - 200) + "), 'ok')");
            await m.Shot("R14-B-3b-sketch-phone");
            bool onCard(int[] n, int[] c) => n.Length == 4 && c.Length == 4 && n[0] + n[2] > c[0] && n[0] < c[0] + c[2] && n[1] + n[3] > c[1] && n[1] < c[1] + c[3];
            a.Expect(onCard(noteN, p3n), $"3 the note drawn on Plums is still on Plums after the layout reflowed (note {string.Join(',', noteN)}, Plums {string.Join(',', p3n)}; scroll width/view {ovN})");
            // back to wide: the sketch is where it was (it never moved)
            await Width(a, 1300);

            // 4. pointing (the Alt chat open): a badge on Plums at the wide window, then phone width
            await m.Js("scrollTo(0,0)");
            await m.Js("__czApi.pointing(true)");
            var b3 = await m.Box("[data-t=c3]"); await m.Click(b3.x + b3.w - 10, b3.y + 6); await Task.Delay(300);
            var bd = await m.Js(RectJs + "(document.querySelector('.__cz_pt'))");
            a.Note($"4 badge at 1300: {bd}; Plums {await PageRect(m, "[data-t=c3]")}");
            await Width(a, 390);
            var bdn = P(await m.Js(RectJs + "(document.querySelector('.__cz_pt'))")); var pc = P(await PageRect(m, "[data-t=c3]"));
            var pointed = await m.Js("(() => { const n = document.querySelector('.__cz_pointed'); return n ? n.getAttribute('data-t') || n.tagName : 'none'; })()");
            await m.Js("(scrollTo(0, " + Math.Max(0, (pc.Length == 4 ? pc[1] : 0) - 200) + "), 'ok')");
            await m.Shot("R14-B-4-badge-phone");
            a.Expect(bdn.Length == 4 && pc.Length == 4 && Math.Abs(bdn[1] - (pc[1] - 8)) <= 30 && Math.Abs(bdn[0] - (pc[0] - 8)) <= 60 + (pointed == "c3h" ? 200 : 0),
                $"4 the badge follows Plums to its phone-width place (badge {string.Join(',', bdn)}, Plums {string.Join(',', pc)}, pointed {pointed})");
            await m.Js("__czApi.pointing(false)");
        });
        Done(a);
    }

    // =====================================================================================================================
    // C. A resize at the wide window (the request's pixel size); a style changed at phone width where an @media rule gives
    //    it, judged after the window became wide again; a style on a clamp() title at the wide window.
    // =====================================================================================================================

    [Fact]
    public void C_sizes_and_styles_across_widths()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-C-sizes", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            // 1. resize Pears in place at the wide window (lift a little, grip, Enter), the window narrowed during the turn
            await Clear(a); int k = a.Prompts.Count;
            var c2 = await m.Box("[data-t=c2]");
            await m.Click(c2.x + c2.w - 8, c2.y + 3); await Task.Delay(150);
            await Hold(m, (c2.x + c2.w - 8, c2.y + 3), c2.x + c2.w + 4, c2.y + 3, ""); await m.Up(c2.x + c2.w + 4, c2.y + 3); await Task.Delay(200);
            var gr = await m.Box("#__cz_grip");
            await Hold(m, (gr.x + 5, gr.y + 5), gr.x + 5 + 120, gr.y + 5 + 40, ""); await m.Up(gr.x + 5 + 120, gr.y + 5 + 40); await Task.Delay(200);
            await m.Shot("R14-C-1a-resized-floating");
            await m.Key("Enter", vk: 13); await Task.Delay(400);
            await m.Shot("R14-C-1b-resize-preview");
            a.Delay = 1500; a.During = async () => { await Width(a, 390); };
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note("1 request: " + req); a.Note("1 said: " + J(said));
            var ov = await Overflow(m); var sz = await PageRect(m, "[data-t=c2]");
            a.Note($"1 at 390 after the turn: Pears {sz}; scroll width/view {ov}; file: {Regex.Match(a.Read(), "<div class=\"card\"[^>]*data-t=\"c2\"[^>]*>").Value}");
            await Scroll(m, "[data-t=c2]");
            await m.Shot("R14-C-1c-resized-phone");
            a.Expect(req.StartsWith("Resize"), "1 the request is a resize: " + req);
            a.Expect(Regex.IsMatch(req, @"\b1300\s?px|window (is|was) \d+|at this width|max-width|wide window|viewport|narrower", RegexOptions.IgnoreCase),
                "1 the fixed pixel size is said for the window width it was made at (or kept fluid with max-width): " + req);
            a.Info(!Miss(said), "1 the check after the turn at another width: " + J(said));
            a.Expect(int.Parse(ov.Split('/')[0]) <= int.Parse(ov.Split('/')[1]) + 1, "1 at phone width the resized card doesn't push the page wider than the window: " + ov);

            // 2. the title at phone width: its size comes from h1 inside @media (max-width:700px); the window becomes wide
            //    again while the agent changes that rule
            await Width(a, 390); await m.Js("scrollTo(0,0)");
            a.Do = (n, ctx) => RuleAgent(a, n, ctx);
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=h1]"); await Field(m, "font-size", "40px"); await Esc(m);
            await m.Shot("R14-C-2a-title-phone-preview");
            a.Delay = 1500; a.During = async () => { await Width(a, 1300); };
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("2 request: " + req); a.Note("2 said: " + J(said));
            a.Note("2 file: " + Regex.Match(a.Read(), @"@media \(max-width:700px\)\{[^@]*").Value.Replace("\n", " "));
            await m.Shot("R14-C-2b-title-wide-after");
            a.Expect(req.Contains("@media (max-width:700px)") || req.Contains("@media (max-width: 700px)"), "2 the request names the @media rule that sizes the title at this width: " + req);
            a.Expect(!Miss(said), "2 the agent did exactly that (the phone-width rule); the check made after the window became wide doesn't call it Not as asked: " + J(said));

            // 3. the same title at the wide window: its size is clamp(28px,6vw,56px); a phone-width @media rule overrides it
            await Clear(a); k = a.Prompts.Count;
            a.Do = (n, ctx) => RuleAgent(a, n, ctx); a.Delay = 300;
            await Pick(m, "[data-t=h1]"); await Field(m, "font-size", "44px"); await Esc(m);
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("3 request: " + req); a.Note("3 said: " + J(said));
            a.Info(req.Contains("clamp"), "3 the request says the title's size is fluid (clamp(28px, 6vw, 56px)), not 'it was 56px': " + req);
            a.Info(Regex.IsMatch(req, "@media|narrower|phone|other widths", RegexOptions.IgnoreCase), "3 the request says a narrower-width rule (@media max-width:700px) sets the title there: " + req);
            a.Expect(!Miss(said), "3 done at this width: " + J(said));
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. The window resized in the middle of things: the style panel open, a text edit, a drag, the Ask again chip.
    // =====================================================================================================================

    [Fact]
    public void D_resize_in_the_middle_of_things()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-D-midway", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            // 1. the style panel open on Plums (right of the grid), then phone width
            await PickBox(m, "[data-t=c3]"); await OpenPanel(m);
            var pb = await PanelBox(m);
            await m.Shot("R14-D-1a-panel-wide");
            await Width(a, 390);
            var pbn = P(await PanelBox(m)); var iw = int.Parse(await m.Js("String(innerWidth)"));
            var sel = await Selected(m);
            await m.Shot("R14-D-1b-panel-phone");
            a.Note($"1 panel {pb} at 1300 → {string.Join(',', pbn)} at {iw}; selected {sel}");
            a.Expect(pbn.Length == 4 && pbn[0] >= 0 && pbn[0] + Math.Min(pbn[2], iw) <= iw + 2 && pbn[0] < iw - 40, $"1 after the window narrowed the style panel is still in the view (panel {string.Join(',', pbn)}, view {iw} wide)");
            await Esc(m); await Esc(m);

            // 2. a text edit in progress (typing in Apples) when the window is resized; then Enter
            await Width(a, 1300); await m.Js("scrollTo(0,0)");
            await Clear(a); int k = a.Prompts.Count;
            var h = await m.Box("[data-t=c1h]");
            await m.DoubleClick(h.x + 15, h.y + h.h / 2); await Task.Delay(200);
            await m.Type("Green apples"); await Task.Delay(100);
            await Width(a, 760);
            var editing = await m.Js("(() => { const f = document.activeElement; return f ? (f.getAttribute('data-t') || f.tagName) + (f.isContentEditable ? ' editable' : '') : 'none'; })()");
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            await m.Shot("R14-D-2a-text-after-resize");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note($"2 editing after resize: {editing}; request: {req}; said {J(said)}");
            a.Expect(req.Contains("\"Green apples\"") && !Miss(said), "2 a text edit survives a window resize: " + req + " / " + J(said));

            // 3. a drag in progress when the window narrows (a hand still holding the card), dropped before Apples
            await Width(a, 1300); await m.Js("scrollTo(0,0)");
            await Clear(a); k = a.Prompts.Count;
            var c4 = await m.Box("[data-t=c4]");
            var mid = (x: c4.x + 5 + 60.0, y: c4.y + 5 + 40.0);
            await Hold(m, (c4.x + 5, c4.y + 5), mid.x, mid.y);
            var liftW = await m.Js(RectJs + "(document.querySelector('#__cz_layer > [data-cz-of]'))");
            await Width(a, 390);
            var c1 = await m.Box("[data-t=c1]");
            var lb = P(await m.Js(RectJs + "(document.querySelector('#__cz_layer > [data-cz-of]'))"));
            double lw = lb.Length == 4 ? lb[2] : 196, lh = lb.Length == 4 ? lb[3] : 90;
            var dropAt = (x: c1.x + c1.w / 2 - lw / 2 + 5, y: c1.y + c1.h * 0.2 - lh / 2 + 5);
            for (int i = 1; i <= 10; i++) { await m.Move(mid.x + (dropAt.x - mid.x) * i / 10, mid.y + (dropAt.y - mid.y) * i / 10, "ctrl", pressed: true); await Task.Delay(20); }
            await Task.Delay(150);
            var liftN = await m.Js(RectJs + "(document.querySelector('#__cz_layer > [data-cz-of]'))");
            var line = await m.Js(RectJs + "(document.getElementById('__cz_drop'))");
            await m.Shot("R14-D-3a-dragging-narrowed");
            await m.Up(dropAt.x, dropAt.y, "ctrl"); await Task.Delay(300);
            var ord = await Order(m);
            await m.Shot("R14-D-3b-dropped");
            a.Note($"3 lifted copy {liftW} → {liftN} after narrowing; drop line {line}; order {ord}");
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("3 request: " + req + "; said " + J(said));
            a.Expect(ord.StartsWith("c4,c1") && req.Contains("Figs") && Regex.IsMatch(req, "as its first child|right before <div class=\"card\"> containing \"(Green a|A)pples") && !Miss(said) && !Chip(said),
                $"3 the card dragged while the window narrowed goes where it was let go (before Apples): order {ord}; request {req}; said {J(said)}");

            // 4. an Ask again chip at a wide window, then phone width: still on screen, readable
            await Width(a, 1300); await m.Js("scrollTo(0,0)");
            await Clear(a); k = a.Prompts.Count;
            a.Do = (n, ctx) => Task.CompletedTask; a.Reply = "I changed the colour.";
            await PickBox(m, "[data-t=c5]"); await Field(m, "background-color", "#fecaca"); await Esc(m);
            await Idle(a, 900);
            await Width(a, 390);
            var ag = P(await m.Js(RectJs + "(document.getElementById('__cz_again'))"));
            var st = P(await m.Js(RectJs + "(document.getElementById('__cz_status'))"));
            await m.Shot("R14-D-4-again-phone");
            var sy = int.Parse(await m.Js("String(Math.round(scrollY))"));
            a.Note($"4 said {J(await Said(a))}; ask-again chip {string.Join(',', ag)}, status {string.Join(',', st)} (scrollY {sy})");
            a.Info(ag.Length == 4, "4 the miss is offered again");
            if (ag.Length == 4) a.Expect(ag[0] - 0 >= 0 && ag[0] + ag[2] <= 390 + 2, $"4 the Ask again chip is inside the phone-width view ({string.Join(',', ag)})");
            if (ag.Length == 4 && st.Length == 4) a.Expect(ag[1] + ag[3] <= st[1] + 2 || st[1] + st[3] <= ag[1] + 2, $"4 the Ask again chip and the status don't cover each other at phone width (chip {string.Join(',', ag)}, status {string.Join(',', st)})");
        });
        Done(a);
    }

    // =====================================================================================================================
    // E. Container queries and the rule a style is said to come from
    // =====================================================================================================================

    [Fact]
    public void E_container_query_rules()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-E-container", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            a.Note("card h3 size at 1300 (card ~190px, the @container (min-width:260px) rule doesn't apply): " + await Css(a, "[data-t=c2h]", "font-size"));
            a.Do = (n, ctx) => RuleAgent(a, n, ctx);   // edits the rule the request names
            // 1. the size of Pears' title at the wide window, widened with Tab to all titles
            await Clear(a); int k = a.Prompts.Count;
            await Pick(m, "[data-t=c2h]"); await Field(m, "font-size", "20px"); await Esc(m); await m.Move(1250, 700); await Tab(m);
            await m.Shot("R14-E-1a-tab-preview");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note("1 request: " + req); a.Note("1 said: " + J(said));
            a.Note("1 file: " + Regex.Match(a.Read(), @"\.card h3\{[^}]*\}").Value + " / " + Regex.Match(a.Read(), @"\.card > h3\{[^}]*\}").Value);
            a.Expect(req.Contains("`.card h3`") && !req.Contains("`.card > h3`"), "1 at the wide window the titles' size comes from `.card h3` (the @container rule doesn't apply at this card width): the request names that one: " + req);
            a.Expect(!Miss(said), "1 done: " + J(said));
            await m.Shot("R14-E-1b-after");
            // 2. at phone width the @container rule applies: is it said to be one?
            await Width(a, 390); await m.Js("scrollTo(0,0)");
            a.Note("card h3 size at 390 (card ~350px, the @container rule applies): " + await Css(a, "[data-t=c1h]", "font-size"));
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=c1h]"); await Field(m, "font-size", "28px"); await Esc(m);
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("2 request: " + req); a.Note("2 said: " + J(said));
            a.Expect(req.Contains("@container"), "2 at phone width the title's size comes from a rule inside @container (min-width: 260px): the request says so, as it does for @media: " + req);
        });
        Done(a);
    }

    // =====================================================================================================================
    // F. Page zoom (Ctrl+wheel / Ctrl+plus) and display scaling (device pixel ratio 1.5)
    // =====================================================================================================================

    [Fact]
    public void F_zoom_and_scaling()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-F-zoom", ShopPage, async a =>
        {
            var m = a.M;
            await Width(a, 1300);
            var env0 = await m.Js("innerWidth + 'x' + innerHeight + ' dpr ' + devicePixelRatio");
            // 1. Ctrl+wheel and Ctrl+plus as the user would zoom
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseWheel", x = 600, y = 400, deltaX = 0, deltaY = -120, modifiers = 2 }));
            await Task.Delay(500);
            var envW = await m.Js("innerWidth + 'x' + innerHeight + ' dpr ' + devicePixelRatio + ' scrollY ' + scrollY");
            await m.Key("=", "ctrl", "Equal", 187); await Task.Delay(500);
            var envK = await m.Js("innerWidth + 'x' + innerHeight + ' dpr ' + devicePixelRatio");
            var web = (Microsoft.Web.WebView2.Wpf.WebView2)typeof(CanvasWindow).GetField("web", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
            a.Note($"1 zoom: start {env0}; after Ctrl+wheel {envW}; after Ctrl+= {envK}; ZoomFactor {web.ZoomFactor}");
            // 2. the user's zoom at 150% (what Ctrl+wheel does in the canvas window): the page's viewport is 867 CSS px
            web.ZoomFactor = 1.5; await Task.Delay(800);
            var envZ = await m.Js("innerWidth + 'x' + innerHeight + ' dpr ' + devicePixelRatio");
            a.Note("2 at 150%: " + envZ);
            await m.Shot("R14-F-2a-zoom150");
            // where synthetic input lands under zoom (CSS px or DIPs): a click at a card's centre selects it?
            await m.Js("(window.__pt = [], addEventListener('mousedown', e => window.__pt.push(Math.round(e.clientX) + ',' + Math.round(e.clientY)), true), 'ok')");
            var b2 = await m.Box("[data-t=c2]");
            await m.Click(b2.x + b2.w - 6, b2.y + 4); await Task.Delay(200);
            var got = await m.Js("window.__pt.join(' ')"); var sel = await Selected(m);
            a.Note($"2 click at CSS ({b2.x + b2.w - 6:0},{b2.y + 4:0}) arrives at {got}; selected {sel}");
            double z = 1;
            var g = got.Split(' ').LastOrDefault()?.Split(',');
            if (g is { Length: 2 } && double.TryParse(g[0], out var gx) && Math.Abs(gx - (b2.x + b2.w - 6)) > 4) z = (b2.x + b2.w - 6) / gx;   // input in DIPs: scale
            a.Note("2 input scale (test only): " + z);
            if (z != 1) { await m.Click((b2.x + b2.w - 6) * z, (b2.y + 4) * z); await Task.Delay(200); sel = await Selected(m); }
            a.Expect(sel == "c2", "2 a click at 150% zoom selects the card under it: " + sel);
            // the style panel's numbers are the page's CSS px (not zoomed)
            await OpenPanel(m);
            var pad = await m.Js("(() => { const p = document.getElementById('__cz_insp'); const i = p && p.shadowRoot.querySelector('[data-prop=\"padding\"]'); return i ? i.value || i.placeholder : 'no field'; })()");
            var radius = await m.Js("(() => { const p = document.getElementById('__cz_insp'); const i = p && p.shadowRoot.querySelector('[data-prop=\"border-radius\"]'); return i ? i.value || i.placeholder : 'no field'; })()");
            await m.Shot("R14-F-2b-panel-zoom150");
            a.Note($"2 panel at 150%: padding {pad}, radius {radius} (CSS: 14px, 10px)");
            a.Expect(pad.Contains("14") && !pad.Contains("21") && radius.Contains("10") && !radius.Contains("15"), $"2 the panel's px are the page's own at 150% zoom: padding {pad}, radius {radius}");
            await Esc(m); await Esc(m);
            // a move at 150%: Kiwis before Pears; a pin in the margin (is the margin still there at 867px?)
            await Clear(a); int k = a.Prompts.Count;
            var c2 = await m.Box("[data-t=c2]"); var c5 = await m.Box("[data-t=c5]");
            double fx = c2.x + c2.w * 0.25 - c5.w / 2 + 5, fy = c2.y + c2.h / 2 - c5.h / 2 + 5;
            await Hold(m, ((c5.x + 5) * z, (c5.y + 5) * z), fx * z, fy * z);
            await m.Up(fx * z, fy * z, "ctrl"); await Task.Delay(300);
            var ord = await Order(m);
            await m.Shot("R14-F-2c-move-zoom150");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note($"2 move at 150%: order {ord}; request {req}; said {J(said)}");
            a.Expect(ord.StartsWith("c1,c5,c2") && !Miss(said) && !Chip(said) && await FileOrder(a) == "c1,c5,c2,c3,c4", $"2 a move at 150% zoom lands where dropped and is done: preview {ord}, file {await FileOrder(a)}, said {J(said)}");
            // a sketch made and resized with its grip at 150%: the grip under the pointer
            m.W.Add("sz", "<div style=\"background:#fde68a\">Note</div>", 40, 300, 120, 40, false); await Task.Delay(400);
            var sk = await m.Box("#__cz_layer > [data-cz-id=sz]");
            await m.Click((sk.x + 20) * z, (sk.y + 10) * z); await Task.Delay(200);
            var gr = await m.Box("#__cz_grip");
            a.Note($"2 sketch {sk.x:0},{sk.y:0} {sk.w:0}x{sk.h:0}; grip {gr.x:0},{gr.y:0} {gr.w:0}x{gr.h:0}");
            await Hold(m, ((gr.x + gr.w / 2) * z, (gr.y + gr.h / 2) * z), (gr.x + gr.w / 2 + 60) * z, (gr.y + gr.h / 2 + 20) * z, "");
            await m.Up((gr.x + gr.w / 2 + 60) * z, (gr.y + gr.h / 2 + 20) * z); await Task.Delay(200);
            var sk2 = await m.Box("#__cz_layer > [data-cz-id=sz]");
            await m.Shot("R14-F-2d-grip-zoom150");
            a.Expect(Math.Abs(sk2.w - (sk.w + 60)) <= 6 && Math.Abs(sk2.h - (sk.h + 20)) <= 6, $"2 the grip resizes the sketch by what the pointer moved at 150% zoom ({sk.w:0}x{sk.h:0} → {sk2.w:0}x{sk2.h:0}, moved 60x20)");
            web.ZoomFactor = 1.0; await Task.Delay(600);

            // 3. display scaling 150% (device pixel ratio 1.5): the same hand
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", JsonSerializer.Serialize(new { width = 0, height = 0, deviceScaleFactor = 1.5, mobile = false }));
            await Task.Delay(500);
            a.Note("3 at dpr 1.5: " + await m.Js("innerWidth + 'x' + innerHeight + ' dpr ' + devicePixelRatio"));
            await Clear(a); k = a.Prompts.Count;
            await m.Js("scrollTo(0,0)");
            var h1 = await m.Box("[data-t=h1]");
            var prev = await Bake(a, "dp", "<div data-t=\"dp\" style=\"background:#fde68a;padding:6px\">Hot</div>", 100, h1.y + 36, 80);
            await m.Shot("R14-F-3a-pin-dpr15");
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            var dp = await PageRect(m, "[data-t=dp]");
            a.Note($"3 pin preview {prev}; after the turn {dp}; request {req}; said {J(said)}");
            a.Expect(P(dp).Length == 4 && Math.Abs(P(dp)[0] - 100) <= 4 && req.Contains("pinned") && !Miss(said) && !Chip(said), $"3 a pin at device pixel ratio 1.5 lands where dropped: {dp} (dropped at 100); said {J(said)}");
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
        });
        Done(a);
    }

    // =====================================================================================================================
    // G. A sticky header: drops near it while the page is scrolled
    // =====================================================================================================================

    [Fact]
    public void G_sticky_header()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("R14-G-sticky", ShopPage + "", async a =>
        {
            var m = a.M;
            await Width(a, 760, 520);
            // make the page long enough to scroll
            File.WriteAllText(a.M.Path, a.Read().Replace("<p data-t=\"more3\">Ask us about boxes.</p>", "<p data-t=\"more3\">Ask us about boxes.</p>\n" + string.Concat(Enumerable.Range(1, 12).Select(i => $"<p data-t=\"x{i}\">Line {i} of the story.</p>\n"))));
            await Task.Delay(1500);
            await m.Js("(document.querySelector('[data-t=x6]').scrollIntoView({ block: 'center' }), 'ok')"); await Task.Delay(300);
            var hdr = await m.Box("[data-t=hdr]");
            a.Note($"header on screen {hdr.x:0},{hdr.y:0} {hdr.w:0}x{hdr.h:0}; scrollY {await m.Js("String(scrollY)")}");
            // 1. a "Call us" sketch dropped right under the header (on the visible paragraph there)
            await Clear(a); int k = a.Prompts.Count;
            var under = await m.Js("(() => { const h = document.querySelector('[data-t=hdr]').getBoundingClientRect(); const n = document.elementFromPoint(200, h.bottom + 8); return n ? (n.getAttribute('data-t') || n.tagName) : 'none'; })()");
            var prev = await Bake(a, "call", "<div data-t=\"call\" style=\"background:#fde68a;padding:4px\">Call us</div>", 200, hdr.y + hdr.h + 2);
            var vis = await m.Js("(() => { const n = document.querySelector('[data-cz-pending=add]'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.top) + ' (view top)'; })()");
            await m.Shot("R14-G-1-under-header");
            await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note($"1 under the header is {under}; preview {prev}, {vis}; request {req}; said {J(said)}");
            a.Expect(!req.Contains("<header") || req.Contains("in <header"), "1 a drop under the sticky header (on the page's text) isn't placed after the header at the top of the page: " + req);
            // 2. a drop on the header's empty middle: goes in the header
            await Clear(a); k = a.Prompts.Count;
            hdr = await m.Box("[data-t=hdr]");
            prev = await Bake(a, "badge", "<span data-t=\"badge\" style=\"background:#f43f5e;color:#fff;padding:2px 6px\">-20%</span>", 240, hdr.y + 8, 60, 22);
            await m.Shot("R14-G-2-on-header");
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            var inHdr = await m.Js("(() => { const n = document.querySelector('[data-t=badge]'); return n ? (n.closest('header') ? 'in header' : 'elsewhere: ' + n.parentElement.tagName) : 'missing'; })()");
            a.Note($"2 preview {prev}; request {req}; said {J(said)}; now {inHdr}");
            a.Expect(inHdr == "in header" && !Miss(said) && !Chip(said), "2 a drop on the sticky header while scrolled goes in the header and is done: " + inHdr + " / " + J(said));
        });
        Done(a);
    }

    static async Task<int> Width(Ag a, int inner, int height)
    {
        a.M.W.Height = height; await Task.Delay(200);
        return await Width(a, inner);
    }
}
