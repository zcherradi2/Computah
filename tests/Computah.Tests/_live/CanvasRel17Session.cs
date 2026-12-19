using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 17: one long real session, end to end, split in three facts that continue from each other's saved
/// file (the machine is short of memory: one window at a time, each fact a few minutes):
///  A. building the page: moves, words, a style widened with Tab, sketches baked (one pinned in the margin), a copy,
///     deletions (one taken back in the pause), Keep my spot, a sloppy agent and Ask again, a resize from the grip, a slow
///     agent with a change queued behind it, an undo/redo run, then the whole history walked back to the start and forward.
///  B. refining it: Use-mode state through turns, a narrower window, Keep my spot across a width change, a reload, a
///     keyboard-only stretch (words, a style, Ctrl+Up, the chip by Enter, Ctrl+D, Delete), long words with emoji, the
///     history walked back and forward, then the window closed while a baked sketch is with the agent and reopened.
///  C. endurance: 24 quick round trips (styles, words, moves, sketches, a sloppy agent with Ask again, the same words
///     twice, Ask again while another turn is out), with the page's memory, nodes, listeners, timers, the canvas's own
///     nodes, the sketch file and the undo history measured as it goes; the history walked back and forward at the end.
/// The agents are rounds 3 and 6's stand-ins: literal (faithful), "elsewhere" (puts a moved part first), creative
/// (reformats the file, CSS rules, its own wrapper, comments out removals, saves in steps), sloppy (skips one of two
/// edits), slow (9 s), gated (answers when the test says). Every verdict the canvas gives is logged and audited against
/// what the agent did. COMPUTAH_LIVE=1 only. Shots and logs: %COMPUTAH_R17% (else %COMPUTAH_SHOTS%).
[Collection("webview2")]
public class CanvasRel17Session
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_R17") ?? Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string R3 = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
    static readonly string R6 = (string)typeof(CanvasRel6Agents).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- one window ----------

    sealed class Hand
    {
        public required CanvasWindow W;
        public required string Path;
        public int No;
        static int Mods(string mods) => (mods.Contains("alt") ? 1 : 0) | (mods.Contains("ctrl") ? 2 : 0) | (mods.Contains("shift") ? 8 : 0);
        public Task<string> Cdp(string method, object args) => W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
        public Task Move(double x, double y, string mods = "", bool pressed = false) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, modifiers = Mods(mods), button = pressed ? "left" : "none", buttons = pressed ? 1 : 0 });
        public Task Down(double x, double y, string mods = "", int clicks = 1) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, modifiers = Mods(mods), button = "left", buttons = 1, clickCount = clicks });
        public Task Up(double x, double y, string mods = "", int clicks = 1) =>
            Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, modifiers = Mods(mods), button = "left", buttons = 0, clickCount = clicks });
        public async Task Click(double x, double y, string mods = "") { await Move(x, y, mods); await Down(x, y, mods); await Up(x, y, mods); await Task.Delay(80); }
        public async Task DoubleClick(double x, double y) { await Click(x, y); await Down(x, y, "", 2); await Up(x, y, "", 2); await Task.Delay(120); }
        public async Task Key(string key, string mods = "", string? code = null, int vk = 0)
        {
            if (key == "Enter" && mods == "") await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key, code = code ?? key, windowsVirtualKeyCode = vk, text = "\r" });
            else await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
            await Task.Delay(60);
        }
        public Task Type(string text) => Cdp("Input.insertText", new { text });
        public async Task<(double x, double y, double w, double h)> Box(string selector)
        {
            var raw = await W.Eval($"(() => {{ const all = [...document.querySelectorAll({JsonSerializer.Serialize(selector)})].filter(x => !x.closest('#__cz_layer') || {(selector.Contains("data-cz-id") || selector.StartsWith("#__cz") ? "true" : "false")}); const n = all.find(x => !x.classList.contains('__cz_gone') && !x.classList.contains('__cz_ghost') && x.getClientRects().length) || all[0]; if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
            var s = raw == null ? "" : JsonSerializer.Deserialize<string>(raw)!;
            if (s == "") throw new Exception("no element " + selector);
            var p = s.Split(',').Select(double.Parse).ToArray();
            return (p[0], p[1], p[2], p[3]);
        }
        public async Task<string> Js(string script) { var raw = await W.Eval(script); return raw == null ? "" : raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw)! : raw; }
        public async Task Shot(string name)
        {
            await Task.Delay(120);
            try { using var fs = File.Create(System.IO.Path.Combine(Dir, name + ".png")); await W.Core!.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs); } catch { }
        }
    }

    // ---------- the agent ----------

    sealed class Plan
    {
        public string Name = "faithful";
        public string Brain = "r3";        // r3: round 3's literal agent (arg = its mode); r6: round 6's agent (arg = its options)
        public string Arg = "'literal'";
        public int Delay = 500;
        public string? Reply;
        public TaskCompletionSource? Gate;
        public TaskCompletionSource? WriteGate;   // works it out at once, saves and answers when this opens
    }
    static Plan Faithful(int delay = 500) => new() { Delay = delay };
    static Plan Elsewhere() => new() { Name = "elsewhere", Arg = "'elsewhere'", Delay = 500 };
    static Plan Creative() => new() { Name = "creative", Brain = "r6", Arg = "{\"cssRule\":true,\"wrap\":\"promo\",\"reformat\":true,\"wrapText\":true,\"reorder\":true,\"quotes\":\"'\",\"comments\":true,\"commentOut\":true,\"steps\":true,\"pin\":\"class\"}", Delay = 700 };
    static Plan Sloppy() => new() { Name = "sloppy (skips the 2nd edit)", Brain = "r6", Arg = "{\"skipIdx\":[1]}", Delay = 600 };
    static Plan Slow() => new() { Name = "slow (9 s)", Delay = 9000 };

    sealed class Verdict { public string Label = "", Agent = "", Expect = "", Said = "", Got = ""; public bool Ok; public long Overhead = -1, Trip = -1; }

    sealed class Rig
    {
        public string Name = "";
        public readonly Queue<Plan> Next = new();
        public int Busy, Opened, N;
        public bool Finished;
        public readonly List<Hand> Hands = new();
        public readonly List<(int win, string summary, string prompt, string agent, long at)> Prompts = new();
        public readonly List<long> Replies = new();
        public readonly List<string> Log = new(), Fails = new(), Hits = new();
        public readonly List<Verdict> Verdicts = new();
        public readonly List<(string label, Dictionary<string, double> v, string extra)> Metrics = new();
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public void Note(string s) { lock (Log) { Log.Add($"{Clock.ElapsedMilliseconds,7} {s}"); try { File.AppendAllText(System.IO.Path.Combine(Dir, Name + ".live.txt"), $"{Clock.ElapsedMilliseconds,7} {s}\n"); } catch { } } }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public void Info(bool ok, string what) => Note((ok ? "   ok: " : "   info (not counted): ") + what);
        public Hand? Live() => Hands.LastOrDefault(h => !h.W.IsClosed);

        public async Task<Hand> Open(string path, int w = 1000, int h = 760)
        {
            int no = ++Opened;
            var win = new CanvasWindow(new CanvasRef { Id = "r17-" + no, Title = "Rel17", Path = path })
            { Left = -4000 - no * 50, Top = -4000, Width = w, Height = h, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            var hand = new Hand { W = win, Path = path, No = no };
            Wire(this, hand);
            win.Show();
            for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
            await Task.Delay(600);
            await hand.Js(WatchJs); await hand.Js(TimersJs);
            Hands.Add(hand);
            // a page with a script opens in Use mode: the session shapes it
            if (await hand.Js("document.body.classList.contains('__cz_use')") == "true") { await hand.Key("e", "ctrl", "KeyE", 69); await Task.Delay(300); Note($"[window {no}: opened in Use mode, Ctrl+E to shape]"); }
            Note($"[window {no} opened]");
            return hand;
        }
        public async Task Close(Hand h) { Note($"[window {h.No} closed]"); h.W.Close(); await Task.Delay(500); }
    }

    static void Wire(Rig r, Hand h)
    {
        h.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            Plan p; lock (r.Next) p = r.Next.Count > 0 ? r.Next.Dequeue() : Faithful();
            int n; lock (r.Prompts) { r.Prompts.Add((h.No, text, ctx, p.Name, r.Clock.ElapsedMilliseconds)); n = r.Prompts.Count; }
            r.Note($"  [request #{n} from window {h.No}, agent {p.Name}] \"{text}\"\n" + string.Join("\n", Lines(ctx).Select(l => "        · " + (l.Length > 220 ? l[..220] + "…" : l))));
            Go();
            async void Go()
            {
                Interlocked.Increment(ref r.Busy);
                try
                {
                    await Task.Delay(p.Delay);
                    if (p.Gate != null) await p.Gate.Task;
                    Hand? brain = null;
                    for (int i = 0; i < 200 && (brain = r.Live()) == null; i++) await Task.Delay(100);
                    if (brain == null) { r.Note($"  [agent #{n}] no window to think in"); reply("Couldn't do it."); return; }
                    var path = win.Ref.Path;
                    var src = File.ReadAllText(path);
                    var raw = await brain.Js($"({(p.Brain == "r6" ? R6 : R3)})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, {p.Arg})");
                    using var jd = JsonDocument.Parse(raw);
                    foreach (var x in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (r.Hits) r.Hits.Add($"#{n} {x.GetString()}");
                    foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) r.Note($"  [agent #{n}] {l.GetString()}");
                    var now = jd.RootElement.GetProperty("src").GetString()!;
                    if (jd.RootElement.TryGetProperty("steps", out var st))
                    {
                        var steps = st.EnumerateArray().Select(s => s.GetString()!).ToList();
                        for (int i = 0; i + 1 < steps.Count; i++) { File.WriteAllText(path, steps[i]); r.Note($"  [agent #{n}] step save {i + 1}"); await Task.Delay(160); }
                    }
                    if (p.WriteGate != null) { r.Note($"  [agent #{n}] worked it out, waits to save"); await p.WriteGate.Task; }
                    if (now != src) File.WriteAllText(path, now);
                    await Task.Delay(250);
                    var say = p.Reply ?? "Done.";
                    lock (r.Replies) r.Replies.Add(r.Clock.ElapsedMilliseconds);
                    r.Note($"  [agent #{n} replies] {say}{(win.IsClosed ? " (its window is closed)" : "")}");
                    reply(say);
                }
                catch (Exception ex) { r.Note("AGENT ERROR " + ex); try { reply("Couldn't do it."); } catch { } }
                finally { Interlocked.Decrement(ref r.Busy); }
            }
        };
    }

    static List<string> Lines(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();

    static Rig Run(string name, Func<Rig, Task> act, int seconds = 540)
    {
        var r = new Rig { Name = name };
        Directory.CreateDirectory(Dir);
        try { File.Delete(Path.Combine(Dir, name + ".live.txt")); } catch { }
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { r.Fails.Add("UI ERROR: " + e.Exception.GetType().Name + ": " + e.Exception.Message); r.Note("UI ERROR " + e.Exception); e.Handled = true; };
            async void Go()
            {
                try { await act(r); }
                catch (Exception ex) { r.Fails.Add("TEST ERROR " + ex.Message); r.Note("TEST ERROR " + ex); }
                for (int i = 0; i < 60 && Volatile.Read(ref r.Busy) > 0; i++) await Task.Delay(150);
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
        t.Join(seconds * 1000);
        if (!r.Finished) r.Fails.Add($"TEST TIMEOUT: the session didn't finish in {seconds} s");
        var keys = r.Metrics.SelectMany(x => x.v.Keys).Distinct().ToList();
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", r.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", r.Fails) +
            "\n\n----- every verdict, audited -----\n" + string.Join("\n", r.Verdicts.Select((v, i) => $"{i + 1,2}. {(v.Ok ? "true " : "FALSE")} [{v.Label}] agent={v.Agent} expected={v.Expect} got={v.Got} trip={v.Trip}ms canvas-after-reply={v.Overhead}ms\n      said: {v.Said}")) +
            "\n\n----- metrics -----\n" + "label".PadRight(26) + string.Join(" ", keys.Select(k => k.PadLeft(12))) + "\n" +
            string.Join("\n", r.Metrics.Select(x => x.label.PadRight(26) + string.Join(" ", keys.Select(k => (x.v.TryGetValue(k, out var d) ? d.ToString("0.#") : "-").PadLeft(12))) + "\n      " + x.extra)) +
            "\n\n----- what the agents found -----\n" + string.Join("\n", r.Hits) + "\n\n----- requests -----\n" +
            string.Join("\n\n", r.Prompts.Select((p, i) => $"[#{i + 1} from window {p.win}, agent {p.agent}, at {p.at}] summary=\"{p.summary}\"\n{p.prompt}")));
        return r;
    }

    static void Done(Rig r) => Assert.True(r.Fails.Count == 0, r.Name + ":\n" + string.Join("\n", r.Fails));

    // ---------- what the screen and the file say ----------

    const string SigJs = "(root => { const out = []; const walk = (n, d) => { for (const c of n.children) {" +
        " if (/^__cz_/.test(c.id || '') || c.dataset.czLi != null || root === document && (c.classList.contains('__cz_gone') || c.classList.contains('__cz_ghost'))) { if (c.dataset && c.dataset.czLi != null) walk(c, d); continue; }" +
        " const at = [...c.attributes].filter(a => !(a.name.startsWith('data-cz-') && (a.name !== 'data-cz-id' || c.hasAttribute('data-cz-live'))) && a.name !== 'contenteditable' && a.name !== 'spellcheck')" +
        "   .map(a => a.name === 'class' ? 'class=' + a.value.split(/\\s+/).filter(x => x && !x.startsWith('__cz_') && x !== 'on').join('.') : a.name === 'style' ? 'style=' + a.value.replace(/\\s+/g, '').replace(/;$/, '') : a.name + '=' + a.value)" +
        "   .filter(x => x !== 'class=' && x !== 'style=').sort().join(',');" +
        " const own = [...c.childNodes].filter(t => t.nodeType === 3).map(t => t.nodeValue).join('').replace(/\\s+/g, ' ').trim();" +
        " if (c.tagName === 'SCRIPT') continue;" +
        " out.push('  '.repeat(d) + c.tagName.toLowerCase() + '[' + at + ']' + (own ? ' \"' + own + '\"' : '')); walk(c, d + 1); } };" +
        " walk(root.body, 0); return out.join('\\n'); })";
    static Task<string> ScreenSig(Hand m) => m.Js(SigJs + "(document)");
    static Task<string> FileSig(Hand m, string? text = null) { string t; try { t = text ?? File.ReadAllText(m.Path); } catch { return Task.FromResult("(no file)"); } return m.Js(SigJs + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(t) + ", 'text/html'))"); }
    static string Diff(string a, string b)
    {
        var x = a.Split('\n'); var y = b.Split('\n');
        var sb = new StringBuilder();
        for (int i = 0, k = 0; i < Math.Max(x.Length, y.Length) && k < 5; i++)
            if (i >= x.Length || i >= y.Length || x[i] != y[i]) { sb.Append($"\n        screen: {(i < x.Length ? x[i].Trim() : "-")}\n        file:   {(i < y.Length ? y[i].Trim() : "-")}"); k++; }
        return sb.ToString();
    }
    static async Task<bool> ScreenIsFile(Rig r, Hand m, string what, bool count = true)
    {
        string s = "", f = "", pd = "";
        for (int i = 0; i < 12; i++)   // a morph or a glide may still be going
        {
            s = await ScreenSig(m); f = await FileSig(m); pd = await Pending(m);
            if (s == f && pd == "none") break;
            await Task.Delay(250);
        }
        var ok = s == f && pd == "none";
        if (count) r.Expect(ok, $"{what}: the screen is the file, nothing left violet (pending {pd}){Diff(s, f)}");
        else r.Info(ok, $"{what}: the screen is the file (pending {pd}){Diff(s, f)}");
        return ok;
    }
    /// canvas marks that must never reach the file
    static string Marks(string file)
    {
        var ms = Regex.Matches(file, @"__cz\w*|data-cz-(?!id\b)[a-z-]+|contenteditable|spellcheck|data-cz-slot|cz-ghost").Select(x => x.Value).Distinct().ToList();
        return ms.Count == 0 ? "none" : string.Join(",", ms);
    }

    static Task<string> Chips(Hand m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent + (n.dataset.work ? ' ⏎ (under it) ' + n.dataset.work : '') : '-'); }).join(' || ')");
    static Task<string> Status(Hand m) => m.Js("(() => { const n = document.getElementById('__cz_status'); return n && n.isConnected ? n.textContent + (n.dataset.work ? ' ⏎ ' + n.dataset.work : '') : ''; })()");
    static Task<string> Pending(Hand m) => m.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> Layer(Hand m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => ([...n.textContent.trim()].slice(0, 24).join('') || n.tagName) + (n.dataset.czOf ? '(lifted)' : '') + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");
    static Task<string> Css(Hand m, string sel, string prop) => m.Js($"(n => n ? getComputedStyle(n).getPropertyValue({JsonSerializer.Serialize(prop)}) : '(gone)')([...document.querySelectorAll({JsonSerializer.Serialize(sel)})].find(n => !n.closest('#__cz_layer') && !n.classList.contains('__cz_gone')))");
    static Task<string> Order(Hand m, string sel) => m.Js($"[...document.querySelectorAll({JsonSerializer.Serialize(sel)})].filter(n => !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost') && !n.closest('#__cz_layer')).map(n => n.dataset.t).join(',')");
    static string FileOrder(string file, string re) => string.Join(",", Regex.Matches(file, $@"data-t=[""']({re})[""']").Select(x => x.Groups[1].Value));
    static async Task<int> OnScreen(Hand m, string words) => int.Parse(await m.Js($"String([...document.body.querySelectorAll('*')].filter(n => !n.closest('#__cz_layer') && !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost') && [...n.childNodes].some(t => t.nodeType === 3 && t.nodeValue.replace(/\\s+/g, ' ').includes({JsonSerializer.Serialize(words)}))).length)"));
    static string FileText(Hand m) { try { return File.ReadAllText(m.Path); } catch { return ""; } }
    static string Words(string file) => Regex.Replace(Regex.Replace(Regex.Replace(file, @"<!--[\s\S]*?-->|<script[\s\S]*?</script>|<style[\s\S]*?</style>", " "), "<[^>]+>", " ").Replace("&nbsp;", " ").Replace(' ', ' '), @"\s+", " ");
    static int InFile(string file, string words) => Regex.Matches(Words(file), Regex.Escape(words)).Count;
    const string RectJs = "(n => { if (!n) return 'none'; const r = n.getBoundingClientRect(); return [Math.round(r.left + scrollX), Math.round(r.top + scrollY), Math.round(r.width), Math.round(r.height)].join(','); })";
    static int[] P(string r) => r == "none" || r == "" ? Array.Empty<int>() : r.Split(',').Select(int.Parse).ToArray();
    static Task<string> LoadId(Hand m) => m.Js("String(window.__loadId)");

    // every status line and chip, when it showed and went
    const string WatchJs = "(() => { if (window.__r17) return 'had'; const W = window.__r17 = { said: [], t0: performance.now() }; const T = () => Math.round(performance.now() - W.t0);" +
        "let cur = {}; const say = (k, s) => { if (cur[k] === s) return; if (cur[k] != null) W.said.push({ k, s: cur[k], end: T() }); cur[k] = s; if (s != null) W.said.push({ k, s, at: T() }); };" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent + (id === '__cz_status' && n.dataset.work ? ' ⏎ ' + n.dataset.work : '') : null; say(id.slice(5), t); } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true, attributes: true, attributeFilter: ['data-work'] }); return 'ok'; })()";
    // the page's timers from now on: pending timeouts and live intervals
    const string TimersJs = "(() => { if (window.__r17t) return 'had'; const T = window.__r17t = { to: new Set(), iv: new Set(), made: 0 };" +
        "const st = window.setTimeout, ct = window.clearTimeout, si = window.setInterval, ci = window.clearInterval;" +
        "window.setTimeout = function (f, d, ...a) { T.made++; const id = st.call(window, function () { T.to.delete(id); return typeof f === 'function' ? f.apply(this, a) : (0, eval)(f); }, d); T.to.add(id); return id; };" +
        "window.clearTimeout = function (id) { T.to.delete(id); return ct.call(window, id); };" +
        "window.setInterval = function (f, d, ...a) { const id = si.call(window, f, d, ...a); T.iv.add(id); return id; };" +
        "window.clearInterval = function (id) { T.iv.delete(id); return ci.call(window, id); }; return 'ok'; })()";
    static async Task Clear(Hand m) { await m.Js(WatchJs); await m.Js("(window.__r17.said = [], 'ok')"); }
    static async Task<List<(string k, string s, int at, int end)>> Said(Hand m)
    {
        var raw = await m.Js("JSON.stringify(window.__r17 ? window.__r17.said : [])");
        var list = new List<(string, string, int, int)>();
        using var jd = JsonDocument.Parse(raw == "" ? "[]" : raw);
        foreach (var e in jd.RootElement.EnumerateArray())
        {
            var k = e.GetProperty("k").GetString()!; var s = e.GetProperty("s").GetString()!;
            if (e.TryGetProperty("at", out var at)) list.Add((k, s, at.GetInt32(), -1));
            else if (e.TryGetProperty("end", out var end)) { int i = list.FindLastIndex(x => x.Item1 == k && x.Item2 == s && x.Item4 < 0); if (i >= 0) list[i] = (k, s, list[i].Item3, end.GetInt32()); }
        }
        return list;
    }
    static string SaidText(List<(string k, string s, int at, int end)> said) => string.Join(" ¦ ", said.Select(x => $"{x.k}: {x.s.Replace("\n", " ⏎ ")}"));

    // ---------- the measures ----------

    static async Task<Dictionary<string, double>> Measure(Rig r, Hand m, string label)
    {
        var v = new Dictionary<string, double>();
        string extra = "";
        try
        {
            try { await m.Cdp("HeapProfiler.enable", new { }); await m.Cdp("HeapProfiler.collectGarbage", new { }); await Task.Delay(200); await m.Cdp("HeapProfiler.collectGarbage", new { }); } catch { }
            await m.Cdp("Performance.enable", new { });
            var raw = await m.Cdp("Performance.getMetrics", new { });
            using var jd = JsonDocument.Parse(raw);
            foreach (var x in jd.RootElement.GetProperty("metrics").EnumerateArray())
            {
                var n = x.GetProperty("name").GetString()!; var d = x.GetProperty("value").GetDouble();
                if (n == "Nodes") v["nodes"] = d;
                else if (n == "JSEventListeners") v["listeners"] = d;
                else if (n == "JSHeapUsedSize") v["heapKB"] = Math.Round(d / 1024);
                else if (n == "Documents") v["docs"] = d;
                else if (n == "LayoutObjects") v["layoutObj"] = d;
            }
        }
        catch (Exception ex) { extra += "perf: " + ex.Message + "; "; }
        var page = await m.Js("JSON.stringify((() => { const all = document.getElementsByTagName('*').length; const body = [...document.body.querySelectorAll('*')].filter(n => !/^__cz/.test(n.id) && !n.closest('[id^=__cz]')).length;" +
            " const cz = [...document.querySelectorAll('[id^=__cz], [class*=__cz_], [data-cz-pending], [data-cz-wait], [data-cz-of]')]; const ids = {}; for (const n of cz) { const k = n.id && /^__cz/.test(n.id) ? '#' + n.id : [...n.classList].filter(c => c.startsWith('__cz_')).map(c => '.' + c).join('') || '[' + [...n.attributes].filter(a => a.name.startsWith('data-cz')).map(a => a.name).join(',') + ']'; ids[k] = (ids[k] || 0) + 1; }" +
            " const T = window.__r17t; return { all, body, cz: cz.length, ids, layer: (document.getElementById('__cz_layer') || { children: [] }).children.length, styles: document.querySelectorAll('style').length + document.adoptedStyleSheets.length, to: T ? T.to.size : -1, iv: T ? T.iv.size : -1, made: T ? T.made : -1 }; })())");
        try
        {
            using var pj = JsonDocument.Parse(page);
            var e = pj.RootElement;
            v["elements"] = e.GetProperty("all").GetDouble(); v["pageEls"] = e.GetProperty("body").GetDouble(); v["czNodes"] = e.GetProperty("cz").GetDouble();
            v["layer"] = e.GetProperty("layer").GetDouble(); v["styleEls"] = e.GetProperty("styles").GetDouble();
            v["timeouts"] = e.GetProperty("to").GetDouble(); v["intervals"] = e.GetProperty("iv").GetDouble();
            extra += "cz: " + string.Join(" ", e.GetProperty("ids").EnumerateObject().Select(p => p.Name + "×" + p.Value)) + $"; timeouts made since watch {e.GetProperty("made")}";
        }
        catch (Exception ex) { extra += "page: " + ex.Message + " " + page; }
        // the window's own history
        foreach (var (field, key) in new[] { ("undo", "undo"), ("redo", "redo") })
        {
            var list = (System.Collections.IList?)typeof(CanvasWindow).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(m.W);
            if (list == null) continue;
            v[key] = list.Count;
            long bytes = 0; foreach (var it in list) if (it is System.Runtime.CompilerServices.ITuple tu) bytes += ((tu[1] as string)?.Length ?? 0) + ((tu[2] as string)?.Length ?? 0);
            v[key + "KB"] = Math.Round(bytes / 1024.0);
        }
        var sk = Path.ChangeExtension(m.Path, ".sketch.json");
        v["sketchB"] = File.Exists(sk) ? new FileInfo(sk).Length : 0;
        v["fileB"] = File.Exists(m.Path) ? new FileInfo(m.Path).Length : 0;
        v["managedMB"] = Math.Round(GC.GetTotalMemory(true) / 1048576.0, 1);
        lock (r.Metrics) r.Metrics.Add((label, v, extra));
        r.Note($"[measure {label}] " + string.Join(" ", v.Select(x => x.Key + "=" + x.Value.ToString("0.#"))) + "\n      " + extra);
        return v;
    }

    // ---------- a user action and its turn, with the verdict audited ----------

    /// expect: done (the agent did it: "Done.", no chip), again (Not as asked · Ask again), spot (Keep my spot), none (no
    /// request goes), any (logged only)
    static async Task<Verdict> Act(Rig r, Hand m, string label, string expect, Func<Task> act, Plan? plan = null, int requests = 1, int extra = 1000, bool consistent = true)
    {
        await Clear(m);
        int k = r.Prompts.Count, rep0; lock (r.Replies) rep0 = r.Replies.Count;
        if (plan != null) lock (r.Next) { r.Next.Clear(); r.Next.Enqueue(plan); }
        r.Note($"--- {label} (expect {expect}{(plan != null ? ", agent " + plan.Name : "")})");
        var t0 = r.Clock.ElapsedMilliseconds;
        await act();
        if (requests > 0) for (int i = 0; i < 120 && r.Prompts.Count < k + requests; i++) await Task.Delay(100);
        else { await Task.Delay(2400); lock (r.Next) r.Next.Clear(); }
        long sent = r.Prompts.Count > k ? r.Prompts[k].at : -1;
        for (int i = 0; i < 900 && (Volatile.Read(ref r.Busy) > 0 || await m.Js("document.querySelectorAll('[data-cz-pending]').length") != "0"); i++) await Task.Delay(50);
        long shown = -1;
        if (r.Prompts.Count > k)
            for (int i = 0; i < 80; i++)
            {
                var st = await Status(m);
                if (Regex.IsMatch(st, @"Done\.|not as asked|Not as asked|Not done|didn't|The agent") || await m.Js("String(!!document.getElementById('__cz_again'))") == "true") { shown = r.Clock.ElapsedMilliseconds; break; }
                await Task.Delay(50);
            }
        await Task.Delay(extra);
        var said = await Said(m);
        var v = new Verdict { Label = label, Agent = plan?.Name ?? "-", Expect = expect, Said = SaidText(said) };
        long lastReply; lock (r.Replies) lastReply = r.Replies.Count > rep0 ? r.Replies[^1] : -1;
        if (shown > 0 && lastReply > 0) v.Overhead = shown - lastReply;
        if (shown > 0 && sent > 0) v.Trip = shown - sent;
        bool again = said.Any(x => x.k == "again"), spot = said.Any(x => x.k == "spotchip"), done = said.Any(x => x.k == "status" && x.s.Contains("Done."));
        int reqs = r.Prompts.Count - k;
        v.Got = $"{reqs} request(s){(done ? ", Done." : "")}{(again ? ", Ask again" : "")}{(spot ? ", Keep my spot" : "")}";
        v.Ok = expect switch
        {
            "done" => reqs >= 1 && done && !again && !spot,
            "again" => reqs >= 1 && again && !spot,
            "spot" => reqs >= 1 && spot && !again,
            "none" => reqs == 0 && !again && !spot,
            _ => true,
        };
        lock (r.Verdicts) r.Verdicts.Add(v);
        r.Expect(v.Ok, $"[{label}] the canvas's verdict is true: expected {expect}, got {v.Got} — said: {v.Said}");
        r.Note($"   trip {v.Trip} ms (canvas after the reply {v.Overhead} ms)");
        await m.Shot($"{r.Name}-{r.Verdicts.Count:00}-{Regex.Replace(label, @"[^\w]+", "-")}");
        var marks = Marks(FileText(m));
        r.Expect(marks == "none", $"[{label}] the file has no canvas marks: {marks}");
        if (consistent && expect != "spot" && expect != "again") await ScreenIsFile(r, m, $"[{label}]");
        return v;
    }

    // ---------- the hand ----------

    static async Task Hold(Hand m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task Pick(Hand m, string sel) { var b = await m.Box(sel); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120); }
    static Task Esc(Hand m) => m.Key("Escape", vk: 27);
    static Task Del(Hand m) => m.Key("Delete", code: "Delete", vk: 46);
    static Task Tab(Hand m, bool back = false) => m.Key("Tab", back ? "shift" : "", "Tab", 9);
    static Task Enter(Hand m) => m.Key("Enter", vk: 13);
    static async Task Undo(Hand m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(300); }
    static async Task Redo(Hand m) { await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(300); }
    const string Insp = "document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{0}\"]')";
    static async Task Style(Hand m, string prop, string value, bool tab = false)
    {
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        await Field(m, prop, value);
        await Task.Delay(150);
        await Esc(m); await Task.Delay(100);
        if (tab) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(150); }
    }
    static async Task Field(Hand m, string prop, string value)
    {
        if (await m.Js($"{string.Format(Insp, prop)}.type") == "color")
        {
            await m.Js($"(() => {{ const i = {string.Format(Insp, prop)}; i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; }})()");
            return;
        }
        await m.Js($"(() => {{ const i = {string.Format(Insp, prop)}; i.focus(); if (i.select) i.select(); return 'ok'; }})()");
        await m.Type(value); await m.Key("Enter", vk: 13);
    }
    static async Task Retype(Hand m, string sel, string words)
    {
        var b = await m.Box(sel);
        await m.DoubleClick(b.x + 8, b.y + b.h / 2); await Task.Delay(150);
        await m.Js($"(() => {{ const s = [...document.querySelectorAll({JsonSerializer.Serialize(sel)})].find(n => !n.closest('#__cz_layer') && !n.classList.contains('__cz_gone')); const r = document.createRange(); r.selectNodeContents(s); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await m.Type(words); await m.Key("Enter", vk: 13); await Task.Delay(150);
    }
    /// a part Ctrl+dragged and let go over the left (before) or right (after) part of another one in a row
    static async Task MoveInRow(Hand m, string sel, string target, bool after)
    {
        // the drop line follows the dragged part's centre (not the pointer): the pointer goes where that centre lands
        // on the target's left or right quarter
        var a = await m.Box(sel); var b = await m.Box(target);
        var tx = b.x + b.w * (after ? 0.8 : 0.2) - (a.w / 2 - 10); var ty = b.y + b.h / 2;
        await Hold(m, (a.x + 10, a.y + a.h / 2), tx, ty); await m.Up(tx, ty, "ctrl"); await Task.Delay(250);
    }
    /// a part Ctrl+dragged and let go over the lower part of another one in a column
    static async Task MoveAfter(Hand m, string sel, string after)
    {
        var a = await m.Box(sel); var b = await m.Box(after);
        await Hold(m, (a.x + 12, a.y + a.h / 2), b.x + 30, b.y + b.h * 0.8);
        await m.Up(b.x + 30, b.y + b.h * 0.8, "ctrl"); await Task.Delay(250);
    }
    /// a sketch made and Ctrl+dragged so its top-left lands at the view point (tx, ty): baked there. Returns the preview's page rect.
    static async Task<string> Bake(Rig r, Hand m, string html, double tx, double ty, int w = 220, int h = 34)
    {
        var sid = "s17k" + (++r.N);
        var sy0 = double.Parse(await m.Js("String(Math.round(scrollY))"));
        m.W.Add(sid, html, 740, sy0 + 600, w, h, false);
        await Task.Delay(350);
        var b = await m.Box($"[data-cz-id={sid}]");
        await Hold(m, (b.x + 8, b.y + 8), tx + 8, ty + 8);
        await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(300);
        var prev = await m.Js(RectJs + "(document.querySelector('[data-cz-pending=add]'))");
        r.Note($"  [bake {sid}] top-left to ({tx:0},{ty:0}); preview {prev}");
        return prev;
    }
    static async Task ClickChip(Rig r, Hand m, string id)
    {
        var raw = await m.Js($"(() => {{ const all = document.querySelectorAll('[id={id}]'); const n = all[all.length - 1]; if (!n) return ''; const rc = n.getBoundingClientRect(); return [rc.left, rc.top, rc.width, rc.height].join(','); }})()");
        if (raw == "") { r.Note($"  [no {id} to click]"); return; }
        var p = raw.Split(',').Select(double.Parse).ToArray();
        r.Note($"  [clicked {id} at {p[0]:0},{p[1]:0} {p[2]:0}x{p[3]:0} (view {await m.Js("innerWidth + 'x' + innerHeight")})]");
        await m.Click(p[0] + 12, p[1] + p[3] / 2);
    }
    static Task<string> Selected(Hand m) => m.Js("(() => { const n = [...document.querySelectorAll('.__cz_sel')][0]; return n ? (n.dataset.t || n.tagName.toLowerCase()) : 'none'; })()");
    static async Task<bool> TabTo(Hand m, string t, int n = 40)
    {
        for (int i = 0; i < n; i++) { if (await Selected(m) == t) return true; await Tab(m); }
        return await Selected(m) == t;
    }
    static async Task UseMode(Hand m, bool use)
    {
        var now = await m.Js("document.body.classList.contains('__cz_use')") == "true";
        if (now != use) { await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(300); }
    }
    static async Task Width(Rig r, Hand m, int w) { m.W.Width = w; await Task.Delay(1200); r.Note($"[window {w} wide: view {await m.Js("innerWidth + 'x' + innerHeight")}]"); }

    /// Ctrl+Z all the way back (until "Nothing to undo."), the screen checked at each step; then Ctrl+Y all the way forward.
    static async Task WalkHistory(Rig r, Hand m, string label, string start, string end)
    {
        var undoList = (System.Collections.IList)typeof(CanvasWindow).GetField("undo", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
        int total = undoList.Count, steps = 0, bad = 0;
        r.Note($"[{label}] walking the history back: {total} step(s)");
        await Clear(m);
        for (int i = 0; i < 90 && undoList.Count > 0; i++)
        {
            await Undo(m); await Task.Delay(500); steps++;
            if (!await ScreenIsFile(r, m, $"[{label}] undo step {steps}", count: false)) bad++;
        }
        await Undo(m); await Task.Delay(400);
        var back = FileText(m);
        var said = await Said(m);
        r.Note($"[{label}] back at the start after {steps} step(s); said: " + SaidText(said).Replace(" ¦ ", "\n        "));
        await m.Shot($"{r.Name}-history-start");
        r.Expect(Norm(back) == Norm(start), $"[{label}] Ctrl+Z all the way brings back the file the session started from ({steps} steps){FirstDiff(Norm(back), Norm(start))}");
        r.Expect(Marks(back) == "none", $"[{label}] the file at the start has no canvas marks: {Marks(back)}");
        r.Expect(bad == 0, $"[{label}] every undo step shows the file it wrote ({bad} of {steps} didn't, see the log)");
        var lay = await Layer(m); r.Note($"[{label}] sketches at the start: '{lay}'");
        await Clear(m);
        int fwd = 0; bad = 0;
        var redoList = (System.Collections.IList)typeof(CanvasWindow).GetField("redo", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
        for (int i = 0; i < 90 && redoList.Count > 0; i++)
        {
            await Redo(m); await Task.Delay(500); fwd++;
            if (!await ScreenIsFile(r, m, $"[{label}] redo step {fwd}", count: false)) bad++;
        }
        var fin = FileText(m);
        r.Note($"[{label}] forward again after {fwd} step(s); said: " + SaidText(await Said(m)).Replace(" ¦ ", "\n        "));
        await m.Shot($"{r.Name}-history-end");
        r.Expect(fwd == steps, $"[{label}] Ctrl+Y walks forward as many steps as Ctrl+Z walked back ({fwd} vs {steps})");
        r.Expect(Norm(fin) == Norm(end), $"[{label}] Ctrl+Y all the way brings back the file the session ended with{FirstDiff(Norm(fin), Norm(end))}");
        r.Expect(bad == 0, $"[{label}] every redo step shows the file it wrote ({bad} of {fwd} didn't)");
        await ScreenIsFile(r, m, $"[{label}] after the walk");
    }
    static string Norm(string s) => s.Replace("\r\n", "\n").TrimStart('﻿');
    static string FirstDiff(string a, string b)
    {
        if (a == b) return "";
        int i = 0; while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        string cut(string s) => s.Substring(Math.Max(0, i - 60), Math.Min(160, s.Length - Math.Max(0, i - 60))).Replace("\n", "⏎");
        return $"\n        now:      …{cut(a)}…\n        expected: …{cut(b)}…";
    }

    // ---------- the page ----------

    const string Page = """
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>Roastery</title><style id="cz-styles">
* { box-sizing:border-box; margin:0; padding:0 }
body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }
header { display:flex; justify-content:space-between; align-items:center; padding:14px 24px; background:#fff }
nav a { margin-left:14px; color:#333; text-decoration:none }
main { max-width:640px; margin:0 auto; padding:24px }
h1 { font-size:30px; margin-bottom:8px }
.lead { color:#555; margin-bottom:16px }
.feats { margin:0 0 16px 20px }
.feats li { padding:4px 0 }
.cards { display:grid; grid-template-columns:repeat(3,1fr); gap:12px; margin-bottom:18px }
.card { background:#fff; border-radius:10px; padding:14px; box-shadow:0 1px 3px rgba(0,0,0,.1) }
.card h3 { font-size:17px; margin-bottom:4px; color:#111 }
.tabs button { padding:6px 10px; border:1px solid #ccc; background:#fff; font:inherit }
.tabs button.on { background:#111; color:#fff }
.panel { display:none; padding:10px; background:#fff; margin-top:6px }
.panel.on { display:block }
footer { margin-top:20px; color:#777; padding:16px 24px }
</style></head><body>
<header data-t="head"><strong data-t="logo">Roastery</strong><nav data-t="nav"><a href="#plans" data-t="n1">Plans</a><a href="#faq" data-t="n2">FAQ</a></nav></header>
<main data-t="main">
<h1 data-t="title">Fresh coffee, delivered</h1>
<p class="lead" data-t="lead">Beans roasted this week, at your door by Friday.</p>
<ul class="feats" data-t="feats">
<li data-t="f1">Free shipping</li>
<li data-t="f2">Cancel anytime</li>
<li data-t="f3">Roaster notes</li>
</ul>
<section class="cards" id="plans" data-t="cards">
<div class="card" data-t="c1"><h3 data-t="c1h">Starter</h3><p data-t="c1p">One bag a month.</p></div>
<div class="card" data-t="c2"><h3 data-t="c2h">Regular</h3><p data-t="c2p">Two bags a month.</p></div>
<div class="card" data-t="c3"><h3 data-t="c3h">Office</h3><p data-t="c3p">Five bags a month.</p></div>
</section>
<div class="tabs" id="faq" data-t="tabs"><button class="on" data-k="a" data-t="tb1">Shipping</button><button data-k="b" data-t="tb2">Returns</button>
<div class="panel on" data-k="a" data-t="pa">We ship on Fridays.</div><div class="panel" data-k="b" data-t="pb">Unopened bags come back free.</div></div>
</main>
<footer data-t="foot"><p data-t="fp">Questions? Write to us.</p><p data-t="fsmall">Made in small batches.</p></footer>
<script>
window.__loadId = Math.random().toString(36).slice(2, 8);
document.querySelectorAll('.tabs button').forEach(b => b.addEventListener('click', () => { document.querySelectorAll('.tabs [data-k]').forEach(x => x.classList.toggle('on', x.dataset.k === b.dataset.k)); }));
</script>
</body></html>
""";

    static string NewPage(string html)
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-r17-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, "roastery.html");
        File.WriteAllText(p, html);
        return p;
    }
    /// the file the session got to in the fact before (or the fresh page, said)
    static string Continue(Rig r, string from)
    {
        var f = Path.Combine(Dir, from);
        if (File.Exists(f)) { r.Note($"[continuing from {from}]"); return NewPage(File.ReadAllText(f)); }
        r.Note($"[{from} not there: starting from the fresh page]");
        return NewPage(Page);
    }
    static void Keep(Rig r, Hand m, string name) { File.WriteAllText(Path.Combine(Dir, name), FileText(m)); r.Note($"[saved the session's file as {name}]"); }

    // =====================================================================================================================
    // A. building the page
    // =====================================================================================================================

    [Fact]
    public void A_build_the_page()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("A-build", async r =>
        {
            var path = NewPage(Page);
            var m = await r.Open(path);
            var start = FileText(m);
            var load0 = await LoadId(m);
            await Measure(r, m, "A start");
            await m.Shot("A-build-00-start");

            // 1. the third card dragged to the front of the row
            await Act(r, m, "A1 move Office before Starter", "done", () => MoveInRow(m, "[data-t=c3]", "[data-t=c1]", after: false), Faithful());
            r.Expect(FileOrder(FileText(m), @"c\d") == "c3,c1,c2", "A1 the file has Office first: " + FileOrder(FileText(m), @"c\d"));

            // 2. the title re-worded
            await Act(r, m, "A2 title words", "done", () => Retype(m, "[data-t=title]", "Fresh coffee, every week"), Faithful());

            // 3. a card heading's colour, widened with Tab to the rule all three share (round 11)
            await Act(r, m, "A3 heading colour + Tab", "done", async () => { await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#b45309", tab: true); }, Faithful());
            var cols = await m.Js("[...document.querySelectorAll('.card h3')].map(n => getComputedStyle(n).color).join(' / ')");
            r.Expect(Regex.Matches(cols, @"rgb\(180, 83, 9\)").Count == 3 && Regex.IsMatch(FileText(m), @"\.card h3\s*\{[^}]*#b45309"), "A3 all three headings brown, written in the .card h3 rule: " + cols);

            // 4. a sketch baked between the lead and the list; the creative agent writes it its own way (round 6)
            var lead = await m.Box("[data-t=lead]");
            await Act(r, m, "A4 bake 'New: single-origin Ethiopia'", "done", async () => { await Bake(r, m, "<p class=\"badge\">New: single-origin Ethiopia</p>", lead.x, lead.y + lead.h + 2); }, Creative());
            r.Expect(await OnScreen(m, "New: single-origin Ethiopia") == 1 && !(await Layer(m)).Contains("single-origin"), $"A4 the addition is on the page once, its sketch not beside it: on screen {await OnScreen(m, "New: single-origin Ethiopia")}, layer '{await Layer(m)}'");

            // 5. one Ctrl+Z takes the bake back whole (round 2), Ctrl+Y brings it again
            var afterBake = FileText(m);
            await Act(r, m, "A5 Ctrl+Z after the bake", "none", async () => { await Esc(m); await Undo(m); }, consistent: false);
            var u1 = FileText(m);
            r.Expect(InFile(u1, "single-origin Ethiopia") == 0, "A5 one Ctrl+Z after a baked sketch takes the addition out of the file");
            await ScreenIsFile(r, m, "A5 after Ctrl+Z");
            r.Note("   sketches after the Ctrl+Z: " + await Layer(m));
            await Act(r, m, "A5b Ctrl+Y", "none", () => Redo(m));
            r.Expect(Norm(FileText(m)) == Norm(afterBake) && !(await Layer(m)).Contains("single-origin"), $"A5 Ctrl+Y brings the addition back (and its sketch doesn't stay beside it): layer '{await Layer(m)}'{FirstDiff(Norm(FileText(m)), Norm(afterBake))}");

            // 6. a copy of a feature (Ctrl+D)
            await Act(r, m, "A6 Ctrl+D 'Cancel anytime'", "done", async () => { await Pick(m, "[data-t=f2]"); await m.Key("d", "ctrl", "KeyD", 68); }, Faithful());
            r.Expect(InFile(FileText(m), "Cancel anytime") == 2, "A6 the file has the feature twice: " + InFile(FileText(m), "Cancel anytime"));

            // 7. a deletion taken back in the pause: nothing is sent (round 4)
            await Act(r, m, "A7 Delete then Ctrl+Z in the pause", "none", async () => { await Pick(m, "[data-t=f3]"); await Del(m); await Task.Delay(400); await Undo(m); });
            r.Expect(await OnScreen(m, "Roaster notes") == 1 && InFile(FileText(m), "Roaster notes") == 1, "A7 the feature is back on screen and still in the file");

            // 8. a deletion for real, by the creative agent (comments it out); the page's script isn't reloaded (round 8)
            await Act(r, m, "A8 delete 'Made in small batches.'", "done", async () => { await Pick(m, "[data-t=fsmall]"); await Del(m); }, Creative());
            r.Expect(InFile(FileText(m), "Made in small batches.") == 0 && await OnScreen(m, "Made in small batches.") == 0, "A8 the line is gone from the file and the screen");
            r.Expect(await LoadId(m) == load0, $"A8 the page wasn't reloaded for a removal its script doesn't use ({load0} → {await LoadId(m)})");

            // 9. the owner's bug (round 0/1): a sketch baked in the empty margin left of the centred page is pinned there
            var title = await m.Box("[data-t=title]");
            string prev9 = "";
            await Act(r, m, "A9 bake 'Roasted in Leeds' in the left margin", "done", async () => { prev9 = await Bake(r, m, "<div class=\"note\">Roasted in Leeds</div>", 20, title.y, 140, 30); }, Faithful());
            var got9 = await m.Js(RectJs + "([...document.querySelectorAll('div')].find(n => n.textContent.trim() === 'Roasted in Leeds' && !n.closest('#__cz_layer')))");
            var a9 = P(prev9); var b9 = P(got9);
            r.Note($"   pinned: preview {prev9}, now {got9}");
            r.Expect(a9.Length == 4 && b9.Length == 4 && Math.Abs(a9[0] - b9[0]) <= 16 && Math.Abs(a9[1] - b9[1]) <= 16, $"A9 the margin note is where it was let go (preview {prev9}, page {got9})");

            await Measure(r, m, "A after 9 actions");

            // 10. Keep my spot: Regular dragged between Office and Starter; the agent puts it first instead
            await Act(r, m, "A10 move Regular before Starter (agent puts it first)", "spot", () => MoveInRow(m, "[data-t=c2]", "[data-t=c1]", after: false), Elsewhere());
            r.Note("   order now " + FileOrder(FileText(m), @"c\d"));
            await Act(r, m, "A10b Keep my spot", "done", () => ClickChip(r, m, "__cz_spotchip"), Faithful());
            r.Expect(FileOrder(FileText(m), @"c\d") == "c3,c2,c1", "A10 after Keep my spot the cards are Office, Regular, Starter: " + FileOrder(FileText(m), @"c\d"));

            // 11. two changes in one pause; the sloppy agent skips the second; Ask again (round 9: "1 of 2 done")
            var v11 = await Act(r, m, "A11 colour + words, agent skips one", "again", async () =>
            {
                await Pick(m, "[data-t=c2p]"); await Style(m, "color", "#15803d");
                await Retype(m, "[data-t=c3p]", "Five bags, office size.");
            }, Sloppy());
            r.Expect(v11.Said.Contains("1 of 2 done"), "A11 the status says 1 of 2 done: " + v11.Said);
            await Act(r, m, "A11b Ask again", "done", () => ClickChip(r, m, "__cz_again"), Faithful());
            r.Expect(InFile(FileText(m), "Five bags, office size.") == 1, "A11 after Ask again the words are in the file");

            // 12. Starter resized from its grip
            await Act(r, m, "A12 resize Starter from the grip", "done", async () =>
            {
                var c = await m.Box("[data-t=c1]");
                await m.Click(c.x + c.w - 8, c.y + 3); await Task.Delay(150);
                await Hold(m, (c.x + c.w - 8, c.y + 3), c.x + c.w + 4, c.y + 3, ""); await m.Up(c.x + c.w + 4, c.y + 3); await Task.Delay(200);
                var gr = await m.Box("#__cz_grip");
                await Hold(m, (gr.x + 5, gr.y + 5), gr.x + 5 - 30, gr.y + 5 + 30, ""); await m.Up(gr.x + 5 - 30, gr.y + 5 + 30); await Task.Delay(200);
                await Enter(m); await Task.Delay(300);
            }, Faithful());

            // 13. a slow agent on the lead; a colour change made meanwhile is queued ("Next:") and goes after (round 15)
            string during = "";
            await Act(r, m, "A13 slow words + a queued colour", "done", async () =>
            {
                await Retype(m, "[data-t=lead]", "Roasted on Monday, at your door by Friday.");
                for (int i = 0; i < 80 && !r.Prompts.Any(p => p.prompt.Contains("Roasted on Monday")); i++) await Task.Delay(100);
                lock (r.Next) r.Next.Enqueue(Faithful());
                await Task.Delay(800);
                await Pick(m, "[data-t=f1]"); await Style(m, "color", "#7c3aed");
                await Task.Delay(1800);
                during = await Status(m);
                await m.Shot("A-build-13-queued");
            }, Slow(), requests: 2);
            r.Note("   status while the slow turn was out: " + during);
            r.Expect(during.Contains("Next:"), "A13 while the agent works, the queued change shows as Next: — " + during);
            r.Expect(InFile(FileText(m), "Roasted on Monday, at your door by Friday.") == 1 && await Css(m, "[data-t=f1]", "color") == "rgb(124, 58, 237)", "A13 both changes landed");

            // 14. a run of 6 Ctrl+Z and 6 Ctrl+Y in the middle of the session
            var before14 = FileText(m);
            var seen = new List<string>();
            await Clear(m);
            for (int i = 0; i < 6; i++) { await Undo(m); await Task.Delay(450); await ScreenIsFile(r, m, $"A14 undo {i + 1}"); seen.Add((await Status(m)).Replace("\n", " ")); }
            r.Note("   statuses on the way back: " + string.Join(" | ", seen));
            for (int i = 0; i < 6; i++) { await Redo(m); await Task.Delay(450); await ScreenIsFile(r, m, $"A14 redo {i + 1}"); }
            r.Expect(Norm(FileText(m)) == Norm(before14), "A14 six Ctrl+Z then six Ctrl+Y gives back the very same file" + FirstDiff(Norm(FileText(m)), Norm(before14)));
            await m.Shot("A-build-14-after-run");

            await Measure(r, m, "A end of work");
            var end = FileText(m);
            r.Expect(Marks(end) == "none", "A the file has no canvas marks at the end: " + Marks(end));
            var st = await Chips(m); r.Note("   end: " + st);
            await WalkHistory(r, m, "A history", start, end);
            await Measure(r, m, "A after the walk");
            Keep(r, m, "session-A.html");
        });
        Done(r);
    }

    // =====================================================================================================================
    // B. refining it: Use mode, window width, a reload, keys only, close and reopen
    // =====================================================================================================================

    [Fact]
    public void B_refine_the_page()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("B-refine", async r =>
        {
            var path = Continue(r, "session-A.html");
            var m = await r.Open(path);
            var start = FileText(m);
            await Measure(r, m, "B start");
            await m.Shot("B-refine-00-start");

            // 1. Use mode: the Returns tab opened; back to shaping
            await UseMode(m, true);
            await Pick(m, "[data-t=tb2]"); await Task.Delay(200);
            await UseMode(m, false);
            r.Expect(await Css(m, "[data-t=pb]", "display") == "block", "B1 the Returns panel is open after Ctrl+E back to shaping");
            var load0 = await LoadId(m);

            // 2. a word change: the open tab stays open through the turn (round 13)
            await Act(r, m, "B2 'Free shipping' words", "done", () => Retype(m, "[data-t=f1]", "Free shipping, always"), Faithful());
            r.Expect(await Css(m, "[data-t=pb]", "display") == "block" && await LoadId(m) == load0, $"B2 the Returns tab is still open, the page not reloaded ({load0} → {await LoadId(m)})");

            // 3. a narrower window; Starter dragged to the end of the row; the agent puts it first; the window wide again
            //    before Keep my spot (round 14: the spot shown in the view, where it is now)
            await Width(r, m, 720);
            var order0 = await Order(m, ".card");
            var cards = order0.Split(',');
            await Act(r, m, $"B3 move {cards[0]} after {cards[2]} at 720 px (agent puts it first)", "spot", () => MoveInRow(m, $"[data-t={cards[0]}]", $"[data-t={cards[2]}]", after: true), Elsewhere());
            await Width(r, m, 1000);
            var spot = await m.Js("(() => { const n = document.getElementById('__cz_spot') || document.querySelector('[id^=__cz_spot]:not(#__cz_spotchip)'); if (!n) return 'none'; const rc = n.getBoundingClientRect(); return Math.round(rc.left) + ',' + Math.round(rc.top) + ' ' + Math.round(rc.width) + 'x' + Math.round(rc.height) + ' in ' + innerWidth + 'x' + innerHeight; })()");
            r.Note("   the spot after widening: " + spot + "; chips " + await Chips(m));
            await m.Shot("B-refine-03-spot-after-widening");
            var chipUp = await m.Js("String(!!document.getElementById('__cz_spotchip'))") == "true";
            r.Expect(chipUp, "B3 Keep my spot is still offered after the window was widened");
            if (chipUp) await Act(r, m, "B3b Keep my spot (window wide again)", "done", () => ClickChip(r, m, "__cz_spotchip"), Faithful());
            var order3 = await Order(m, ".card");
            r.Expect(order3 == string.Join(",", cards[1], cards[2], cards[0]), $"B3 the card ends last, where it was let go: {order0} → {order3}");

            // 4. a reload (the context menu's Reload): the line about the Use-mode state lost, the page the same
            var before4 = FileText(m);
            await Clear(m);
            m.W.Reload(); await Task.Delay(2800);
            await m.Js(WatchJs); await m.Js(TimersJs);
            var said4 = SaidText(await Said(m)); var st4 = await Status(m);
            r.Note($"   after the reload: status '{st4}', said {said4}; Returns open: {await Css(m, "[data-t=pb]", "display")}");
            await m.Shot("B-refine-04-reloaded");
            r.Expect(FileText(m) == before4, "B4 a reload doesn't touch the file");
            await ScreenIsFile(r, m, "B4 after the reload");
            r.Info(await Css(m, "[data-t=pb]", "display") == "block" || Regex.IsMatch(st4 + said4, "reload", RegexOptions.IgnoreCase), "B4 the Returns tab the user opened is closed by the reload: said? " + st4);

            // 5. keys only: words, a style, a keyboard move the agent misplaces, the chip answered by Enter, a copy, a deletion
            await Esc(m); await m.Js("(document.activeElement && document.activeElement.blur && document.activeElement.blur(), 'ok')");
            await Act(r, m, "B5a keys: 'Cancel anytime' words", "done", async () =>
            {
                r.Expect(await TabTo(m, "f2"), "B5a Tab reaches the second feature");
                await Enter(m); await Task.Delay(200); await m.Type("Cancel any time, no fee"); await Enter(m);
            }, Faithful());
            await Act(r, m, "B5b keys: heading size", "done", async () =>
            {
                await Esc(m);
                r.Expect(await TabTo(m, "c2h"), "B5b Tab reaches the Regular heading");
                await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250);
                await Field(m, "font-size", "20px"); await Task.Delay(150); await Esc(m);
            }, Faithful());
            var ord5 = (await Order(m, ".card")).Split(',');
            await Esc(m);
            await Act(r, m, $"B5c keys: Ctrl+Up on {ord5[2]} (agent puts it first)", "spot", async () =>
            {
                r.Expect(await TabTo(m, ord5[2]), "B5c Tab reaches the last card");
                await m.Key("ArrowUp", "ctrl", "ArrowUp", 38);
            }, Elsewhere());
            await Act(r, m, "B5d keys: Esc, Enter answers Keep my spot", "done", async () => { await Esc(m); await Esc(m); await Enter(m); }, Faithful());
            var ord5d = await Order(m, ".card");
            r.Expect(ord5d == string.Join(",", ord5[0], ord5[2], ord5[1]), $"B5 the card ends one place up, as Ctrl+Up asked: {string.Join(",", ord5)} → {ord5d}");
            await Act(r, m, "B5e keys: Ctrl+D on the first feature", "done", async () => { await Esc(m); r.Expect(await TabTo(m, "f1"), "B5e Tab reaches f1"); await m.Key("d", "ctrl", "KeyD", 68); }, Faithful());
            await Act(r, m, "B5f keys: Delete the FAQ link", "done", async () => { await Esc(m); r.Expect(await TabTo(m, "n2"), "B5f Tab reaches the FAQ link"); await Del(m); }, Faithful());
            r.Expect(InFile(FileText(m), "FAQ") == 0, "B5f the FAQ link is gone from the file");

            // 6. long words with emoji around the 60th character (round 5)
            const string longWords = "One bag a month — freshly roasted, ground to your order ☕🚚 and shipped free on Fridays";
            await Act(r, m, "B6 long words with emoji", "done", () => Retype(m, "[data-t=c1p]", longWords), Faithful());
            r.Expect(InFile(FileText(m), longWords) == 1, "B6 the words are in the file whole");

            await Measure(r, m, "B end of work");
            var end = FileText(m);
            await WalkHistory(r, m, "B history", start, end);

            // 7. the window closed while a baked sketch is with the agent, reopened (round 7)
            var gate = new TaskCompletionSource();
            var foot = await m.Box("[data-t=fp]");
            await Clear(m);
            lock (r.Next) { r.Next.Clear(); r.Next.Enqueue(new Plan { Name = "gated", Gate = gate, Delay = 200 }); }
            int k = r.Prompts.Count;
            await Bake(r, m, "<p class=\"gift\">Gift cards available</p>", foot.x, foot.y + foot.h + 4);
            for (int i = 0; i < 60 && r.Prompts.Count == k; i++) await Task.Delay(100);
            r.Expect(r.Prompts.Count == k + 1, "B7 the bake went to the agent");
            await Task.Delay(400);
            await r.Close(m);
            gate.SetResult();
            for (int i = 0; i < 100 && Volatile.Read(ref r.Busy) > 0; i++) await Task.Delay(100);
            await Task.Delay(800);
            var m2 = await r.Open(path);
            await Clear(m2);
            await Task.Delay(1500);
            var lay = await Layer(m2); var scr = await OnScreen(m2, "Gift cards available");
            r.Note($"   reopened: on screen {scr}, sketches '{lay}', said {SaidText(await Said(m2))}, sketch file: {(File.Exists(Path.ChangeExtension(path, ".sketch.json")) ? File.ReadAllText(Path.ChangeExtension(path, ".sketch.json")) : "(none)")}");
            await m2.Shot("B-refine-07-reopened");
            r.Expect(scr == 1 && !lay.Contains("Gift cards"), $"B7 after reopening, the addition is on the page once and its sketch isn't beside it: on screen {scr}, sketches '{lay}'");
            await ScreenIsFile(r, m2, "B7 reopened");
            await Clear(m2); await Undo(m2); await Task.Delay(500);
            var st7 = await Status(m2);
            r.Note("   Ctrl+Z in the reopened window: " + st7 + "; the gift line in the file: " + InFile(FileText(m2), "Gift cards available"));
            r.Info(!st7.Contains("Nothing to undo"), "B7 Ctrl+Z in a reopened window: the session's history is gone with the closed window (" + st7 + ")");
            if (InFile(FileText(m2), "Gift cards available") == 0) { await Redo(m2); await Task.Delay(500); }
            await Measure(r, m2, "B reopened");
            Keep(r, m2, "session-B.html");
        });
        Done(r);
    }

    // =====================================================================================================================
    // C. endurance: 24 quick round trips, measured
    // =====================================================================================================================

    [Fact]
    public void C_endurance()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("C-endure", async r =>
        {
            var path = Continue(r, "session-B.html");
            var m = await r.Open(path);
            var start = FileText(m);
            var m0 = await Measure(r, m, "C start");
            var colours = new[] { "#dc2626", "#2563eb", "#059669", "#d97706", "#7c3aed", "#0891b2", "#be185d" };
            var heads = new[] { "c1h", "c2h", "c3h" };
            var trips = new List<(int i, string kind, long trip, long over)>();
            int notes = 0;
            for (int i = 0; i < 24; i++)
            {
                Verdict v;
                switch (i)
                {
                    case 7: case 17:
                        v = await Act(r, m, $"C{i} two changes, sloppy agent", "again", async () =>
                        {
                            await Pick(m, "[data-t=lead]"); await Style(m, "color", colours[i % colours.Length]);
                            await Retype(m, "[data-t=fp]", $"Questions? Write to us (round {i}).");
                        }, Sloppy());
                        trips.Add((i, "sloppy", v.Trip, v.Overhead));
                        v = await Act(r, m, $"C{i}b Ask again", "done", () => ClickChip(r, m, "__cz_again"), Faithful(300));
                        break;
                    case 11:
                        // the same words edited twice in a row (round 10)
                        await Act(r, m, "C11 words once", "done", () => Retype(m, "[data-t=c2p]", "Two bags a month, roasted fresh."), Faithful(300));
                        v = await Act(r, m, "C11b the same words again", "done", () => Retype(m, "[data-t=c2p]", "Two bags a month, roasted to order."), Faithful(300));
                        break;
                    case 20:
                        // Ask again pressed while another turn is out (round 15)
                        await Act(r, m, "C20 two changes, sloppy agent", "again", async () =>
                        {
                            await Pick(m, "[data-t=title]"); await Style(m, "color", "#1d4ed8");
                            await Retype(m, "[data-t=pa]", "We ship on Fridays and Tuesdays.");
                        }, Sloppy());
                        string line = "";
                        v = await Act(r, m, "C20b a slow turn, Ask again during it", "done", async () =>
                        {
                            await Retype(m, "[data-t=f3]", "Roaster notes in every bag");
                            for (int j = 0; j < 60 && !r.Prompts[^1].prompt.Contains("Roaster notes in every bag"); j++) await Task.Delay(100);
                            lock (r.Next) r.Next.Enqueue(Faithful(300));
                            await Task.Delay(600);
                            await ClickChip(r, m, "__cz_again");
                            await Task.Delay(700);
                            line = await Status(m);
                            await m.Shot("C-endure-20-ask-again-during");
                        }, Slow(), requests: 2);
                        r.Note("   while the slow turn was out, after Ask again: " + line);
                        r.Expect(line.Contains("Next:"), "C20 Ask again during another turn shows it goes next: " + line);
                        r.Expect(InFile(FileText(m), "We ship on Fridays and Tuesdays.") == 1, "C20 the asked-again words landed");
                        break;
                    default:
                        switch (i % 4)
                        {
                            case 0:
                                v = await Act(r, m, $"C{i} heading colour", "done", async () => { await Pick(m, $"[data-t={heads[(i / 4) % 3]}]"); await Style(m, "color", colours[(i / 4) % colours.Length]); }, Faithful(300));
                                break;
                            case 1:
                                v = await Act(r, m, $"C{i} words", "done", () => Retype(m, "[data-t=c3p]", $"Five bags, office size ({i})."), Faithful(300));
                                break;
                            case 2:
                                // the list's last item dragged to just under its first (always a real move)
                                v = await Act(r, m, $"C{i} move the last feature up under the first", "done", () => MoveAfter(m, ".feats > li:last-child", ".feats > li:first-child"), Faithful(300));
                                break;
                            default:
                                if (notes % 2 == 0)
                                {
                                    var tt = await m.Box("[data-t=title]");
                                    v = await Act(r, m, $"C{i} bake a margin note", "done", async () => { await Bake(r, m, $"<div class=\"tip\">Tip {i}</div>", 830, tt.y + 40, 120, 28); }, Faithful(300));
                                }
                                else
                                {
                                    var tip = await m.Js("(() => { const n = [...document.querySelectorAll('div.tip')].find(n => !n.closest('#__cz_layer')); return n ? n.textContent.trim() : ''; })()");
                                    v = tip == ""
                                        ? await Act(r, m, $"C{i} (no tip to remove) words", "done", () => Retype(m, "[data-t=c3p]", $"Five bags ({i})."), Faithful(300))
                                        : await Act(r, m, $"C{i} delete '{tip}'", "done", async () => { var b = await m.Js("(() => { const n = [...document.querySelectorAll('div.tip')].find(n => !n.closest('#__cz_layer')); const rc = n.getBoundingClientRect(); return rc.left + ',' + rc.top + ',' + rc.width + ',' + rc.height; })()"); var p = b.Split(',').Select(double.Parse).ToArray(); await m.Click(p[0] + p[2] / 2, p[1] + p[3] / 2); await Task.Delay(120); await Del(m); }, Faithful(300));
                                }
                                notes++;
                                break;
                        }
                        break;
                }
                trips.Add((i, v.Label, v.Trip, v.Overhead));
                if (i % 6 == 5) await Measure(r, m, $"C after {i + 1} trips");
            }
            var mEnd = await Measure(r, m, "C end of work");
            r.Note("   round trips (request sent → verdict shown / canvas time after the reply):\n      " + string.Join("\n      ", trips.Select(t => $"{t.i,2} {t.trip,6} ms / {t.over,5} ms  {t.kind}")));
            var plain = trips.Where(t => t.over > 0 && !t.kind.Contains("sloppy") && !t.kind.Contains("slow")).ToList();
            if (plain.Count >= 10)
            {
                double first = plain.Take(5).Average(t => t.over), last = plain.TakeLast(5).Average(t => t.over);
                r.Note($"   canvas time after the reply: first five {first:0} ms, last five {last:0} ms");
                r.Expect(last <= first * 1.6 + 250, $"C the canvas isn't slower at the end of the session: {first:0} → {last:0} ms after the agent's reply");
            }
            double G(Dictionary<string, double> d, string k) => d.TryGetValue(k, out var x) ? x : 0;
            r.Expect(G(mEnd, "intervals") <= G(m0, "intervals") + 1, $"C no intervals pile up: {G(m0, "intervals")} → {G(mEnd, "intervals")}");
            r.Expect(G(mEnd, "timeouts") <= G(m0, "timeouts") + 6, $"C no pending timeouts pile up: {G(m0, "timeouts")} → {G(mEnd, "timeouts")}");
            double grow = G(mEnd, "pageEls") - G(m0, "pageEls");
            r.Expect(G(mEnd, "czNodes") <= G(m0, "czNodes") + 4, $"C the canvas's own nodes don't pile up: {G(m0, "czNodes")} → {G(mEnd, "czNodes")}");
            r.Expect(G(mEnd, "listeners") <= G(m0, "listeners") * 1.3 + 40, $"C event listeners don't pile up: {G(m0, "listeners")} → {G(mEnd, "listeners")}");
            r.Expect(G(mEnd, "nodes") <= G(m0, "nodes") + 6 * Math.Max(0, grow) + 300, $"C DOM nodes don't pile up beyond the page's own growth ({grow} elements): {G(m0, "nodes")} → {G(mEnd, "nodes")}");
            r.Expect(G(mEnd, "heapKB") <= G(m0, "heapKB") * 1.6 + 3000, $"C the page's JS heap doesn't keep growing: {G(m0, "heapKB")} → {G(mEnd, "heapKB")} KB");
            r.Expect(G(mEnd, "sketchB") <= G(m0, "sketchB") + 2048, $"C the sketch file doesn't grow with baked sketches gone: {G(m0, "sketchB")} → {G(mEnd, "sketchB")} B");
            r.Expect(await Pending(m) == "none" && !(await Layer(m)).Contains("*"), "C nothing left violet: " + await Pending(m) + " / " + await Layer(m));
            await Task.Delay(21000);
            var lingering = await Chips(m);
            r.Note("   21 s later: " + lingering + "; work line " + await m.Js("(document.getElementById('__cz_status') || {dataset:{}}).dataset.work || 'none'"));
            r.Expect(!lingering.Contains("again: Not") && !lingering.Contains("Keep my spot"), "C no chip stays up when everything was done: " + lingering);
            await m.Shot("C-endure-end");
            var end = FileText(m);
            r.Expect(Marks(end) == "none", "C the file has no canvas marks: " + Marks(end));
            await WalkHistory(r, m, "C history", start, end);
            await Measure(r, m, "C after the walk");
            Keep(r, m, "session-C.html");
        }, seconds: 560);
        Done(r);
    }

    // =====================================================================================================================
    // D. focused repros of what the session showed
    // =====================================================================================================================

    [Fact]
    public void D_repros()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("D-repro", async r =>
        {
            var path = Continue(r, "session-A.html");
            var m = await r.Open(path);
            r.Note("order " + await Order(m, ".card"));
            // 1. the documents and nodes the page holds as the file changes (no test DOMParser in the page meanwhile)
            var m0 = await Measure(r, m, "D start");
            for (int round = 1; round <= 1; round++)
            {
                for (int i = 0; i < 10; i++)
                {
                    var t = FileText(m);
                    File.WriteAllText(m.Path, Regex.Replace(t, @"Questions\? Write to us[^<]*", $"Questions? Write to us ({round}.{i})."));
                    await Task.Delay(700);
                }
                await Task.Delay(800);
                await Measure(r, m, $"D after {round * 10} saves");
            }
            // 2. the test's own DOMParser reads of the file (the screen/file comparison), no turn
            for (int i = 0; i < 20; i++) await FileSig(m);
            await Measure(r, m, "D after 20 test parses");
            // 3. the agent's DOMParser alone (its result thrown away)
            for (int i = 0; i < 10; i++) await m.Js($"(({R3})({JsonSerializer.Serialize(FileText(m))}, '1. nothing\\nThen reply.', 'literal'), 'ok')");
            await Measure(r, m, "D after 10 agent parses");
            // 4. turns: 10 colour changes, faithful agent
            var cols = new[] { "#dc2626", "#2563eb", "#059669", "#d97706", "#7c3aed" };
            for (int i = 0; i < 10; i++)
                await Act(r, m, $"D4 colour {i}", "done", async () => { await Pick(m, "[data-t=lead]"); await Style(m, "color", cols[i % 5]); }, Faithful(300), consistent: false);
            var d10 = await Measure(r, m, "D after 10 turns");
            for (int i = 0; i < 10; i++)
                await Act(r, m, $"D4 words {i}", "done", () => Retype(m, "[data-t=fp]", $"Write to us, {i}."), Faithful(300), consistent: false);
            var d20 = await Measure(r, m, "D after 20 turns");
            r.Expect(d20["docs"] <= d10["docs"] + 3 && d20["nodes"] <= d10["nodes"] + 400,
                $"D the page doesn't keep a parsed copy of the file per word change (after a forced GC): documents {d10["docs"]} → {d20["docs"]}, nodes {d10["nodes"]} → {d20["nodes"]} over 10 word changes (10 colour changes before kept it flat)");
            var objs = await m.Js("(() => { let n = 0; for (const e of document.querySelectorAll('*')) { if (e.__f || e.__fNow) n++; } return String(n); })()");
            r.Note("elements with a file twin kept on them: " + objs);
        });
        Done(r);
    }

    // =====================================================================================================================
    // E. the window closed while a baked sketch is with the agent: the answer lands while it is closed, or after reopening
    // =====================================================================================================================

    [Fact]
    public void E_close_and_reopen()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("E-reopen", async r =>
        {
            foreach (var whileClosed in new[] { true, false })
            {
                var tag = whileClosed ? "E1 answer while closed" : "E2 answer after reopening";
                var path = NewPage(Page);
                var m = await r.Open(path);
                var gate = new TaskCompletionSource();
                var foot = await m.Box("[data-t=fp]");
                lock (r.Next) { r.Next.Clear(); r.Next.Enqueue(new Plan { Name = "gated", WriteGate = gate, Delay = 200 }); }
                int k = r.Prompts.Count;
                await Bake(r, m, "<p class=\"gift\">Gift cards available</p>", foot.x + 200, foot.y + foot.h + 4);
                for (int i = 0; i < 60 && r.Prompts.Count == k; i++) await Task.Delay(100);
                await Task.Delay(1200);
                await r.Close(m);
                if (whileClosed) { gate.SetResult(); for (int i = 0; i < 100 && Volatile.Read(ref r.Busy) > 0; i++) await Task.Delay(100); await Task.Delay(500); }
                var m2 = await r.Open(path);
                await Clear(m2);
                if (!whileClosed) { await Task.Delay(1500); r.Note($"[{tag}] before the answer: {await Chips(m2)}; layer '{await Layer(m2)}'"); await m2.Shot($"E-{(whileClosed ? 1 : 2)}-0-reopened-before-answer"); gate.SetResult(); for (int i = 0; i < 100 && Volatile.Read(ref r.Busy) > 0; i++) await Task.Delay(100); }
                await Task.Delay(2500);
                var lay = await Layer(m2); var scr = await OnScreen(m2, "Gift cards available");
                var st = await Chips(m2);
                r.Note($"[{tag}] after the answer: on screen {scr}, sketches '{lay}', {st}; said {SaidText(await Said(m2))}");
                await m2.Shot($"E-{(whileClosed ? 1 : 2)}-1-after-answer");
                r.Expect(scr == 1 && !lay.Contains("Gift"), $"[{tag}] the addition is on the page once, no sketch of it beside it: on screen {scr}, sketches '{lay}'");
                r.Expect(!st.Contains("still with the agent"), $"[{tag}] once the agent has answered, the canvas no longer says the change is still with the agent: {st}");
                await ScreenIsFile(r, m2, $"[{tag}] reopened");
                // Ctrl+Z in the reopened window
                await Clear(m2);
                await Undo(m2); await Task.Delay(900);
                lay = await Layer(m2); scr = await OnScreen(m2, "Gift cards available");
                var st2 = await Chips(m2);
                var visible = await m2.Js("String([...(document.getElementById('__cz_layer') || { children: [] }).children].filter(n => n.getClientRects().length && getComputedStyle(n).visibility !== 'hidden' && n.textContent.includes('Gift')).length)");
                r.Note($"[{tag}] Ctrl+Z: on screen {scr}, sketches '{lay}' ({visible} visible), in the file {InFile(FileText(m2), "Gift cards available")}; {st2}; said {SaidText(await Said(m2))}");
                await m2.Shot($"E-{(whileClosed ? 1 : 2)}-2-ctrl-z");
                r.Expect(scr + int.Parse(visible) <= 1, $"[{tag}] after Ctrl+Z in the reopened window the gift line isn't shown twice (page {scr} + sketch {visible})");
                r.Expect(!st2.Contains("still with the agent"), $"[{tag}] Ctrl+Z long after the answer isn't refused as 'still with the agent': {st2}");
                await r.Close(m2);
            }
        });
        Done(r);
    }

    // =====================================================================================================================
    // F. a note baked in the empty left margin of the centred page, at three heights (the owner's case, round 0/1)
    // =====================================================================================================================

    [Fact]
    public void F_margin_notes()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("F-margin", async r =>
        {
            var path = NewPage(Page);
            var m = await r.Open(path);
            var head = await m.Box("[data-t=head]"); var title = await m.Box("[data-t=title]"); var cards = await m.Box("[data-t=cards]");
            var spots = new (string what, double y)[] { ("just under the header, level with the top of the page column", head.y + head.h + 14), ("beside the title", title.y + 4), ("beside the cards", cards.y + 10) };
            int n = 0;
            foreach (var (what, y) in spots)
            {
                n++;
                int k = r.Prompts.Count;
                string prev = "";
                await Act(r, m, $"F{n} note {what}", "done", async () => { prev = await Bake(r, m, $"<div class=\"note\">Note {n}</div>", 24, y, 120, 26); }, Faithful());
                var got = await m.Js(RectJs + $"([...document.querySelectorAll('div')].find(x => x.textContent.trim() === 'Note {n}' && !x.closest('#__cz_layer')))");
                var req = r.Prompts.Count > k ? Lines(r.Prompts[k].prompt).FirstOrDefault() ?? "" : "(none)";
                var g = P(got);
                var tt = await m.Box("[data-t=title]");
                r.Note($"   {what}: let go with its top-left at (24,{y:0}); preview {prev}; now {got}; the title moved to y={tt.y:0}; request: {(req.Length > 260 ? req[..260] : req)}");
                r.Expect(g.Length == 4 && Math.Abs(g[0] - 24) <= 16 && Math.Abs(g[1] - y) <= 16 && g[2] < 400,
                    $"F{n} a note let go in the empty margin {what} stays there, its own size, the page not pushed: let go at (24,{y:0}), now {got}");
                await Undo(m); await Task.Delay(800);
            }
        });
        Done(r);
    }
}
