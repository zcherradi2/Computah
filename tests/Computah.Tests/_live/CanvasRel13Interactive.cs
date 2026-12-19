using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 13: interactive components, forms and media. Real pages are full of parts with state (a filled
/// form, an open <details>, a modal <dialog>, the second tab, an open menu, a class-built modal) or that move on their
/// own (a carousel on a timer, CSS animations and transitions), and of media (<video>, <audio>, <iframe>, <picture>, lazy
/// images, SVG icons in buttons). For each: can the user select, move, restyle and re-word the part (placeholder, alt,
/// label words), does the request say it so an agent finds it, is the check after the turn right, does Use mode let the
/// user open the state and does Shape mode (and the agent's turn, and a reload) keep it. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel13Interactive
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness (as round 12's, one folder per scenario) ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "", Root = "";
        /// the agent: request number, the request → edits files itself. Default: the literal agent of round 3.
        public Func<int, string, Task>? Do;
        public string Reply = "Done.";
        public int Delay = 300;
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Info(bool ok, string what) => Note((ok ? "   ok: " : "   info (not counted): ") + what);
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public string F(string rel) => Path.Combine(Root, rel.Replace('/', '\\'));
        public string Read(string rel = "index.html") => File.Exists(F(rel)) ? File.ReadAllText(F(rel)) : "(no file)";
    }

    /// the literal agent of round 3; it keeps the file's line endings (as a careful editing tool does) unless told not to
    static async Task Literal(Ag a, int n, string ctx, bool keepEol = true)
    {
        var src = File.ReadAllText(a.M.Path);
        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
        using var jd = JsonDocument.Parse(raw);
        foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) a.Note($"  [agent #{n}] hit {h.GetString()}");
        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n}] {l.GetString()}");
        var now = jd.RootElement.GetProperty("src").GetString()!;
        if (keepEol && now != src && src.Contains("\r\n")) now = now.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (now != src) File.WriteAllText(a.M.Path, now);
    }

    /// a careful agent: the exact place the request gives ("In the file, line N: `old` becomes `new`"), the rest literal
    static async Task Exact(Ag a, int n, string ctx)
    {
        var rest = new List<string>();
        var src = File.ReadAllText(a.M.Path);
        foreach (var line in Lines(ctx))
        {
            var x = Regex.Match(line, @"In the file, line \d+(?: \(to line \d+\))?: `([\s\S]+?)` becomes `([\s\S]*?)`\.");
            if (x.Success && src.Contains(x.Groups[1].Value)) { var i = src.IndexOf(x.Groups[1].Value); src = src[..i] + x.Groups[2].Value + src[(i + x.Groups[1].Value.Length)..]; a.Note($"  [agent #{n}] exact: `{x.Groups[1].Value}` → `{x.Groups[2].Value}`"); }
            else rest.Add(line);
        }
        if (src != File.ReadAllText(a.M.Path)) File.WriteAllText(a.M.Path, src);
        if (rest.Count > 0) await Literal(a, n, "[Computah] rest\n" + string.Join("\n", rest.Select((l, i) => $"{i + 1}. {l}")) + "\nThen reply.");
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
                    if (a.Do != null) await a.Do(n, ctx); else await Literal(a, n, ctx);
                    await Task.Delay(250);
                    reply(a.Reply);
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    const string Pic = """<svg xmlns="http://www.w3.org/2000/svg" width="120" height="120"><circle cx="60" cy="60" r="50" fill="#dc2626"/></svg>""";
    const string Pic2 = """<svg xmlns="http://www.w3.org/2000/svg" width="120" height="120"><rect x="10" y="10" width="100" height="100" fill="#16a34a"/></svg>""";

    static Ag Scenario(string name, string page, Func<Ag, Task> act, int w = 1000, int h = 700)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var root = Path.Combine(Path.GetTempPath(), "cz-r13-" + Guid.NewGuid().ToString("N")[..6], "site");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.html"), page);
        File.WriteAllText(Path.Combine(root, "pic.svg"), Pic);
        File.WriteAllText(Path.Combine(root, "pic2.svg"), Pic2);
        var path = Path.Combine(root, "index.html");
        Ag? a = null; string error = "";
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r13", Title = "Widgets", Path = path })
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
        try { Directory.Delete(Path.GetDirectoryName(root)!, true); } catch { }
        Assert.True(error == "", error);
        Assert.NotNull(a);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    const string WatchJs = "(() => { if (window.__r13) return 'had'; const W = window.__r13 = { said: [] }; let cur = {};" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; if (cur[id] !== t) { cur[id] = t; if (t) W.said.push(id.slice(5) + ': ' + t); } } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r13.said = [], 'ok')"); }
    static async Task<List<string>> Said(Ag a) { try { return JsonSerializer.Deserialize<List<string>>(await a.M.Js("JSON.stringify(window.__r13 ? window.__r13.said : [])")) ?? new(); } catch { return new(); } }
    static bool Miss(List<string> said) => said.Any(s => s.StartsWith("again:") || s.Contains("Not as asked") || s.Contains("not as asked") || s.Contains("didn't change") || s.Contains("Not done"));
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

    // ---------- the hand ----------

    static async Task ClickOn(CanvasMouse m, string sel, string mods = "") { await m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); const r = n.getBoundingClientRect(); if (r.top < 0 || r.bottom > innerHeight) n.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()"); var b = await m.Box(sel); await m.Click(b.x + b.w / 2, b.y + b.h / 2, mods); }
    static async Task Pick(CanvasMouse m, string sel) { await ClickOn(m, sel); await Task.Delay(150); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static Task Del(CanvasMouse m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task Undo(CanvasMouse m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400); }
    static Task<string> IsUse(CanvasMouse m) => m.Js("document.body.classList.contains('__cz_use') ? 'use' : 'shape'");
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
    /// as a person does it: double-click a word (the canvas selects all the part's words), type the new words, Enter
    static async Task Retype(CanvasMouse m, string sel, string word, string with)
    {
        var p = await At(m, sel, word);
        await m.DoubleClick(p.x, p.y); await Task.Delay(200);
        await m.Type(with); await Task.Delay(80);
        await m.Key("Enter", vk: 13); await Task.Delay(200);
    }
    static Task<string> Selected(CanvasMouse m) => m.Js("(() => { const n = [...document.querySelectorAll('.__cz_sel')].filter(x => !x.closest('#__cz_layer'))[0] || document.querySelector('#__cz_layer > .__cz_sel'); return n ? n.tagName.toLowerCase() + (n.dataset.t ? '[' + n.dataset.t + ']' : n.className ? '.' + String(n.className).replace(/__cz_\\w+/g, '').trim() : '') : 'none'; })()");
    /// what is on top at the centre of an element (the top layer of a modal dialog covers the rest)
    static Task<string> Top(CanvasMouse m, string js) => m.Js($"(() => {{ const n = {js}; if (!n) return 'gone'; const r = n.getBoundingClientRect(); const t = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return t ? (t === n || n.contains(t) ? 'itself' : t.tagName.toLowerCase() + (t.id ? '#' + t.id : '')) : 'nothing'; }})()");

    const string Head = """<!doctype html><html><head><meta charset="utf-8"><title>Widgets</title><style>body{font-family:Segoe UI,sans-serif;margin:24px;color:#1f2937}""";

    // =====================================================================================================================
    // A. A form: label, input with placeholder and value, select, checkbox and radio in labels, textarea, an error message
    //    the script shows on submit, a submit button with an SVG icon. Filled in Use mode, shaped in Shape mode.
    // =====================================================================================================================

    const string FormPage = Head + """
form{max-width:460px;display:flex;flex-direction:column;gap:10px}
label{font-weight:600}
input,select,textarea{font:inherit;padding:6px 8px;border:1px solid #cbd5e1;border-radius:6px;background:#fff}
.err{color:#b91c1c;font-size:13px;margin:0}
.send{display:inline-flex;gap:6px;align-items:center;background:#2563eb;color:#fff;border:0;border-radius:6px;padding:8px 14px;align-self:flex-start;font:inherit}
.row{display:flex;gap:16px;align-items:center}
</style></head><body>
<form id="f" novalidate>
<label for="email" data-t="lab-email">Email</label>
<input id="email" type="email" placeholder="you@example.com" value="ada@acme.io" required data-t="email" title="Your work email">
<p class="err" id="err" hidden data-t="err">Please enter an email.</p>
<label for="plan" data-t="lab-plan">Plan</label>
<select id="plan" data-t="plan"><option value="free">Free</option><option value="pro">Pro</option><option value="team">Team</option></select>
<div class="row" data-t="row"><label data-t="lab-news"><input type="checkbox" id="news" data-t="news"> Send me news</label>
<label data-t="lab-m"><input type="radio" name="b" value="m" checked data-t="monthly"> Monthly</label><label data-t="lab-y"><input type="radio" name="b" value="y" data-t="yearly"> Yearly</label></div>
<label for="msg" data-t="lab-msg">Message</label>
<textarea id="msg" rows="3" placeholder="Tell us more" data-t="msg">Hello there</textarea>
<button class="send" type="submit" data-t="send"><svg width="16" height="16" viewBox="0 0 16 16" data-t="send-ico"><path d="M1 8 L15 1 L11 15 Z" fill="currentColor"/></svg>Send</button>
</form>
<script>
document.getElementById('f').addEventListener('submit', e => { e.preventDefault(); const em = document.getElementById('email'); document.getElementById('err').hidden = em.value.includes('@'); });
</script>
</body></html>
""";

    const string FormStateJs = "(() => { const q = s => document.querySelector(s); return [q('#email').value, q('#news').checked, q('[data-t=yearly]').checked, q('#plan').value, q('#err').hidden ? 'err hidden' : 'err shown', q('#msg').value].join('|'); })()";

    [Fact]
    public void A_form_fill_then_shape()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-form-state", FormPage, async a =>
        {
            var m = a.M;
            a.Note("opens in: " + await IsUse(m));
            await UseMode(m, true);
            // fill it in as a person does: type, tick, choose, submit
            await ClickOn(m, "[data-t=email]"); await m.Js("(document.querySelector('#email').select(), 'ok')"); await m.Type("bob"); await Task.Delay(100);
            await ClickOn(m, "[data-t=news]"); await ClickOn(m, "[data-t=yearly]");
            await m.Js("(() => { const s = document.querySelector('#plan'); s.value = 'team'; s.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; })()");
            await ClickOn(m, "[data-t=send]"); await Task.Delay(300);
            var st0 = await m.Js(FormStateJs); a.Note("filled in Use mode: " + st0);
            Assert.Equal("bob|true|true|team|err shown|Hello there", st0);
            await m.Shot("A-1-filled-use");
            await UseMode(m, false);
            a.Expect(await m.Js(FormStateJs) == st0, "Ctrl+E to Shape mode keeps the filled form: " + await m.Js(FormStateJs));
            // what a click selects; a click never ticks or chooses in Shape mode
            foreach (var t in new[] { "lab-email", "email", "plan", "news", "yearly", "msg", "send", "send-ico", "err" })
            { await Pick(m, $"[data-t={t}]"); a.Note($"Shape click on {t} selects {await Selected(m)}"); }
            a.Expect(await m.Js(FormStateJs) == st0, "clicks in Shape mode don't tick, choose or type: " + await m.Js(FormStateJs));
            await Esc(m);
            await m.Shot("A-2-shape");
            // a style on the field the user typed in: the agent's turn keeps what they typed
            var originA = await m.Js("String(performance.timeOrigin)");
            await Clear(a); int k = a.Prompts.Count;
            await Pick(m, "[data-t=email]"); await Field(m, "background-color", "#fef3c7"); await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("style request: " + req);
            var said = await Said(a); a.Note("said: " + J(said));
            a.Expect(await Css(a, "#email", "background-color") == "rgb(254, 243, 199)" && !Miss(said), "the input's background is done: " + J(said));
            // the error message the script showed: re-worded, the agent's turn
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=err]", "Please", "Enter a valid email."); await Idle(a);
            req = Req(a, k); a.Note("error text request: " + req);
            said = await Said(a); a.Note("said: " + J(said));
            a.Info(Regex.IsMatch(req, "hidden|script|shown|submit", RegexOptions.IgnoreCase), "the request says the message is hidden in the file (the page's script shows it): " + req);
            a.Expect(!Miss(said), "error text done: " + J(said));
            var st1 = await m.Js(FormStateJs); a.Note("after two agent turns: " + st1 + "; the page loaded again: " + (originA != await m.Js("String(performance.timeOrigin)")) + "; file has CR: " + a.Read().Contains('\r'));
            await m.Shot("A-3-after-turns");
            a.Expect(st1 == st0.Replace("Hello there", "Hello there"), "the agent's turns keep the filled form (typed value, ticks, choice, the shown error): " + st1);
        });
        Done(a);
    }

    [Fact]
    public void B_form_words()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-form-words", FormPage, async a =>
        {
            var m = a.M;
            await UseMode(m, false);
            int k;
            // 1. the placeholder: a double-click on the field (round 10's gap)
            await Clear(a); k = a.Prompts.Count;
            var e = await m.Box("[data-t=email]");
            await m.DoubleClick(e.x + e.w / 2, e.y + e.h / 2); await Task.Delay(300);
            var editing = await m.Js("(() => { const f = document.activeElement; return (f ? f.tagName + (f.isContentEditable ? ' editable' : '') + (f.closest && f.closest('[id^=__cz_]') ? ' canvas-ui' : '') : 'none') + ' / panel ' + !!document.getElementById('__cz_insp'); })()");
            await m.Type("name@company.com"); await m.Key("Enter", vk: 13); await Idle(a, 600);
            a.Note("double-click on the email field: focus " + editing + "; field now " + await m.Js("document.querySelector('#email').value + ' / placeholder ' + document.querySelector('#email').placeholder"));
            await m.Shot("B-1-dblclick-input");
            a.Expect(a.Prompts.Count > k, "a double-click on an input lets the user change its placeholder or value words (nothing happens; still chat only): " + Req(a, k));
            // the agent follows the exact place the request gives ("In the file, line N: `x` becomes `y`"), else it's literal
            a.Do = (n, ctx) => Exact(a, n, ctx);
            // 3. a label holding a checkbox the user ticked in Use mode: double-click its words, type
            await UseMode(m, true); await ClickOn(m, "[data-t=news]"); await UseMode(m, false);
            a.Note("ticked in Use mode: " + await m.Js("document.querySelector('#news').checked"));
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=lab-news]", "news", "Email me news");
            var box = await m.Js("document.querySelectorAll('[data-t=lab-news] input[type=checkbox]').length");
            await m.Shot("B-2-label-retyped");
            a.Expect(box == "1", "re-wording a label that holds a checkbox keeps its checkbox in the preview (select-all + typing deletes it; the user sees it vanish): checkboxes now " + box);
            await Idle(a);
            var req = Req(a, k); var said = await Said(a); a.Note("label request: " + req + "; said " + J(said));
            var after = await m.Js("(() => { const c = document.querySelector('[data-t=lab-news] input'); return c ? 'checkbox back, checked=' + c.checked : 'no checkbox'; })()");
            a.Note("after the turn: " + after + "; file: " + Regex.Match(a.Read(), "<label data-t=\"lab-news\">.*?</label>").Value);
            await m.Shot("B-2b-label-after");
            a.Expect(after == "checkbox back, checked=true", "after the turn the label's checkbox is there and still ticked as the user left it: " + after);
            a.Expect(!Miss(said), "label words done: " + J(said));
            // 4. a button with an SVG icon: double-click "Send", type
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=send]", "Send", "Send now");
            var ico = await m.Js("document.querySelectorAll('[data-t=send] svg').length");
            await m.Shot("B-3-button-retyped");
            a.Expect(ico == "1", "re-wording a button with an icon keeps its icon in the preview: icons now " + ico);
            await Idle(a);
            req = Req(a, k); said = await Said(a); a.Note("button request: " + req + "; said " + J(said));
            a.Expect(req.Contains("In the file") || req.Contains("<svg"), "the button request says where the words are (exact line) or gives the markup with the icon: " + req);
            a.Expect(Regex.IsMatch(a.Read(), @"<button class=""send""[^>]*><svg[\s\S]*?</svg>Send now</button>") && !Miss(said), "the agent's turn: icon kept, words changed, done: " + Regex.Match(a.Read(), "<button class=\"send\".*?</button>", RegexOptions.Singleline).Value + " / " + J(said));
            // 5. the textarea's words: double-click, type
            await Clear(a); k = a.Prompts.Count;
            var tb = await m.Box("[data-t=msg]");
            await m.DoubleClick(tb.x + 30, tb.y + 18); await Task.Delay(200);
            var tfocus = await m.Js("(() => { const f = document.activeElement; return f ? f.tagName + (f.isContentEditable ? ' editable' : '') : 'none'; })()");
            await m.Type("Hi team"); await Task.Delay(80); await m.Key("Enter", vk: 13); await Task.Delay(200);
            await Idle(a, 600);
            req = Req(a, k);
            a.Note("textarea: focus " + tfocus + "; value " + await m.Js("document.querySelector('#msg').value") + " / text " + await m.Js("document.querySelector('#msg').textContent") + "; request: " + req + "; said " + J(await Said(a)));
            await m.Shot("B-4-textarea");
            a.Expect(req.Contains("Hi team") || (await Said(a)).Any(s => s.Contains("chat")), "re-wording a textarea's words makes a request (or is refused with a word): " + req + " / " + J(await Said(a)));
            // 6. the label of a field (a plain label): the control case
            await Clear(a); k = a.Prompts.Count;
            var t0 = await m.Js("String(performance.timeOrigin)");
            await Retype(m, "[data-t=lab-email]", "Email", "Work email"); await Idle(a);
            a.Note("page loaded again during the label turn: " + (t0 != await m.Js("String(performance.timeOrigin)")) + "; textarea now " + await m.Js("document.querySelector('#msg').value"));
            said = await Said(a); a.Note("label 'Email' → " + Req(a, k) + "; said " + J(said));
            a.Expect(a.Read().Contains(">Work email</label>") && !Miss(said), "a plain label re-worded: done");
        });
        Done(a);
    }

    // =====================================================================================================================
    // C. <details> opened and a modal <dialog> shown in Use mode, then shaped in Shape mode
    // =====================================================================================================================

    const string DialogPage = Head + """
details{border:1px solid #cbd5e1;border-radius:8px;padding:8px 12px;margin:16px 0;max-width:420px}
summary{font-weight:600;cursor:pointer}
dialog{border:0;border-radius:12px;padding:20px;box-shadow:0 10px 40px rgba(0,0,0,.3);max-width:360px}
dialog::backdrop{background:rgba(15,23,42,.55)}
.open-btn{background:#2563eb;color:#fff;border:0;border-radius:6px;padding:8px 14px;font:inherit}
.dlg-title{margin:0 0 8px;color:#0f172a}
</style></head><body>
<h1 data-t="h1">Help centre</h1>
<details data-t="det"><summary data-t="sum">How do refunds work?</summary><p data-t="det-p">Refunds take five days.</p></details>
<button class="open-btn" id="open" data-t="open">Contact us</button>
<dialog id="dlg" data-t="dlg"><h2 class="dlg-title" data-t="dlg-h">Talk to us</h2><p data-t="dlg-p">We answer within a day.</p><form method="dialog"><button data-t="dlg-close">Close</button></form></dialog>
<script>document.getElementById('open').onclick = () => document.getElementById('dlg').showModal();</script>
</body></html>
""";

    [Fact]
    public void C_details_and_modal_dialog()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-dialog", DialogPage, async a =>
        {
            var m = a.M; int k;
            a.Note("opens in: " + await IsUse(m));
            await UseMode(m, true);
            await ClickOn(m, "[data-t=sum]"); await Task.Delay(200);
            a.Expect(await m.Js("document.querySelector('details').open") == "true", "Use mode: a click on the summary opens the details");
            await ClickOn(m, "[data-t=open]"); await Task.Delay(300);
            a.Expect(await m.Js("document.querySelector('#dlg').matches(':modal')") == "true", "Use mode: the button opens the modal dialog");
            await m.Shot("C-1-use-open");
            // Shape mode with the modal open: Ctrl+E reaches the canvas, its pill shows
            await UseMode(m, false);
            a.Note("after Ctrl+E: " + await IsUse(m) + "; mode pill on top: " + await Top(m, "document.getElementById('__cz_mode')"));
            a.Expect(await IsUse(m) == "shape", "Ctrl+E switches to Shape mode while a modal dialog is open");
            a.Expect(await m.Js("document.querySelector('details').open + ',' + document.querySelector('#dlg').open") == "true,true", "Shape mode keeps the open details and the open dialog");
            a.Expect(await Top(m, "document.getElementById('__cz_mode')") == "itself", "the mode pill (Ctrl+E · Shaping) is visible over the modal's backdrop: on top is " + await Top(m, "document.getElementById('__cz_mode')"));
            // select the dialog's heading: the style panel and status must be usable over the modal
            await Pick(m, "[data-t=dlg-h]");
            a.Note("click on the dialog heading selects " + await Selected(m));
            await OpenPanel(m);
            var panelTop = await Top(m, "document.getElementById('__cz_insp')");
            await m.Shot("C-2-shape-panel-over-modal");
            a.Expect(panelTop == "itself", "the style panel (S) opens over the modal dialog and can be clicked: what's on top at its centre is " + panelTop);
            await Esc(m); await Task.Delay(200);
            a.Expect(await m.Js("document.querySelector('#dlg').open") == "true", "Esc in Shape mode (closing the panel / unselecting) doesn't close the page's modal dialog");
            if (await m.Js("document.querySelector('#dlg').open") != "true") { await UseMode(m, true); await ClickOn(m, "[data-t=open]"); await Task.Delay(300); await UseMode(m, false); a.Note("(opened the dialog again in Use mode)"); }
            // re-word the dialog's paragraph and the details' paragraph; a literal agent
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=dlg-p]", "within", "We answer within an hour.");
            await m.Shot("C-3-retyped-in-dialog");
            a.Note("status on top: " + await Top(m, "document.getElementById('__cz_status')"));
            await Idle(a);
            var req = Req(a, k); a.Note("dialog text request: " + req);
            var said = await Said(a); a.Note("said: " + J(said));
            a.Info(Regex.IsMatch(req, "dialog", RegexOptions.IgnoreCase), "the request says the words are in the dialog: " + req);
            a.Expect(!Miss(said), "dialog text done: " + J(said));
            a.Expect(await Top(m, "document.getElementById('__cz_status')") != "dialog#dlg" && await m.Js("!!document.querySelector('#dlg:modal')") == "false", "the status (the verdict) shows over the modal: on top is " + await Top(m, "document.getElementById('__cz_status')"));
            a.Expect(await m.Js("document.querySelector('#dlg').open") == "true", "after the agent's turn the dialog is still open (shaping shows it as a plain dialog, round 13 fix)");
            // the dialog's Close button (<form method="dialog">) in Use mode closes it, as in a browser
            await UseMode(m, true);
            a.Note("Use mode: " + await IsUse(m) + "; on top at Close: " + await Top(m, "document.querySelector('[data-t=dlg-close]')"));
            await ClickOn(m, "[data-t=dlg-close]"); await Task.Delay(300);
            var closed = await m.Js("document.querySelector('#dlg').open");
            a.Expect(closed == "false", "Use mode: the dialog's Close button (form method=dialog) closes it: open=" + closed);
            if (closed != "false") await m.Js("(document.querySelector('#dlg').close(), 'ok')");
            // the open details' words, now the modal is gone
            await UseMode(m, false);
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=det-p]", "five", "Refunds take three days.");
            await Idle(a);
            said = await Said(a); a.Note("details request: " + Req(a, k) + "; said " + J(said));
            a.Expect(a.Prompts.Count > k && !Miss(said), "the open details' words: done");
            a.Expect(await m.Js("document.querySelector('details').open") == "true", "after the agent's turn the details are still open");
            await m.Shot("C-4-after-turns");
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. Tabs, a click menu and a class-built modal: the state opened in Use mode, an agent that follows the request's
    //    advice for "only this one" (a modifier class), a removal in an open menu
    // =====================================================================================================================

    const string TabsPage = Head + """
.tabs{display:flex;gap:4px;margin-bottom:-1px}
.tab{padding:6px 12px;border:1px solid #cbd5e1;background:#f8fafc;font:inherit}
.tab.on{background:#1d4ed8;color:#fff}
.panel{display:none;padding:16px;border:1px solid #cbd5e1;background:#fff;max-width:520px}
.panel.active{display:block}
.dd{position:relative;margin-top:20px}
.menu{display:none;position:absolute;top:36px;left:0;background:#fff;border:1px solid #cbd5e1;padding:4px 0;list-style:none;margin:0;min-width:160px}
.menu.open{display:block}
.menu a{display:block;padding:4px 12px;color:#1f2937;text-decoration:none}
.modal{display:none;position:fixed;inset:0;background:rgba(0,0,0,.45);align-items:center;justify-content:center}
.modal.show{display:flex}
.box{background:#fff;padding:20px;border-radius:10px;width:300px}
</style></head><body>
<div class="tabs" data-t="tabs"><button class="tab on" data-tab="1" data-t="t1">Overview</button><button class="tab" data-tab="2" data-t="t2">Pricing</button><button class="tab" data-tab="3" data-t="t3">FAQ</button></div>
<section class="panel active" id="p1" data-t="p1"><p>Overview text.</p></section>
<section class="panel" id="p2" data-t="p2"><h3>Plans</h3><p data-t="p2-p">Pro costs 9 euros.</p></section>
<section class="panel" id="p3" data-t="p3"><p>FAQ text.</p></section>
<div class="dd"><button id="mb" data-t="mb">Account ▾</button><ul class="menu" id="menu" data-t="menu"><li><a href="#" data-t="m1">Profile</a></li><li><a href="#" data-t="m2">Billing</a></li><li><a href="#" data-t="m3">Sign out</a></li></ul></div>
<p style="margin-top:120px"><button id="om" data-t="om">Subscribe…</button></p>
<div class="modal" id="modal" data-t="modal"><div class="box" data-t="box"><h3>Subscribe</h3><p data-t="box-p">Get news weekly.</p></div></div>
<script>
document.querySelectorAll('.tab').forEach(b => b.onclick = () => { document.querySelectorAll('.tab').forEach(x => x.classList.toggle('on', x === b)); document.querySelectorAll('.panel').forEach(p => p.classList.toggle('active', p.id === 'p' + b.dataset.tab)); });
document.getElementById('mb').onclick = () => document.getElementById('menu').classList.toggle('open');
document.getElementById('om').onclick = () => document.getElementById('modal').classList.add('show');
document.getElementById('modal').onclick = e => { if (e.target.id === 'modal') e.target.classList.remove('show'); };
</script>
</body></html>
""";

    const string TabStateJs = "(() => { const v = s => { const n = document.querySelector(s); return n && getComputedStyle(n).display !== 'none' ? 1 : 0; }; return 'p1=' + v('#p1') + ' p2=' + v('#p2') + ' p3=' + v('#p3') + ' tab2on=' + document.querySelector('[data-t=t2]').classList.contains('on') + ' menu=' + v('#menu') + ' modal=' + v('#modal'); })()";

    [Fact]
    public void D_tabs_menu_modal()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-tabs", TabsPage, async a =>
        {
            var m = a.M; int k;
            await UseMode(m, true);
            await ClickOn(m, "[data-t=t2]"); await ClickOn(m, "[data-t=mb]"); await Task.Delay(200);
            var st0 = await m.Js(TabStateJs); a.Note("Use: Pricing tab + menu open: " + st0);
            Assert.Equal("p1=0 p2=1 p3=0 tab2on=true menu=1 modal=0", st0);
            await UseMode(m, false);
            a.Expect(await m.Js(TabStateJs) == st0, "Shape mode keeps the tab and the open menu: " + await m.Js(TabStateJs));
            // 1. the second tab's words: the request should say it's the second tab's panel (hidden in the file)
            static string Scr(string h) => string.Join("\n", Regex.Matches(h, @"<script\b[\s\S]*?</script>", RegexOptions.IgnoreCase).Select(x => x.Value));
            a.Do = async (n, ctx) => { var b0 = a.Read(); a.Note($"  [agent #{n}] file has CR when the agent reads it: {b0.Contains('\r')}"); await Literal(a, n, ctx); var b1 = a.Read(); a.Note($"  [agent #{n}] scripts same after a literal rewrite: {Scr(b0) == Scr(b1)}"); if (Scr(b0) != Scr(b1)) { var x0 = Scr(b0); var x1 = Scr(b1); int d = 0; while (d < x0.Length && d < x1.Length && x0[d] == x1[d]) d++; a.Note($"  first difference at {d}/{x0.Length}: before {JsonSerializer.Serialize(x0.Substring(Math.Max(0, d - 20), Math.Min(50, x0.Length - Math.Max(0, d - 20))))} after {JsonSerializer.Serialize(x1.Substring(Math.Max(0, d - 20), Math.Min(50, x1.Length - Math.Max(0, d - 20))))}"); } };
            var origin0 = await m.Js("String(performance.timeOrigin)");
            a.Note("file has CR before the request: " + a.Read().Contains('\r') + "; page constant has CR: " + TabsPage.Contains('\r'));
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=p2-p]", "costs", "Pro costs 12 euros."); await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            a.Note("panel 2 text: " + req + "; said " + J(said) + "; state " + await m.Js(TabStateJs));
            a.Note("the page loaded again during the turn: " + (origin0 != await m.Js("String(performance.timeOrigin)")));
            a.Expect(!Miss(said) && await m.Js(TabStateJs) == st0, "panel 2's words done and the tab stays: " + await m.Js(TabStateJs));
            if (await m.Js(TabStateJs) != st0) { await UseMode(m, true); await ClickOn(m, "[data-t=t2]"); await ClickOn(m, "[data-t=mb]"); await UseMode(m, false); a.Note("(Pricing tab and menu opened again)"); }
            a.Info(Regex.IsMatch(req, @"hidden|tab|Pricing|display:\s*none|not shown", RegexOptions.IgnoreCase), "the request says the part is in the Pricing tab's panel, hidden in the file until that tab is clicked: " + req);
            // 2. "only this one" background on panel 2; the agent does what the request suggests: a modifier class
            a.Do = async (n, ctx) =>
            {
                if (ctx.Contains("background-color to #fef9c3") && ctx.Contains("modifier class"))
                {
                    var src = a.Read();
                    src = src.Replace("<section class=\"panel\" id=\"p2\"", "<section class=\"panel panel--hl\" id=\"p2\"").Replace("</style>", ".panel--hl{background:#fef9c3}\n</style>");
                    File.WriteAllText(a.F("index.html"), src); a.Note($"  [agent #{n}] gave #p2 the modifier class panel--hl");
                }
                else await Literal(a, n, ctx);
            };
            await Clear(a); k = a.Prompts.Count;
            var p2 = await m.Box("#p2"); await m.Click(p2.x + p2.w - 10, p2.y + 8); await Task.Delay(150);
            a.Note("click in panel 2's padding selects " + await Selected(m));
            await Field(m, "background-color", "#fef9c3"); await Esc(m); await Idle(a);
            req = Req(a, k); said = await Said(a);
            var st2 = await m.Js(TabStateJs);
            a.Note("panel 2 background: " + req + "; said " + J(said) + "; state " + st2);
            await m.Shot("D-1-after-modifier-class");
            a.Expect(!req.Contains("class=\"panel active\""), "the request names panel 2 by its classes in the file (class=\"panel\"), not with the 'active' the page's script added: " + req);
            a.Expect(st2 == st0, "after the agent adds a modifier class to panel 2 (as the request suggests), the Pricing panel the user was editing is still shown (the script's 'active' class kept): " + st2);
            a.Expect(!said.Any(s => s.Contains("Done")) || st2.Contains("p2=1"), "never 'Done' while the part the user styled has vanished from view: " + J(said));
            a.Do = null;
            // put the tab state back for the rest
            await UseMode(m, true); await ClickOn(m, "[data-t=t2]"); if (await m.Js("getComputedStyle(document.querySelector('#menu')).display") == "none") await ClickOn(m, "[data-t=mb]"); await UseMode(m, false);
            // 3. Delete an item of the open menu
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=m2]"); a.Note("click on Billing selects " + await Selected(m));
            await Del(m); await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("remove Billing: " + req + "; said " + J(said) + "; state " + await m.Js(TabStateJs) + "; file has Billing: " + a.Read().Contains("Billing"));
            a.Expect(!a.Read().Contains("Billing") && !Miss(said), "the menu item is removed: " + J(said));
            a.Expect((await m.Js(TabStateJs)).Contains("menu=1"), "the menu stays open after the removal");
            // 4. the class-built modal: opened in Use mode, its words re-worded in Shape mode
            await UseMode(m, true); await ClickOn(m, "[data-t=om]"); await Task.Delay(200); await UseMode(m, false);
            a.Expect((await m.Js(TabStateJs)).Contains("modal=1"), "the class-built modal opened in Use mode stays open in Shape mode");
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=box-p]", "weekly", "Get news monthly."); await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("modal text: " + req + "; said " + J(said) + "; state " + await m.Js(TabStateJs));
            await m.Shot("D-2-modal");
            a.Expect(!Miss(said) && (await m.Js(TabStateJs)).Contains("modal=1"), "modal words done, the modal stays open");
            a.Info(Regex.IsMatch(req, @"hidden|modal|display:\s*none|not shown|opened|Subscribe", RegexOptions.IgnoreCase), "the request says the words are in the modal hidden until 'Subscribe…' is clicked: " + req);
        });
        Done(a);
    }

    // =====================================================================================================================
    // E. Things that move on their own: a pulsing badge (an animation on its colour), a spinner (rotating), a carousel
    //    on a timer, a button with a hover transition, a heading that fades in
    // =====================================================================================================================

    const string MotionPage = Head + """
.live{display:inline-block;padding:4px 10px;border-radius:999px;color:#fff;background:#16a34a;animation:pulse 1s infinite alternate}
@keyframes pulse{from{background-color:#16a34a}to{background-color:#4ade80}}
.spin{width:48px;height:48px;box-sizing:border-box;border:6px solid #93c5fd;border-top-color:#1d4ed8;border-radius:50%;animation:spin 1.2s linear infinite;margin:16px 0}
@keyframes spin{to{transform:rotate(360deg)}}
.carousel{width:600px;overflow:hidden;border:1px solid #cbd5e1}
.track{display:flex;transition:transform .4s}
.slide{flex:0 0 600px;height:140px;display:flex;align-items:center;justify-content:center;font-size:28px;color:#fff}
.s1{background:#1d4ed8}.s2{background:#7c3aed}.s3{background:#db2777}
.cta{background:#0f172a;color:#fff;padding:10px 18px;border-radius:8px;border:0;margin-top:16px;font:inherit;transition:background-color .6s, transform .6s}
.cta:hover{background:#334155;transform:translateY(-2px)}
.cta2{background:#7c2d12;color:#fff;padding:10px 18px;border-radius:8px;border:0;margin:16px 0 0 12px;font:inherit;transition:background-color .5s}
.fade{animation:fadein 2s both}
@keyframes fadein{from{opacity:0}to{opacity:1}}
</style></head><body>
<h1 class="fade" data-t="h1">Live now</h1>
<p><span class="live" data-t="live">LIVE</span> <span data-t="note">Streaming from Lisbon.</span></p>
<div class="spin" data-t="spin"></div>
<div class="carousel" data-t="car"><div class="track" id="track"><div class="slide s1" data-t="s1">First slide</div><div class="slide s2" data-t="s2">Second slide</div><div class="slide s3" data-t="s3">Third slide</div></div></div>
<button class="cta" data-t="cta">Start trial</button><button class="cta2" data-t="cta2">Book a demo</button>
<script>let i = 0; setInterval(() => { i = (i + 1) % 3; document.getElementById('track').style.transform = 'translateX(' + (-600 * i) + 'px)'; }, 1500);</script>
</body></html>
""";

    [Fact]
    public void E_motion()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-motion", MotionPage, async a =>
        {
            var m = a.M; int k;
            await UseMode(m, false);
            // 1. the pulsing badge: its colour comes from an animation
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=live]"); await Field(m, "background-color", "#dc2626");
            var prev = new List<string>(); for (int i = 0; i < 4; i++) { prev.Add(await Css(a, "[data-t=live]", "background-color")); await Task.Delay(300); }
            a.Note("badge preview over 1.2 s: " + string.Join(", ", prev));
            await m.Shot("E-1-badge-preview");
            await Esc(m); await Idle(a);
            var req = Req(a, k); var said = await Said(a);
            var after = new List<string>(); for (int i = 0; i < 4; i++) { after.Add(await Css(a, "[data-t=live]", "background-color")); await Task.Delay(300); }
            a.Note("badge request: " + req + "; said " + J(said) + "; shown after: " + string.Join(", ", after));
            a.Expect(prev.All(c => c == "rgb(220, 38, 38)"), "the preview shows red: " + string.Join(", ", prev));
            a.Expect(Regex.IsMatch(req, "animation|keyframes|pulse", RegexOptions.IgnoreCase), "the request says the badge's colour comes from its animation (@keyframes pulse), so an agent changes the right thing: " + req);
            a.Expect(after.All(c => c == "rgb(220, 38, 38)") || Miss(said), "after the agent's turn the badge is red as previewed, or the user is told it isn't: shown " + string.Join(", ", after) + "; said " + J(said));
            // 2. the spinner, moved a little: a rotating part isn't 'resized'
            await Clear(a); k = a.Prompts.Count;
            var sp = await m.Box("[data-t=spin]");
            var nt = await m.Box("[data-t=note]");
            await Esc(m); await Esc(m);
            a.Note("before the press: on top at the spinner " + await Top(m, "document.querySelector('[data-t=spin]')") + "; spinner box " + sp);
            await m.Move(sp.x + sp.w / 2, sp.y + sp.h / 2); await m.Down(sp.x + sp.w / 2, sp.y + sp.h / 2);
            await Task.Delay(60); a.Note("pressed: selected " + await Selected(m));
            for (int i = 1; i <= 14; i++) { await m.Move(sp.x + sp.w / 2 + (nt.x + nt.w + 20 - sp.x - sp.w / 2) * i / 14, sp.y + sp.h / 2 + (nt.y + nt.h / 2 - sp.y - sp.h / 2) * i / 14, pressed: true); await Task.Delay(16); }
            await Task.Delay(150);
            var copy = await m.Js("(() => { const c = document.querySelector('#__cz_layer > *'); if (!c) return 'none'; const r = c.getBoundingClientRect(); return Math.round(c.offsetWidth) + 'x' + Math.round(c.offsetHeight) + ' (box ' + Math.round(r.width) + 'x' + Math.round(r.height) + ')'; })()");
            await m.Shot("E-2-spinner-lifted");
            await m.Up(nt.x + nt.w + 20, nt.y + nt.h / 2); await Task.Delay(300);
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("spinner lifted copy " + copy + "; request: " + req + "; said " + J(said));
            a.Expect(copy.StartsWith("48x48"), "the lifted spinner is its own size (48×48), not its rotated bounding box: " + copy);
            a.Expect(!Regex.IsMatch(req, @"resiz|Resize|\d+×\d+"), "moving a spinning part doesn't ask to resize it: " + req);
            a.Expect(!said.Any(s => Regex.IsMatch(s, @"is \d+×\d+, asked")), "no false size miss on a rotating part: " + J(said));
            // 3. the carousel: select the second slide while it shows, re-word it while the timer moves it away
            await Clear(a); k = a.Prompts.Count;
            for (int i = 0; i < 40 && await m.Js("document.getElementById('track').style.transform") != "translateX(-600px)"; i++) await Task.Delay(100);
            await Task.Delay(450);
            var s2 = await At(m, "[data-t=s2]", "Second");
            await m.DoubleClick(s2.x, s2.y); await Task.Delay(200);
            var grip0 = await m.Js("(() => { const g = document.getElementById('__cz_grip'); return g ? getComputedStyle(g).display + ' ' + Math.round(g.getBoundingClientRect().left) : 'none'; })()");
            await Task.Delay(1700);   // the timer moves it away meanwhile
            var editing = await m.Js("document.querySelector('[data-t=s2]').isContentEditable + ' focus=' + (document.activeElement && document.activeElement.dataset.t) + ' x=' + Math.round(document.querySelector('[data-t=s2]').getBoundingClientRect().left)");
            await m.Shot("E-3-slide-editing-moved");
            await m.Type("Slide two"); await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("slide 2 while editing (after the timer moved it): " + editing + "; grip at dblclick " + grip0 + "; request: " + req + "; said " + J(said));
            a.Expect(a.Read().Contains(">Slide two<") && !Miss(said), "slide 2 re-worded while the carousel moves: done: " + J(said));
            // the slide restyled: picked when visible, checked when off screen
            await Clear(a); k = a.Prompts.Count;
            for (int i = 0; i < 40 && await m.Js("document.getElementById('track').style.transform") != "translateX(-600px)"; i++) await Task.Delay(100);
            await Task.Delay(450);
            var b2 = await m.Box("[data-t=s2]"); await m.Click(b2.x + 30, b2.y + 20); await Task.Delay(150);
            var selNow = await Selected(m);
            await Field(m, "background-color", "#0f766e");
            await Task.Delay(1600);
            var outline = await m.Js("(() => { const s = document.querySelector('[data-t=s2]'); const r = s.getBoundingClientRect(); const i = document.getElementById('__cz_insp'); return 'slide x=' + Math.round(r.left) + ' panel=' + (i ? Math.round(i.getBoundingClientRect().left) + ',' + Math.round(i.getBoundingClientRect().top) : 'none'); })()");
            await m.Shot("E-4-slide-panel-after-timer");
            await Esc(m); await Idle(a);
            said = await Said(a);
            a.Note("slide 2 selected " + selNow + "; after the timer: " + outline + "; request " + Req(a, k) + "; said " + J(said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=s2]", "background-color") == "rgb(15, 118, 110)", "slide 2 restyled while the carousel moves: done, no false miss: " + J(said));
            // 4. the hover button (round 11's resting value) and the fading heading: regression
            await Clear(a); k = a.Prompts.Count;
            await Esc(m); await Pick(m, "[data-t=cta]"); a.Note("cta click selects " + await Selected(m) + "; panel open before: " + await m.Js("!!document.getElementById('__cz_insp')"));
            await Field(m, "background-color", "#059669"); a.Note("cta panel for: " + await m.Js("(() => { const i = document.getElementById('__cz_insp'); return i ? i.shadowRoot.textContent.slice(0, 40) : 'none'; })()") + "; cta now " + await Css(a, "[data-t=cta]", "background-color"));
            await Esc(m); await m.Move(900, 650); await Idle(a);
            req = Req(a, k); said = await Said(a); a.Note("cta: " + req + "; said " + J(said));
            a.Expect(req.Contains("it was rgb(15, 23, 42)") && !Miss(said), "the hover button (a transition on its colour) restyled: a request is sent, its old value is the resting one, the check is right: " + req + " / " + J(said));
            // 5. a button with only a colour transition (no hover rule), the pointer away from it
            await Clear(a); k = a.Prompts.Count;
            await Esc(m); await Pick(m, "[data-t=cta2]"); await m.Move(900, 650); await Task.Delay(300);
            await Field(m, "background-color", "#1d4ed8"); await Task.Delay(700);
            var shown = await Css(a, "[data-t=cta2]", "background-color");
            await m.Shot("E-5-transition-preview");
            await Esc(m); await Idle(a);
            req = Req(a, k); said = await Said(a);
            a.Note("cta2 (transition only): preview shows " + shown + "; request " + req + "; said " + J(said));
            a.Expect(shown == "rgb(29, 78, 216)" && req.Contains("#1d4ed8"), "a part with a colour transition: the colour the preview shows is sent to the agent (not dropped as 'the value it already has'): " + req);
        });
        Done(a);
    }

    // =====================================================================================================================
    // F. Media: a background video, an image (alt, title), a <picture>, a <video> and an <audio> with controls, an
    //    <iframe>, a button with an SVG icon, a lazy image far down
    // =====================================================================================================================

    static readonly string MediaPage = Head.Replace("margin:24px", "margin:0") + """
.hero{position:relative;height:220px;overflow:hidden;display:flex;align-items:center;justify-content:center;background:#0f172a}
.hero video{position:absolute;inset:0;width:100%;height:100%;object-fit:cover;z-index:0}
.hero h1{position:relative;z-index:1;color:#fff;font-size:40px;margin:0}
.media{display:flex;gap:16px;padding:16px;align-items:flex-start;flex-wrap:wrap}
.icon-btn{display:inline-flex;gap:6px;align-items:center;padding:8px 12px;border:1px solid #cbd5e1;border-radius:6px;background:#fff;font:inherit}
iframe{border:1px solid #cbd5e1}
</style></head><body>
<section class="hero" data-t="hero"><video autoplay muted loop playsinline poster="pic2.svg" data-t="bgv"></video><h1 data-t="hero-h">Ride the wave</h1></section>
<div class="media" data-t="media">
<img src="pic.svg" alt="A red circle" title="Our logo" width="120" height="120" data-t="img">
<picture data-t="pic"><source srcset="pic2.svg" media="(min-width: 600px)"><img src="pic.svg" alt="Responsive art" width="120" height="120" data-t="pic-img"></picture>
<video controls width="240" height="135" poster="pic.svg" data-t="vid"></video>
<audio controls data-t="aud"></audio>
<iframe srcdoc="<p style='font:14px sans-serif;margin:8px'>Embedded map</p>" width="240" height="135" title="Map" data-t="ifr"></iframe>
<button class="icon-btn" data-t="ibtn"><svg width="16" height="16" viewBox="0 0 16 16" data-t="ibtn-svg"><circle cx="8" cy="8" r="6" fill="#2563eb"/></svg>Download</button>
</div>
<div style="height:1200px"></div>
<img loading="lazy" src="pic.svg" alt="Lazy picture" width="200" height="200" data-t="lazy">
</body></html>
""";

    [Fact]
    public void F_media()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-media", MediaPage, async a =>
        {
            var m = a.M; int k;
            a.Note("opens in: " + await IsUse(m));
            await UseMode(m, false);
            await m.Shot("F-0-start");
            // what a click selects
            await m.Js("(addEventListener('mousedown', e => { window.__md = (e.target.tagName || '?') + (e.target.dataset && e.target.dataset.t ? '[' + e.target.dataset.t + ']' : '') + ' path0=' + (e.composedPath()[0].tagName || e.composedPath()[0].nodeName) + ' default=' + e.defaultPrevented; }, true), 'ok')");
            var picks = new Dictionary<string, string>();
            foreach (var t in new[] { "img", "pic-img", "vid", "aud", "ifr", "ibtn-svg", "ibtn", "hero-h" })
            { await Esc(m); await Pick(m, $"[data-t={t}]"); picks[t] = await Selected(m); a.Note($"click on {t} selects {picks[t]} (mousedown target {await m.Js("window.__md || 'none'")}; classes {await m.Js($"document.querySelector('[data-t={t}]').className")})"); await m.Js("(window.__md = null, 'ok')"); }
            var hero = await m.Box("[data-t=hero]"); await Esc(m); await m.Click(hero.x + 40, hero.y + 30); await Task.Delay(150);
            a.Note("click on the hero's empty area (the background video) selects " + await Selected(m));
            var vb = await m.Box("[data-t=vid]"); await Esc(m); await m.Click(vb.x + 16, vb.y + vb.h - 16); await Task.Delay(300);
            a.Note("click on the video's play control in Shape mode: selects " + await Selected(m) + ", paused=" + await m.Js("document.querySelector('[data-t=vid]').paused"));
            a.Expect(picks["ifr"].StartsWith("iframe"), "a click on an iframe selects the iframe: " + picks["ifr"]);
            a.Expect(picks["ibtn-svg"].StartsWith("button"), "a click on a button's 16px icon selects the button (as a click on its word does), not the icon alone: " + picks["ibtn-svg"]);
            a.Expect(picks["vid"].StartsWith("video") && picks["aud"].StartsWith("audio") && picks["img"].StartsWith("img"), "video, audio, img are selectable: " + string.Join(", ", picks.Select(p => p.Key + "→" + p.Value)));
            // the image's alt: a double-click
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            var ib = await m.Box("[data-t=img]"); await m.DoubleClick(ib.x + 60, ib.y + 60); await Task.Delay(300);
            var focus = await m.Js("(() => { const f = document.activeElement; return f ? f.tagName + (f.isContentEditable ? ' editable' : '') : 'none'; })()");
            await m.Type("Acme logo"); await m.Key("Enter", vk: 13); await Idle(a, 600);
            a.Note("double-click on the image: focus " + focus + "; requests " + Req(a, k) + "; said " + J(await Said(a)));
            a.Expect(a.Prompts.Count > k && Req(a, k).Contains("Acme logo"), "a double-click on an image lets the user change its alt words (still chat only): " + Req(a, k));
            // the iframe: press-drag it after the button
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            var fb = await m.Box("[data-t=ifr]"); var bb = await m.Box("[data-t=ibtn]");
            await m.Drag(fb.x + fb.w / 2, fb.y + fb.h / 2, bb.x + bb.w + 30, bb.y + bb.h / 2, steps: 14); await Task.Delay(300);
            var lifted = await m.Js("document.querySelectorAll('#__cz_layer > *').length + ' floating; ghost=' + !!document.querySelector('[data-t=ifr].__cz_ghost,[data-t=ifr].__cz_gone')");
            await m.Shot("F-1-iframe-drag");
            var liftedWhat = await m.Js("(() => { const c = document.querySelector('#__cz_layer > *'); return c ? c.tagName.toLowerCase() + (c.dataset.t ? '[' + c.dataset.t + ']' : '') : 'nothing'; })()");
            await Esc(m); await Task.Delay(300); await Idle(a, 300);
            a.Note("press-drag the iframe lifts " + liftedWhat + ": " + lifted + "; request " + Req(a, k));
            a.Expect(liftedWhat.StartsWith("iframe"), "a press-drag on an iframe lifts the iframe (not the whole row around it): lifted " + liftedWhat);
            // the video: restyle (border-radius) — done, no false miss
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=vid]"); await Field(m, "border-radius", "12px"); await Esc(m); await Idle(a);
            var said = await Said(a); a.Note("video radius: " + Req(a, k) + "; said " + J(said));
            a.Expect(!Miss(said) && a.Prompts.Count > k, "video restyled: " + J(said));
            // the picture's image moved before the image: the request names the <picture> (the img alone would leave its <source> behind)
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            var pb = await m.Box("[data-t=pic-img]"); var ib2 = await m.Box("[data-t=img]");
            await m.Drag(pb.x + pb.w / 2, pb.y + pb.h / 2, ib2.x + 10, ib2.y + ib2.h / 2, steps: 14); await Task.Delay(300);
            await m.Key("Enter", vk: 13); await Idle(a);
            var req = Req(a, k); said = await Said(a);
            var file = a.Read();
            a.Note("picture moved: " + req + "; said " + J(said) + "; file order: " + string.Join(" ", Regex.Matches(file, "data-t=\"(img|pic|pic-img)\"").Select(x => x.Groups[1].Value)));
            a.Expect(!Regex.IsMatch(file, @"<picture[^>]*>\s*<source[^>]*>\s*</picture>"), "moving a <picture>'s image doesn't leave an empty <picture> with only its <source> behind");
            // the lazy image far down: selected and re-sized by the panel, named by its alt
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=lazy]"); await Field(m, "border-radius", "50%"); await Esc(m); await Idle(a);
            said = await Said(a); a.Note("lazy image: " + Req(a, k) + "; said " + J(said));
            a.Expect(Req(a, k).Contains("Lazy picture") && !Miss(said), "the lazy image is named by its alt and done");
        });
        Done(a);
    }

    // =====================================================================================================================
    // G. A reload after the agent's turn (it touched the page's script, or removed a part the script names) while the user
    //    had a tab, an open details and a modal open: is the state kept, or is the user told?
    // =====================================================================================================================

    [Fact]
    public void G_reload_loses_state()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("G-reload", TabsPage.Replace("<p style=\"margin-top:120px\">", "<details data-t=\"det\"><summary data-t=\"sum\">More</summary><p>Hidden words.</p></details><p style=\"margin-top:120px\">"), async a =>
        {
            var m = a.M; int k;
            const string StateJs = "(() => { const t2 = document.querySelector('[data-t=t2]'), p2 = document.querySelector('#p2'), d = document.querySelector('details'); return 'tab2on=' + !!(t2 && t2.classList.contains('on')) + ' p2shown=' + !!(p2 && getComputedStyle(p2).display !== 'none') + ' det=' + !!(d && d.open); })()";
            async Task Open()
            {
                await UseMode(m, true);
                if (!(await m.Js(StateJs)).Contains("tab2on=true")) await ClickOn(m, "[data-t=t2]");
                if (!(await m.Js(StateJs)).Contains("det=true")) await ClickOn(m, "[data-t=sum]");
                await Task.Delay(200); await UseMode(m, false);
            }
            // every status line and chip through the turn, re-armed after each page load
            async Task<List<string>> Through(int extra = 3000)
            {
                var all = new List<string>(); var origin = await m.Js("String(performance.timeOrigin)"); int loads = 0;
                var end = DateTime.Now.AddSeconds(40); DateTime? idleAt = null;
                while (DateTime.Now < end)
                {
                    await m.Js(WatchJs);
                    var o = await m.Js("String(performance.timeOrigin)"); if (o != origin) { loads++; origin = o; }
                    foreach (var x in await Said(a)) if (!all.Contains(x)) all.Add(x);
                    var idle = Volatile.Read(ref a.Busy) == 0 && a.Prompts.Count > 0 && await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0";
                    if (idle) { idleAt ??= DateTime.Now; if ((DateTime.Now - idleAt.Value).TotalMilliseconds > extra) break; } else idleAt = null;
                    await Task.Delay(100);
                }
                all.Insert(0, "(page loads: " + loads + ")");
                return all;
            }
            await Open();
            var st0 = await m.Js(StateJs); a.Note("Use: Pricing tab, details open: " + st0);
            Assert.Equal("tab2on=true p2shown=true det=true", st0);
            // 1. a plain words request; the agent's editor writes the file with \n line endings (the page had \r\n)
            a.Do = async (n, ctx) => { await Literal(a, n, ctx, keepEol: false); a.Note($"  [agent #{n}] wrote the file with LF line endings"); };
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=p2-p]", "costs", "Pro costs 12 euros.");
            var said = await Through();
            var st1 = await m.Js(StateJs);
            a.Note("1. words, file re-saved with LF: " + st1 + "; said " + J(said));
            await m.Shot("G-1-after-lf");
            a.Expect(st1 == st0, "a turn whose only change to the script is its line endings (CRLF → LF) doesn't reload the app: the Pricing tab and the open details stay: " + st1 + " / " + J(said));
            // 2. the user removes the FAQ tab (its class is in the page's script: the canvas reloads the page)
            a.Do = null;
            await Open();
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=t3]"); await Del(m);
            said = await Through();
            var st2 = await m.Js(StateJs);
            a.Note("2. the agent removed the FAQ tab: " + st2 + "; mode " + await IsUse(m) + "; request " + Req(a, k) + "; said " + J(said));
            await m.Shot("G-2-after-remove-reload");
            a.Expect(st2 == st0 || said.Any(s => Regex.IsMatch(s, "reload|loaded again|ran again|state|open again", RegexOptions.IgnoreCase)),
                "the page reloaded after the turn: the Pricing tab and the open details are kept, or the user is told the page was reloaded (and what to open again): " + st2 + " / " + J(said));
            // 3. the agent also tidies the script while changing words (an agent doing extra work)
            await Open();
            a.Do = async (n, ctx) => { await Literal(a, n, ctx); File.WriteAllText(a.F("index.html"), a.Read().Replace("<script>", "<script>// tabs, menu and modal\r\n")); a.Note($"  [agent #{n}] also commented the script"); };
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=p2-p]", "12", "Pro costs 15 euros.");
            said = await Through();
            var st3 = await m.Js(StateJs);
            a.Note("3. a turn that also touched the script: " + st3 + "; mode " + await IsUse(m) + "; said " + J(said));
            await m.Shot("G-3-after-script-edit");
            a.Expect(st3 == st0 || said.Any(s => Regex.IsMatch(s, "reload|loaded again|ran again|state|open again", RegexOptions.IgnoreCase)),
                "after a reload the Pricing panel the user just edited is shown again, or the user is told why it's gone: " + st3 + " / " + J(said));
        });
        Done(a);
    }
}
