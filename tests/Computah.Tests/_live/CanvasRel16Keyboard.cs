using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 16: keyboard-only use, accessibility, right-to-left and international pages. Everything a mouse
/// user can do, done with keys only (Tab walk, Enter/F2, S, Ctrl+Up/Down, Ctrl+D, Delete, Ctrl+Z/Y, Ctrl+E, the menu
/// key, Alt, the chips); the canvas's own UI for assistive tech (roles, names, live status, contrast) and what it does to
/// the page's own accessibility; requests about accessibility (alt, aria-label, a button's name, a copied field's label);
/// and dir=rtl pages (drops before/after, Keep my spot, Ctrl+Up/Down, words with mixed bidi, logical paddings).
/// COMPUTAH_LIVE=1 only. Synthetic DevTools input only.
[Collection("webview2")]
public class CanvasRel16Keyboard
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness (round 13's) ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "", Root = "";
        public Func<int, string, Task>? Do;
        public string Reply = "Done.";
        public int Delay = 300;
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Info(bool ok, string what) => Note((ok ? "   ok: " : "   info (not counted): ") + what);
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public string Read() => File.Exists(M.Path) ? File.ReadAllText(M.Path) : "(no file)";
    }

    static async Task Literal(Ag a, int n, string ctx, string mode = "literal")
    {
        var src = File.ReadAllText(a.M.Path);
        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, {JsonSerializer.Serialize(mode)})");
        using var jd = JsonDocument.Parse(raw);
        foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) a.Note($"  [agent #{n}] hit {h.GetString()}");
        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n}] {l.GetString()}");
        var now = jd.RootElement.GetProperty("src").GetString()!;
        if (now != src) File.WriteAllText(a.M.Path, now);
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

    static Ag Scenario(string name, string page, Func<Ag, Task> act, int w = 1000, int h = 700)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var root = Path.Combine(Path.GetTempPath(), "cz-r16-" + Guid.NewGuid().ToString("N")[..6], "site");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.html"), page);
        File.WriteAllText(Path.Combine(root, "pic.svg"), """<svg xmlns="http://www.w3.org/2000/svg" width="120" height="80"><rect width="120" height="80" fill="#0ea5e9"/></svg>""");
        var path = Path.Combine(root, "index.html");
        Ag? a = null; string error = "";
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r16", Title = "Keys", Path = path })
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
                    await m.Js(WatchJs); await m.Js(TrapJs);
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

    const string WatchJs = "(() => { if (window.__r16) return 'had'; const W = window.__r16 = { said: [] }; let cur = {};" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; if (cur[id] !== t) { cur[id] = t; if (t) W.said.push(id.slice(5) + ': ' + t); } } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    /// the canvas's 'menu' and 'chat' messages are caught here (they would open a real WPF menu / chat window on the screen)
    const string TrapJs = "(() => { if (window.__r16msgs) return 'had'; window.__r16msgs = []; const wv = chrome.webview, o = wv.postMessage.bind(wv);" +
        "const f = s => { let m = null; try { m = JSON.parse(s); } catch (e) {} if (m && (m.t === 'menu' || m.t === 'chat')) { window.__r16msgs.push(m); return; } o(s); };" +
        "try { wv.postMessage = f; } catch (e) {} if (wv.postMessage !== f) Object.defineProperty(wv, 'postMessage', { value: f, configurable: true }); return wv.postMessage === f ? 'ok' : 'not patched'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js(TrapJs); await a.M.Js("(window.__r16.said = [], window.__r16msgs.length = 0, 'ok')"); }
    static async Task<List<string>> Said(Ag a) { try { return JsonSerializer.Deserialize<List<string>>(await a.M.Js("JSON.stringify(window.__r16 ? window.__r16.said : [])")) ?? new(); } catch { return new(); } }
    static Task<string> Msgs(Ag a) => a.M.Js("JSON.stringify(window.__r16msgs || [])");
    static bool Miss(List<string> said) => said.Any(s => s.StartsWith("again:") || s.Contains("Not as asked") || s.Contains("not as asked") || s.Contains("didn't change") || s.Contains("Not done"));
    static string J(List<string> said) => string.Join(" / ", said);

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

    // ---------- the keyboard ----------

    /// Alt pressed and let go alone, as Windows reports it (altKey on while it is down)
    static async Task AltTap(CanvasMouse m)
    {
        foreach (var (type, mods) in new[] { ("rawKeyDown", 1), ("keyUp", 0) })
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type, key = "Alt", code = "AltLeft", modifiers = mods, windowsVirtualKeyCode = 18, nativeVirtualKeyCode = 18, isSystemKey = type == "keyUp" }));
        await Task.Delay(60);
        // DevTools never delivers the Alt key-up to the page (the browser keeps it as its own accelerator); a real one
        // reaches it (the window hook stops only the system menu): the key-up the page would get, sent to it
        // (a real key-up's target is the focused element: the body while shaping)
        await m.Js("((document.activeElement || document.body).dispatchEvent(new KeyboardEvent('keyup', { key: 'Alt', code: 'AltLeft', bubbles: true, cancelable: true, composed: true })), 'ok')");
        await Task.Delay(100);
    }
    static Task Tab(CanvasMouse m, bool back = false) => m.Key("Tab", back ? "shift" : "", "Tab", 9);
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static Task Enter(CanvasMouse m) => m.Key("Enter", vk: 13);
    static Task Del(CanvasMouse m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task Undo(CanvasMouse m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400); }
    static async Task Redo(CanvasMouse m) { await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(400); }
    static Task<string> IsUse(CanvasMouse m) => m.Js("document.body.classList.contains('__cz_use') ? 'use' : 'shape'");
    static async Task UseMode(CanvasMouse m, bool use)
    {
        var now = await m.Js("document.body.classList.contains('__cz_use')") == "true";
        if (now != use) { await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(250); }
    }
    static Task<string> Selected(CanvasMouse m) => m.Js("(() => { const n = [...document.querySelectorAll('.__cz_sel')][0]; return n ? (n.dataset.t || n.tagName.toLowerCase()) : 'none'; })()");
    /// where the keyboard focus is (through the style panel's shadow root)
    const string FocusJs = "(() => { let a = document.activeElement, p = ''; while (a && a.shadowRoot && a.shadowRoot.activeElement) { p += (a.id || a.tagName) + '>'; a = a.shadowRoot.activeElement; } " +
        "return a ? p + a.tagName.toLowerCase() + (a.id ? '#' + a.id : '') + (a.dataset && a.dataset.t ? '[' + a.dataset.t + ']' : '') + (a.dataset && a.dataset.prop ? '{' + a.dataset.prop + '}' : '') + (a.className && typeof a.className === 'string' && a.className.trim() ? '.' + a.className.trim().split(/\\s+/)[0] : '') + (a.isContentEditable ? ' editable' : '') : 'none'; })()";
    static Task<string> Focus(CanvasMouse m) => m.Js(FocusJs);
    /// Tab until the part with this data-t is selected (at most n presses); true when it is
    static async Task<bool> TabTo(CanvasMouse m, string t, int n = 30, bool back = false)
    {
        for (int i = 0; i < n; i++) { if (await Selected(m) == t) return true; await Tab(m, back); }
        return await Selected(m) == t;
    }
    static async Task<string> Order(CanvasMouse m, string sel) => await m.Js($"[...document.querySelectorAll({JsonSerializer.Serialize(sel)})].filter(n => !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost') && !n.closest('#__cz_layer')).map(n => n.dataset.t).join(',')");
    static string FileOrder(string file, string prefix) => string.Join(",", Regex.Matches(file, $@"data-t=""({prefix}\d)""").Select(x => x.Groups[1].Value));

    /// WCAG contrast of two CSS colours (computed rgb/rgba over an opaque base)
    const string ContrastJs = "window.__contrast = (fg, bg, base) => { const p = c => { const m = /rgba?\\(([^)]+)\\)/.exec(c); const v = m[1].split(',').map(Number); return { r: v[0], g: v[1], b: v[2], a: v.length > 3 ? v[3] : 1 }; };" +
        "const over = (t, u) => ({ r: t.r * t.a + u.r * (1 - t.a), g: t.g * t.a + u.g * (1 - t.a), b: t.b * t.a + u.b * (1 - t.a), a: 1 });" +
        "const L = c => { const f = x => { x /= 255; return x <= 0.03928 ? x / 12.92 : Math.pow((x + 0.055) / 1.055, 2.4); }; return 0.2126 * f(c.r) + 0.7152 * f(c.g) + 0.0722 * f(c.b); };" +
        "const B = base ? p(base) : { r: 255, g: 255, b: 255, a: 1 }; const b2 = over(p(bg), B), f2 = over(p(fg), b2); const x = L(f2), y = L(b2); return Math.round((Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05) * 100) / 100; }; 'ok'";

    const string Head = """<!doctype html><html lang="en"><head><meta charset="utf-8"><title>Keys</title><style>body{font-family:Segoe UI,sans-serif;margin:24px;color:#1f2937;background:#fff}""";

    // =====================================================================================================================
    // A. Keyboard only: every kind of request without the mouse (the pointer never touches the page)
    // =====================================================================================================================

    const string KeysPage = Head + """
.cards{display:flex;flex-direction:column;gap:10px;max-width:520px}
.card{border:1px solid #cbd5e1;border-radius:8px;padding:10px 14px}
.icon-btn{background:#2563eb;color:#fff;border:0;border-radius:6px;padding:6px 10px}
input{font:inherit;padding:6px 8px;border:1px solid #cbd5e1;border-radius:6px}
</style></head><body>
<h1 data-t="h1">Team notes</h1>
<p data-t="intro">Short notes for the whole team.</p>
<img src="pic.svg" alt="A blue banner" data-t="img" width="120" height="80">
<p><input id="q" placeholder="Search notes" data-t="q"></p>
<button class="icon-btn" aria-label="Close panel" data-t="close"><svg width="14" height="14" viewBox="0 0 14 14"><path d="M2 2 L12 12 M12 2 L2 12" stroke="currentColor" stroke-width="2"/></svg></button>
<div class="cards" data-t="cards">
<div class="card" data-t="c1">Alpha plan</div>
<div class="card" data-t="c2">Beta plan</div>
<div class="card" data-t="c3">Gamma plan</div>
</div>
</body></html>
""";

    [Fact]
    public void A_keyboard_walk_and_edit()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-keys", KeysPage, async a =>
        {
            var m = a.M; int k;
            await UseMode(m, false);
            a.Note("start: mode " + await IsUse(m) + ", focus " + await Focus(m) + ", selected " + await Selected(m));
            // 1. Tab walks the parts; Shift+Tab back; the selection is visible
            var walk = new List<string>();
            for (int i = 0; i < 9; i++) { await Tab(m); walk.Add(await Selected(m)); }
            a.Note("Tab walk: " + string.Join(" → ", walk) + "; focus stays " + await Focus(m));
            a.Expect(walk.Contains("h1") && walk.Contains("c2") && walk.Contains("img") && walk.Contains("close"), "Tab reaches the heading, the picture, the button and the cards: " + string.Join(",", walk));
            await Tab(m, back: true); a.Note("Shift+Tab → " + await Selected(m));
            var ring = await m.Js("(() => { const n = document.querySelector('.__cz_sel'); const c = getComputedStyle(n); return c.outlineStyle + ' ' + c.outlineWidth + ' ' + c.outlineColor; })()");
            await m.Js(ContrastJs);
            var ringC = await m.Js("String(__contrast(getComputedStyle(document.querySelector('.__cz_sel')).outlineColor, 'rgb(255, 255, 255)'))");
            a.Note("selection ring: " + ring + "; contrast against the white page " + ringC + ":1");
            a.Expect(double.Parse(ringC) >= 3, "the keyboard selection ring (the only focus indicator while shaping) has at least 3:1 contrast against a white page (WCAG 1.4.11): " + ringC + ":1, " + ring);
            await m.Shot("A-1-tab-selected");
            // 2. Enter on a card: words typed in place
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "c2"), "Tab reaches card 2");
            await Enter(m); await Task.Delay(200);
            var f2 = await Focus(m); a.Note("Enter on card 2: focus " + f2);
            a.Expect(f2.Contains("editable"), "Enter on a selected part starts typing its words: focus " + f2);
            await m.Type("Beta plan v2"); await Enter(m); await Idle(a);
            a.Note("text request: " + Req(a, k) + "; said " + J(await Said(a)) + "; selected after " + await Selected(m) + ", focus " + await Focus(m));
            a.Expect(a.Read().Contains(">Beta plan v2</div>"), "the words were changed by keyboard alone");
            a.Info(await Selected(m) == "c2", "after the edit the part stays selected (the keyboard user keeps their place): " + await Selected(m));
            // 3. Enter / F2 on the picture: its description (alt) — the mouse user's double-click opens a box
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "img"), "Tab reaches the picture");
            await Enter(m); await Task.Delay(250);
            var altBox = await m.Js("!!document.getElementById('__cz_attr')");
            if (altBox != "true") { await m.Key("F2", code: "F2", vk: 113); await Task.Delay(250); altBox = await m.Js("!!document.getElementById('__cz_attr')"); }
            a.Note("Enter/F2 on the picture: alt box " + altBox + ", focus " + await Focus(m));
            await m.Shot("A-2-enter-on-img");
            a.Expect(altBox == "true", "Enter or F2 on a selected picture opens its description (alt) box, as a double-click does (keyboard users can't change alt text)");
            if (altBox == "true") { await m.Js("(document.getElementById('__cz_attr').select(), 'ok')"); await m.Type("Team banner"); await Enter(m); await Idle(a); a.Note("alt request: " + Req(a, k)); }
            // 4. the field's placeholder, the same way
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "q"), "Tab reaches the search field");
            await m.Key("F2", code: "F2", vk: 113); await Task.Delay(250);
            var phBox = await m.Js("!!document.getElementById('__cz_attr')");
            a.Note("F2 on the field: placeholder box " + phBox + ", focus " + await Focus(m));
            a.Expect(phBox == "true", "F2 on a selected field opens its placeholder box, as a double-click does");
            if (phBox == "true") { await Esc(m); }
            // 5. S: the style panel; Tab moves through its fields; focus never leaves into the page; Esc comes back
            await Esc(m);
            a.Expect(await TabTo(m, "c1"), "Tab reaches card 1");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(300);
            var pf = new List<string> { await Focus(m) };
            for (int i = 0; i < 26; i++) { await Tab(m); pf.Add(await Focus(m) + " (" + await Selected(m) + ")"); }
            a.Note("S then Tab ×26 in the panel: " + string.Join(" → ", pf));
            var named = await m.Js("(() => { const r = document.getElementById('__cz_insp').shadowRoot; return [...r.querySelectorAll('input,select')].map(i => i.dataset.prop + '=' + (i.labels && i.labels.length ? 'label' : i.getAttribute('aria-label') ? 'aria' : 'NONE')).join(' '); })()");
            a.Note("panel fields' accessible names: " + named);
            a.Expect(!named.Contains("NONE"), "the style panel's fields have accessible names (their <label>s aren't tied to them: a screen reader says 'edit text' for each): " + named);
            var swKeys = await m.Js("(() => { const r = document.getElementById('__cz_insp').shadowRoot; const s = [...r.querySelectorAll('.sw i')]; return s.length + ' swatches, ' + s.filter(i => i.tabIndex >= 0).length + ' reachable'; })()");
            a.Note("swatches: " + swKeys);
            a.Expect(!Regex.IsMatch(swKeys, @"^[1-9]\d* swatches, 0 reachable"), "the page's colour swatches in the panel can be chosen by keyboard: " + swKeys);
            var left = pf.Where(x => !x.StartsWith("__cz_insp>")).ToList();
            a.Expect(pf[0].StartsWith("__cz_insp>"), "S puts the keyboard focus in the style panel: " + pf[0]);
            a.Expect(left.Count == 0, "Tab in the style panel stays in the panel (it doesn't wander into the page's links and fields): left to " + string.Join(", ", left.Distinct()));
            await m.Shot("A-3-panel-tab");
            a.Expect(await Selected(m) == "c1", "Tab inside the style panel doesn't change which part is selected (the panel then styles another part): now " + await Selected(m));
            // Esc from a field: closed; where is focus and the selection?
            await Esc(m); await Esc(m);
            if (await Selected(m) != "c1") await TabTo(m, "c1");
            if (await m.Js("!!document.getElementById('__cz_insp')") != "true") { await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(300); }
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=padding]'); i.focus(); return 'ok'; })()");
            await Esc(m); await Task.Delay(200);
            a.Note("Esc in the panel: panel " + await m.Js("!!document.getElementById('__cz_insp')") + ", focus " + await Focus(m) + ", selected " + await Selected(m));
            a.Expect(await Selected(m) == "c1", "after Esc closes the panel, the part is still selected (the keyboard user keeps their place): " + await Selected(m));
            await Idle(a, 300);
            // 6. Ctrl+Down, Ctrl+D, Delete, Ctrl+Z, Ctrl+Y
            await Clear(a); k = a.Prompts.Count;
            if (await Selected(m) != "c1") await TabTo(m, "c1");
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Idle(a);
            a.Note("Ctrl+Down: " + Req(a, k) + "; order on screen " + await Order(m, ".card") + ", in the file " + FileOrder(a.Read(), "c"));
            a.Expect(FileOrder(a.Read(), "c") == "c2,c1,c3", "Ctrl+Down moved card 1 after card 2: " + FileOrder(a.Read(), "c"));
            a.Info(await Selected(m) == "c1", "after the move the moved card is still selected: " + await Selected(m));
            await Clear(a); k = a.Prompts.Count;
            if (await Selected(m) != "c3") await TabTo(m, "c3");
            await m.Key("d", "ctrl", "KeyD", 68); await Idle(a);
            a.Note("Ctrl+D: " + Req(a, k) + "; cards " + Regex.Matches(a.Read(), "class=\"card\"").Count);
            a.Expect(Regex.Matches(a.Read(), "Gamma plan").Count == 2, "Ctrl+D added a copy of card 3");
            var before = a.Read();
            await Clear(a); k = a.Prompts.Count;
            if (await Selected(m) != "intro") await TabTo(m, "intro");
            await Del(m); await Idle(a);
            a.Expect(!a.Read().Contains("Short notes"), "Delete removed the paragraph");
            a.Note("after Delete: selected " + await Selected(m) + ", focus " + await Focus(m));
            await Undo(m); await Task.Delay(800);
            a.Expect(a.Read().Contains("Short notes"), "Ctrl+Z brought it back");
            await Redo(m); await Task.Delay(800);
            a.Expect(!a.Read().Contains("Short notes"), "Ctrl+Y removed it again");
            a.Note("after undo/redo: selected " + await Selected(m) + "; said " + J(await Said(a)));
            // 7. Ctrl+E: Use mode; the page's own Tab order reaches its controls with their focus ring
            await UseMode(m, true);
            var uf = new List<string>();
            for (int i = 0; i < 4; i++) { await Tab(m); uf.Add(await Focus(m) + " ring " + await m.Js("(() => { const f = document.activeElement; const c = getComputedStyle(f); return f.matches(':focus-visible') + '/' + c.outlineStyle; })()")); }
            a.Note("Use mode Tab: " + string.Join(" → ", uf));
            a.Expect(uf.Any(x => x.Contains("[q]")) && uf.Any(x => x.Contains("[close]")), "in Use mode Tab reaches the page's field and button: " + string.Join(", ", uf));
            a.Expect(!uf.Any(x => x.Contains("#__cz_")), "in Use mode Tab never lands on the canvas's own UI: " + string.Join(", ", uf));
            await m.Shot("A-4-use-tab");
            await UseMode(m, false);
            a.Note("back to Shape: focus " + await Focus(m) + ", the page's field still focused? " + await m.Js("document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.t || '' : ''"));
        });
        Done(a);
    }

    // =====================================================================================================================
    // B. The menu key, Shift+F10 and Alt with a part selected by keyboard (the pointer is elsewhere)
    // =====================================================================================================================

    [Fact]
    public void B_menu_key_and_alt()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-menu-alt", KeysPage, async a =>
        {
            var m = a.M;
            await UseMode(m, false);
            // the pointer last rested on the heading (a mouse user nudged it), then the user works by keyboard
            var h = await m.Box("[data-t=h1]"); await m.Move(h.x + 20, h.y + h.h / 2); await Task.Delay(100);
            a.Expect(await TabTo(m, "c2"), "Tab reaches card 2");
            await Clear(a);
            await m.Key("F10", "shift", "F10", 121); await Task.Delay(400);
            var menu1 = await Msgs(a); var sel1 = await Selected(m);
            a.Note("Shift+F10 with card 2 selected: messages " + menu1 + "; selected now " + sel1);
            await Clear(a);
            if (await Selected(m) != "c2") await TabTo(m, "c2");
            await m.Key("ContextMenu", code: "ContextMenu", vk: 93); await Task.Delay(400);
            var menu2 = await Msgs(a); var sel2 = await Selected(m);
            a.Note("Menu key with card 2 selected: messages " + menu2 + "; selected now " + sel2);
            var c2id = await m.Js("document.querySelector('[data-t=c2]').dataset.czId || ''");
            bool MenuFor(string msgs, string want) => msgs.Contains("\"t\":\"menu\"") && msgs.Contains("Beta plan");
            a.Expect(MenuFor(menu1, "c2") || MenuFor(menu2, "c2"), "Shift+F10 or the menu key opens the canvas menu for the part selected by keyboard (card 2): " + menu1 + " / " + menu2);
            a.Expect(sel1 == "c2" && sel2 == "c2", "the menu key keeps the keyboard selection: after Shift+F10 " + sel1 + ", after the menu key " + sel2);
            await m.Shot("B-1-menu-key");
            // Alt alone: ask about the selected part
            await Clear(a);
            if (await Selected(m) != "c2") await TabTo(m, "c2");
            await AltTap(m); await Task.Delay(300);
            var chat = await Msgs(a);
            a.Note("Shape mode, Alt with card 2 selected (pointer on the heading): " + chat + "; selected " + await Selected(m));
            a.Expect(chat.Contains("\"t\":\"chat\""), "Shape mode: Alt alone opens the chat at all (the page-keys guard registered before it stops its key-up): " + chat);
            a.Expect(chat.Contains("\"t\":\"chat\"") && chat.Contains("Beta plan"), "Alt asks about the part selected by keyboard (card 2), not what the pointer last rested on: " + chat);
            // control 1: the mouse user's Alt while shaping (pointer on card 3)
            await Clear(a);
            var c3 = await m.Box("[data-t=c3]"); await m.Move(c3.x + 30, c3.y + c3.h / 2); await Task.Delay(100);
            await AltTap(m); await Task.Delay(300);
            var chatMouse = await Msgs(a); a.Note("Shape mode, Alt with the pointer on card 3: " + chatMouse);
            a.Expect(chatMouse.Contains("\"t\":\"chat\""), "Shape mode: Alt with the pointer on a part opens the chat about it: " + chatMouse);
            // control 2: Use mode
            await UseMode(m, true); await Clear(a);
            await AltTap(m); await Task.Delay(300);
            var chatUse = await Msgs(a); a.Note("Use mode, Alt: " + chatUse);
            a.Info(chatUse.Contains("\"t\":\"chat\""), "Use mode: Alt opens the chat: " + chatUse);
            await UseMode(m, false);
        });
        Done(a);
    }

    // =====================================================================================================================
    // C. The chips by keyboard: Ask again (a style the agent didn't make) and Keep my spot (a move the agent did elsewhere)
    // =====================================================================================================================

    [Fact]
    public void C_chips_by_keyboard()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-chips", KeysPage, async a =>
        {
            var m = a.M; int k;
            await UseMode(m, false);
            // the agent writes something else (a comment) instead of the style
            a.Do = async (n, ctx) => { await Task.Yield(); File.WriteAllText(a.M.Path, a.Read().Replace("</body>", "<!-- seen " + n + " -->\n</body>")); };
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "h1"), "Tab reaches the heading");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"color\"]'); i.value = '#b91c1c'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; })()");
            await Esc(m); await Idle(a);
            var said = await Said(a); a.Note("style request: " + Req(a, k) + "; said " + J(said));
            var again = await m.Js("(() => { const c = document.getElementById('__cz_again'); return c ? 'role=' + c.getAttribute('role') + ' tabindex=' + c.getAttribute('tabindex') + ' text=' + c.textContent : 'none'; })()");
            a.Note("Ask again chip: " + again);
            a.Expect(again != "none", "a style the agent didn't make shows Ask again");
            await m.Shot("C-1-ask-again");
            if (again != "none")
            {
                await m.Js(ContrastJs);
                var cc = await m.Js("(() => { const c = getComputedStyle(document.getElementById('__cz_again')); return String(__contrast(c.color, c.backgroundColor)); })()");
                a.Note("Ask again contrast " + cc);
                // a keyboard user: Tab around, Enter — does anything reach the chip?
                k = a.Prompts.Count;
                var hit = new List<string>();
                for (int i = 0; i < 14; i++) { await Tab(m); hit.Add(await Selected(m) + "/" + await Focus(m)); }
                a.Note("Tab ×14 with Ask again up: " + string.Join(" → ", hit));
                await Esc(m); await Task.Delay(100);
                await Enter(m); await Task.Delay(1800);
                a.Expect(hit.Any(x => x.Contains("__cz_again")) || a.Prompts.Count > k, "Ask again can be answered by keyboard (it is reachable with Tab, or Enter answers it): it is a div with only a mousedown handler, " + again);
            }
            // Keep my spot: Ctrl+Up on card 2; a sloppy agent puts it at the end instead
            a.Do = async (n, ctx) =>
            {
                await Task.Yield();
                var f = a.Read(); var line = Regex.Match(f, "<div class=\"card\" data-t=\"c2\">.*?</div>\\n").Value;
                if (line.Length > 0) { f = f.Replace(line, ""); f = f.Replace("<div class=\"card\" data-t=\"c3\">Gamma plan</div>\n", "<div class=\"card\" data-t=\"c3\">Gamma plan</div>\n" + line); File.WriteAllText(a.M.Path, f); }
            };
            await Clear(a); k = a.Prompts.Count;
            await Esc(m);
            a.Expect(await TabTo(m, "c2"), "Tab reaches card 2");
            await m.Key("ArrowUp", "ctrl", "ArrowUp", 38); await Idle(a, 2200);
            said = await Said(a); a.Note("Ctrl+Up request: " + Req(a, k) + "; said " + J(said) + "; file order " + FileOrder(a.Read(), "c"));
            var spot = await m.Js("(() => { const c = document.getElementById('__cz_spotchip'); return c ? 'role=' + c.getAttribute('role') + ' tabindex=' + c.getAttribute('tabindex') + ' text=' + c.textContent : 'none'; })()");
            a.Note("Keep my spot chip: " + spot);
            await m.Shot("C-2-keep-my-spot");
            a.Expect(spot != "none", "the agent put it elsewhere: Keep my spot shows");
            if (spot != "none")
            {
                await m.Js(ContrastJs);
                var sc = await m.Js("(() => { const c = getComputedStyle(document.getElementById('__cz_spotchip')); return String(__contrast(c.color, c.backgroundColor)); })()");
                a.Note("Keep my spot contrast " + sc + ":1 (12px text)");
                a.Expect(double.Parse(sc) >= 4.5, "the Keep my spot chip's 12px words have 4.5:1 contrast (white on #0891B2): " + sc + ":1");
                k = a.Prompts.Count;
                var hit = new List<string>();
                for (int i = 0; i < 10; i++) { await Tab(m); hit.Add(await Selected(m) + "/" + await Focus(m)); }
                await Esc(m); await Enter(m); await Task.Delay(1800);
                a.Note("Tab ×10 with Keep my spot up: " + string.Join(" → ", hit));
                a.Expect(hit.Any(x => x.Contains("__cz_spotchip")) || a.Prompts.Count > k, "Keep my spot can be answered by keyboard (Tab reaches it, or Enter answers it): " + spot);
            }
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. The canvas's own UI for assistive tech, and what it does to the page's own accessibility
    // =====================================================================================================================

    const string A11yPage = Head + """
.tabs{display:flex;gap:6px}
.tabs button{border:1px solid #94a3b8;background:#f8fafc;border-radius:6px;padding:6px 10px}
.panel{border:1px solid #cbd5e1;border-radius:8px;padding:10px;margin-top:8px;max-width:420px}
.skip{position:absolute;left:-999px}
</style></head><body>
<a class="skip" href="#main" data-t="skip">Skip to content</a>
<header role="banner" data-t="hdr"><h1 data-t="h1">Store</h1></header>
<main id="main" tabindex="-1" data-t="main">
<button id="more" aria-expanded="false" aria-controls="faq" data-t="more">Shipping details</button>
<div id="faq" role="region" aria-labelledby="more" hidden data-t="faq">Ships in two days.</div>
<div class="field" data-t="field"><label for="email" data-t="lab">Email</label> <input id="email" aria-describedby="hint" data-t="email"> <small id="hint" data-t="hint">We never share it.</small></div>
<p data-t="p">Prices include tax.</p>
</main>
<script>document.getElementById('more').addEventListener('click', e => { const b = e.currentTarget, open = b.getAttribute('aria-expanded') !== 'true'; b.setAttribute('aria-expanded', String(open)); document.getElementById('faq').hidden = !open; });</script>
</body></html>
""";

    /// the page's own accessibility: every element's id/class/role/tabindex/aria-*/hidden/inert/contenteditable
    const string A11ySigJs = "(root => { const out = []; for (const n of root.body.querySelectorAll('*')) { if (/^__cz_/.test(n.id) || n.closest('[id^=__cz_]') || n.tagName === 'SCRIPT') continue; const a = [...n.attributes].filter(x => /^(id|class|role|tabindex|hidden|inert|contenteditable|for|alt|title)$|^aria-/.test(x.name)).map(x => x.name + '=' + x.value).sort(); out.push((n.dataset.t || n.tagName.toLowerCase()) + '{' + a.join(';') + '}'); } return out.join(' '); })";

    [Fact]
    public void D_canvas_ui_and_page_accessibility()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-a11y", A11yPage, async a =>
        {
            var m = a.M; int k;
            a.Note("opens in " + await IsUse(m));
            // 1. the canvas UI: status, mode pill
            await UseMode(m, false);
            await m.Js("window.__czApi.status('Asking the agent…', true, 0, 0)");
            var ui = await m.Js("(() => { const d = id => { const n = document.getElementById(id); return n ? id + ' role=' + n.getAttribute('role') + ' aria-live=' + n.getAttribute('aria-live') + ' tabindex=' + n.getAttribute('tabindex') + ' aria-hidden=' + n.getAttribute('aria-hidden') : id + ' none'; }; return ['__cz_status', '__cz_mode', '__cz_layer'].map(d).join(' | '); })()");
            a.Note("canvas UI: " + ui);
            a.Expect(Regex.IsMatch(ui, @"__cz_status role=(status|alert)|__cz_status role=\S+ aria-live=(polite|assertive)"), "the status line is a live region (role=status / aria-live): a screen reader hears 'Asking the agent…', 'Done.', 'Not as asked': " + ui);
            a.Expect(Regex.IsMatch(ui, @"__cz_mode role=(button|switch) aria-live=\S+ tabindex=0"), "the mode pill (Shaping · Ctrl+E) is a button a keyboard and screen reader can use: " + ui);
            await m.Js(ContrastJs);
            var pillC = await m.Js("(() => { const p = document.getElementById('__cz_mode'), c = getComputedStyle(p); const o = +c.opacity; const mix = (x) => x.replace(/rgba?\\(([^)]+)\\)/, (s, v) => { const q = v.split(',').map(Number); return 'rgba(' + q[0] + ',' + q[1] + ',' + q[2] + ',' + o + ')'; }); return String(__contrast(mix(c.color), mix(c.backgroundColor))); })()");
            a.Note("mode pill contrast over the white page at opacity .7: " + pillC + ":1");
            a.Expect(double.Parse(pillC) >= 4.5, "the mode pill's 12px words have 4.5:1 contrast at rest (opacity .7 over a white page): " + pillC + ":1");
            // 2. the page's own accessibility in Use mode is the file's (no canvas ids/classes/roles/tabindex left on the page)
            var fileSig = await m.Js(A11ySigJs + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(a.Read()) + ", 'text/html'))");
            await Tab(m); await Tab(m); await Tab(m);   // select some parts while shaping
            await UseMode(m, true);
            var liveSig = await m.Js(A11ySigJs + "(document)");
            a.Note("file a11y: " + fileSig + "\nlive a11y (Use mode, after shaping): " + liveSig);
            a.Expect(fileSig == liveSig, "in Use mode the page's own accessibility (ids, classes, roles, tabindex, aria-*) is the file's: diff " + string.Join(" ", liveSig.Split(' ').Except(fileSig.Split(' '))));
            var extra = await m.Js("[...document.body.children].filter(n => /^__cz_/.test(n.id)).map(n => n.id + (n.getAttribute('aria-hidden') ? '(hidden from AT)' : '') + ':' + n.textContent.trim().slice(0, 40)).join(' | ')");
            a.Note("canvas elements in the page's body in Use mode: " + extra);
            a.Info(!Regex.IsMatch(extra, @"__cz_mode:"), "the mode pill is read as part of the page by a screen reader in Use mode (it sits in the body, not aria-hidden): " + extra);
            // 3. the page's disclosure opened in Use mode; the agent's turn on the button's class keeps aria-expanded and the open region
            await m.Js("(() => { const b = document.getElementById('more'); b.focus(); return 'ok'; })()");
            await Enter(m); await Task.Delay(300);
            var open0 = await m.Js("document.getElementById('more').getAttribute('aria-expanded') + '/' + (document.getElementById('faq').hidden ? 'hidden' : 'shown')");
            a.Note("Use mode, Enter on the disclosure button: " + open0);
            a.Expect(open0 == "true/shown", "Enter on the page's button in Use mode runs it (keyboard Use mode): " + open0);
            await UseMode(m, false);
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "more"), "Tab reaches the disclosure button");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"padding\"]'); i.value = '10px 16px'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; })()");
            await Esc(m); await Idle(a);
            var open1 = await m.Js("document.getElementById('more').getAttribute('aria-expanded') + '/' + (document.getElementById('faq').hidden ? 'hidden' : 'shown')");
            a.Note("style request: " + Req(a, k) + "; said " + J(await Said(a)) + "; after the turn: " + open1 + "; file tag " + Regex.Match(a.Read(), "<button id=\"more\"[^>]*>").Value);
            await m.Shot("D-1-disclosure-after-turn");
            a.Expect(open1 == "true/shown", "the agent's turn on the button keeps what the user opened in Use mode: aria-expanded and the region stay as the script set them (round 13 kept classes only): " + open1);
            // 4. the file never gets canvas marks
            a.Expect(!Regex.IsMatch(a.Read(), "__cz|data-cz-"), "the file has no canvas ids/classes/attributes");
            // 5. contrast of the canvas UI on a dark page
            await m.Js("(document.body.style.background = '#0f172a', 'ok')");
            await Tab(m);
            var ringDark = await m.Js("String(__contrast(getComputedStyle(document.querySelector('.__cz_sel')).outlineColor, 'rgb(15, 23, 42)'))");
            a.Note("selection ring on a dark page: " + ringDark + ":1");
            await m.Js("(document.body.style.background = '', 'ok')");
        });
        Done(a);
    }

    // =====================================================================================================================
    // E. Requests about accessibility: alt, aria-label, a button whose name is its aria-label, a copied labelled field
    // =====================================================================================================================

    [Fact]
    public void E_accessibility_requests()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-a11y-requests", A11yPage.Replace("<p data-t=\"p\">Prices include tax.</p>", "<p data-t=\"p\">Prices include tax.</p>\n<button aria-label=\"Add to basket\" class=\"buy\" data-t=\"buy\">Add</button>\n<img src=\"pic.svg\" alt=\"Our shop\" data-t=\"img\">\n<h2 data-t=\"h2\">Delivery</h2>"), async a =>
        {
            var m = a.M; int k;
            // a careful agent: "In the file: `x` becomes `y`." done exactly; the rest literal
            a.Do = async (n, ctx) =>
            {
                var rest = new List<string>(); var src = a.Read();
                foreach (var line in Lines(ctx))
                {
                    var x = Regex.Match(line, @"In the file(?:, line \d+)?: `([\s\S]+?)` becomes `([\s\S]*?)`\.");
                    if (x.Success && src.Contains(x.Groups[1].Value)) { var i = src.IndexOf(x.Groups[1].Value); src = src[..i] + x.Groups[2].Value + src[(i + x.Groups[1].Value.Length)..]; }
                    else rest.Add(line);
                }
                if (src != a.Read()) File.WriteAllText(a.M.Path, src);
                if (rest.Count > 0) await Literal(a, n, "[Computah] rest\n" + string.Join("\n", rest.Select((l, i) => $"{i + 1}. {l}")) + "\nThen reply.");
            };
            await UseMode(m, false);
            // 1. alt by double-click (round 13) — regression check
            await Clear(a); k = a.Prompts.Count;
            var ib = await m.Box("[data-t=img]"); await m.DoubleClick(ib.x + ib.w / 2, ib.y + ib.h / 2); await Task.Delay(250);
            await m.Js("(document.getElementById('__cz_attr').select(), 'ok')"); await m.Type("Our shop front"); await Enter(m); await Idle(a);
            a.Note("alt: " + Req(a, k) + "; said " + J(await Said(a)));
            a.Expect(a.Read().Contains("alt=\"Our shop front\"") && !Miss(await Said(a)), "alt changed by double-click, done");
            a.Expect(!Req(a, k).Contains("<img> \"Our shop front\""), "the alt request names the picture as the file has it (alt \"Our shop\"), not by the new description that isn't in the file yet: " + Req(a, k));
            // 2. a button whose accessible name is its aria-label: the user re-words its visible words
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "buy"), "Tab reaches the Add button");
            await Enter(m); await Task.Delay(200); await m.Type("Buy now"); await Enter(m); await Idle(a);
            var req = Req(a, k);
            a.Note("button words: " + req + "; file " + Regex.Match(a.Read(), "<button aria-label[^>]*>[^<]*</button>").Value);
            a.Expect(req.Contains("aria-label"), "re-wording a button whose name for screen readers is its aria-label (\"Add to basket\") says so, so the agent can keep the two in step (WCAG 2.5.3 label in name): " + req);
            // 3. a copied labelled field (Ctrl+D): the copy's label must still name its own input
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "field"), "Tab reaches the email field group");
            await m.Key("d", "ctrl", "KeyD", 68); await Idle(a);
            req = Req(a, k);
            var copies = Regex.Matches(a.Read(), "<div class=\"field\"[^>]*>.*?</div>", RegexOptions.Singleline).Select(x => x.Value).ToList();
            a.Note("Ctrl+D on the field: " + req + "\n   file: " + string.Join("\n   ", copies));
            var linked = await m.Js("[...document.querySelectorAll('.field')].map(f => { const l = f.querySelector('label'), i = f.querySelector('input'); return (l && i && (l.control === i) ? 'linked' : 'UNLINKED') + (i && i.getAttribute('aria-describedby') ? '+described' : ''); }).join(',')");
            a.Note("label ↔ input after the copy: " + linked);
            a.Expect(Regex.IsMatch(req, @"\bid\b|for=|label", RegexOptions.IgnoreCase) && !linked.Contains("UNLINKED"), "a copy of a labelled field keeps a working label (the request asks for its own id/for, or the agent's copy links them): request " + req + " / " + linked);
            // 4. heading level, aria-label, a label's for=: no canvas gesture — the chat (Alt) is the way; does Alt name the part?
            await Clear(a);
            a.Expect(await TabTo(m, "h2"), "Tab reaches the h2");
            await AltTap(m); await Task.Delay(300);
            var chat = await Msgs(a);
            a.Note("Alt on the h2 (to ask: make it an h3): " + chat);
            a.Info(chat.Contains("Delivery"), "the chat opened on the h2 for a heading-level change: " + chat);
        });
        Done(a);
    }

    // =====================================================================================================================
    // F. A right-to-left page (Arabic): drops before/after, Ctrl+Up/Down, Keep my spot, mixed-bidi words, logical padding
    // =====================================================================================================================

    const string RtlPage = """
<!doctype html><html lang="ar" dir="rtl"><head><meta charset="utf-8"><title>متجر</title><style>body{font-family:Segoe UI,Tahoma,sans-serif;margin:24px;color:#1f2937;background:#fff}
.row{display:flex;gap:16px;max-width:760px}
.card{flex:1;border:1px solid #cbd5e1;border-radius:8px;padding:16px;padding-inline-start:40px;min-height:60px}
.note{max-width:600px}
</style></head><body>
<h1 data-t="h1">الخطط</h1>
<div class="row" data-t="row">
<div class="card" data-t="k1">الأولى</div>
<div class="card" data-t="k2">الثانية</div>
<div class="card" data-t="k3">الثالثة</div>
</div>
<p class="note" data-t="note">جرّب Computah Pro مجانًا لمدة 14 يومًا.</p>
<p lang="he" dir="rtl" data-t="he">שלום לכולם</p>
</body></html>
""";

    [Fact]
    public void F_rtl_page()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-rtl", RtlPage, async a =>
        {
            var m = a.M; int k;
            await UseMode(m, false);
            var b1 = await m.Box("[data-t=k1]"); var b2 = await m.Box("[data-t=k2]"); var b3 = await m.Box("[data-t=k3]");
            a.Note($"RTL row: k1 at x={b1.x:0} (rightmost), k2 at x={b2.x:0}, k3 at x={b3.x:0} (leftmost)");
            await m.Shot("F-0-rtl");
            // 1. drag k3 (leftmost) and let it go on the RIGHT part of k1: to the right of k1 = first, before k1 in an RTL row
            await Clear(a); k = a.Prompts.Count;
            await m.Drag(b3.x + b3.w / 2, b3.y + b3.h / 2, b1.x + b1.w - 12, b1.y + b1.h / 2, "ctrl", steps: 16);
            await Task.Delay(150);
            var ind = await m.Js("(() => { const d = document.getElementById('__cz_drop'); if (!d) return 'none'; const r = d.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top) + ' ' + Math.round(r.width) + 'x' + Math.round(r.height); })()");
            await m.Shot("F-1-dropped-right-of-k1");
            await Task.Delay(300);
            var scr = await Order(m, ".card");
            var xs = await m.Js("[...document.querySelectorAll('.card')].filter(n => !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost')).map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')");
            a.Note("after dropping k3 on the right part of k1: DOM order " + scr + "; on screen " + xs + "; indicator " + ind);
            await Idle(a);
            var req = Req(a, k); a.Note("request: " + req + "; file " + FileOrder(a.Read(), "k"));
            a.Expect(FileOrder(a.Read(), "k") == "k3,k1,k2", "in an RTL row, a card let go on the right (start) side of the first card goes before it — the rightmost place, where it was let go (an LTR rule put it after k1, on k1's left): file " + FileOrder(a.Read(), "k"));
            await Undo(m); await Task.Delay(800);
            a.Note("after Ctrl+Z: file " + FileOrder(a.Read(), "k"));
            // 2. drag k1 (rightmost) and let it go on the LEFT part of k3: left of k3 = last, after k3
            await Clear(a); k = a.Prompts.Count;
            b1 = await m.Box("[data-t=k1]"); b3 = await m.Box("[data-t=k3]");
            await m.Drag(b1.x + b1.w / 2, b1.y + b1.h / 2, b3.x + 12, b3.y + b3.h / 2, "ctrl", steps: 16);
            await Task.Delay(400); await m.Shot("F-2-dropped-left-of-k3");
            await Idle(a);
            a.Note("k1 dropped on the left part of k3: " + Req(a, k) + "; file " + FileOrder(a.Read(), "k"));
            a.Expect(FileOrder(a.Read(), "k") == "k2,k3,k1", "in an RTL row, a card let go on the left (end) side of the last card goes after it: file " + FileOrder(a.Read(), "k"));
            await Undo(m); await Task.Delay(800);
            // 3. Ctrl+Down on k1 (keyboard): one place along the reading order (to its left on screen)
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "k1"), "Tab reaches k1");
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Idle(a);
            a.Note("Ctrl+Down on k1: " + Req(a, k) + "; file " + FileOrder(a.Read(), "k") + "; on screen " + await m.Js("[...document.querySelectorAll('.card')].map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')"));
            a.Expect(FileOrder(a.Read(), "k") == "k2,k1,k3", "Ctrl+Down moves the card one place along the reading order: " + FileOrder(a.Read(), "k"));
            // 4. the Tab walk follows the reading order (right to left)
            await Esc(m);
            var walk = new List<string>(); for (int i = 0; i < 5; i++) { await Tab(m); walk.Add(await Selected(m)); }
            a.Note("Tab walk in RTL: " + string.Join(" → ", walk));
            // 5. words with mixed bidi: change the number in the Arabic sentence with a Latin brand
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "note"), "Tab reaches the note");
            await Enter(m); await Task.Delay(200);
            await m.Type("جرّب Computah Pro مجانًا لمدة 30 يومًا."); await Enter(m); await Idle(a);
            req = Req(a, k); a.Note("bidi words: " + req + "; said " + J(await Said(a)));
            a.Expect(a.Read().Contains("لمدة 30 يومًا") && !Miss(await Said(a)), "mixed Arabic/Latin words re-typed by keyboard: done");
            // 6. Hebrew words with lang=he
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "he"), "Tab reaches the Hebrew line");
            await Enter(m); await Task.Delay(200); await m.Type("שלום עולם"); await Enter(m); await Idle(a);
            a.Note("Hebrew: " + Req(a, k) + "; said " + J(await Said(a)));
            a.Expect(a.Read().Contains("שלום עולם") && !Miss(await Said(a)), "Hebrew words: done");
            // 7. the style panel's padding on a card whose start padding is a logical property (padding-inline-start)
            await Clear(a); k = a.Prompts.Count;
            a.Expect(await TabTo(m, "k3"), "Tab reaches k3");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250);
            var ph = await m.Js("document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=padding]').placeholder");
            a.Note("padding field shows (placeholder): " + ph);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"padding\"]'); i.value = '8px'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; })()");
            await Esc(m); await Idle(a);
            req = Req(a, k); var said = await Said(a);
            var padNow = await m.Js("(() => { const c = getComputedStyle(document.querySelector('[data-t=k3]')); return c.paddingTop + ' ' + c.paddingRight + ' ' + c.paddingBottom + ' ' + c.paddingLeft; })()");
            a.Note("padding request: " + req + "; said " + J(said) + "; now " + padNow + "; file .card rule " + Regex.Match(a.Read(), @"\.card\{[^}]*\}").Value + " / k3 tag " + Regex.Match(a.Read(), "<div class=\"card\"[^>]*data-t=\"k3\"[^>]*>").Value);
            a.Expect(Regex.IsMatch(req, @"padding-inline-start|it was 16px 40px 16px 16px"), "the padding request says what the part had: 40px on its start (right) side from padding-inline-start, not just the rule's `padding: 16px` (\"it was 16px\"), and that padding-inline-start must change too if the change goes in the rule: " + req);
            // the canvas's own words on an RTL page: the status, the mode pill
            var uiDir = await m.Js("['__cz_status', '__cz_mode', '__cz_hint'].map(i => { const n = document.getElementById(i); return i + ':' + (n ? getComputedStyle(n).direction : '-'); }).join(' ')");
            a.Note("canvas UI direction: " + uiDir);
            a.Expect(!uiDir.Contains(":rtl"), "the canvas's own English notes keep left-to-right order on an RTL page (they inherit dir=rtl: 'Move \"X\" · Ctrl+Z takes it back' shows as 'Ctrl+Z takes it back · \"X\" Move', 'Done.' as '.Done'): " + uiDir);
            a.Expect(padNow == "8px 8px 8px 8px" && !Miss(said) || Miss(said) && padNow != "8px 8px 8px 8px", "the check matches what the page shows (8px all round, or a miss said): " + padNow + " / " + J(said));
            await m.Shot("F-3-padding");
            // 8. Keep my spot in RTL: Ctrl+Up on k3 (wants it before k2); a sloppy agent puts it first instead
            a.Do = async (n, ctx) =>
            {
                await Task.Yield();
                var f = a.Read(); var line = Regex.Match(f, "<div class=\"card\"[^>]*data-t=\"k3\"[^>]*>.*?</div>\n").Value;
                var first = Regex.Match(f, "<div class=\"card\"[^>]*data-t=\"k\\d\"").Value;
                if (line.Length > 0 && first.Length > 0) { f = f.Replace(line, ""); var i = f.IndexOf(first); f = f[..i] + line + f[i..]; File.WriteAllText(a.M.Path, f); }
            };
            await Esc(m); await Clear(a); k = a.Prompts.Count;
            a.Note("order before: " + FileOrder(a.Read(), "k"));
            a.Expect(await TabTo(m, "k3"), "Tab reaches k3");
            await m.Key("ArrowUp", "ctrl", "ArrowUp", 38);
            await Task.Delay(300);
            var want = await m.Js("[...document.querySelectorAll('.card')].filter(n => !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost')).map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')");
            await Idle(a, 2200);
            var spot = await m.Js("(() => { const g = document.getElementById('__cz_spot'), c = document.getElementById('__cz_spotchip'); if (!g) return 'none'; const r = g.getBoundingClientRect(); return 'spot at x=' + Math.round(r.left) + ' w=' + Math.round(r.width) + ' / ' + (c ? c.textContent : ''); })()");
            var now = await m.Js("[...document.querySelectorAll('.card')].map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')");
            a.Note("Ctrl+Up on k3: preview " + want + "; request " + Req(a, k) + "; agent's file " + FileOrder(a.Read(), "k") + "; now " + now + "; " + spot);
            await m.Shot("F-4-rtl-keep-my-spot");
            a.Info(spot != "none", "the agent put it elsewhere: Keep my spot shows in RTL (keyboard moves never get one: G1/G2): " + spot);
            var c = spot == "none" ? (0d, 0d, 0d, 0d) : await m.Box("#__cz_spotchip");
            if (spot != "none")
            {
                k = a.Prompts.Count;
                await m.Click(c.Item1 + 10, c.Item2 + c.Item4 / 2); await Idle(a);
                a.Note("Keep my spot (by mouse): " + Req(a, k) + "; file " + FileOrder(a.Read(), "k"));
            }
        });
        Done(a);
    }

    // =====================================================================================================================
    // G. Keep my spot in a row: Ctrl+Up on the last card, the agent puts it first instead. RTL page and the same page LTR.
    // =====================================================================================================================

    static Ag SpotRow(string name, bool rtl, bool mouse = false) => Scenario(name, RtlPage.Replace("dir=\"rtl\"><head>", rtl ? "dir=\"rtl\"><head>" : "dir=\"ltr\"><head>"), async a =>
    {
        var m = a.M; int k;
        await UseMode(m, false);
        a.Do = async (n, ctx) =>
        {
            await Task.Yield();
            var f = a.Read(); var line = Regex.Match(f, "<div class=\"card\"[^>]*data-t=\"k3\"[^>]*>[^<]*</div>\r?\n").Value;
            var first = Regex.Match(f, "<div class=\"card\"[^>]*data-t=\"k1\"").Value;
            if (line.Length > 0 && first.Length > 0) { f = f.Replace(line, ""); var i = f.IndexOf(first); f = f[..i] + line + f[i..]; File.WriteAllText(a.M.Path, f); a.Note("  [agent] put k3 first"); }
        };
        await Clear(a); k = a.Prompts.Count;
        if (mouse)
        {
            // by mouse: k3 held and let go (Ctrl) on k1's far side from k2... i.e. between k1 and k2
            var b1 = await m.Box("[data-t=k1]"); var b3 = await m.Box("[data-t=k3]");
            var x = rtl ? b1.x + 12 : b1.x + b1.w - 12;
            await m.Drag(b3.x + b3.w / 2, b3.y + b3.h / 2, x, b1.y + b1.h / 2, "ctrl", steps: 16); await Task.Delay(300);
        }
        else
        {
            a.Expect(await TabTo(m, "k3"), "Tab reaches k3");
            await m.Key("ArrowUp", "ctrl", "ArrowUp", 38); await Task.Delay(300);
        }
        var want = await m.Js("[...document.querySelectorAll('.card')].filter(n => !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost')).map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')");
        await Idle(a, 1200);
        var spot = await m.Js("(() => { const g = document.getElementById('__cz_spot'), c = document.getElementById('__cz_spotchip'); if (!g) return 'none'; const r = g.getBoundingClientRect(); return 'spot at x=' + Math.round(r.left) + ' w=' + Math.round(r.width) + ' / ' + (c ? c.textContent : ''); })()");
        var now = await m.Js("[...document.querySelectorAll('.card')].map(n => n.dataset.t + '@' + Math.round(n.getBoundingClientRect().left)).join(' ')");
        a.Note("Ctrl+Up on k3: preview " + want + "; request " + Req(a, k) + "; file " + FileOrder(a.Read(), "k") + "; now " + now + "; " + spot + "; said " + J(await Said(a)));
        await m.Shot(name + "-1");
        a.Expect(FileOrder(a.Read(), "k") == "k3,k1,k2", "the sloppy agent put k3 first: " + FileOrder(a.Read(), "k"));
        a.Expect(spot != "none" || Miss(await Said(a)), "k3 isn't where the user put it (between k1 and k2): Keep my spot shows (or a miss is said): " + spot + " / " + J(await Said(a)));
        if (spot != "none")
        {
            var b = await m.Box("#__cz_spotchip");
            k = a.Prompts.Count; a.Do = null;
            await m.Click(b.x + 10, b.y + b.h / 2); await Idle(a);
            a.Note("Keep my spot clicked: " + Req(a, k) + "; file " + FileOrder(a.Read(), "k") + "; said " + J(await Said(a)));
            a.Expect(FileOrder(a.Read(), "k") == "k1,k3,k2", "Keep my spot puts it back between k1 and k2 (its request names k1 by a selector, nth-of-type(1), that is now the moved card itself; a literal agent puts it after itself): " + FileOrder(a.Read(), "k") + " / " + Req(a, k));
            await m.Shot(name + "-2");
        }
    });

    [Fact]
    public void G1_keep_my_spot_rtl_row() { if (!CanvasMouse.Live) return; Done(SpotRow("G1-spot-rtl", true)); }

    [Fact]
    public void G2_keep_my_spot_ltr_row() { if (!CanvasMouse.Live) return; Done(SpotRow("G2-spot-ltr", false)); }

    [Fact]
    public void G3_keep_my_spot_ltr_row_by_mouse() { if (!CanvasMouse.Live) return; Done(SpotRow("G3-spot-ltr-mouse", false, mouse: true)); }
}
