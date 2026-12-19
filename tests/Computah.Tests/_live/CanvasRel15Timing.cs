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

/// Reliability round 15: timing and concurrency between the user, the agent and other writers.
///  A. an agent that writes in many small saves (one edit per save, a half-written file between) while the user keeps
///     changing things; the queued changes go next; undo/redo of both turns.
///  B. a very slow agent (25 s) and the user changing the same part again meanwhile (style and words); a silent agent
///     answering late after the user changed that part again.
///  C. a reply that arrives after the window was closed and reopened; the reopened window's own change meanwhile.
///  D. two windows on the same file, both sending.
///  E. the user's own editor writing the file during a request (rename-over, BOM, CRLF) and in the pause before one goes.
///  F. queued changes and Ctrl+Z: queued vs in flight, the "Next:" line at each step; Ask again while a turn is out.
///  G. rapid fire: 20 style values in 2 s, a burst of drags, a save landing while words are typed, Tab while a save lands.
///  H. a question back while changes queue; Ask again pressed twice; Keep my spot pressed during another turn.
/// The stand-in agent is round 3's literal agent (AgentJs), run per item so it can save once per edit, reading the file
/// again before each save (as a real agent's Edit tool does). COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel15Timing
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- one window ----------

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
            var raw = await W.Eval($"(() => {{ const all = [...document.querySelectorAll({JsonSerializer.Serialize(selector)})]; const n = all.find(x => !x.classList.contains('__cz_gone') && !x.classList.contains('__cz_ghost') && x.getClientRects().length) || all[0]; if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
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

    // ---------- the agent: how it answers one request ----------

    sealed class Plan
    {
        public string Mode = "literal";   // literal | first | nothing
        public int Delay = 300;           // before its first save
        public bool PerItem = true;       // one save per numbered line
        public int Gap = 700;             // between saves
        public bool Half;                 // a half-written file before each save after the first
        public string? Reply;             // default "Done."
        public bool Never;                // never answers by itself (Rig.Late)
        public TaskCompletionSource? Gate;
        public Func<string, string>? Extra;   // its own edit on top, the last save
    }

    sealed class Rig
    {
        public string Name = "";
        public Func<int, Plan>? PlanFor;  // per request number (1-based)
        public Plan Default = new();
        public bool Serial = true;        // one conversation: a request waits for the one before
        public readonly SemaphoreSlim One = new(1, 1);
        public int Busy, Opened;
        public bool Finished;
        public readonly List<Hand> Hands = new();
        public readonly List<(int win, string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new(), Hits = new();
        public readonly List<(int n, Action<string> reply)> Late = new();
        public readonly List<(int n, int save, long ms)> Saves = new();
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public void Note(string s) { lock (Log) { Log.Add($"{Clock.ElapsedMilliseconds,7} {s}"); try { File.AppendAllText(System.IO.Path.Combine(Dir, Name + ".live.txt"), $"{Clock.ElapsedMilliseconds,7} {s}\n"); } catch { } } }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
        public Hand? Live() => Hands.LastOrDefault(h => !h.W.IsClosed);

        public async Task<Hand> Open(string path, int w = 1000, int h = 760)
        {
            int no = ++Opened;
            var win = new CanvasWindow(new CanvasRef { Id = "r15-" + no, Title = "Rel15", Path = path })
            { Left = -4000 - no * 50, Top = -4000, Width = w, Height = h, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            var hand = new Hand { W = win, Path = path, No = no };
            Wire(this, hand);
            win.Show();
            for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
            await Task.Delay(500);
            await hand.Js(WatchJs);
            Hands.Add(hand);
            Note($"[window {no} opened]");
            return hand;
        }
        public async Task Close(Hand h) { Note($"[window {h.No} closed]"); h.W.Close(); await Task.Delay(400); }
    }

    /// the numbered lines of a request
    static List<string> Lines(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();

    static void Wire(Rig r, Hand h)
    {
        h.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (r.Prompts) { r.Prompts.Add((h.No, text, ctx)); n = r.Prompts.Count; }
            r.Note($"  [request #{n} from window {h.No}] \"{text}\"\n" + string.Join("\n", Lines(ctx).Select(l => "        · " + (l.Length > 200 ? l[..200] + "…" : l))));
            Go();
            async void Go()
            {
                Interlocked.Increment(ref r.Busy);
                bool held = false;
                try
                {
                    if (r.Serial) { await r.One.WaitAsync(); held = true; }
                    var p = r.PlanFor?.Invoke(n) ?? r.Default;
                    await Task.Delay(p.Delay);
                    if (p.Gate != null) await p.Gate.Task;
                    var path = win.Ref.Path;
                    var items = Lines(ctx);
                    if (p.Mode == "first") items = items.Take(1).ToList();
                    if (p.Mode == "nothing") items.Clear();
                    var batches = p.PerItem ? items.Select(i => new List<string> { i }).ToList() : items.Count > 0 ? new List<List<string>> { items } : new();
                    int save = 0;
                    foreach (var b in batches)
                    {
                        Hand? brain = null;
                        for (int i = 0; i < 200 && (brain = r.Live()) == null; i++) await Task.Delay(100);
                        if (brain == null) { r.Note($"  [agent #{n}] no window to think in"); break; }
                        var src = File.ReadAllText(path);
                        var sub = string.Join("\n", b.Select((l, i) => $"{i + 1}. {l}")) + "\nThen reply in one short sentence.";
                        var raw = await brain.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(sub)}, 'literal')");
                        using var jd = JsonDocument.Parse(raw);
                        foreach (var x in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (r.Hits) r.Hits.Add($"#{n} {x.GetString()}");
                        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) r.Note($"  [agent #{n}] {l.GetString()}");
                        var now = jd.RootElement.GetProperty("src").GetString()!;
                        if (save == batches.Count - 1 && p.Extra != null) now = p.Extra(now);
                        if (now == src) continue;
                        if (p.Half && save > 0)
                        {
                            File.WriteAllText(path, now[..(now.Length * 55 / 100)]);
                            r.Note($"  [agent #{n}] half-written save");
                            await Task.Delay(260);
                        }
                        File.WriteAllText(path, now);
                        save++; lock (r.Saves) r.Saves.Add((n, save, r.Clock.ElapsedMilliseconds));
                        r.Note($"  [agent #{n}] save {save}/{batches.Count}");
                        if (save < batches.Count) await Task.Delay(p.Gap);
                    }
                    await Task.Delay(250);
                    var say = p.Reply ?? "Done.";
                    if (p.Never) { r.Note($"  [agent #{n}] keeps its answer"); lock (r.Late) r.Late.Add((n, reply)); return; }
                    r.Note($"  [agent #{n} replies] {say}{(win.IsClosed ? " (its window is closed)" : "")}");
                    reply(say);
                }
                catch (Exception ex) { r.Note("AGENT ERROR " + ex); try { reply("Couldn't do it."); } catch { } }
                finally { if (held) r.One.Release(); Interlocked.Decrement(ref r.Busy); }
            }
        };
    }

    static Rig Run(string name, Func<Rig, Task> act, int seconds = 280)
    {
        var r = new Rig { Name = name };
        try { File.Delete(Path.Combine(Dir, name + ".live.txt")); } catch { }
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { r.Fails.Add("UI ERROR: " + e.Exception.GetType().Name + ": " + e.Exception.Message); r.Note("UI ERROR " + e.Exception); e.Handled = true; };
            async void Go()
            {
                try { await act(r); }
                catch (Exception ex) { r.Fails.Add("TEST ERROR " + ex.Message); r.Note("TEST ERROR " + ex); }
                lock (r.Late) { foreach (var (_, late) in r.Late) try { late("Done."); } catch { } r.Late.Clear(); }
                for (int i = 0; i < 40 && Volatile.Read(ref r.Busy) > 0; i++) await Task.Delay(150);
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
        if (!r.Finished) r.Fails.Add($"TEST TIMEOUT: the scenario didn't finish in {seconds} s");
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", r.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", r.Fails) +
            "\n\n----- what the literal agent found -----\n" + string.Join("\n", r.Hits) + "\n\n----- requests -----\n" +
            string.Join("\n\n", r.Prompts.Select((p, i) => $"[#{i + 1} from window {p.win}] summary=\"{p.summary}\"\n{p.prompt}")));
        return r;
    }

    static void Done(Rig r) => Assert.True(r.Fails.Count == 0, r.Name + ":\n" + string.Join("\n", r.Fails));

    static string NewPage(string html)
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-r15-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, "beans.html");
        File.WriteAllText(p, html);
        return p;
    }

    // ---------- what the screen and the file say ----------

    // every element under <body> as tag[attributes]"own words" (canvas UI, its marks and classes left out): the screen
    // and the file side by side, so a part out of step (a lost or doubled change, a stale value) shows
    const string SigJs = "(root => { const out = []; const walk = (n, d) => { for (const c of n.children) {" +
        " if (/^__cz_/.test(c.id || '') || c.dataset.czLi != null || root === document && (c.classList.contains('__cz_gone') || c.classList.contains('__cz_ghost'))) { if (c.dataset && c.dataset.czLi != null) walk(c, d); continue; }" +
        " const at = [...c.attributes].filter(a => !(a.name.startsWith('data-cz-') && (a.name !== 'data-cz-id' || c.hasAttribute('data-cz-live'))) && a.name !== 'contenteditable' && a.name !== 'spellcheck')" +
        "   .map(a => a.name === 'class' ? 'class=' + a.value.split(/\\s+/).filter(x => x && !x.startsWith('__cz_')).join('.') : a.name === 'style' ? 'style=' + a.value.replace(/\\s+/g, '').replace(/;$/, '') : a.name + '=' + a.value)" +
        "   .filter(x => x !== 'class=' && x !== 'style=').sort().join(',');" +
        " const own = [...c.childNodes].filter(t => t.nodeType === 3).map(t => t.nodeValue).join('').replace(/\\s+/g, ' ').trim();" +
        " if (c.tagName === 'SCRIPT') continue;" +
        " out.push('  '.repeat(d) + c.tagName.toLowerCase() + '[' + at + ']' + (own ? ' \"' + own + '\"' : '')); walk(c, d + 1); } };" +
        " walk(root.body, 0); return out.join('\\n'); })";
    static Task<string> ScreenSig(Hand m) => m.Js(SigJs + "(document)");
    static Task<string> FileSig(Hand m) { string t; try { t = File.ReadAllText(m.Path); } catch { return Task.FromResult("(no file)"); } return m.Js(SigJs + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(t) + ", 'text/html'))"); }
    static string Diff(string a, string b)
    {
        var x = a.Split('\n'); var y = b.Split('\n');
        var sb = new StringBuilder();
        for (int i = 0, k = 0; i < Math.Max(x.Length, y.Length) && k < 6; i++)
            if (i >= x.Length || i >= y.Length || x[i] != y[i]) { sb.Append($"\n        screen: {(i < x.Length ? x[i].Trim() : "-")}\n        file:   {(i < y.Length ? y[i].Trim() : "-")}"); k++; }
        return sb.ToString();
    }
    static async Task ScreenIsFile(Rig r, Hand m, string what)
    {
        var s = await ScreenSig(m); var f = await FileSig(m); var pd = await Pending(m);
        r.Expect(s == f && pd == "none", $"{what}: the screen is the file, nothing left violet (pending {pd}){Diff(s, f)}");
    }

    static Task<string> Chips(Hand m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent + (n.dataset.work ? ' ⏎ (under it) ' + n.dataset.work : '') : '-'); }).join(' || ')");
    /// the status as the user reads it: the note, and the work line shown under it
    static Task<string> Status(Hand m) => m.Js("(() => { const n = document.getElementById('__cz_status'); return n && n.isConnected ? n.textContent + (n.dataset.work ? ' ⏎ ' + n.dataset.work : '') : ''; })()");
    static Task<string> Pending(Hand m) => m.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> Css(Hand m, string sel, string prop) => m.Js($"getComputedStyle(document.querySelector({JsonSerializer.Serialize(sel)})).getPropertyValue({JsonSerializer.Serialize(prop)})");
    static Task<string> Words(Hand m, string sel) => m.Js($"(n => n ? n.textContent.trim() : '(gone)')(document.querySelector({JsonSerializer.Serialize(sel + ":not(.__cz_gone):not(.__cz_ghost)")}))");
    /// the opening tag of a part in the file, and whether it sets this colour (as #hex or as the rgb() a DOM writes)
    static string Tag(string file, string t) => Regex.Match(file, $"<[a-z0-9]+[^>]*data-t=\"{t}\"[^>]*>").Value;
    static bool Sets(string tag, string hex) { var h = hex.TrimStart('#'); var rgb = $"rgb({Convert.ToInt32(h[..2], 16)}, {Convert.ToInt32(h[2..4], 16)}, {Convert.ToInt32(h[4..], 16)})"; return tag.Contains(hex, StringComparison.OrdinalIgnoreCase) || tag.Contains(rgb); }
    static string FileText(Hand m) { try { return File.ReadAllText(m.Path); } catch { return ""; } }

    // every status line and chip, with when it showed and went (ms since the watch started)
    const string WatchJs = "(() => { if (window.__r15) return 'had'; const W = window.__r15 = { said: [], t0: performance.now() }; const T = () => Math.round(performance.now() - W.t0);" +
        "let cur = {}; const say = (k, s) => { if (cur[k] === s) return; if (cur[k] != null) W.said.push({ k, s: cur[k], end: T() }); cur[k] = s; if (s != null) W.said.push({ k, s, at: T() }); };" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; say(id.slice(5), t); } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Hand m) { await m.Js(WatchJs); await m.Js("(window.__r15.said = [], 'ok')"); }
    static async Task<List<(string k, string s, int at, int end)>> Said(Hand m)
    {
        var raw = await m.Js("JSON.stringify(window.__r15 ? window.__r15.said : [])");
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
    static async Task<string> SaidText(Hand m) => string.Join("\n      ", (await Said(m)).Select(x => $"{x.k}: {x.s.Replace("\n", " ⏎ ")}  [{x.at}..{(x.end < 0 ? "up" : x.end.ToString())}]"));
    static async Task<List<string>> StatusSaid(Hand m) => (await Said(m)).Where(x => x.k == "status").Select(x => x.s).ToList();

    static async Task Snap(Rig r, Hand m, string label)
    {
        r.Note($"[{label}] (window {m.No}) pending {await Pending(m)}\n   {(await Chips(m)).Replace("\n", " ⏎ ")}");
        await m.Shot($"{r.Name}-{label}");
    }

    static async Task Idle(Rig r, Hand? m, int extra = 1200)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 200; i++)
        {
            if (Volatile.Read(ref r.Busy) == 0 && (m == null || m.W.IsClosed || await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0")) break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    // ---------- the hand ----------

    static async Task Hold(Hand m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task Pick(Hand m, string sel) { var b = await m.Box(sel); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120); }
    static async Task PickBox(Hand m, string sel) { var b = await m.Box(sel); await m.Click(b.x + b.w - 6, b.y + 4); await Task.Delay(120); }
    static Task Esc(Hand m) => m.Key("Escape", vk: 27);
    static Task Del(Hand m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task Undo(Hand m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(250); }
    static async Task Redo(Hand m) { await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(250); }
    const string Insp = "document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{0}\"]')";
    static async Task Style(Hand m, string prop, string value, bool tab = false)
    {
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        await Field(m, prop, value);
        await Task.Delay(150);
        await Esc(m); await Task.Delay(100);
        if (tab) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(150); }
    }
    /// one value into the open panel: typed and Enter in a text field; a colour picker moved to it (input) and let go (change)
    static async Task Field(Hand m, string prop, string value, bool letGo = true)
    {
        if (await m.Js($"{string.Format(Insp, prop)}.type") == "color")
        {
            await m.Js($"(() => {{ const i = {string.Format(Insp, prop)}; i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); {(letGo ? "i.dispatchEvent(new Event('change'));" : "")} return 'ok'; }})()");
            return;
        }
        await m.Js($"(() => {{ const i = {string.Format(Insp, prop)}; i.focus(); if (i.select) i.select(); return 'ok'; }})()");
        await m.Type(value); await m.Key("Enter", vk: 13);
    }
    static async Task Retype(Hand m, string sel, string words)
    {
        var b = await m.Box(sel);
        await m.DoubleClick(b.x + 8, b.y + b.h / 2); await Task.Delay(150);
        await m.Js($"(() => {{ const s = document.querySelector({JsonSerializer.Serialize(sel)}); const r = document.createRange(); r.selectNodeContents(s); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await m.Type(words); await m.Key("Enter", vk: 13); await Task.Delay(150);
    }
    /// a part pressed and dragged (Ctrl) so it's let go over the lower half of `after`
    static async Task MoveAfter(Hand m, string sel, string after)
    {
        var a = await m.Box(sel); var b = await m.Box(after);
        await Hold(m, (a.x + 12, a.y + a.h / 2), b.x + 30, b.y + b.h * 0.8);
        await m.Up(b.x + 30, b.y + b.h * 0.8, "ctrl"); await Task.Delay(250);
    }

    // ---------- the user's own editor ----------

    static void EditorAtomic(string path, string text) { var tmp = path + ".~tmp"; File.WriteAllText(tmp, text); File.Move(tmp, path, true); }   // write a temp file, rename it over
    static void EditorBom(string path, string text) => File.WriteAllText(path, text, new UTF8Encoding(true));
    static void EditorCrlf(string path, string text) => File.WriteAllText(path, text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
    static string Strip(string t) => t.TrimStart('﻿');

    // ---------- the page ----------

    const string Page = """
<!doctype html>
<html><head><meta charset="utf-8"><title>Beans</title><style id="cz-styles">
* { box-sizing:border-box; margin:0; padding:0 }
body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }
main { max-width:600px; margin:0 auto; padding:24px }
h1 { font-size:28px; margin-bottom:8px }
.lead { color:#555; margin-bottom:16px }
.feats { margin:0 0 16px 20px }
.feats li { padding:4px 0 }
.cards { display:flex; flex-direction:column; gap:12px }
.card { background:#fff; border-radius:10px; padding:14px; box-shadow:0 1px 3px rgba(0,0,0,.1) }
.card h3 { font-size:17px; margin-bottom:4px }
.btn { color:#2563eb }
footer { margin-top:20px; color:#777 }
</style></head><body>
<main data-t="main">
<h1 data-t="title">Fresh coffee, delivered</h1>
<p class="lead" data-t="lead">Beans roasted this week, at your door by Friday.</p>
<ul class="feats" data-t="feats">
<li data-t="f1">Free shipping</li>
<li data-t="f2">Cancel anytime</li>
<li data-t="f3">Roaster notes</li>
</ul>
<section class="cards" data-t="cards">
<div class="card" data-t="c1"><h3 data-t="c1h">Starter</h3><p data-t="c1p">One bag a month.</p><a class="btn" href="#" data-t="c1b">Learn more</a></div>
<div class="card" data-t="c2"><h3 data-t="c2h">Regular</h3><p data-t="c2p">Two bags a month.</p><a class="btn" href="#" data-t="c2b">Learn more</a></div>
<div class="card" data-t="c3"><h3 data-t="c3h">Office</h3><p data-t="c3p">Five bags a month.</p><a class="btn" href="#" data-t="c3b">Learn more</a></div>
</section>
<footer data-t="foot">Questions? Write to us.</footer>
</main>
</body></html>
""";

    static string Order(string sig, string prefix) => string.Join(",", Regex.Matches(sig, $@"data-t=({prefix}\d)\b").Select(x => x.Groups[1].Value));

    // =====================================================================================================================
    // A. an agent saving one edit at a time (with half-written files between) while the user keeps working
    // =====================================================================================================================

    [Fact]
    public void A_many_saves_while_the_user_works()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("A-saves", async r =>
        {
            var m = await r.Open(NewPage(Page));
            var orig = FileText(m);
            r.Default = new Plan { Delay = 600, PerItem = true, Gap = 1300, Half = true };
            await Clear(m);
            // request 1: three changes in the pause
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#7c3aed");
            await Retype(m, "[data-t=c2p]", "Two bags, every month.");
            await Pick(m, "[data-t=f3]"); await Del(m);
            // wait for it to go
            for (int i = 0; i < 40 && r.Prompts.Count == 0; i++) await Task.Delay(100);
            r.Expect(r.Prompts.Count == 1 && Lines(r.Prompts[0].prompt).Count == 3, $"the three changes go as one request ({r.Prompts.Count})");
            // while the agent saves (≈ 0.6 s, 1.9 s, 3.2 s from now, half files between), the user goes on
            var seen = new List<string>();
            async Task Look(string label)
            {
                var sig = await ScreenSig(m);
                var whole = sig.Contains("data-t=foot") && sig.Contains("data-t=title") && sig.Contains("data-t=c3h");
                seen.Add($"{label}: whole page {whole}; c1h {await Css(m, "[data-t=c1h]", "color")}; c2p \"{await Words(m, "[data-t=c2p]")}\"; f3 {await Words(m, "[data-t=f3]")}");
                r.Expect(whole, $"{label}: the page is never shown half-written (title, cards and footer all there)");
            }
            await Look("t0");
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a");
            await Look("t1");
            await Retype(m, "[data-t=lead]", "Roasted this week, with you by Friday.");
            await Look("t2");
            await MoveAfter(m, "[data-t=f1]", "[data-t=f2]");
            await Look("t3");
            await Snap(r, m, "1-user-working-while-agent-saves");
            var st = await Status(m);
            r.Note("   status while busy: " + st.Replace("\n", " ⏎ "));
            r.Expect(st.Contains("asking") && st.Contains("Next:"), "while the agent works the line says it's asking and what goes next: " + st);
            r.Expect(Regex.IsMatch(st, "Next:.*(3 changes|color|Roasted|Free shipping)"), "the Next: line names what's queued (3 changes): " + st);
            await Task.Delay(800); await Look("t4");
            await Task.Delay(800); await Look("t5");
            await Snap(r, m, "2-mid");
            r.Note("   what the user saw:\n      " + string.Join("\n      ", seen));
            await Idle(r, m, 2500);
            await Snap(r, m, "3-both-turns-done");
            r.Note("   said: " + await SaidText(m));
            r.Expect(r.Prompts.Count == 2, $"the changes made meanwhile went as one more request ({r.Prompts.Count})");
            if (r.Prompts.Count >= 2) r.Expect(Lines(r.Prompts[1].prompt).Count == 3, "the second request has the three changes made meanwhile: " + Lines(r.Prompts[1].prompt).Count);
            r.Expect(!r.Hits.Any(h => h.Contains("CONFLICT") || h.Contains("finds nothing") || Regex.IsMatch(h, @" x(0|[2-9])")), "every part named was found once in the file as it was then: " + string.Join(" / ", r.Hits));
            await ScreenIsFile(r, m, "after both turns");
            var f = FileText(m);
            r.Expect(f.Contains("Two bags, every month.") && f.Contains("Roasted this week, with you by Friday.") && !f.Contains("Roaster notes"), "both turns' words are in the file");
            var said = await StatusSaid(m);
            r.Expect(!said.Any(s => s.Contains("Not as asked") || s.Contains("not as asked") || s.Contains("didn't change")) && !(await Said(m)).Any(x => x.k is "again" or "spotchip"),
                "a faithful agent saving step by step: no Not as asked / Keep my spot: " + string.Join(" / ", said));
            r.Expect(said.LastOrDefault() == "Done.", "the turns end with Done. (the same note twice reads as one): " + string.Join(" / ", said));
            var afterTurn2 = f;
            // Ctrl+Z: the second turn is one step back, then the first
            await Undo(m); await Task.Delay(900);
            var u1 = FileText(m);
            r.Expect(u1.Contains("Two bags, every month.") && !u1.Contains("Roasted this week, with you by Friday."), "one Ctrl+Z takes back the whole second turn (its three saves), the first stays");
            await ScreenIsFile(r, m, "after one Ctrl+Z");
            await Undo(m); await Task.Delay(900);
            {
                var u2 = FileText(m);
                r.Note($"   after two Ctrl+Z: {u2.Length} chars vs {orig.Length}, CRs {u2.Count(ch => ch == '\r')} vs {orig.Count(ch => ch == '\r')}");
                var ul = u2.Split('\n'); var ol = orig.Split('\n');
                for (int q = 0; q < Math.Max(ul.Length, ol.Length); q++) { var x = q < ul.Length ? ul[q] : "(none)"; var y = q < ol.Length ? ol[q] : "(none)"; if (x != y) r.Note($"   diff line {q + 1}: now [{x.Trim()}] was [{y.Trim()}]"); }
            }
            r.Expect(FileText(m) == orig, "a second Ctrl+Z is the file before the first request");
            await ScreenIsFile(r, m, "after two Ctrl+Z");
            await Redo(m); await Task.Delay(600); await Redo(m); await Task.Delay(900);
            r.Expect(FileText(m) == afterTurn2, "two Ctrl+Y bring both turns back exactly");
            await ScreenIsFile(r, m, "after two Ctrl+Y");
            await Snap(r, m, "4-undo-redo");
        });
        Done(r);
    }

    // =====================================================================================================================
    // A2. the last save is followed by a second writer (a formatter) truncating and rewriting the file as the reply lands
    // =====================================================================================================================

    [Fact]
    public void A2_reply_lands_during_a_two_step_rewrite()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("A2-rewrite", async r =>
        {
            var m = await r.Open(NewPage(Page));
            for (int round = 1; round <= 2; round++)
            {
                await Clear(m);
                var final = "";
                r.Default = new Plan
                {
                    Delay = 400, PerItem = false,
                    Extra = s =>
                    {
                        // a formatter run on save: the file is emptied, the reply comes, the whole file is written 600 ms later
                        final = s.Replace("<main data-t=\"main\">", "<main data-t=\"main\" >");
                        var path = m.Path;
                        _ = Task.Run(async () => { await Task.Delay(150); File.WriteAllText(path, final[..final.IndexOf("<section")]); await Task.Delay(1200); File.WriteAllText(path, final); });
                        return s;
                    }
                };
                var col = round == 1 ? "#dc2626" : "#0891b2";
                await Pick(m, "[data-t=c2h]"); await Style(m, "color", col);
                for (int i = 0; i < 60 && r.Saves.Count < round; i++) await Task.Delay(100);
                var whole = new List<string>();
                for (int i = 0; i < 24; i++)
                {
                    var sig = await ScreenSig(m);
                    whole.Add(sig.Contains("data-t=c2h") && sig.Contains("data-t=foot") ? "whole" : "HALF");
                    if (i == 8) await Snap(r, m, $"{round}-mid");
                    await Task.Delay(100);
                }
                r.Note("   the page every 100 ms from the agent's save: " + string.Join(" ", whole));
                r.Expect(!whole.Contains("HALF"), $"round {round}: the half-written file another writer left as the reply came is never shown (cards and footer gone)");
                await Idle(r, m, 2500);
                await Snap(r, m, $"{round}-after");
                var said = await Said(m);
                r.Note("   said: " + await SaidText(m));
                r.Expect(!said.Any(x => x.k == "again") && !said.Any(x => x.k == "status" && x.s.Contains("not as asked", StringComparison.OrdinalIgnoreCase)),
                    $"round {round}: the reply came while another writer had the file half-written; the change is in the file in the end: no false Not as asked: " + string.Join(" / ", said.Select(x => x.k + ": " + x.s)));
                await ScreenIsFile(r, m, $"round {round}: once the writer is done");
                var h = await ScreenSig(m);
                r.Expect(h.Contains("data-t=foot"), $"round {round}: the page ends whole");
                if (round == 1)
                {
                    // one Ctrl+Z: the file as it was before the request (never the half-written moment)
                    var whole1 = FileText(m);
                    await Undo(m); await Task.Delay(900);
                    var u = FileText(m);
                    r.Note($"   Ctrl+Z after it: {u.Length} chars, has the cards {u.Contains("data-t=\"c2h\"")}, has </html> {u.Contains("</html>")}");
                    await Snap(r, m, "1-undo");
                    r.Expect(u.Contains("</html>") && u.Contains("data-t=\"c2h\"") && !Sets(Tag(u, "c2h"), "#dc2626"), "one Ctrl+Z after that turn is the page before it, not the half-written file the other writer left for a moment");
                    for (int i = 0; i < 3 && FileText(m) != whole1; i++) { await Redo(m); await Task.Delay(700); }
                    if (FileText(m) != whole1) File.WriteAllText(m.Path, whole1);
                    await Task.Delay(800);
                }
            }
        });
        Done(r);
    }

    // =====================================================================================================================
    // B. a very slow agent; the user changes the same part again meanwhile; a silent agent answering late
    // =====================================================================================================================

    [Fact]
    public void B_slow_agent_same_part_again()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("B-slow", async r =>
        {
            var m = await r.Open(NewPage(Page));
            // 1. style: red goes to a 25 s agent; at 3 s the user makes it blue
            await Clear(m);
            r.PlanFor = n => n == 1 ? new Plan { Delay = 25000 } : new Plan { Delay = 400 };
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#dc2626");
            await Task.Delay(3000);
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#2563eb");
            await Task.Delay(600);
            var st = await Status(m); r.Note("   queued: " + st.Replace("\n", " ⏎ "));
            await Snap(r, m, "1a-red-out-blue-queued");
            r.Expect(st.Contains("Next:"), "the blue goes next: " + st);
            r.Expect(await Css(m, "[data-t=c1h]", "color") == "rgb(37, 99, 235)", "the screen shows the newest choice (blue) while red is out");
            // the moment red lands: the screen stays blue (the blue is still to come)
            for (int i = 0; i < 300 && r.Saves.Count == 0; i++) await Task.Delay(100);
            var colours = new List<string>();
            for (int i = 0; i < 14; i++) { colours.Add(await Css(m, "[data-t=c1h]", "color")); await Task.Delay(150); }
            r.Note("   c1h colour as red's turn ends: " + string.Join(" ", colours.Distinct()));
            r.Expect(!colours.Contains("rgb(220, 38, 38)") && !colours.Contains("rgb(17, 17, 17)"), "as the slow red turn lands the part doesn't flash red or the old colour: it stays the user's newest (blue): " + string.Join(" ", colours));
            await Idle(r, m, 2000);
            await Snap(r, m, "1b-both-done");
            r.Note("   said: " + await SaidText(m));
            r.Expect(r.Prompts.Count == 2, "red then blue went as two requests: " + r.Prompts.Count);
            r.Expect(await Css(m, "[data-t=c1h]", "color") == "rgb(37, 99, 235)" && Sets(Tag(FileText(m), "c1h"), "#2563eb"), "the end is blue, as the user last chose");
            var said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again"), "neither turn is called Not as asked: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
            await ScreenIsFile(r, m, "1 end");

            // 2. words: "A" goes to a 20 s agent; at 3 s the user retypes the same paragraph "B"
            await Clear(m); int k = r.Prompts.Count;
            r.PlanFor = n => n == k + 1 ? new Plan { Delay = 20000 } : new Plan { Delay = 400 };
            await Retype(m, "[data-t=c2p]", "Two bags, every other week.");
            await Task.Delay(3000);
            await Retype(m, "[data-t=c2p]", "Two bags, whenever you like.");
            await Task.Delay(600);
            st = await Status(m); r.Note("   queued words: " + st.Replace("\n", " ⏎ "));
            await Snap(r, m, "2a-words-out-words-queued");
            r.Expect(await Words(m, "[data-t=c2p]") == "Two bags, whenever you like.", "the screen shows the newest words while the first are out");
            await Idle(r, m, 2000);
            await Snap(r, m, "2b-words-done");
            r.Note("   said: " + await SaidText(m));
            var got = r.Prompts.Skip(k).ToList();
            r.Expect(got.Count == 2, "two requests: " + got.Count);
            if (got.Count == 2)
            {
                var l2 = Lines(got[1].prompt).FirstOrDefault() ?? "";
                r.Note("   second request: " + l2);
                r.Expect(l2.Contains("from \"Two bags, every other week.\""), "the second request starts from the words the file has by then (the first turn's): " + l2);
            }
            r.Expect(FileText(m).Contains("Two bags, whenever you like.") && await Words(m, "[data-t=c2p]") == "Two bags, whenever you like.", "the end is the newest words, on screen and in the file");
            said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again"), "no false Not as asked: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
            await ScreenIsFile(r, m, "2 end");

            // 3. a silent agent: green on the footer, no answer for 35 s; the user then changes the footer's words and
            //    colour again; the agent answers late (having made green)
            await Clear(m); k = r.Prompts.Count;
            r.PlanFor = n => n == k + 1 ? new Plan { Delay = 300, Never = true } : new Plan { Delay = 400 };
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a");
            await Task.Delay(35000);
            await Snap(r, m, "3a-silent-35s");
            var c35 = await Chips(m); r.Note("   35 s: " + c35);
            r.Expect(c35.Contains("asking") || c35.Contains("agent"), "35 s without an answer: the canvas still says the agent has it: " + c35);
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#9333ea");
            await Retype(m, "[data-t=foot]", "Questions? Call us.");
            await Task.Delay(800);
            st = await Status(m); r.Note("   queued behind the silent one: " + st.Replace("\n", " ⏎ "));
            r.Expect(st.Contains("Next:"), "the new changes wait behind the silent one: " + st);
            await Snap(r, m, "3b-queued-behind-silent");
            (int n, Action<string> reply) late; lock (r.Late) { late = r.Late.FirstOrDefault(); r.Late.Clear(); }
            if (late.reply != null) late.reply("Done.");
            await Idle(r, m, 2500);
            await Snap(r, m, "3c-late-answer");
            r.Note("   said: " + await SaidText(m));
            r.Expect(await Css(m, "[data-t=foot]", "color") == "rgb(147, 51, 234)" && Sets(Tag(FileText(m), "foot"), "#9333ea"), $"the end is the user's newest colour (violet): screen {await Css(m, "[data-t=foot]", "color")}, file: {Regex.Match(FileText(m), "<footer[^>]*>").Value}");
            r.Expect(FileText(m).Contains("Questions? Call us."), "the new words are in");
            said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again"), "no false Not as asked: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
            await ScreenIsFile(r, m, "3 end");
        }, 400);
        Done(r);
    }

    // =====================================================================================================================
    // C. the window closed and reopened while a request is out; the reopened window's own change; the late reply
    // =====================================================================================================================

    [Fact]
    public void C_reply_after_close_and_reopen()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("C-reopen", async r =>
        {
            var path = NewPage(Page);
            var m = await r.Open(path);
            var gate = new TaskCompletionSource();
            r.PlanFor = n => n == 1 ? new Plan { Delay = 300, Gate = gate, Gap = 900 } : new Plan { Delay = 300 };
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#dc2626");
            await Retype(m, "[data-t=c2p]", "Two bags, every month.");
            for (int i = 0; i < 40 && r.Prompts.Count == 0; i++) await Task.Delay(100);
            await Task.Delay(600);
            await r.Close(m);
            var m2 = await r.Open(path);
            await Clear(m2);
            await Snap(r, m2, "1-reopened-while-out");
            var c = await Chips(m2); r.Note("   reopened: " + c);
            r.Expect(c.Contains("agent") || c.Contains("asking") || c.Contains("another"), "the reopened canvas says a change of this page is still with the agent: " + c);
            // the user changes the same heading again in the reopened window
            await Pick(m2, "[data-t=c1h]"); await Style(m2, "color", "#2563eb");
            await Task.Delay(2500);
            var c2 = await Chips(m2); r.Note("   after a change in the reopened window: " + c2);
            await Snap(r, m2, "2-new-change-in-reopened");
            gate.SetResult();
            await Idle(r, m2, 3000);
            await Snap(r, m2, "3-after-both");
            r.Note("   said: " + await SaidText(m2));
            r.Expect(r.Prompts.Count == 2, "two requests: " + r.Prompts.Count);
            var f = FileText(m2);
            r.Expect(f.Contains("Two bags, every month."), "the first request's words are in");
            r.Expect(await Css(m2, "[data-t=c1h]", "color") == "rgb(37, 99, 235)" && Sets(Tag(f, "c1h"), "#2563eb") && !f.Contains("#dc2626") && !f.Contains("220, 38, 38"),
                $"the heading ends as the user last chose it (blue), the earlier red doesn't win: screen {await Css(m2, "[data-t=c1h]", "color")}");
            await ScreenIsFile(r, m2, "end");
            var said = await Said(m2);
            r.Expect(!said.Any(x => x.k == "again"), "no false Not as asked: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
        });
        Done(r);
    }

    // =====================================================================================================================
    // D. two windows on one file, both sending
    // =====================================================================================================================

    [Fact]
    public void D_two_windows_one_file()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("D-two", async r =>
        {
            var path = NewPage(Page);
            var a = await r.Open(path); var b = await r.Open(path);
            r.Default = new Plan { Delay = 2500, Gap = 900 };
            await Clear(a); await Clear(b);
            await Pick(a, "[data-t=c1h]"); await Style(a, "color", "#dc2626");
            await Retype(a, "[data-t=lead]", "Roasted this week.");
            await Task.Delay(1800);   // A's request is out
            await Retype(b, "[data-t=c2p]", "Two bags, every month.");
            await Pick(b, "[data-t=f3]"); await Del(b);
            await Task.Delay(1800);
            await Snap(r, a, "1a-A-out"); await Snap(r, b, "1b-B-out");
            r.Note("   A: " + await Chips(a) + "\n   B: " + await Chips(b));
            await Idle(r, a, 1500); await Idle(r, b, 2500);
            await Snap(r, a, "2a-A-end"); await Snap(r, b, "2b-B-end");
            r.Note("   A said: " + await SaidText(a) + "\n   B said: " + await SaidText(b));
            r.Expect(r.Prompts.Count == 2, "each window sent its request: " + r.Prompts.Count);
            var f = FileText(a);
            r.Expect(Sets(Tag(f, "c1h"), "#dc2626") && f.Contains("Roasted this week.") && f.Contains("Two bags, every month.") && !f.Contains("Roaster notes"), "all four changes are in the file");
            await ScreenIsFile(r, a, "window A");
            await ScreenIsFile(r, b, "window B");
            foreach (var (h, nm) in new[] { (a, "A"), (b, "B") })
            {
                var said = await Said(h);
                r.Expect(!said.Any(x => x.k == "again") && !said.Any(x => x.k == "status" && (x.s.Contains("not as asked", StringComparison.OrdinalIgnoreCase) || x.s.Contains("didn't change"))),
                    $"window {nm}: its own turn is judged on its own changes: " + string.Join(" / ", said.Select(x => x.k + ": " + x.s.Replace("\n", " ⏎ "))));
            }
            // B's Ctrl+Z: what goes back?
            var before = FileText(b);
            await Undo(b); await Task.Delay(1200);
            var after = FileText(b);
            r.Note($"   B's Ctrl+Z: red {Sets(Tag(after, "c1h"), "#dc2626")}, lead {after.Contains("Roasted this week.")}, c2p {after.Contains("Two bags, every month.")}, f3 back {after.Contains("Roaster notes")}");
            r.Expect(!after.Contains("Two bags, every month.") && after.Contains("Roaster notes"), "Ctrl+Z in window B takes back B's turn");
            r.Expect(Sets(Tag(after, "c1h"), "#dc2626") && after.Contains("Roasted this week."), "Ctrl+Z in window B keeps window A's changes (made by A's turn)");
            await Task.Delay(800);
            await ScreenIsFile(r, a, "window A after B's undo");
            await ScreenIsFile(r, b, "window B after its undo");
            await Snap(r, a, "3a-A-after-B-undo"); await Snap(r, b, "3b-B-after-undo");
        });
        Done(r);
    }

    // =====================================================================================================================
    // E. the user's own editor saving the file during a request and in the pause before one
    // =====================================================================================================================

    [Fact]
    public void E_editor_saves_during_a_request()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("E-editor", async r =>
        {
            var m = await r.Open(NewPage(Page));
            // 1. in flight: the editor saves three times (rename-over, BOM, CRLF), each a change of the footer/title
            var gate = new TaskCompletionSource();
            r.PlanFor = n => n == 1 ? new Plan { Delay = 300, Gate = gate } : new Plan { Delay = 400 };
            await Clear(m);
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#dc2626");
            for (int i = 0; i < 40 && r.Prompts.Count == 0; i++) await Task.Delay(100);
            await Task.Delay(500);
            EditorAtomic(m.Path, Strip(FileText(m)).Replace("Write to us.", "Write to us any time."));
            await Task.Delay(900);
            EditorBom(m.Path, Strip(FileText(m)).Replace("Fresh coffee, delivered", "Fresh coffee, delivered weekly"));
            await Task.Delay(900);
            EditorCrlf(m.Path, Strip(FileText(m)));
            await Task.Delay(900);
            await Snap(r, m, "1a-editor-saved-during-request");
            var mid = await ScreenSig(m);
            r.Note($"   during the request the screen shows the editor's words: footer {mid.Contains("any time")}, title {mid.Contains("delivered weekly")}");
            gate.SetResult();
            await Idle(r, m, 2500);
            await Snap(r, m, "1b-after-turn");
            r.Note("   said: " + await SaidText(m));
            var f = FileText(m);
            r.Expect(Sets(Tag(f, "c1h"), "#dc2626") && f.Contains("any time") && f.Contains("delivered weekly"), "the agent's change and the editor's saves are all in the file");
            await ScreenIsFile(r, m, "after the turn");
            var said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again") && !said.Any(x => x.k == "status" && x.s.Contains("not as asked", StringComparison.OrdinalIgnoreCase)), "no false verdict: " + string.Join(" / ", said.Select(x => x.k + ": " + x.s)));
            // Ctrl+Z after that turn: what does it take back?
            await Undo(m); await Task.Delay(1000);
            var u = Strip(FileText(m));
            r.Note($"   Ctrl+Z after the turn: red {Sets(Tag(u, "c1h"), "#dc2626")}, editor footer {u.Contains("any time")}, editor title {u.Contains("delivered weekly")}");
            r.Expect(!Sets(Tag(u, "c1h"), "#dc2626"), "Ctrl+Z takes the agent's change back");
            // owner question 2 (default taken): a whole-file step that says what else it takes back (the canvas can't tell an
            // editor's save from the agent's own extra work); kept, or said, and Ctrl+Y brings it back
            var undoSaid = string.Join(" / ", (await Said(m)).Select(x => x.s));
            r.Expect(u.Contains("any time") && u.Contains("delivered weekly") || Regex.IsMatch(undoSaid, "what else changed in the file during that turn.*Ctrl\\+Y"),
                "Ctrl+Z after the agent's turn keeps what the user saved in their own editor during it, or says it took that back too: " + undoSaid);
            await ScreenIsFile(r, m, "after Ctrl+Z");
            await Redo(m); await Task.Delay(1000);
            await ScreenIsFile(r, m, "after Ctrl+Y");

            // 2. in the pause: a style change on the third card's heading, and within the 1.4 s the editor adds lines above it
            await Clear(m); int k = r.Prompts.Count;
            r.PlanFor = null; r.Default = new Plan { Delay = 400 };
            await Pick(m, "[data-t=c3h]"); await Style(m, "color", "#0891b2");
            await Task.Delay(300);
            EditorAtomic(m.Path, Strip(FileText(m)).Replace("<section class=\"cards\" data-t=\"cards\">", "<p data-t=\"note\">New:\nfive\nlines\nadded\nhere</p>\n<section class=\"cards\" data-t=\"cards\">"));
            await Idle(r, m, 2000);
            await Snap(r, m, "2-editor-in-pause");
            var got = r.Prompts.Skip(k).ToList();
            r.Note("   request: " + (got.Count > 0 ? string.Join(" | ", Lines(got[0].prompt)) : "-"));
            r.Expect(got.Count == 1, "one request: " + got.Count);
            var hits = r.Hits.Where(h => h.StartsWith($"#{k + 1} ")).ToList();
            r.Expect(hits.All(h => h.Contains(" x1")) && !hits.Any(h => h.Contains("CONFLICT") || h.Contains("finds nothing")), "the request names the heading as the file now has it (its line after the editor's lines): " + string.Join(" / ", hits));
            r.Expect(FileText(m).Contains("five\nlines") || FileText(m).Contains("five\r\nlines"), "the editor's lines are kept");
            await ScreenIsFile(r, m, "after the request made around an editor save");
            said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again"), "no false verdict: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
        });
        Done(r);
    }

    // =====================================================================================================================
    // F. queued changes and Ctrl+Z; Ask again pressed while another turn is out
    // =====================================================================================================================

    [Fact]
    public void F_queue_and_undo()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("F-queue", async r =>
        {
            var m = await r.Open(NewPage(Page));
            var orig = FileText(m);
            var gate = new TaskCompletionSource();
            r.PlanFor = n => n == 1 ? new Plan { Delay = 300, Gate = gate } : new Plan { Delay = 400 };
            await Clear(m);
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#dc2626");
            for (int i = 0; i < 40 && r.Prompts.Count == 0; i++) await Task.Delay(100);
            await Task.Delay(400);
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a");
            await Retype(m, "[data-t=f1]", "Free shipping, always");
            await Pick(m, "[data-t=c3]"); await PickBox(m, "[data-t=c3]"); await Del(m);
            await Task.Delay(500);
            var lines = new List<string> { "queued 3: " + (await Status(m)).Replace("\n", " ⏎ ") };
            await Snap(r, m, "1-three-queued");
            r.Expect(Regex.IsMatch(lines[0], "Next:.*Questions.*Free shipping.*Office"), "Next: names the three changes: " + lines[0]);
            await Undo(m); await Task.Delay(500);
            lines.Add("after Ctrl+Z 1: " + (await Status(m)).Replace("\n", " ⏎ ") + " · c3 " + await Words(m, "[data-t=c3h]"));
            r.Expect(await Words(m, "[data-t=c3h]") == "Office", "the first Ctrl+Z takes back the last queued change (the removal): the card is back");
            r.Expect(Regex.IsMatch(lines[^1].Split(" · c3 ")[0], "Next:.*Questions.*Free shipping") && !Regex.IsMatch(lines[^1].Split(" · c3 ")[0], "Next:.*Office"), "Next: now names the two left: " + lines[^1]);
            await Undo(m); await Task.Delay(500);
            lines.Add("after Ctrl+Z 2: " + (await Status(m)).Replace("\n", " ⏎ ") + " · f1 " + await Words(m, "[data-t=f1]"));
            r.Expect(await Words(m, "[data-t=f1]") == "Free shipping", "the second takes back the words");
            r.Expect(Regex.IsMatch(lines[^1].Split(" · f1 ")[0], "Next:.*Questions") && !Regex.IsMatch(lines[^1].Split(" · f1 ")[0], "Next:.*Free shipping"), "Next: now names the one left (the footer colour): " + lines[^1]);
            await Undo(m); await Task.Delay(500);
            lines.Add("after Ctrl+Z 3: " + (await Status(m)).Replace("\n", " ⏎ ") + " · foot " + await Css(m, "[data-t=foot]", "color"));
            r.Expect(await Css(m, "[data-t=foot]", "color") == "rgb(119, 119, 119)", "the third takes back the footer colour");
            r.Expect(!lines[^1].Contains("Next:") && lines[^1].Contains("asking"), "nothing next; the first request is still out: " + lines[^1]);
            await Undo(m); await Task.Delay(500);
            lines.Add("after Ctrl+Z 4 (in flight): " + (await Status(m)).Replace("\n", " ⏎ ") + " · c1h " + await Css(m, "[data-t=c1h]", "color"));
            await Snap(r, m, "2-undo-in-flight");
            r.Expect(await Css(m, "[data-t=c1h]", "color") == "rgb(220, 38, 38)", "Ctrl+Z on the change that's out doesn't take its preview away (it's with the agent)");
            await Task.Delay(3500);
            lines.Add("3.5 s later: " + (await Status(m)).Replace("\n", " ⏎ "));
            r.Note("   the line at each step:\n      " + string.Join("\n      ", lines));
            r.Expect(lines[^1].Contains("asking"), "after the 'still working' note, the line says it's asking again: " + lines[^1]);
            gate.SetResult();
            await Idle(r, m, 2000);
            await Snap(r, m, "3-after");
            r.Expect(r.Prompts.Count == 1, "nothing taken back was sent: " + r.Prompts.Count);
            var f = FileText(m);
            r.Expect(Sets(Tag(f, "c1h"), "#dc2626") && !Sets(Tag(f, "foot"), "#16a34a") && !f.Contains("always") && f.Contains("Office"), "the file has the red heading only");
            await ScreenIsFile(r, m, "after the turn");

            // 2. a turn with a miss (the agent does only the first of two), then a new change goes (slow), then Ask again
            //    is pressed while that one is out: it waits and says so
            await Clear(m); int k = r.Prompts.Count;
            var g2 = new TaskCompletionSource();
            r.PlanFor = n => n == k + 1 ? new Plan { Delay = 300, Mode = "first" } : n == k + 2 ? new Plan { Delay = 300, Gate = g2 } : new Plan { Delay = 400 };
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#b91c1c");
            await Pick(m, "[data-t=c2p]"); await Style(m, "font-size", "19px");
            await Idle(r, m, 1500);
            var chip = await Chips(m); r.Note("   after the half turn: " + chip);
            r.Expect(chip.Contains("Ask again"), "the miss is offered again: " + chip);
            await Retype(m, "[data-t=c1p]", "One bag, every month.");
            for (int i = 0; i < 40 && r.Prompts.Count < k + 2; i++) await Task.Delay(100);
            await Task.Delay(400);
            if (await m.Js("String(!!document.getElementById('__cz_again'))") == "true")
            {
                var ch = await m.Box("#__cz_again"); await m.Click(ch.x + 12, ch.y + ch.h / 2); await Task.Delay(500);
                var stq = await Status(m); r.Note("   Ask again pressed while a turn is out: " + stq.Replace("\n", " ⏎ "));
                await Snap(r, m, "4-ask-again-while-out");
                r.Expect(stq.Contains("Next:"), "Ask again pressed while another turn is out: the line says it goes next: " + stq);
            }
            else r.Expect(false, "an Ask again chip to press (it went before the next turn was out)");
            g2.SetResult();
            await Idle(r, m, 2000);
            await Snap(r, m, "5-after-ask-again");
            r.Note("   said: " + await SaidText(m));
            r.Expect(r.Prompts.Count == k + 3, "the Ask again went after the turn that was out: " + (r.Prompts.Count - k));
            r.Expect(await Css(m, "[data-t=c2p]", "font-size") == "19px", "the asked-again size landed");
            await ScreenIsFile(r, m, "end");
        });
        Done(r);
    }

    // =====================================================================================================================
    // G. rapid fire
    // =====================================================================================================================

    [Fact]
    public void G_rapid_fire()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("G-rapid", async r =>
        {
            var m = await r.Open(NewPage(Page));
            r.Default = new Plan { Delay = 600, PerItem = false };
            // 1. 20 values in 2 s: font-size of a paragraph and the colour of a heading, typed one after another
            await Clear(m);
            await Pick(m, "[data-t=c1p]");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            for (int i = 0; i < 10; i++)
            {
                await m.Js($"(() => {{ const i = {string.Format(Insp, "font-size")}; i.focus(); i.select(); return 'ok'; }})()");
                await m.Type((14 + i) + "px"); await m.Key("Enter", vk: 13); await Task.Delay(40);
            }
            await Esc(m);
            await Pick(m, "[data-t=c2h]");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var cols = new[] { "#111111", "#222222", "#333333", "#444444", "#555555", "#666666", "#777777", "#888888", "#999999", "#0891b2" };
            for (int i = 0; i < cols.Length; i++) { await Field(m, "color", cols[i], letGo: i == cols.Length - 1); await Task.Delay(60); }   // a picker dragged through ten colours, let go on the last
            await Esc(m);
            await Idle(r, m, 1500);
            await Snap(r, m, "1-twenty-values");
            r.Note("   said: " + await SaidText(m));
            r.Expect(r.Prompts.Count == 1 && Lines(r.Prompts[0].prompt).Count == 2, $"20 values on two parts: one request of two lines ({r.Prompts.Count}; {(r.Prompts.Count > 0 ? Lines(r.Prompts[0].prompt).Count : 0)})");
            r.Expect(await Css(m, "[data-t=c1p]", "font-size") == "23px" && await Css(m, "[data-t=c2h]", "color") == "rgb(8, 145, 178)", "the last values won");
            var said = await Said(m);
            r.Expect(!said.Any(x => x.k == "again"), "no false verdict: " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
            await ScreenIsFile(r, m, "after 20 values");

            // 2. a burst of drags: the three list items reordered four times in quick succession
            await Clear(m); int k = r.Prompts.Count;
            await MoveAfter(m, "[data-t=f1]", "[data-t=f3]");
            await MoveAfter(m, "[data-t=f2]", "[data-t=f1]");
            await MoveAfter(m, "[data-t=f3]", "[data-t=f2]");
            var shown = Order(await ScreenSig(m), "f");
            await Snap(r, m, "2a-drags");
            r.Note("   order after the drags: " + shown);
            await Idle(r, m, 1800);
            await Snap(r, m, "2b-drags-done");
            var got = r.Prompts.Skip(k).ToList();
            r.Note($"   {got.Count} request(s): " + string.Join(" || ", got.Select(g => string.Join(" | ", Lines(g.prompt)))));
            var fileOrder = Order(await FileSig(m), "f");
            r.Expect(fileOrder == shown, $"the file ends in the order the user saw when they let go ({fileOrder} vs {shown})");
            r.Expect(!(await Said(m)).Any(x => x.k is "again" or "spotchip"), "no Keep my spot/Not as asked for a faithful agent: " + await SaidText(m));
            await ScreenIsFile(r, m, "after the drag burst");

            // 3. words being typed while a save lands (the user's editor changes the same card's heading and another part)
            await Clear(m); k = r.Prompts.Count;
            var b = await m.Box("[data-t=c3p]");
            await m.DoubleClick(b.x + 8, b.y + b.h / 2); await Task.Delay(150);
            await m.Js("(() => { const s = document.querySelector('[data-t=c3p]'); const r = document.createRange(); r.selectNodeContents(s); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; })()");
            await m.Type("Five bags");
            EditorAtomic(m.Path, Strip(FileText(m)).Replace(">Office<", ">Office pack<").Replace("Write to us.", "Write to us today."));
            await Task.Delay(700);
            await m.Type(", every week."); await Task.Delay(200);
            var typing = await Words(m, "[data-t=c3p]");
            r.Note("   while typing, after the save: c3p \"" + typing + "\", c3h \"" + await Words(m, "[data-t=c3h]") + "\", foot \"" + await Words(m, "[data-t=foot]") + "\"");
            r.Expect(typing == "Five bags, every week.", "the words being typed are kept when a save lands");
            await m.Key("Enter", vk: 13);
            await Idle(r, m, 1800);
            await Snap(r, m, "3-typed-while-saved");
            var f = FileText(m);
            r.Expect(f.Contains("Five bags, every week.") && f.Contains("Office pack") && f.Contains("Write to us today."), "the typed words and the editor's both end in the file");
            await ScreenIsFile(r, m, "after typing through a save");

            // 4. Tab widening while a save lands: a card's background, Tab, an editor save in the pause
            await Clear(m); k = r.Prompts.Count;
            await PickBox(m, "[data-t=c1]"); await Style(m, "background-color", "#fef3c7");
            EditorAtomic(m.Path, Strip(FileText(m)).Replace("Learn more</a></div>\n<div class=\"card\" data-t=\"c2\">", "Learn more</a></div>\n<div class=\"card\" data-t=\"c2\" title=\"two\">"));
            await Task.Delay(250);
            await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(300);
            var tabLine = await Status(m); r.Note("   pause after Tab: " + tabLine);
            await Snap(r, m, "4a-tab");
            await Idle(r, m, 1800);
            await Snap(r, m, "4b-tab-done");
            got = r.Prompts.Skip(k).ToList();
            r.Note("   request: " + (got.Count > 0 ? string.Join(" | ", Lines(got[0].prompt)) : "-"));
            r.Expect(got.Count == 1 && Lines(got[0].prompt).Any(l => l.Contains("in the rule `.card`")), "Tab across a save: the request is for the rule");
            var bgs = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            r.Expect(Regex.Matches(bgs, "254, 243, 199").Count == 3, "all three cards got it: " + bgs);
            r.Expect(FileText(m).Contains("title=\"two\""), "the editor's change is kept");
            await ScreenIsFile(r, m, "after Tab across a save");
        });
        Done(r);
    }

    // =====================================================================================================================
    // G2. a drop onto a part whose own move is still waiting (the burst of drags, one drag at a time, slowly looked at)
    // =====================================================================================================================

    [Fact]
    public void G2_drop_on_a_part_waiting_to_move()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("G2-drops", async r =>
        {
            var m = await r.Open(NewPage(Page));
            r.Default = new Plan { Delay = 600, PerItem = false };   // all the lines read against the file as it was (selectors from before the edits)
            for (int round = 1; round <= 2; round++)
            {
                await Clear(m); int k = r.Prompts.Count;
                var start = Order(await ScreenSig(m), "f");
                // 1. the first item after the last (it waits in the pause)
                await MoveAfter(m, "[data-t=f1]", "[data-t=f3]");
                var o1 = Order(await ScreenSig(m), "f");
                await Snap(r, m, $"{round}-1-first-drag");
                // 2. the (now) first item let go over the lower half of the item that's waiting to move
                var f1 = await m.Box("[data-t=f1]");
                r.Note($"   round {round}: after drag 1 the list shows {o1}; 'Free shipping' (waiting) is at y {f1.y:0}..{f1.y + f1.h:0}");
                await MoveAfter(m, "[data-t=f2]", "[data-t=f1]");
                var o2 = Order(await ScreenSig(m), "f");
                var inList = await m.Js("String(!!document.querySelector('[data-t=feats] > [data-t=f2], [data-t=feats] > li > [data-t=f2]'))");
                var top = await m.Js("(() => { const n = document.querySelector('[data-t=f2]:not(.__cz_gone):not(.__cz_ghost)'); return n ? n.parentElement.tagName + '>' + n.tagName + ' at y ' + Math.round(n.getBoundingClientRect().top) : 'none'; })()");
                await Snap(r, m, $"{round}-2-second-drag");
                r.Note($"   after drag 2 the list shows {o2}; 'Cancel anytime' is {top}");
                r.Expect(top.StartsWith("UL>"), $"round {round}: 'Cancel anytime' dropped on the lower half of 'Free shipping' (which waits to move) stays in the list, after it — not at the top of the page above the heading: {top}");
                await Idle(r, m, 1800);
                await Snap(r, m, $"{round}-3-after");
                var got = r.Prompts.Skip(k).ToList();
                r.Note("   request: " + (got.Count > 0 ? string.Join(" || ", Lines(got[0].prompt)) : "-"));
                r.Note("   literal agent: " + string.Join(" / ", r.Hits.Where(h => h.StartsWith($"#{k + 1} "))));
                r.Expect(got.Count > 0 && !got[0].prompt.Contains("nth-of-type(0)"), $"round {round}: the request names the waiting part by a selector that exists (no nth-of-type(0))");
                var end = Order(await FileSig(m), "f");
                r.Expect(end == o2, $"round {round}: the list ends in the order the user left it ({end}, wanted {o2})");
                var said = await Said(m);
                r.Expect(!said.Any(x => x.k is "spotchip" or "again"), $"round {round}: a faithful agent: no Keep my spot / Not as asked: " + string.Join(" / ", said.Where(x => x.k != "status").Select(x => x.s)));
                await ScreenIsFile(r, m, $"round {round} after the agent");
                // put the page back for round 2
                if (round == 1) { await m.Js("(document.querySelectorAll('#__cz_spot,#__cz_spotchip,#__cz_again').forEach(n => n.remove()), 'ok')"); File.WriteAllText(m.Path, Page); await Task.Delay(1500); }
            }
        });
        Done(r);
    }

    // =====================================================================================================================
    // H. a question back while changes queue; Ask again pressed twice; Keep my spot pressed during another turn
    // =====================================================================================================================

    [Fact]
    public void H_question_ask_again_keep_spot()
    {
        if (!CanvasMouse.Live) return;
        var r = Run("H-chips", async r =>
        {
            var m = await r.Open(NewPage(Page));
            // 1. the agent asks back (4 s), the user queues two changes meanwhile
            await Clear(m);
            r.PlanFor = n => n == 1 ? new Plan { Delay = 4000, Mode = "nothing", Reply = "Which red: the brand red or a darker one?" } : new Plan { Delay = 3000 };
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#dc2626");
            await Task.Delay(2200);
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a");
            await Retype(m, "[data-t=lead]", "Roasted this week.");
            await Task.Delay(2500);
            await Snap(r, m, "1a-question-arrived");
            var st = await Status(m); r.Note("   when the question came: " + st.Replace("\n", " ⏎ "));
            r.Expect(st.Contains("Which red"), "the question shows: " + st);
            r.Expect(st.Contains("asking") || st.Contains("Next"), "under the question, the line says the queued changes are out now: " + st);
            r.Expect(await Css(m, "[data-t=c1h]", "color") != "rgb(220, 38, 38)", "the unanswered red preview went back");
            await Idle(r, m, 1500);
            await Snap(r, m, "1b-queued-done");
            var said = await Said(m);
            r.Note("   said: " + await SaidText(m));
            var q = said.FirstOrDefault(x => x.k == "status" && x.s.Contains("Which red"));
            r.Expect(q.s != null && (q.end < 0 || q.end - q.at >= 6000), $"the question stays readable while the next turn runs ({(q.s == null ? 0 : q.end - q.at)} ms)");
            r.Expect(r.Prompts.Count == 2 && Lines(r.Prompts[1].prompt).Count == 2, "the two queued changes went as one request");
            await ScreenIsFile(r, m, "after the question");

            // 2. Ask again pressed twice quickly
            await Clear(m); int k = r.Prompts.Count;
            r.PlanFor = n => n == k + 1 ? new Plan { Delay = 300, Mode = "nothing", Reply = "Done." } : new Plan { Delay = 1500 };
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#b91c1c");
            await Idle(r, m, 1200);
            var chip = await Chips(m); r.Note("   after an unmade change: " + chip);
            if (await m.Js("String(!!document.getElementById('__cz_again'))") == "true")
            {
                var ch = await m.Box("#__cz_again");
                await m.Click(ch.x + 12, ch.y + ch.h / 2); await m.Click(ch.x + 12, ch.y + ch.h / 2);
                await Task.Delay(300);
                await Snap(r, m, "2a-ask-again-twice");
                await Idle(r, m, 1500);
                r.Expect(r.Prompts.Count == k + 2, "Ask again pressed twice: asked once: " + (r.Prompts.Count - k - 1));
                r.Expect(await Css(m, "[data-t=c2h]", "color") == "rgb(185, 28, 28)", "it landed");
            }
            else r.Expect(false, "an Ask again (or Try again) chip after a change the agent didn't make: " + chip);
            await ScreenIsFile(r, m, "after Ask again");

            // 3. Keep my spot pressed while another turn is out
            await Clear(m); k = r.Prompts.Count;
            var g = new TaskCompletionSource();
            // the agent of the move doesn't make it (the card stays where it was): Keep my spot
            r.PlanFor = n => n == k + 1 ? new Plan { Delay = 300, Mode = "nothing" } : n == k + 2 ? new Plan { Delay = 300, Gate = g } : new Plan { Delay = 400 };
            await MoveAfter(m, "[data-t=c1]", "[data-t=c3]");
            var wanted = Order(await ScreenSig(m), "c");
            r.Note("   the user put the cards: " + wanted);
            for (int i = 0; i < 40 && r.Prompts.Count < k + 1; i++) await Task.Delay(100);
            await Task.Delay(100);
            await Idle(r, m, 300);
            var chips = await Chips(m); r.Note("   after the move turn: " + chips);
            await Retype(m, "[data-t=c2p]", "Two bags, every month.");
            for (int i = 0; i < 40 && r.Prompts.Count < k + 2; i++) await Task.Delay(100);
            await Task.Delay(400);
            if (await m.Js("String(!!document.getElementById('__cz_spotchip'))") == "true" || await m.Js("String(!!document.getElementById('__cz_again'))") == "true")
            {
                var id = await m.Js("String(document.getElementById('__cz_spotchip') ? '#__cz_spotchip' : '#__cz_again')");
                var ch = await m.Box(id); await m.Click(ch.x + 12, ch.y + ch.h / 2); await Task.Delay(500);
                var sq = await Status(m); r.Note($"   {id} pressed while a turn is out: " + sq.Replace("\n", " ⏎ "));
                await Snap(r, m, "3a-keep-spot-while-out");
                r.Expect(sq.Contains("Next:"), $"{id} pressed while another turn is out: the line says it goes next: " + sq);
            }
            else r.Note("   (no chip after the unmade move: " + chips + ")");
            r.PlanFor = n => n == k + 2 ? new Plan { Delay = 300, Gate = g } : new Plan { Delay = 400 };
            g.SetResult();
            await Idle(r, m, 2000);
            await Snap(r, m, "3b-after");
            r.Note("   said: " + await SaidText(m));
            var endOrder = Order(await ScreenSig(m), "c");
            r.Expect(endOrder == wanted, $"the cards end where the user put them ({endOrder} vs {wanted})");
            await ScreenIsFile(r, m, "end");
        });
        Done(r);
    }
}
