using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 7: the sketch side and the canvas's lifecycle, everything around the page rather than in it.
///  A. sketches themselves: added, overlapping, moved, resized, nudged, restyled, deleted; undo/redo of sketch edits mixed
///     with a page edit; .sketch.json equal to the screen at every step; kept across reload, close/reopen, scroll, a page
///     that grows above them.
///  B. a positioned body (body{position:relative} on a centred page): sketches, grip, lift, duplicate and badges in the
///     same coordinates.
///  C. closing the canvas with a request in the pause / in flight, reopening before or after the agent's answer.
///  D. two canvas windows: two files at once, and the same file twice.
///  E. the window resized (centred layout) with a Keep my spot chip up; zoom.
///  F. keyboard only.
///  G. the Alt chat's pointing: numbered badges, what the agent is told, "here".
///  H. the canvas's notes are true when they show (no "Done." for nothing, no stale chips after an undo).
/// Own harness (several windows per scenario, closing and reopening). The stand-in agent is round 3's literal agent run in
/// a live canvas, or (no canvas open) a plain C# agent that puts additions at the end of the <main>.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel7Lifecycle
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- the hand on one window ----------

    sealed class Hand
    {
        public required CanvasWindow W;
        public required string Path;
        public int No;
        static int Mods(string mods) => (mods.Contains("alt") ? 1 : 0) | (mods.Contains("ctrl") ? 2 : 0) | (mods.Contains("shift") ? 8 : 0);
        Task Cdp(string method, object args) => W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
        public Task Move(double x, double y, string mods = "", bool pressed = false) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, modifiers = Mods(mods), button = pressed ? "left" : "none", buttons = pressed ? 1 : 0 });
        public Task Down(double x, double y, string mods = "", int clicks = 1) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, modifiers = Mods(mods), button = "left", buttons = 1, clickCount = clicks });
        public Task Up(double x, double y, string mods = "", int clicks = 1) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, modifiers = Mods(mods), button = "left", buttons = 0, clickCount = clicks });
        public async Task Drag(double x0, double y0, double x1, double y1, string mods = "", int steps = 12)
        {
            await Move(x0, y0); await Down(x0, y0, mods);
            for (int i = 1; i <= steps; i++) { await Move(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps, mods, pressed: true); await Task.Delay(16); }
            await Up(x1, y1, mods); await Task.Delay(150);
        }
        public async Task Click(double x, double y, string mods = "") { await Move(x, y, mods); await Down(x, y, mods); await Up(x, y, mods); await Task.Delay(100); }
        public async Task DoubleClick(double x, double y) { await Click(x, y); await Down(x, y, "", 2); await Up(x, y, "", 2); await Task.Delay(120); }
        public async Task Key(string key, string mods = "", string? code = null, int vk = 0)
        {
            if (key == "Enter" && mods == "") await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key, code = code ?? key, windowsVirtualKeyCode = vk, text = "\r" });
            else await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
            await Task.Delay(70);
        }
        public Task Type(string text) => Cdp("Input.insertText", new { text });
        public async Task<(double x, double y, double w, double h)> Box(string selector)
        {
            var raw = await W.Eval($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(selector)}); if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
            var s = raw == null ? "" : JsonSerializer.Deserialize<string>(raw)!;
            if (s == "") throw new Exception("no element " + selector);
            var p = s.Split(',').Select(double.Parse).ToArray();
            return (p[0], p[1], p[2], p[3]);
        }
        public async Task<string> Js(string script) { var raw = await W.Eval(script); return raw == null ? "" : raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw)! : raw; }
        public async Task Shot(string name)
        {
            await Task.Delay(150);
            try { using var fs = File.Create(System.IO.Path.Combine(Dir, name + ".png")); await W.Core!.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs); } catch { }
        }
    }

    // ---------- the rig: windows opened and closed on one UI thread, a stand-in agent ----------

    sealed class Rig
    {
        public string Name = "";
        public string Mode = "literal";   // literal | append | nothing
        public int Delay = 300;
        public TaskCompletionSource? Gate;
        public int Busy, Opened;
        public bool Finished;
        public readonly List<Hand> Hands = new();
        public readonly List<string> Prompts = new(), Log = new(), Fails = new(), Hits = new();
        public void Note(string s) { lock (Log) { Log.Add(s); try { File.AppendAllText(System.IO.Path.Combine(Dir, Name + ".live.txt"), s + "\n"); } catch { } } }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public Hand? Live() => Hands.LastOrDefault(h => !h.W.IsClosed);

        public async Task<Hand> Open(string path, int w = 1000, int h = 760)
        {
            int no = ++Opened;
            var win = new CanvasWindow(new CanvasRef { Id = "r7-" + no, Title = "Rel7", Path = path })
            { Left = -4000 - no * 50, Top = -4000, Width = w, Height = h, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            var hand = new Hand { W = win, Path = path, No = no };
            Wire(this, hand);
            win.Show();
            for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
            await Task.Delay(500);
            await hand.Js(WatchJs);
            Hands.Add(hand);
            Note($"[window {no} opened on {System.IO.Path.GetFileName(path)}]");
            return hand;
        }
        public async Task Close(Hand h) { Note($"[window {h.No} closed]"); h.W.Close(); await Task.Delay(400); }
    }

    static void Wire(Rig r, Hand h)
    {
        h.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (r.Prompts) { r.Prompts.Add($"[#{r.Prompts.Count + 1} from window {h.No} ({System.IO.Path.GetFileName(win.Ref.Path)})] summary=\"{text}\"\n{ctx}"); n = r.Prompts.Count; }
            r.Note($"  [prompt #{n} sent by window {h.No}{(win.IsClosed ? " (closed)" : "")}] {text}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref r.Busy);
                try
                {
                    await Task.Delay(r.Delay);
                    if (r.Gate != null) await r.Gate.Task;
                    var mode = r.Mode; var path = win.Ref.Path;
                    var src = File.ReadAllText(path); var now = src;
                    var brain = !h.W.IsClosed ? h : r.Hands.LastOrDefault(x => !x.W.IsClosed && x.Path == path);
                    if (mode == "nothing") r.Note($"  [agent #{n}] does nothing");
                    else if (mode == "append" || brain == null)
                    {
                        foreach (Match m in Regex.Matches(ctx, @"Add this element [^\n]*:\n([\s\S]*?)(?=\n\d+\. |\nThen reply)"))
                        { var html = m.Groups[1].Value.Split("\n   (the picture")[0].Trim(); now = mode != "append" && m.Value.Contains("right after <main") ? now.Replace("</main>\n", "</main>\n" + html + "\n") : now.Replace("</main>", html + "\n</main>"); }
                        r.Note($"  [agent #{n} {(brain == null ? "C#, no canvas open" : "append")}] additions put at the end of <main>");
                    }
                    else
                    {
                        var raw = await brain.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
                        using var jd = JsonDocument.Parse(raw);
                        foreach (var x in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (r.Hits) r.Hits.Add($"#{n} {x.GetString()}");
                        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) r.Note($"  [agent #{n}] {l.GetString()}");
                        now = jd.RootElement.GetProperty("src").GetString()!;
                    }
                    if (now != src) File.WriteAllText(path, now);
                    await Task.Delay(250);
                    r.Note($"  [agent #{n} replies Done.{(win.IsClosed ? " — its canvas is closed" : "")}]");
                    reply("Done.");
                }
                catch (Exception ex) { r.Note("AGENT ERROR " + ex.Message); try { reply("Couldn't do it."); } catch (Exception e2) { r.Fails.Add("UI ERROR in the reply: " + e2.Message); } }
                finally { Interlocked.Decrement(ref r.Busy); }
            }
        };
    }

    static Rig Run(string name, Func<Rig, Task> act)
    {
        var r = new Rig { Name = name };
        try { File.Delete(Path.Combine(Dir, name + ".live.txt")); } catch { }
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { r.Fails.Add("UI ERROR (the app logs it and carries on): " + e.Exception.GetType().Name + ": " + e.Exception.Message); r.Note("UI ERROR " + e.Exception); e.Handled = true; };
            async void Go()
            {
                try { await act(r); }
                catch (Exception ex) { r.Fails.Add("TEST ERROR " + ex.Message); r.Note("TEST ERROR " + ex); }
                r.Finished = true;
                foreach (var h in r.Hands) try { if (!h.W.IsClosed) h.W.Close(); } catch { }
                await Task.Delay(300);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(200_000);
        if (!r.Finished) r.Fails.Add("TEST TIMEOUT: the scenario didn't finish in 200 s");
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", r.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", r.Fails) +
            "\n\n----- what the literal agent found -----\n" + string.Join("\n", r.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", r.Prompts));
        return r;
    }

    static void Done(Rig r) => Assert.True(r.Fails.Count == 0, r.Name + ":\n" + string.Join("\n", r.Fails));

    static string NewPage(string html, string file = "page.html")
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-r7-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, file);
        File.WriteAllText(p, html);
        return p;
    }

    // ---------- what the screen, the file and the sketch file say ----------

    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + [...n.textContent.trim().replace(/\\s+/g, ' ')].slice(0, 26).join('')).join(' | '))";
    static Task<string> Screen(Hand m) => m.Js(Outline + "(document)");
    static Task<string> FileView(Hand m) { string t; try { t = File.ReadAllText(m.Path); } catch { return Task.FromResult("(no file)"); } return m.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(t) + ", 'text/html'))"); }
    // each sketch: id@left,top,width,height{its content's own style}
    const string SketchSig = "(n => n.getAttribute('data-cz-id') + '@' + [n.style.left, n.style.top, n.style.width, n.style.height].join(',') + (n.firstElementChild && n.firstElementChild.getAttribute('style') ? '{' + n.firstElementChild.getAttribute('style') + '}' : '') + ':' + n.textContent.trim().slice(0, 16))";
    static Task<string> Layer(Hand m) => m.Js($"[...(document.getElementById('__cz_layer') || {{ children: [] }}).children].filter(n => !n.dataset.czOf && !n.dataset.czPending).map({SketchSig}).join(' | ')");
    static string SketchFile(Hand m) { var p = Path.ChangeExtension(m.Path, ".sketch.json"); try { return File.Exists(p) ? File.ReadAllText(p) : "(no sketch file)"; } catch { return "(unreadable)"; } }
    static Task<string> SketchFileView(Hand m)
    {
        var raw = SketchFile(m); if (!raw.StartsWith("[")) return Task.FromResult(raw);
        return m.Js($"({raw}).map(h => {{ const t = document.createElement('template'); t.innerHTML = h; return t.content.firstElementChild; }}).filter(Boolean).filter(n => !n.hasAttribute('data-cz-wait')).map({SketchSig}).join(' | ')");
    }
    static Task<string> Chips(Hand m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip', '__cz_place'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Pending(Hand m) => m.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> Sel(Hand m) => m.Js("(() => { const s = [...document.querySelectorAll('.__cz_sel')]; return s.length ? s.map(n => n.getAttribute('data-t') || n.getAttribute('data-cz-id') || n.tagName.toLowerCase()).join(',') : 'none'; })()");
    const string RectJs = "(n => { if (!n) return 'none'; const r = n.getBoundingClientRect(); return [Math.round(r.left + scrollX), Math.round(r.top + scrollY), Math.round(r.width), Math.round(r.height)].join(','); })";
    static Task<string> PageRect(Hand m, string sel) => m.Js($"{RectJs}(document.querySelector({JsonSerializer.Serialize(sel)}))");
    static int[] P(string r) => r == "none" || r == "" ? Array.Empty<int>() : r.Split(',').Select(int.Parse).ToArray();
    static int Off(string a, string b) { var x = P(a); var y = P(b); return x.Length < 2 || y.Length < 2 ? 9999 : Math.Max(Math.Abs(x[0] - y[0]), Math.Abs(x[1] - y[1])); }
    static async Task<double> ScrollY(Hand m) => double.Parse(await m.Js("String(Math.round(scrollY))"));

    // everything the canvas said (status, chips), recorded by a watcher on the page
    const string WatchJs = "(() => { if (window.__r7) return 'had'; const W = window.__r7 = { said: [] };" +
        "const say = s => { if (W.said[W.said.length - 1] !== s) W.said.push(s); };" +
        "new MutationObserver(ms => { for (const m of ms) { for (const a of m.addedNodes) if (a.nodeType === 1 && /^__cz_(again|spotchip|place)$/.test(a.id)) say(a.id.slice(5) + ': ' + a.textContent);" +
        "   const st = m.target.nodeType === 1 && m.target.id === '__cz_status' ? m.target : m.target.parentElement && m.target.parentElement.id === '__cz_status' ? m.target.parentElement : null; if (st && st.textContent) say('status: ' + st.textContent);" +
        "   for (const a of m.addedNodes) if (a.nodeType === 1 && a.id === '__cz_status' && a.textContent) say('status: ' + a.textContent); } })" +
        ".observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Hand m) { await m.Js(WatchJs); await m.Js("(window.__r7.said = [], 'ok')"); }
    static Task<string> Said(Hand m) => m.Js("window.__r7 ? window.__r7.said.join(' ¦ ') : '(no watcher)'");

    static async Task<string> Snap(Rig r, Hand m, string label)
    {
        var line = $"[{label}] (window {m.No})\n   screen:   {await Screen(m)}\n   file:     {await FileView(m)}\n   sketches: {await Layer(m)}\n   sk.json:  {await SketchFileView(m)}\n   selected: {await Sel(m)}   pending: {await Pending(m)}   scrollY: {await ScrollY(m)}\n   {await Chips(m)}\n   said: {await Said(m)}";
        r.Note(line);
        await m.Shot($"{r.Name}-{label}");
        return line;
    }

    static async Task Idle(Rig r, Hand? m, int extra = 900)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 80; i++)
        {
            if (Volatile.Read(ref r.Busy) == 0 && (m == null || m.W.IsClosed || await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0")) break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    /// the sketch file says what the sketch layer shows
    static async Task SameAsFile(Rig r, Hand m, string what)
    {
        await Task.Delay(700);
        var l = await Layer(m); var f = await SketchFileView(m);
        r.Expect(l == f, $"{what}: .sketch.json is what the screen shows\n      screen: {l}\n      file:   {f}");
    }

    // ---------- pages ----------

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Rel7</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; }\n" +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }\n" +
                        ".col{max-width:520px;margin:30px auto;display:flex;flex-direction:column;gap:14px}\n.card{background:#fff;border-radius:10px;padding:12px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px;margin-bottom:4px}\n.card p{font-size:13px;color:#555}\n" +
                        ".card a,.card button{display:inline-block;margin-top:6px;font-size:13px}\n";
    static string Card(string t, string h, string p, string? id = null, string extra = "") =>
        $"<div class=\"card\"{(id != null ? $" data-cz-id=\"{id}\"" : "")} data-t=\"{t}\"><h3 data-t=\"{t}h\">{h}</h3><p data-t=\"{t}p\">{p}</p>{extra}</div>\n";
    static string Col(string css, params string[] cards) => Head + css + "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n" + string.Concat(cards) + "</main>\n</body></html>";
    static readonly string[] Five = { Card("c1", "Alpha", "First card.", "alpha"), Card("c2", "Beta", "Second card."), Card("c3", "Gamma", "Third card.", "gamma"), Card("c4", "Delta", "Fourth card."), Card("c5", "Epsilon", "Fifth card.") };
    const string Svg = "<img alt=\"star\" src=\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24'%3E%3Cpath fill='%23f59e0b' d='M12 2l3 7h7l-5.5 4.5 2 7.5-6.5-4.5-6.5 4.5 2-7.5L2 9h7z'/%3E%3C/svg%3E\" style=\"display:block;width:100%;height:100%\">";

    /// a sketch made and Ctrl+dragged so its top-left lands at (tx, ty) of the view: baked there
    static async Task<string> Bake(Rig r, Hand m, string id, string html, double tx, double ty, int w = 220, int h = 40)
    {
        var sy0 = await ScrollY(m);
        m.W.Add(id, html, 700, sy0 + 560, w, h, false);
        await Task.Delay(400);
        var b = await m.Box($"[data-cz-id={id}]");
        await m.Move(b.x + 8, b.y + 8); await m.Down(b.x + 8, b.y + 8, "ctrl");
        for (int i = 1; i <= 14; i++) { await m.Move(b.x + 8 + (tx - b.x) * i / 14, b.y + 8 + (ty - b.y) * i / 14, "ctrl", pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(250);
        var prev = await m.Js(RectJs + "(document.querySelector('[data-cz-pending=add]'))");
        r.Note($"  [bake {id}] top-left to ({tx},{ty}); preview {prev}");
        return prev;
    }
    static async Task Style(Hand m, string prop, string value)
    {
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); if (i.select) i.select(); return 'ok'; }})()");
        await m.Type(value); await m.Key("Enter", vk: 13); await Task.Delay(150);
        await m.Key("Escape", vk: 27); await Task.Delay(120);
    }
    static async Task SelectCard(Hand m, string t) { var b = await m.Box($"[data-t={t}]"); await m.Click(b.x + b.w - 10, b.y + 6); await Task.Delay(100); }
    static Task Undo(Hand m) => m.Key("z", "ctrl", "KeyZ", 90);
    static Task Redo(Hand m) => m.Key("y", "ctrl", "KeyY", 89);

    // =====================================================================================================================
    // A. sketches: edits, undo/redo, persistence
    // =====================================================================================================================

    [Fact]
    public void A_sketch_edits_undo_and_persistence()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("", Five.Concat(Enumerable.Range(6, 8).Select(i => Card("c" + i, "Card " + i, "More text for card " + i + "."))).ToArray()));
        var r = Run("A-sketches", async r =>
        {
            var m = await r.Open(path);
            // 1. three sketches: a note, a box overlapping it, a picture
            m.W.Add("s1", "<div style=\"background:#fde68a;padding:6px 10px;font-size:14px\">Note A</div>", 40, 80, 180, 40, false); await Task.Delay(250);
            m.W.Add("s2", "<div style=\"background:rgba(99,102,241,.35);border:2px solid #6366f1;height:100%\">Box B</div>", 120, 100, 200, 90, false); await Task.Delay(250);
            m.W.Add("s3", Svg, 820, 300, 64, 64, false); await Task.Delay(250);
            await SameAsFile(r, m, "1 three sketches added");
            var states = new List<string> { await Layer(m) };
            await Snap(r, m, "1-three-sketches");

            // 2. a click where two overlap picks the one on top
            await m.Click(150, 110);
            r.Expect(await Sel(m) == "s2", "a click where two sketches overlap selects the one on top (s2): " + await Sel(m));
            // move it (Alt: no snapping)
            await m.Drag(300, 170, 400, 230, "alt");
            await Snap(r, m, "2-box-moved");
            var s2 = P(await PageRect(m, "[data-cz-id=s2]"));
            r.Expect(Math.Abs(s2[0] - 220) <= 3 && Math.Abs(s2[1] - 160) <= 3, "the box moved by the drag (+100,+60): " + string.Join(",", s2));
            await SameAsFile(r, m, "2 a sketch moved"); states.Add(await Layer(m));
            // Esc after a plain drop: nothing selected, so the "Place here ⏎" chip has nothing to place
            await m.Key("Escape", vk: 27); await Task.Delay(150);
            var chips = await Chips(m);
            r.Expect(chips.Contains("place: -"), "Esc after a plain drop takes the \"Place here ⏎\" chip away with the selection (Enter no longer places anything): " + chips);
            await m.Click(900, 650); await Task.Delay(100);

            // 3. resize the note from its grip
            var n1 = await m.Box("[data-cz-id=s1]");
            await m.Move(n1.x + 20, n1.y + 10); await Task.Delay(120);
            var g = await m.Box("#__cz_grip");
            await m.Drag(g.x + g.w / 2, g.y + g.h / 2, g.x + g.w / 2 + 60, g.y + g.h / 2 + 30);
            var s1 = P(await PageRect(m, "[data-cz-id=s1]"));
            r.Expect(Math.Abs(s1[2] - 240) <= 3 && Math.Abs(s1[3] - 70) <= 3, "the grip resized the note to 240×70: " + string.Join(",", s1));
            await SameAsFile(r, m, "3 a sketch resized"); states.Add(await Layer(m));
            await Snap(r, m, "3-note-resized");

            // 4. nudge the picture with the keys
            var p3 = await m.Box("[data-cz-id=s3]");
            await m.Click(p3.x + 30, p3.y + 30);
            for (int i = 0; i < 3; i++) await m.Key("ArrowRight", code: "ArrowRight", vk: 39);
            for (int i = 0; i < 2; i++) await m.Key("ArrowDown", "shift", "ArrowDown", 40);
            var s3 = P(await PageRect(m, "[data-cz-id=s3]"));
            r.Expect(s3[0] == 823 && s3[1] == 320, "arrows nudge the picture by +3,+20: " + string.Join(",", s3));
            await SameAsFile(r, m, "4 a sketch nudged"); states.Add(await Layer(m));

            // 5. restyle the note
            n1 = await m.Box("[data-cz-id=s1]");
            await m.Click(n1.x + 30, n1.y + 12);
            await Style(m, "font-size", "20");
            var fs = await m.Js("getComputedStyle(document.querySelector('[data-cz-id=s1] > div')).fontSize");
            r.Expect(fs == "20px", "the style panel set the note's font size: " + fs);
            await SameAsFile(r, m, "5 a sketch restyled"); states.Add(await Layer(m));
            await Snap(r, m, "5-note-restyled");

            // 6. delete the picture
            p3 = await m.Box("[data-cz-id=s3]");
            await m.Click(p3.x + 30, p3.y + 30); await m.Key("Delete", code: "Delete", vk: 46);
            r.Expect((await Layer(m)).Split(" | ").Length == 2, "Delete removes the picture sketch: " + await Layer(m));
            await SameAsFile(r, m, "6 a sketch deleted"); states.Add(await Layer(m));
            await Snap(r, m, "6-picture-deleted");

            // 7. undo all the way, then redo all the way: every press visible, each step a state that was, the file follows
            var seen = new List<string>();
            for (int i = 0; i < 14; i++)
            {
                await Clear(m); await Undo(m); await Task.Delay(500);
                var said = await Said(m);
                if (said.Contains("Nothing to undo")) break;
                seen.Add(await Layer(m));
                await SameAsFile(r, m, $"7 undo {i + 1}");
            }
            r.Note("   undo walk: " + string.Join("\n              ", seen));
            r.Expect(seen.Count > 0 && seen[0] == states[4], "the first Ctrl+Z brings the deleted picture back as it was: " + (seen.Count > 0 ? seen[0] : "(none)"));
            r.Expect(seen.Count > 1 && seen[1] == states[3], "the second Ctrl+Z takes the note's style back: " + (seen.Count > 1 ? seen[1] : "(none)"));
            r.Note("   undo steps that are no state recorded after an action (a nudge saved in two steps is fine): " + string.Join(" / ", seen.Where(s => !states.Contains(s) && s != "")));
            r.Expect(seen.Count > 0 && seen[^1] == "", "Ctrl+Z all the way ends with no sketch (before the first was added): " + (seen.Count > 0 ? seen[^1] : "(none)"));
            r.Expect(seen.Distinct().Count() == seen.Count, "no Ctrl+Z press is a no-op (each changes something)");
            await Snap(r, m, "7-undone");
            var back = new List<string>();
            for (int i = 0; i < 14; i++)
            {
                await Clear(m); await Redo(m); await Task.Delay(500);
                if ((await Said(m)).Contains("Nothing to redo")) break;
                back.Add(await Layer(m));
            }
            r.Expect(back.Count > 0 && back[^1] == states[^1], "Ctrl+Y all the way returns to the last state: " + (back.Count > 0 ? back[^1] : "(none)"));
            await SameAsFile(r, m, "7 redone");

            // 8. a page edit between two sketch edits: Ctrl+Z takes back the newest first, each side alone
            await SelectCard(m, "c2");
            await Style(m, "font-size", "22");
            await Idle(r, m);
            var fileAfterStyle = File.ReadAllText(m.Path);
            r.Expect(fileAfterStyle.Contains("font-size: 22px") || fileAfterStyle.Contains("font-size:22px"), "the agent styled Beta");
            n1 = await m.Box("[data-cz-id=s1]");
            await m.Click(n1.x + 30, n1.y + 12);
            for (int i = 0; i < 4; i++) await m.Key("ArrowLeft", "shift", "ArrowLeft", 37);
            await Task.Delay(700);
            var afterNudge = await Layer(m);
            await Undo(m); await Task.Delay(700);
            r.Expect(await Layer(m) == back[^1] && File.ReadAllText(m.Path) == fileAfterStyle, "the first Ctrl+Z takes back the sketch nudge only (Beta keeps its style): " + await Layer(m));
            await Undo(m); await Task.Delay(900);
            var f8 = File.ReadAllText(m.Path);
            r.Expect(!f8.Contains("22px") && await Layer(m) == back[^1], "the second Ctrl+Z takes back Beta's style, the sketches stay: " + await Layer(m));
            await Redo(m); await Task.Delay(900); await Redo(m); await Task.Delay(700);
            r.Expect(await Layer(m) == afterNudge && File.ReadAllText(m.Path).Contains("22px"), "Ctrl+Y twice: Beta styled and the sketch nudged again: " + await Layer(m));
            await SameAsFile(r, m, "8 mixed undo/redo");
            await Snap(r, m, "8-mixed");

            // 9. persistence: a reload, a close and reopen, a scrolled page, a page that grows above them
            m.W.Add("s4", "<div style=\"background:#bbf7d0;padding:6px 10px\">Low note</div>", 600, 1300, 160, 36, false);
            await Task.Delay(700);
            var rects = await m.Js("[...document.getElementById('__cz_layer').children].map(n => n.dataset.czId + ':' + " + RectJs + "(n)).join(' ')");
            await m.Js("scrollTo(0, 1100)"); await Task.Delay(300);
            var syBefore = await ScrollY(m);
            m.W.Reload(); await Task.Delay(2500);
            var afterReload = await m.Js("[...document.getElementById('__cz_layer').children].map(n => n.dataset.czId + ':' + " + RectJs + "(n)).join(' ')");
            r.Expect(afterReload == rects, $"a reload keeps every sketch where it was\n      before: {rects}\n      after:  {afterReload}");
            r.Expect(Math.Abs(await ScrollY(m) - syBefore) <= 2, $"a reload keeps the scroll ({syBefore}): " + await ScrollY(m));
            await Snap(r, m, "9-after-reload");
            await r.Close(m);
            var m2 = await r.Open(path);
            var afterReopen = await m2.Js("[...document.getElementById('__cz_layer').children].map(n => n.dataset.czId + ':' + " + RectJs + "(n)).join(' ')");
            r.Expect(afterReopen == rects, $"closing and reopening the canvas keeps every sketch where it was\n      before: {rects}\n      after:  {afterReopen}");
            await Snap(r, m2, "9b-reopened");
            // the page grows above the sketches (the agent adds a banner): sketches keep their page position
            await m2.Js("scrollTo(0, 1000)"); await Task.Delay(200);
            var under = await m2.Js("(() => { const l = document.getElementById('__cz_layer'); l.style.visibility = 'hidden'; const r = document.querySelector('[data-cz-id=s4]').getBoundingClientRect(); const n = document.elementFromPoint(r.left + 5, r.top + 5); l.style.visibility = ''; return n ? (n.closest('[data-t]') || n).getAttribute('data-t') : 'none'; })()");
            File.WriteAllText(path, File.ReadAllText(path).Replace("<main class=\"col\" data-t=\"col\">\n", "<main class=\"col\" data-t=\"col\">\n<div data-t=\"banner\" style=\"height:200px;background:#e0e7ff\">Banner</div>\n"));
            await Task.Delay(1200);
            var afterGrow = await m2.Js("[...document.getElementById('__cz_layer').children].map(n => n.dataset.czId + ':' + " + RectJs + "(n)).join(' ')");
            r.Expect(afterGrow == rects, "a page that grows above them leaves the sketches at their page position: " + afterGrow);
            await m2.Js("scrollTo(0, 1000)"); await Task.Delay(200);
            var under2 = await m2.Js("(() => { const l = document.getElementById('__cz_layer'); l.style.visibility = 'hidden'; const r = document.querySelector('[data-cz-id=s4]').getBoundingClientRect(); const n = document.elementFromPoint(r.left + 5, r.top + 5); l.style.visibility = ''; return n ? (n.closest('[data-t]') || n).getAttribute('data-t') : 'none'; })()");
            r.Note($"   GAP (not asserted): the low note sat over '{under}' before the banner, over '{under2}' after: sketches are pinned to page coordinates, not to what they were drawn over");
            await Snap(r, m2, "9c-page-grew");
            await SameAsFile(r, m2, "9 after reopen");
        });
        Done(r);
    }

    // =====================================================================================================================
    // B. a positioned body: one coordinate system for sketches, grip, lift, duplicates, badges and the agent
    // =====================================================================================================================

    [Fact]
    public void B_positioned_body_coordinates()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("body{position:relative;max-width:700px;margin:0 auto}\n", Five));
        var r = Run("B-positioned-body", async r =>
        {
            var m = await r.Open(path);
            var bodyLeft = await m.Js("String(Math.round(document.body.getBoundingClientRect().left))");
            r.Note("   body's left edge: " + bodyLeft);
            // 1. the agent puts a sticker at page x=60, y=120 (canvas-add): where is it, and what does the agent hear back?
            m.W.Add("p1", "<div style=\"background:#fde68a;padding:6px 10px\">Sticker</div>", 60, 120, 160, 40, false);
            await Task.Delay(500);
            var p1 = P(await PageRect(m, "[data-cz-id=p1]"));
            var outl = await m.Js("JSON.stringify(__czApi.outline().items.filter(i => i.id === 'p1').map(i => [i.x, i.y]))");
            r.Expect(Math.Abs(p1[0] - 60) <= 2 && Math.Abs(p1[1] - 120) <= 2, $"a sketch the agent puts at page x=60,y=120 shows there (it shows at {p1[0]},{p1[1]}; the agent is told it is at {outl})");
            await Snap(r, m, "1-sticker-at-60-120");

            // 2. hovering it: the resize grip sits on its corner
            await m.Move(p1[0] - 0 + 20 - 0, p1[1] + 10); await Task.Delay(150);
            var sb = await m.Box("[data-cz-id=p1]"); await m.Move(sb.x + 20, sb.y + 10); await Task.Delay(150);
            var g = await m.Box("#__cz_grip");
            r.Expect(Math.Abs(g.x + 5 - (sb.x + sb.w)) <= 3 && Math.Abs(g.y + 5 - (sb.y + sb.h)) <= 3, $"the resize grip sits on the sketch's corner (grip at {g.x:0},{g.y:0}, corner at {sb.x + sb.w:0},{sb.y + sb.h:0})");
            await Snap(r, m, "2-grip");

            // 3. Ctrl+D on the sketch: the copy 20 px down-right of it
            await m.Click(sb.x + 20, sb.y + 10);
            await m.Key("d", "ctrl", "KeyD", 68); await Task.Delay(300);
            var cp = await m.Js("(() => { const l = [...document.getElementById('__cz_layer').children]; const n = l[l.length - 1]; const r = n.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top); })()");
            var cpp = P(cp);
            r.Expect(Math.Abs(cpp[0] - (sb.x + 20)) <= 3 && Math.Abs(cpp[1] - (sb.y + 20)) <= 3, $"Ctrl+D puts the copy 20 px down-right of the sketch (copy at {cp}, sketch at {sb.x:0},{sb.y:0})");
            await Snap(r, m, "3-duplicate");
            await m.Key("Delete", code: "Delete", vk: 46);

            // 4. press-drag a card: the lifted copy stays under the pointer (moves by exactly what the pointer moved)
            var c2 = await m.Box("[data-t=c2]");
            await m.Move(c2.x + 30, c2.y + 4); await m.Down(c2.x + 30, c2.y + 4);
            for (int i = 1; i <= 6; i++) { await m.Move(c2.x + 30 + i * 5, c2.y + 4, pressed: true); await Task.Delay(20); }
            await Task.Delay(120);
            var lifted = await m.Js("(() => { const n = document.querySelector('#__cz_layer > [data-cz-of]'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top); })()");
            await m.Shot($"{r.Name}-4-lifted");
            var lp = P(lifted);
            r.Expect(lp.Length == 2 && Math.Abs(lp[0] - (c2.x + 30)) <= 4 && Math.Abs(lp[1] - c2.y) <= 4, $"the lifted card stays under the pointer (card was at {c2.x:0},{c2.y:0}, pointer moved +30: lifted copy at {lifted})");
            await m.Key("Escape", vk: 27); await m.Up(c2.x + 60, c2.y + 4); await Task.Delay(200);

            // 5. pointing (the Alt chat open): the badge on the card pointed at
            await m.Js("__czApi.pointing(true)");
            var c3 = await m.Box("[data-t=c3]");
            await m.Click(c3.x + 60, c3.y + 20);
            var bd = await m.Box("#__cz_pt1");
            // on the corner of what the click pointed at (the card, or its heading: a part of its own)
            var pt = await m.Box(".__cz_pointed");
            r.Expect(Math.Abs(bd.x - (pt.x - 8)) <= 3 && Math.Abs(bd.y - (pt.y - 8)) <= 3, $"the numbered badge sits on the pointed part's corner (badge at {bd.x:0},{bd.y:0}, part at {pt.x:0},{pt.y:0}; card at {c3.x:0},{c3.y:0})");
            await Snap(r, m, "5-badge");
            await m.Js("__czApi.pointing(false)");
        });
        Done(r);
    }

    // =====================================================================================================================
    // C. closing the canvas with a request waiting or in flight; reopening before or after the answer
    // =====================================================================================================================

    [Fact]
    public void C_close_and_reopen_with_requests()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("", Five[0], Five[1], Five[2]));
        var r = Run("C-close-reopen", async r =>
        {
            // 1. a bake and a style in the 1.4 s pause, then the window is closed
            var m = await r.Open(path);
            var c3 = await m.Box("[data-t=c3]");
            await Bake(r, m, "k1", "<p class=\"strip\" data-t=\"k1\">Promo strip</p>", c3.x, c3.y + c3.h + 30);
            await SelectCard(m, "c1");
            await Style(m, "font-size", "22");
            await Snap(r, m, "1-pause");
            r.Mode = "literal";
            await r.Close(m);
            await Task.Delay(400);
            await Idle(r, null, 600);
            var sent1 = r.Prompts.Count;
            r.Expect(sent1 == 1 && r.Prompts[0].Contains("Promo strip") && r.Prompts[0].Contains("font-size"), $"what was waiting in the pause goes to the agent when the canvas closes ({sent1} request(s))");
            var f1 = File.ReadAllText(path);
            r.Note("   file after: " + (f1.Contains("Promo strip") ? "has Promo strip" : "no Promo strip") + ", " + (f1.Contains("22px") ? "Alpha 22px" : "Alpha not styled"));
            r.Note("   sketch file: " + SketchFile(m));
            m = await r.Open(path);
            await Snap(r, m, "1b-reopened");
            var scr = await Screen(m); var lay = await Layer(m);
            r.Expect(Regex.Matches(scr, "k1=").Count == 1, "reopened after the agent's answer: the strip is on the page once: " + scr);
            r.Expect(!lay.Contains("Promo"), "reopened after the agent's answer: the strip's sketch isn't back beside it: " + lay);

            // 2. a bake in flight, the window closed, then the agent answers
            c3 = await m.Box("[data-t=k1]");
            r.Gate = new TaskCompletionSource();
            await Bake(r, m, "k2", "<p class=\"strip\" data-t=\"k2\">Second strip</p>", c3.x, c3.y + c3.h + 30);
            for (int i = 0; i < 30 && r.Prompts.Count < 2; i++) await Task.Delay(150);
            r.Expect(r.Prompts.Count == 2, "the second bake was sent");
            await Snap(r, m, "2-in-flight");
            await r.Close(m);
            r.Gate.SetResult(); r.Gate = null;
            await Idle(r, null, 800);
            r.Note("   sketch file after the answer (canvas closed): " + SketchFile(m));
            m = await r.Open(path);
            await Snap(r, m, "2b-reopened");
            scr = await Screen(m); lay = await Layer(m);
            r.Expect(Regex.Matches(scr, "k2=").Count == 1, "closed while in flight, reopened after the answer: the strip is on the page once: " + scr);
            r.Expect(!lay.Contains("Second"), "closed while in flight, reopened after the answer: its sketch isn't back beside it (shown twice): " + lay);

            // 3. a bake in flight, closed, reopened BEFORE the agent answers
            var k2 = await m.Box("[data-t=k2]");
            r.Gate = new TaskCompletionSource();
            await Bake(r, m, "k3", "<p class=\"strip\" data-t=\"k3\">Third strip</p>", k2.x, k2.y + k2.h + 30);
            for (int i = 0; i < 30 && r.Prompts.Count < 3; i++) await Task.Delay(150);
            await r.Close(m);
            m = await r.Open(path);
            await Clear(m);
            await Snap(r, m, "3-reopened-while-waiting");
            r.Note("   while the agent works, the reopened canvas shows: sketches '" + await Layer(m) + "', chips " + await Chips(m));
            r.Gate.SetResult(); r.Gate = null;
            await Idle(r, m, 1200);
            await Snap(r, m, "3b-after-answer");
            scr = await Screen(m); lay = await Layer(m);
            r.Expect(Regex.Matches(scr, "k3=").Count == 1, "reopened while the agent worked: the strip lands on the page once: " + scr);
            r.Expect(!lay.Contains("Third"), "reopened while the agent worked: once the file has the strip its sketch goes (not shown twice): " + lay);
            r.Expect(!(await Pending(m)).Contains("k3"), "nothing stays violet");
            r.Expect(r.Prompts.Count == 3, "no request was sent twice (" + r.Prompts.Count + " requests)");
        });
        Done(r);
    }

    // =====================================================================================================================
    // D. two canvas windows: two files at once, and the same file twice
    // =====================================================================================================================

    [Fact]
    public void D_two_windows()
    {
        if (!CanvasMouse.Live) return;
        var pa = NewPage(Col("", Five[0], Five[1], Five[2]), "a.html");
        var pb = Path.Combine(Path.GetDirectoryName(pa)!, "b.html"); File.WriteAllText(pb, Col("", Five[2], Five[3], Five[4]));
        var r = Run("D-two-windows", async r =>
        {
            // 1. two files, a request from each at the same moment
            var a = await r.Open(pa); var b = await r.Open(pb);
            var ac = await a.Box("[data-t=c3]"); var bc = await b.Box("[data-t=c5]");
            await Bake(r, a, "ka", "<p data-t=\"ka\">Only in A</p>", ac.x, ac.y + ac.h + 30);
            await Bake(r, b, "kb", "<p data-t=\"kb\">Only in B</p>", bc.x, bc.y + bc.h + 30);
            await Idle(r, a); await Idle(r, b);
            await Snap(r, a, "1-a"); await Snap(r, b, "1-b");
            var fa = File.ReadAllText(pa); var fb = File.ReadAllText(pb);
            r.Expect(fa.Contains("Only in A") && !fa.Contains("Only in B") && fb.Contains("Only in B") && !fb.Contains("Only in A"), "each file gets only its own window's addition");
            r.Expect(r.Prompts.Count == 2 && r.Prompts.Any(p => p.Contains("a.html") && p.Contains("Only in A") && !p.Contains("Only in B")) && r.Prompts.Any(p => p.Contains("b.html") && p.Contains("Only in B") && !p.Contains("Only in A")),
                     "each request names its own file and only its own change (" + r.Prompts.Count + " requests)");
            r.Expect(await Screen(a) == await FileView(a) && await Screen(b) == await FileView(b), "each window shows its own file");

            // 2. the same file in two windows (two sessions showing one file): sketches from both are kept
            var a2 = await r.Open(pa);
            a.W.Add("fromOne", "<div style=\"background:#fde68a;padding:6px\">From window one</div>", 40, 60, 170, 36, false);
            await Task.Delay(900);
            a2.W.Add("fromTwo", "<div style=\"background:#bbf7d0;padding:6px\">From window two</div>", 40, 140, 170, 36, false);
            await Task.Delay(900);
            await Snap(r, a, "2-window-one"); await Snap(r, a2, "2-window-two");
            var sk = SketchFile(a);
            r.Expect(sk.Contains("From window one") && sk.Contains("From window two"), "the same file in two windows: the sketch file keeps the sketches of both (" + sk.Length + " chars: " + (sk.Contains("From window one") ? "one " : "") + (sk.Contains("From window two") ? "two" : "") + ")");
            var l1 = await Layer(a); var l2 = await Layer(a2);
            r.Expect(l1.Contains("From window two") && l2.Contains("From window one"), $"each window shows the sketch made in the other\n      one: {l1}\n      two: {l2}");
            // the agent's save shows in both
            File.WriteAllText(pa, File.ReadAllText(pa).Replace("</main>", Card("cx", "Shared", "Saved once.") + "</main>"));
            await Task.Delay(1200);
            r.Expect((await Screen(a)).Contains("cx=") && (await Screen(a2)).Contains("cx="), "a save shows in both windows");
            await r.Close(a); await r.Close(a2);
            var a3 = await r.Open(pa);
            var l3 = await Layer(a3);
            await Snap(r, a3, "2b-reopened");
            r.Expect(l3.Contains("From window one") && l3.Contains("From window two"), "reopened: the sketches made in both windows are there: " + l3);
        });
        Done(r);
    }

    // =====================================================================================================================
    // E. the window resized and zoomed with a chip up
    // =====================================================================================================================

    [Fact]
    public void E_resize_and_zoom()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("", Five[0], Five[1], Five[2], Five[3]));
        var r = Run("E-resize-zoom", async r =>
        {
            var m = await r.Open(path);
            // 1. a bake between Alpha and Beta; a sloppy agent puts it at the end: Keep my spot shows the user's spot
            r.Mode = "append";
            var c1 = await m.Box("[data-t=c1]"); var c2 = await m.Box("[data-t=c2]");
            await Bake(r, m, "k1", "<p class=\"nb\" data-t=\"k1\">Between note</p>", c1.x, (c1.y + c1.h + c2.y) / 2 - 20);
            await Idle(r, m, 600);
            await Snap(r, m, "1-keep-my-spot-at-1000");
            var spot = await m.Js(RectJs + "(document.getElementById('__cz_spot'))");
            var col = P(await PageRect(m, "main"));
            r.Note($"   spot outline {spot}, column {string.Join(",", col)}");
            r.Expect(spot != "none", "Keep my spot shows (the agent put it at the end)");
            // 2. the window is made narrower (the centred column moves left): the outline still marks the user's spot
            m.W.Width = 640; await Task.Delay(1200);
            await Snap(r, m, "2-keep-my-spot-at-640");
            spot = await m.Js(RectJs + "(document.getElementById('__cz_spot'))");
            col = P(await PageRect(m, "main"));
            var sp = P(spot);
            r.Note($"   after the resize: spot outline {spot}, column {string.Join(",", col)}");
            r.Expect(sp.Length < 4 || Math.Abs(sp[0] - col[0]) <= 8, $"after the window is made narrower the Keep my spot outline still marks the user's spot in the column (outline x {(sp.Length > 0 ? sp[0] : -1)}, column x {col[0]})");
            // the request it would send still names the slot, not pixels: press it, a literal agent puts it back
            r.Mode = "literal";
            var chip = await m.Js("(() => { const n = document.getElementById('__cz_spotchip'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.left + 10) + ',' + Math.round(r.top + r.height / 2); })()");
            if (chip != "none") { var cp = P(chip); await m.Click(cp[0], cp[1]); await Idle(r, m, 900); }
            var order = await FileView(m);
            r.Expect(order.IndexOf("k1=") > order.IndexOf("c1=") && order.IndexOf("k1=") < order.IndexOf("c2="), "Keep my spot pressed after the resize: the note is back between Alpha and Beta: " + order);
            await Snap(r, m, "2b-kept");
            m.W.Width = 1000; await Task.Delay(800);

            // 3. zoom 150 %: a sketch dragged and baked lands where its preview showed; the sketch file keeps CSS pixels
            m.W.Add("z1", "<div data-t=\"z1\" style=\"background:#fde68a;padding:6px\">Zoom note</div>", 30, 40, 150, 34, false);
            await Task.Delay(600);
            var before = SketchFile(m);
            var web = typeof(CanvasWindow).GetField("web", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
            web.GetType().GetProperty("ZoomFactor")!.SetValue(web, 1.5);
            await Task.Delay(1200);
            await Snap(r, m, "3-zoomed");
            r.Expect(SketchFile(m) == before, "zooming doesn't rewrite the sketch file");
            var z = await m.Box("[data-cz-id=z1]"); var c3 = await m.Box("[data-t=c3]"); var c4 = await m.Box("[data-t=c4]");
            r.Note($"   zoomed: note at {z.x:0},{z.y:0} {z.w:0}×{z.h:0}; devicePixelRatio {await m.Js("String(devicePixelRatio)")}, innerWidth {await m.Js("String(innerWidth)")}");
            var ty = (c3.y + c3.h + c4.y) / 2 - z.h / 2;
            await m.Move(z.x + 8, z.y + 8); await m.Down(z.x + 8, z.y + 8, "ctrl");
            for (int i = 1; i <= 14; i++) { await m.Move(z.x + 8 + (c3.x - z.x) * i / 14, z.y + 8 + (ty - z.y) * i / 14, "ctrl", pressed: true); await Task.Delay(16); }
            await Task.Delay(150);
            await m.Shot($"{r.Name}-3b-zoomed-drag");
            await m.Up(c3.x + 8, ty + 8, "ctrl"); await Task.Delay(300);
            await Snap(r, m, "3c-zoomed-baked");
            await Idle(r, m, 900);
            order = await FileView(m);
            r.Expect(order.Contains("z1=Zoom note") && order.IndexOf("z1=") > order.IndexOf("c3=") && order.IndexOf("z1=") < order.IndexOf("c4="), "at 150 % zoom the note baked between Gamma and Delta lands there: " + order);
            web.GetType().GetProperty("ZoomFactor")!.SetValue(web, 1.0);
            await Task.Delay(600);
        });
        Done(r);
    }

    // =====================================================================================================================
    // F. keyboard only
    // =====================================================================================================================

    [Fact]
    public void F_keyboard_only()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("", Five[0], Card("c2", "Beta", "Second card.", null, "<a href=\"#more\" data-t=\"c2a\">More</a>"), Five[2], Card("c4", "Delta", "Fourth card.", null, "<button data-t=\"c4b\">Buy</button>"), Five[4]));
        var r = Run("F-keyboard", async r =>
        {
            var m = await r.Open(path);
            await m.Js("(document.activeElement && document.activeElement.blur && document.activeElement.blur(), 'ok')");
            // 1. selecting a part with keys alone
            var tried = new List<string>();
            foreach (var (k, code, vk, mods) in new[] { ("Tab", "Tab", 9, ""), ("Tab", "Tab", 9, ""), ("ArrowDown", "ArrowDown", 40, ""), ("Enter", "Enter", 13, "") })
            {
                await m.Key(k, mods, code, vk); await Task.Delay(150);
                tried.Add($"{k} -> selected {await Sel(m)}, focus {await m.Js("(document.activeElement ? (document.activeElement.getAttribute('data-t') || document.activeElement.tagName) : 'none')")}");
            }
            r.Note("   keys tried: " + string.Join(" ; ", tried));
            r.Expect(tried.Any(t => !t.Contains("selected none")), "a part of the page can be selected without a mouse (Tab / arrows): " + string.Join(" ; ", tried));
            await Snap(r, m, "1-keys-to-select");
            await m.Key("Escape", vk: 27);

            // from here a click selects (no other way), then keys only
            // 2. the style panel opened with S: the keyboard is in it
            var b = await m.Box("[data-t=c3]");
            await m.Click(b.x + b.w - 10, b.y + 6);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250);
            var inPanel = await m.Js("String(!!document.activeElement && document.activeElement.id === '__cz_insp')");
            int tabs = 0;
            for (; tabs < 12 && inPanel != "true"; tabs++) { await m.Key("Tab", "", "Tab", 9); inPanel = await m.Js("String(!!document.activeElement && document.activeElement.id === '__cz_insp')"); }
            r.Expect(tabs == 0 && inPanel == "true", $"S opens the style panel with the keyboard in it ({(inPanel == "true" ? tabs + " Tab presses to reach it" : "not reached with 12 Tab presses")})");
            await Snap(r, m, "2-panel");
            await m.Key("Escape", vk: 27); await Task.Delay(150);
            r.Expect(await m.Js("String(!document.getElementById('__cz_insp'))") == "true", "Esc closes the panel");

            // 3. editing the words of the selected heading with a key (Enter or F2)
            var h = await m.Box("[data-t=c3h]");
            await m.Click(h.x + h.w + 60, h.y + 4); await m.Click(h.x + 8, h.y + h.h / 2);   // the heading itself selected
            var selH = await Sel(m);
            await m.Key("Enter", "", "Enter", 13); await Task.Delay(150);
            var ed1 = await m.Js("(() => { const e = document.querySelector('[contenteditable=true]'); return e ? (e.getAttribute('data-t') || e.tagName) : 'none'; })()");
            await m.Key("F2", "", "F2", 113); await Task.Delay(150);
            var ed2 = await m.Js("(() => { const e = document.querySelector('[contenteditable=true]'); return e ? (e.getAttribute('data-t') || e.tagName) : 'none'; })()");
            r.Expect(ed1 != "none" || ed2 != "none", $"the selected part's words can be edited with a key (selected {selH}; Enter -> {ed1}, F2 -> {ed2})");
            await m.Key("Escape", vk: 27); await Task.Delay(150);

            // 4. the keys that exist: Delete + Ctrl+Z, Ctrl+Down twice, Ctrl+D + Ctrl+Z, all keeping the selection
            var c5 = await m.Box("[data-t=c5]");
            await m.Click(c5.x + c5.w - 10, c5.y + 6);
            await m.Key("Delete", code: "Delete", vk: 46); await Task.Delay(200);
            r.Expect(!(await Screen(m)).Contains("c5="), "Delete hides the selected part");
            await Undo(m); await Task.Delay(300);
            r.Expect((await Screen(m)).Contains("c5=") && await Pending(m) == "none", "Ctrl+Z in the pause takes the removal back");
            var c1 = await m.Box("[data-t=c1]");
            await m.Click(c1.x + c1.w - 10, c1.y + 6);
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Task.Delay(200);
            var s1 = await Sel(m);
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Task.Delay(200);
            var scr = await Screen(m);
            r.Expect(s1.Contains("c1") && scr.IndexOf("c1=") > scr.IndexOf("c3="), $"Ctrl+Down twice moves the selected card two places, still selected (after the first: {s1}): {scr}");
            await Idle(r, m);
            var fv = await FileView(m);
            r.Expect(fv.IndexOf("c1=") > fv.IndexOf("c3=") && fv.IndexOf("c1=") < fv.IndexOf("c4="), "the file has Alpha after Gamma: " + fv);
            await Snap(r, m, "4-shoved");

            // 5. a sketch by keys: arrows, Ctrl+Z (still selected?), Enter bakes it
            m.W.Add("kb", "<p data-t=\"kb\" style=\"background:#fde68a;padding:6px\">Keyboard note</p>", 40, 40, 170, 36, false);
            await Task.Delay(500);
            var kb = await m.Box("[data-cz-id=kb]");
            await m.Click(kb.x + 20, kb.y + 10);
            for (int i = 0; i < 5; i++) await m.Key("ArrowRight", "shift", "ArrowRight", 39);
            await Task.Delay(600);
            await Undo(m); await Task.Delay(500);
            var afterUndo = await Sel(m);
            r.Expect(afterUndo == "kb", "after Ctrl+Z of a nudge the sketch is still selected (the keys go on working on it): selected " + afterUndo);
            kb = await m.Box("[data-cz-id=kb]"); await m.Click(kb.x + 20, kb.y + 10);
            await Task.Delay(150);
            // put it below the last card with arrows (Shift: 10 px), then Enter
            var last = await m.Box("[data-t=c4]");
            kb = await m.Box("[data-cz-id=kb]");
            var dx = (int)Math.Round((last.x - kb.x) / 10); var dy = (int)Math.Round((last.y + last.h + 4 - kb.y) / 10);
            for (int i = 0; i < Math.Abs(dx); i++) await m.Key(dx > 0 ? "ArrowRight" : "ArrowLeft", "shift", dx > 0 ? "ArrowRight" : "ArrowLeft", dx > 0 ? 39 : 37);
            for (int i = 0; i < Math.Abs(dy); i++) await m.Key(dy > 0 ? "ArrowDown" : "ArrowUp", "shift", dy > 0 ? "ArrowDown" : "ArrowUp", dy > 0 ? 40 : 38);
            await m.Key("Enter", "", "Enter", 13); await Task.Delay(300);
            r.Expect((await Pending(m)).Contains("kb*add"), "Enter bakes the selected sketch: " + await Pending(m));
            await Idle(r, m);
            await Snap(r, m, "5-keyboard-bake");
            r.Expect((await FileView(m)).Contains("kb=Keyboard note"), "the agent added it");

            // 6. Esc gets out of everything: a text being edited (words back), a lifted part (back in place)
            var hh = await m.Box("[data-t=c2h]");
            await m.DoubleClick(hh.x + 8, hh.y + hh.h / 2); await m.Type("Typed"); await m.Key("Escape", vk: 27); await Task.Delay(150);
            r.Expect((await Screen(m)).Contains("c2h=Beta") && await m.Js("String(!document.querySelector('[contenteditable=true]'))") == "true", "Esc while editing words puts them back and leaves the editing");
            var g = await m.Box("[data-t=c4]");
            await m.Move(g.x + 30, g.y + 4); await m.Down(g.x + 30, g.y + 4);
            for (int i = 1; i <= 8; i++) { await m.Move(g.x + 30, g.y + 4 + i * 10, pressed: true); await Task.Delay(16); }
            await m.Key("Escape", vk: 27); await m.Up(g.x + 30, g.y + 84); await Task.Delay(200);
            r.Expect(await m.Js("String(!document.querySelector('#__cz_layer > [data-cz-of]') && !document.querySelector('.__cz_ghost'))") == "true" && await Pending(m) == "none", "Esc while a part is lifted puts it back, nothing sent");
            await Snap(r, m, "6-esc");
        });
        Done(r);
    }

    // =====================================================================================================================
    // G. the Alt chat's pointing: badges, what the agent is told, "here"
    // =====================================================================================================================

    static Task<string> Ctx(Hand m, string? id, double? x, double? y) =>
        (Task<string>)typeof(CanvasWindow).GetMethod("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(m.W, new object?[] { id, x, y })!;

    [Fact]
    public void G_pointing_and_here()
    {
        if (!CanvasMouse.Live) return;
        var cards = Five.Concat(Enumerable.Range(6, 10).Select(i => Card("c" + i, "Card " + i, "More text for card " + i + "."))).ToArray();
        var path = NewPage(Col("", cards));
        var r = Run("G-pointing", async r =>
        {
            var m = await r.Open(path);
            m.W.Add("s1", "<div style=\"background:#fde68a;padding:6px\">Idea</div>", 40, 60, 120, 36, false);
            await Task.Delay(500);
            // the chat is open (as after Alt): a chat window that isn't shown on screen, and pointing on
            var chat = new CanvasChat("Rel7", null);
            typeof(CanvasWindow).GetField("chat", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(m.W, chat);
            await m.Js("__czApi.pointing(true)");
            var points = (List<string>)typeof(CanvasWindow).GetField("points", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
            var c2 = await m.Box("[data-t=c2]"); await m.Click(c2.x + c2.w - 20, c2.y + 8);
            var s1 = await m.Box("[data-cz-id=s1]"); await m.Click(s1.x + 20, s1.y + 10);
            var c4 = await m.Box("[data-t=c4]"); await m.Click(c4.x + c4.w - 20, c4.y + 8);
            await Task.Delay(300);
            await Snap(r, m, "1-three-pointed");
            r.Expect(points.Count == 3 && await m.Js("String(document.querySelectorAll('.__cz_pt').length)") == "3", $"three things pointed at, three badges ({points.Count} points)");
            var ctx = await Ctx(m, null, null, null);
            r.Note("   context:\n" + ctx);
            // each pointed page part names exactly one element of the file, the right one
            var doc = JsonSerializer.Serialize(File.ReadAllText(path));
            async Task<string> Resolve(string ctxText, int k)
            {
                var mm = Regex.Match(ctxText, k + @": ([^;]*);");
                if (!mm.Success) return "(not listed)";
                var d = mm.Groups[1].Value;
                var sel = Regex.Match(d, @"selector ([^,]+?)(?:, line \d+|$)");
                var id = Regex.Match(d, @"\(data-cz-id=""([^""]+)""\)");
                var q = id.Success ? $"[data-cz-id=\"{id.Groups[1].Value}\"]" : sel.Success ? sel.Groups[1].Value : null;
                if (q == null) return d.StartsWith("a sketch") ? "sketch:" + Regex.Match(d, "data-cz-id=\"([^\"]+)\"").Groups[1].Value : "(no selector) " + d;
                return await m.Js($"(() => {{ const d = new DOMParser().parseFromString({JsonSerializer.Serialize(File.ReadAllText(m.Path))}, 'text/html'); let a = []; try {{ a = [...d.querySelectorAll({JsonSerializer.Serialize(q)})]; }} catch (e) {{}} return a.length + ':' + a.map(n => n.getAttribute('data-t')).join(','); }})()");
            }
            var r1 = await Resolve(ctx, 1); var r2 = await Resolve(ctx, 2); var r3 = await Resolve(ctx, 3);
            r.Expect(r1 == "1:c2" && r2 == "sketch:s1" && r3 == "1:c4", $"each numbered thing is named unambiguously: 1 -> {r1}, 2 -> {r2}, 3 -> {r3}");

            // 2. the agent's save shifts the page (a card on top): badges follow what they number; the names stay right
            File.WriteAllText(path, File.ReadAllText(path).Replace("<main class=\"col\" data-t=\"col\">\n", "<main class=\"col\" data-t=\"col\">\n" + Card("c0", "Zero", "Inserted on top by the agent.")));
            await Task.Delay(1200);
            await Snap(r, m, "2-page-shifted");
            c2 = await m.Box("[data-t=c2]"); var b1 = await m.Box("#__cz_pt1");
            r.Expect(Math.Abs(b1.y - (c2.y - 8)) <= 6, $"after the page shifted, badge 1 still sits on Beta (badge y {b1.y:0}, Beta y {c2.y:0})");
            ctx = await Ctx(m, null, null, null);
            r1 = await Resolve(ctx, 1); r3 = await Resolve(ctx, 3);
            r.Expect(r1 == "1:c2" && r3 == "1:c4", $"after the shift each number still names the right part: 1 -> {r1}, 3 -> {r3}");

            // 3. the agent's save changes the page's script (the page reloads) while the chat is still open: pointing goes on
            File.WriteAllText(path, File.ReadAllText(path).Replace("</body>", "<script>window.x7 = 1;</script>\n</body>"));
            await Task.Delay(2500);
            await Clear(m);
            var c3 = await m.Box("[data-t=c3]"); await m.Click(c3.x + c3.w - 20, c3.y + 8);
            await Task.Delay(300);
            await Snap(r, m, "3-after-reload");
            var badges = await m.Js("[...document.querySelectorAll('.__cz_pt')].map(b => b.textContent).join(',')");
            r.Expect(points.Count == 4 && badges.Contains("4"), $"after a reload with the chat still open, a click still points (badge 4): badges '{badges}', {points.Count} points, selected {await Sel(m)}");
            ctx = await Ctx(m, null, null, null);
            r.Note("   context after the reload:\n" + ctx);
            var listed = Regex.Matches(ctx.Split("The user points at (numbered): ").ElementAtOrDefault(1) ?? "", @"(?:^|; )(\d+): ").Select(x => x.Groups[1].Value).ToList();
            r.Expect(listed.Contains("1") && listed.Contains("2") && listed.Contains("3") && !Regex.IsMatch(ctx, @"\d: the element;"), "after a reload the numbers the user already pointed at are still named for the agent (listed: " + string.Join(",", listed) + "; " + string.Join(" ", Regex.Matches(ctx, @"\d: the element;").Select(x => x.Value)) + ")");
            await m.Js("__czApi.pointing(false)"); points.Clear();

            // 4. "here": the pointer over Alpha, then the user scrolls down before sending
            var a = await m.Box("[data-t=c1]");
            var sy = await ScrollY(m);
            double px = a.x + a.w / 2, py = sy + a.y + a.h / 2;
            var here0 = await Ctx(m, null, px, py);
            await m.Js("scrollTo(0, document.documentElement.scrollHeight)"); await Task.Delay(300);
            var here1 = await Ctx(m, null, px, py);
            var line0 = here0.Split('\n').FirstOrDefault(l => l.StartsWith("The pointer")) ?? "(none)";
            var line1 = here1.Split('\n').FirstOrDefault(l => l.StartsWith("The pointer")) ?? "(none)";
            r.Note($"   here before scrolling: {line0}\n   here after scrolling:  {line1}");
            r.Expect(line1 == line0, $"\"here\" means the spot pointed at, also when the user scrolled before sending\n      before: {line0}\n      after:  {line1}");
            await Snap(r, m, "4-scrolled");
            // 5. the badges go when the chat closes
            await m.Js("__czApi.pointing(true)"); var c6 = await m.Box("[data-t=c15]"); await m.Click(c6.x + 40, c6.y + 8);
            await m.Js("__czApi.pointing(false)");
            r.Expect(await m.Js("String(document.querySelectorAll('.__cz_pt,.__cz_pointed').length)") == "0", "closing the chat takes every badge and outline away");
            typeof(CanvasWindow).GetField("chat", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(m.W, null);
            chat.Close();
        });
        Done(r);
    }

    // =====================================================================================================================
    // H. the notes are true when they show
    // =====================================================================================================================

    [Fact]
    public void H_notes_are_true()
    {
        if (!CanvasMouse.Live) return;
        var path = NewPage(Col("", Five[0], Five[1], Five[2], Five[3]));
        var r = Run("H-notes", async r =>
        {
            var m = await r.Open(path);
            // 1. a style the agent doesn't make, while it answers "Done.": the canvas doesn't say "Done." for nothing
            r.Mode = "nothing";
            await SelectCard(m, "c2");
            await Clear(m);
            await Style(m, "font-size", "24");
            await Idle(r, m, 1200);
            await Snap(r, m, "1-nothing-done");
            var said = await Said(m);
            r.Note("   said: " + said);
            r.Expect(!Regex.IsMatch(said, @"status: Done\.( ¦|$)"), "when the agent changed nothing, the canvas doesn't show a plain \"Done.\": " + said);
            r.Expect(said.Contains("again: Not as asked") || said.Contains("again: Not done"), "and it says what isn't done, with Ask again / Try again");
            await m.Click(880, 420);

            // 2. Keep my spot up, then Ctrl+Z (the user takes the agent's turn back): the chip about it goes
            r.Mode = "append";
            var c1 = await m.Box("[data-t=c1]"); var c2 = await m.Box("[data-t=c2]");
            await Clear(m);
            await Bake(r, m, "k1", "<p class=\"nb\" data-t=\"k1\">Between note</p>", c1.x, (c1.y + c1.h + c2.y) / 2 - 20);
            await Idle(r, m, 600);
            await Snap(r, m, "2-keep-my-spot");
            r.Expect(await m.Js("String(!!document.getElementById('__cz_spotchip'))") == "true", "Keep my spot shows");
            await Undo(m); await Task.Delay(900);
            await Snap(r, m, "2b-after-undo");
            var scr = await Screen(m); var chips = await Chips(m);
            r.Note($"   after Ctrl+Z: screen {scr}; layer {await Layer(m)}; {chips}");
            r.Expect(!scr.Contains("k1="), "Ctrl+Z took the agent's turn back (the note isn't in the page)");
            r.Expect(chips.Contains("spotchip: -") && await m.Js("String(!document.getElementById('__cz_spot'))") == "true",
                     "after Ctrl+Z took the addition back, no \"Keep my spot\" chip for it is left (pressing it would ask to move a part that isn't there): " + chips);

            // pressing that chip now: what goes to the agent?
            var stale = await m.Js("(() => { const n = document.getElementById('__cz_spotchip'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.left + 10) + ',' + Math.round(r.top + r.height / 2); })()");
            if (stale != "none")
            {
                var before = r.Prompts.Count; var sp = P(stale);
                await m.Click(sp[0], sp[1]); await Idle(r, m, 900);
                r.Note("   pressing the stale chip sent: " + (r.Prompts.Count > before ? r.Prompts[^1].Split('\n').FirstOrDefault(l => l.StartsWith("1. ")) : "nothing"));
                await Snap(r, m, "2c-stale-chip-pressed");
            }

            // 3. "Not as asked" up, then Ctrl+Z of that turn's other change: the chip no longer claims a result the user undid
            r.Mode = "literal";
            await m.Click(880, 420);
            await SelectCard(m, "c3");
            await Clear(m);
            await Style(m, "font-size", "26");
            await Idle(r, m, 1200);
            r.Expect(!(await Said(m)).Contains("Not as asked"), "a faithful agent: no Not as asked: " + await Said(m));
            await Undo(m); await Task.Delay(900);
            var stat = await Chips(m);
            r.Note("   after undoing a faithful turn: " + stat);
            await Snap(r, m, "3-undone");
        });
        Done(r);
    }
}
