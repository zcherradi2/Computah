using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 9: the conversation with the agent, as the user reads it and as the agent receives it.
///  A. every kind of request (text, style, Tab-widened style, delete, copy, shove, move, add, pin, resize, the Alt chat's
///     pointing and "here"), each sent alone to round 3's literal agent: is it unambiguous, short, findable, and is the
///     verdict "Done." with nothing else said?
///  B. several actions in one request; a change made while the agent is busy (queued, taken back, a caption on top);
///     the verdict of a request that's followed at once by the next one.
///  C. an agent that asks a question back; one that does half (and Ask again); one that does it and changes other things.
///  D. an agent that errors (with and without a partial edit), a slow agent, one that never answers.
/// The stand-in agent's modes: literal (does all), first (only item 1), nothing, extra (all + its own edits).
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel9Conversation
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "";
        public string Mode = "literal";      // literal | first | nothing | extra
        public string? Reply;                // what it says (default "Done.")
        public Func<string, string>? Extra;  // its own edits on top (mode extra)
        public bool Never;                   // never answers (the reply is kept in Late)
        public int Delay = 300;
        public TaskCompletionSource? Gate;
        public Action<string>? Late;
        public Func<int, (string mode, string? reply)>? Plan;   // per request number: overrides Mode/Reply
        public int Busy, N;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new(), Hits = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add((text, ctx)); n = a.Prompts.Count; }
            a.Note($"  [request #{n}] summary \"{text}\" ({ctx.Length} chars)");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                try
                {
                    await Task.Delay(a.Delay);
                    if (a.Gate != null) await a.Gate.Task;
                    var mode = a.Mode; var plannedReply = a.Reply;
                    if (a.Plan != null) (mode, plannedReply) = a.Plan(n);
                    var src = File.ReadAllText(a.M.Path); var now = src;
                    if (mode is "literal" or "first" or "extra" or "noadd" or "elsewhere")
                    {
                        var p = ctx;
                        if (mode == "first") p = Regex.Replace(ctx, @"(?ms)^2\. .*?(?=^Then reply)", "");
                        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(p)}, {JsonSerializer.Serialize(mode is "noadd" or "elsewhere" ? mode : "literal")})");
                        using var jd = JsonDocument.Parse(raw);
                        foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (a.Hits) a.Hits.Add($"#{n} {h.GetString()}");
                        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n} {mode}] {l.GetString()}");
                        now = jd.RootElement.GetProperty("src").GetString()!;
                        if (mode == "extra" && a.Extra != null) now = a.Extra(now);
                    }
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    await Task.Delay(250);
                    var say = plannedReply ?? "Done.";
                    if (a.Never) { a.Note($"  [agent #{n}] never answers"); a.Late = reply; return; }
                    a.Note($"  [agent #{n} {mode}] replies: {say}");
                    reply(say);
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex.Message); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        Ag? a = null;
        CanvasMouse.Run(html, async m =>
        {
            a = new Ag { M = m, Name = name };
            var aa = a;
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { aa.Fails.Add("UI ERROR: " + e.Exception.GetType().Name + ": " + e.Exception.Message); aa.Note("UI ERROR " + e.Exception); e.Handled = true; };
            Wire(a);
            await m.Js(WatchJs);
            try { await act(a); }
            catch (Exception ex) { a.Fails.Add("TEST ERROR " + ex.Message); a.Note("TEST ERROR " + ex); }
            if (a.Late is { } late) { a.Late = null; late("Done."); }
            for (int i = 0; i < 40 && Volatile.Read(ref a.Busy) > 0; i++) await Task.Delay(150);
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails) +
            "\n\n----- how the literal agent found things -----\n" + string.Join("\n", a.Hits) + "\n\n----- requests -----\n" +
            string.Join("\n\n", a.Prompts.Select((p, i) => $"[#{i + 1}] summary=\"{p.summary}\"\n{p.prompt}")));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // every status line and chip, with the time it showed and the time it went (ms since the watch started)
    const string WatchJs = "(() => { if (window.__r9) return 'had'; const W = window.__r9 = { said: [], t0: performance.now() }; const T = () => Math.round(performance.now() - W.t0);" +
        "let cur = {}; const say = (k, s) => { if (cur[k] === s) return; if (cur[k] != null) W.said.push({ k, s: cur[k], end: T() }); cur[k] = s; if (s != null) W.said.push({ k, s, at: T() }); };" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; say(id.slice(5), t); } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); W.look = look; return 'ok'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r9.said = [], 'ok')"); }
    /// what showed, in order: "status: Done. @1200" (and "/end 10200" once it went)
    static async Task<List<(string k, string s, int at, int end)>> Said(Ag a)
    {
        var raw = await a.M.Js("JSON.stringify(window.__r9 ? window.__r9.said : [])");
        var list = new List<(string, string, int, int)>();
        using var jd = JsonDocument.Parse(raw);
        var open = new Dictionary<string, int>();
        foreach (var e in jd.RootElement.EnumerateArray())
        {
            var k = e.GetProperty("k").GetString()!; var s = e.GetProperty("s").GetString()!;
            if (e.TryGetProperty("at", out var at)) list.Add((k, s, at.GetInt32(), -1));
            else if (e.TryGetProperty("end", out var end))
            {
                int i = list.FindLastIndex(x => x.Item1 == k && x.Item2 == s && x.Item4 < 0);
                if (i >= 0) list[i] = (k, s, list[i].Item3, end.GetInt32());
            }
        }
        return list;
    }
    static async Task<string> SaidText(Ag a) => string.Join("\n      ", (await Said(a)).Select(x => $"{x.k}: {x.s}  [{x.at}..{(x.end < 0 ? "still up" : x.end.ToString())}]"));
    static Task<string> Chips(Ag a) => a.M.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Pending(Ag a) => a.M.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (!n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + [...n.textContent.trim().replace(/\\s+/g, ' ')].slice(0, 18).join('')).join(' '))";
    static Task<string> Screen(Ag a) => a.M.Js(Outline + "(document)");
    static Task<string> FileView(Ag a) => a.M.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(File.ReadAllText(a.M.Path)) + ", 'text/html'))");
    static Task<string> Layer(Ag a) => a.M.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].filter(n => !n.dataset.czOf).map(n => n.textContent.trim().slice(0, 20) + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");

    static async Task Snap(Ag a, string label)
    {
        a.Note($"[{label}] pending {await Pending(a)}\n   {await Chips(a)}\n   said: {await SaidText(a)}");
        await a.M.Shot($"{a.Name}-{label}");
    }

    static async Task Idle(Ag a, int extra = 1200)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 120; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    /// the numbered lines of a request
    static List<string> Lines(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();

    // ---------- the hand ----------

    static async Task<(double x, double y)> Mid(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h / 2); }
    static async Task Hold(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task Pick(CanvasMouse m, string sel) { var b = await m.Box(sel); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120); }
    static async Task PickBox(CanvasMouse m, string sel) { var b = await m.Box(sel); await m.Click(b.x + b.w - 6, b.y + 4); await Task.Delay(120); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static Task Del(CanvasMouse m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task Style(CanvasMouse m, string prop, string value, bool tab = false)
    {
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        var kind = await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); return i.tagName === 'SELECT' ? 'select' : i.type; }})()");
        if (kind == "text")
        {
            await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); if (i.select) i.select(); return 'ok'; }})()");
            await m.Type(value); await m.Key("Enter", vk: 13);
        }
        else await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('change')); return 'ok'; }})()");
        await Task.Delay(150);
        await Esc(m); await Task.Delay(100);
        if (tab) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(150); }
    }
    static async Task Retype(CanvasMouse m, string sel, string words)
    {
        var b = await m.Box(sel);
        await m.DoubleClick(b.x + 8, b.y + b.h / 2); await Task.Delay(150);
        await m.Js($"(() => {{ const s = document.querySelector({JsonSerializer.Serialize(sel)}); const r = document.createRange(); r.selectNodeContents(s); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await m.Type(words); await m.Key("Enter", vk: 13); await Task.Delay(150);
    }
    /// a sketch made and Ctrl+dragged so its top-left lands at the viewport point (tx, ty)
    static async Task Bake(Ag a, string html, double tx, double ty, int w = 200, int h = 36)
    {
        var m = a.M; var sid = "sk" + (++a.N);
        var sy = double.Parse(await m.Js("String(Math.round(scrollY))"));
        await m.Js("(document.getElementById('__cz_again') && document.getElementById('__cz_again').remove(), 'ok')");   // a chip left from the step before sits above the status (round 14): not under the new sketch
        m.W.Add(sid, html, 760, sy + 600, w, h, false);
        await Task.Delay(300);
        var b = await m.Box($"[data-cz-id={sid}]");
        await Hold(m, (b.x + 8, b.y + 8), tx + 8, ty + 8);
        await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(250);
    }
    static Task<string> Ctx(CanvasMouse m, string? id, double? x, double? y) =>
        (Task<string>)typeof(CanvasWindow).GetMethod("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(m.W, new object?[] { id, x, y })!;
    static async Task Undo(CanvasMouse m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(250); }

    // ---------- the page ----------

    const string Page = """
<!doctype html><html><head><meta charset="utf-8"><title>Beans</title><style id="cz-styles">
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

    /// the requests since `from`: exactly one, its lines, each target found once by the literal agent
    static async Task<string?> OneRequest(Ag a, int from, string what, bool doneSaid = true)
    {
        var got = a.Prompts.Skip(from).ToList();
        a.Expect(got.Count == 1, $"{what}: one request ({got.Count})");
        if (got.Count == 0) return null;
        var p = got[0].prompt; var lines = Lines(p);
        a.Note($"   summary: \"{got[0].summary}\"\n   lines ({lines.Count}):\n      " + string.Join("\n      ", lines.Select(l => $"[{l.Length}] {l}")));
        var hits = a.Hits.Where(h => h.StartsWith($"#{from + 1} ")).ToList();
        a.Note("   literal agent: " + string.Join(" / ", hits));
        a.Expect(hits.All(h => h.Contains(" x1") || h.Contains("where: pinned") || h.Contains("where: offsets") || h.Contains("body x1")) && !hits.Any(h => h.Contains("CONFLICT") || h.Contains("finds nothing")),
            $"{what}: every part named in the request is found once in the file: " + string.Join(" / ", hits));
        var said = await Said(a);
        var st = said.Where(x => x.k == "status").Select(x => x.s).ToList();
        a.Note("   said: " + await SaidText(a));
        if (doneSaid)
        {
            a.Expect(st.LastOrDefault() == "Done.", $"{what}: the last word is \"Done.\" ({st.LastOrDefault()})");
            a.Expect(!said.Any(x => x.k is "again" or "spotchip"), $"{what}: no verdict chip for a faithful agent: " + string.Join(" / ", said.Where(x => x.k != "status").Select(x => x.s)));
        }
        var s = await Screen(a); var f = await FileView(a);
        a.Expect(s == f && await Pending(a) == "none", $"{what}: the screen is the file, nothing left violet\n      screen: {s}\n      file:   {f}");
        return p;
    }

    // =====================================================================================================================
    // A. every kind of request, alone, to a faithful (literal) agent
    // =====================================================================================================================

    [Fact]
    public void A_every_request_kind()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-kinds", Page, async a =>
        {
            var m = a.M; int k;
            // 1. text
            await Clear(a); k = a.Prompts.Count;
            await Retype(m, "[data-t=title]", "Fresh coffee, every week");
            await Idle(a); await Snap(a, "1-text");
            var p = await OneRequest(a, k, "text edit");
            a.Expect(p != null && p.Contains("Fresh coffee, every week") && a.Prompts[k].summary.StartsWith("New text"), "text edit: request names the new words");

            // 2. style on one part (the heading of the second card)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#dc2626");
            await Idle(a); await Snap(a, "2-style");
            await OneRequest(a, k, "style");

            // 3. a style widened with Tab (all three cards)
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=c1]"); await Style(m, "background-color", "#fef3c7", tab: true);
            await Snap(a, "3a-tab-pause");
            await Idle(a); await Snap(a, "3-tab-style");
            p = await OneRequest(a, k, "Tab style");
            a.Expect(p != null && p.Contains("in the rule `.card`"), "Tab style: the request names the rule");
            a.Expect(a.Prompts.Count > k && Regex.IsMatch(a.Prompts[k].summary, @"all|\.card|3"), $"Tab style: the summary (the user's chat line, and the agent's last line) says it's for all 3, not only the one clicked: \"{(a.Prompts.Count > k ? a.Prompts[k].summary : "-")}\"");
            var bgs = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            a.Expect(Regex.Matches(bgs, "254, 243, 199").Count == 3, "Tab style: all three cards got it: " + bgs);

            // 4. delete
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=f3]"); await Del(m);
            await Idle(a); await Snap(a, "4-delete");
            await OneRequest(a, k, "delete");

            // 5. copy (Ctrl+D)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=f1]"); await m.Key("d", "ctrl", "KeyD", 68);
            await Idle(a); await Snap(a, "5-copy");
            await OneRequest(a, k, "copy");
            a.Expect(a.Prompts.Count > k && a.Prompts[k].summary.Contains("Free shipping"), $"copy: the summary the user reads says what is copied (\"{(a.Prompts.Count > k ? a.Prompts[k].summary : "-")}\")");
            a.Expect(Regex.Matches(await FileView(a), "f1=").Count == 2, "copy: the file has two 'Free shipping'");

            // 6. shove (Ctrl+Down on the first item)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=f2]"); await m.Key("ArrowUp", "ctrl", "ArrowUp", 38);
            await Idle(a); await Snap(a, "6-shove");
            await OneRequest(a, k, "shove");

            // 7. move a card (Office before Starter)
            await Clear(a); k = a.Prompts.Count;
            var c3 = await m.Box("[data-t=c3]"); var c1 = await m.Box("[data-t=c1]");
            await Hold(m, (c3.x + 30, c3.y + 4), c1.x + 60, c1.y + 10); await m.Up(c1.x + 60, c1.y + 10, "ctrl"); await Task.Delay(300);
            await Snap(a, "7a-move-preview");
            await Idle(a); await Snap(a, "7-move");
            p = await OneRequest(a, k, "move");
            var mv = p == null ? "" : Lines(p).FirstOrDefault() ?? "";
            var moved = Regex.Match(mv, @"^Move (.*?) in <").Groups[1].Value;
            a.Expect(moved.Contains("Office") || Regex.IsMatch(moved, @", line \d"), $"move: the card is named by something besides counting (its words or its line), not only a positional selector: \"{moved}\"");

            // 8. add (a sketch baked under the lead paragraph)
            await Clear(a); k = a.Prompts.Count;
            var lead = await m.Box("[data-t=lead]");
            await Bake(a, "<p data-t=\"note\">Roasted in Lisbon since 1998</p>", lead.x, lead.y + lead.h + 2, 260, 24);
            await Snap(a, "8a-add-preview");
            await Idle(a); await Snap(a, "8-add");
            await OneRequest(a, k, "add");
            a.Expect(a.Prompts.Count > k && a.Prompts[k].summary.Contains("Roasted"), $"add: the summary the user reads says what is added (\"{(a.Prompts.Count > k ? a.Prompts[k].summary : "-")}\")");

            // 9. pin (a sketch baked in the empty margin left of the centred column)
            await Clear(a); k = a.Prompts.Count;
            await Bake(a, "<div data-t=\"sale\" style=\"background:#fde68a;padding:6px\">Sale!</div>", 24, 220, 120, 32);
            await Snap(a, "9a-pin-preview");
            await Idle(a); await Snap(a, "9-pin");
            await OneRequest(a, k, "pin");

            // 10. resize in place: lift a card a little and put it back, then the grip, Enter
            await Clear(a); k = a.Prompts.Count;
            var c2 = await m.Box("[data-t=c2]");
            await m.Click(c2.x + c2.w - 8, c2.y + 3); await Task.Delay(150);
            await Hold(m, (c2.x + c2.w - 8, c2.y + 3), c2.x + c2.w + 4, c2.y + 3, ""); await m.Up(c2.x + c2.w + 4, c2.y + 3); await Task.Delay(200);
            var gr = await m.Box("#__cz_grip");
            await Hold(m, (gr.x + 5, gr.y + 5), gr.x + 5 - 150, gr.y + 5 + 30, ""); await m.Up(gr.x + 5 - 150, gr.y + 5 + 30); await Task.Delay(200);
            await Snap(a, "10a-resized-floating");
            await m.Key("Enter", vk: 13); await Task.Delay(400);
            await Snap(a, "10b-resize-preview");
            await Idle(a); await Snap(a, "10-resize");
            p = await OneRequest(a, k, "resize", doneSaid: false);
            var rl = p == null ? "" : Lines(p).FirstOrDefault() ?? "";
            a.Expect(!rl.StartsWith("Move") && a.Prompts.Count > k && !a.Prompts[k].summary.StartsWith("Move"),
                $"resize in place: the request and its summary say resize, not \"Move\" (it wasn't moved): summary \"{(a.Prompts.Count > k ? a.Prompts[k].summary : "-")}\"; line \"{(rl.Length > 120 ? rl[..120] : rl)}…\"");
            a.Note("   chips after resize: " + await Chips(a));
            // 10b. Ask again on the resize; the agent again doesn't resize: is that said?
            if (await m.Js("String(!!document.getElementById('__cz_again'))") == "true")
            {
                await Clear(a); k = a.Prompts.Count;
                var ag = await m.Box("#__cz_again"); await m.Click(ag.x + 12, ag.y + ag.h / 2);
                await Idle(a, 1500); await Snap(a, "10c-resize-asked-again");
                if (a.Prompts.Count > k) a.Note("   ask again (resize): " + string.Join(" | ", Lines(a.Prompts[k].prompt)).Split("\n")[0]);
                var said10 = await Said(a); a.Note("   said: " + await SaidText(a));
                var sz = await m.Js("(() => { const r = document.querySelector('[data-t=c2]').getBoundingClientRect(); return Math.round(r.width) + '×' + Math.round(r.height); })()");
                var last10 = said10.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
                a.Expect(sz.StartsWith("402") || said10.Any(x => x.k == "again") || !last10.StartsWith("Done"),
                    $"asked again and still not resized ({sz}, asked 402×124): the canvas doesn't just say \"{last10}\"");
            }
            else
            {
                // no chip: the agent read "Resize … to 402×124 px" and made it
                var sz0 = await m.Js("(() => { const r = document.querySelector('[data-t=c2]').getBoundingClientRect(); return Math.round(r.width) + '×' + Math.round(r.height); })()");
                a.Expect(sz0.StartsWith("402"), "no Ask again chip after a resize only when it was made: " + sz0);
            }

            // 11. the Alt chat: two parts pointed at, and "here"
            var chat = new CanvasChat("Rel9", null);
            typeof(CanvasWindow).GetField("chat", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(m.W, chat);
            await m.Js("__czApi.pointing(true)");
            var b1 = await m.Box("[data-t=c1b]"); await m.Click(b1.x + 6, b1.y + b1.h / 2);
            var f2 = await m.Box("[data-t=f2]"); await m.Click(f2.x + 6, f2.y + f2.h / 2);
            await Task.Delay(300); await Snap(a, "11-pointed");
            var sy = double.Parse(await m.Js("String(Math.round(scrollY))"));
            var ft = await m.Box("[data-t=foot]");
            var ctx = await Ctx(m, null, ft.x + 20, sy + ft.y + ft.h / 2);
            a.Note("   chat context:\n" + ctx);
            a.Expect(Regex.IsMatch(ctx, "1: <a class=\"btn\"> \"Learn more\"") && ctx.Contains("2: <li> \"Cancel anytime\""), "pointing: each number names the part by tag, class and words");
            await m.Js("__czApi.pointing(false)");
            typeof(CanvasWindow).GetField("chat", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(m.W, null);
            chat.Close();
            // every request: how long
            a.Note("   request sizes: " + string.Join(", ", a.Prompts.Select(x => x.prompt.Length)));
        });
        Done(a);
    }

    // =====================================================================================================================
    // B. batched, queued while busy, taken back while busy, the verdict of #1 when #2 follows at once
    // =====================================================================================================================

    [Fact]
    public void B_batched_and_queued()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-queue", Page, async a =>
        {
            var m = a.M; int k;
            // 1. a style and a text edit inside the pause: one request with two numbered lines
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#7c3aed");
            await Retype(m, "[data-t=c2p]", "Two bags, every month.");
            await Idle(a); await Snap(a, "1-batched");
            var got = a.Prompts.Skip(k).ToList();
            a.Expect(got.Count == 1 && Lines(got[0].prompt).Count == 2, $"a style and a text edit in the pause go as one request of two lines ({got.Count} requests, {(got.Count > 0 ? Lines(got[0].prompt).Count : 0)} lines)");
            if (got.Count > 0) a.Note($"   summary \"{got[0].summary}\"\n   " + string.Join("\n   ", Lines(got[0].prompt)));

            // 2. busy agent: a removal goes, then a style is made while it works ("Next:"), then taken back with Ctrl+Z
            await Clear(a); k = a.Prompts.Count;
            a.Gate = new TaskCompletionSource();
            await Pick(m, "[data-t=f2]"); await Del(m); await Task.Delay(2200);
            var s0 = await Chips(a); a.Note("   in flight: " + s0);
            a.Expect(s0.Contains("asking the agent"), "while the agent works the canvas says it's asking: " + s0);
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a"); await Task.Delay(400);
            var s1 = await Chips(a); a.Note("   queued: " + s1);
            await Snap(a, "2a-queued");
            a.Expect(s1.Contains("Next:"), "a change made while the agent works says it goes next: " + s1);
            await Undo(m); await Task.Delay(2500);
            var s2 = await Chips(a); await Snap(a, "2b-queued-taken-back");
            a.Expect(await Pending(a) is var pd && !pd.Contains("foot"), "Ctrl+Z takes the queued style back: pending " + pd);
            a.Expect(s2.Contains("asking the agent") || s2.Contains("still") || s2.Contains("working"),
                "after the queued change is taken back, the canvas still says the first request is with the agent (it is): " + s2);
            // 3. a new change while busy, then the agent's tool caption arrives
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a"); await Task.Delay(300);
            m.W.Caption("Editing beans.html"); await Task.Delay(300);
            var s3 = await Chips(a); a.Note("   queued + caption: " + s3);
            await Snap(a, "3-queued-then-caption");
            a.Expect(s3.Contains("Next") || s3.Contains("then"), "with a change queued, the agent's caption doesn't hide that something goes next: " + s3);
            a.Gate.SetResult(); a.Gate = null;
            await Idle(a, 2500); await Snap(a, "3b-both-done");
            got = a.Prompts.Skip(k).ToList();
            a.Expect(got.Count == 2, $"the queued style went after the removal as its own request ({got.Count})");
            a.Note("   said: " + await SaidText(a));

            // 4. #1 fails (the agent asks a question back and changes nothing) while #2 is queued: does the user see #1's answer?
            await Clear(a); k = a.Prompts.Count;
            a.Gate = new TaskCompletionSource();
            a.Plan = n => n == k + 1 ? ("nothing", "Should the note go above or below the list?") : ("literal", null);
            var lead = await m.Box("[data-t=lead]");
            await Bake(a, "<p data-t=\"note\">Roasted in Lisbon since 1998</p>", lead.x, lead.y + lead.h + 2, 260, 24);
            await Task.Delay(2200);
            await Pick(m, "[data-t=c3h]"); await Style(m, "color", "#0891b2"); await Task.Delay(2200);
            await Snap(a, "4a-add-busy-style-queued");
            a.Gate.SetResult(); a.Gate = null;
            await Task.Delay(700);
            await Snap(a, "4b-just-after-reply");
            await Idle(a, 2000); await Snap(a, "4c-after-both");
            a.Plan = null;
            var said = await Said(a);
            a.Note("   said: " + await SaidText(a));
            var q = said.FirstOrDefault(x => x.k == "status" && x.s.Contains("above or below"));
            a.Expect(q.s != null, "the agent's question is shown");
            var shown = q.s == null ? 0 : (q.end < 0 ? 99999 : q.end - q.at);
            a.Expect(shown >= 4000, $"the agent's question (and 'Not in the file yet … your sketch is back') stays readable when the next request goes at once (shown {shown} ms): \"{q.s}\"");
        });
        Done(a);
    }

    // =====================================================================================================================
    // C. the agent asks back; does half (then Ask again); does it and more
    // =====================================================================================================================

    [Fact]
    public void C_question_half_and_extra()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-agents", Page, async a =>
        {
            var m = a.M; int k;
            // 1. a question back, no edit
            await Clear(a); k = a.Prompts.Count;
            a.Mode = "nothing"; a.Reply = "Which blue do you mean: the brand blue (#2563eb) or a lighter one?";
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#60a5fa");
            await Idle(a, 1500); await Snap(a, "1-question");
            var said = await Said(a); a.Note("   said: " + await SaidText(a));
            var st = said.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
            a.Expect(st.Contains("Which blue"), "the agent's question is shown: " + st);
            a.Expect(!said.Any(x => x.k == "again" && x.s.Contains("Ask again")),
                "a question back isn't called \"Not as asked\" with Ask again (Ask again re-sends the request without an answer): " + string.Join(" / ", said.Where(x => x.k == "again").Select(x => x.s)));
            await Task.Delay(9500);
            var later = await Chips(a); a.Note("   10 s later: " + later);
            a.Mode = "literal"; a.Reply = null;

            // 2. half: three changes in one request (two styles, a removal), the agent does only the first
            await Clear(a); k = a.Prompts.Count;
            a.Mode = "first";
            await Pick(m, "[data-t=c3h]"); await Style(m, "color", "#b91c1c");
            await Pick(m, "[data-t=c3p]"); await Style(m, "font-size", "19px");
            await Pick(m, "[data-t=f2]"); await Del(m);
            await Idle(a, 1500); await Snap(a, "2-half");
            said = await Said(a); a.Note("   said: " + await SaidText(a));
            var got = a.Prompts.Skip(k).ToList();
            a.Expect(got.Count == 1 && Lines(got[0].prompt).Count == 3, $"three changes in one request ({got.Count}; lines {(got.Count > 0 ? Lines(got[0].prompt).Count : 0)})");
            var again = said.LastOrDefault(x => x.k == "again").s ?? "";
            a.Expect(again.Contains("font-size") && again.Contains("still there"), "the two that didn't land are named in the Ask again chip: " + again);
            var last = said.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
            a.Expect(last != "Done.", $"the status doesn't say a plain \"Done.\" next to a chip that says 2 of 3 didn't land: status \"{last}\"");
            // Ask again: a better request (the agent again does only the first of them)
            a.Mode = "first"; k = a.Prompts.Count;
            if (await m.Js("String(!!document.getElementById('__cz_again'))") == "true")
            {
                var ch = await m.Box("#__cz_again"); await m.Click(ch.x + 12, ch.y + ch.h / 2);
                await Idle(a, 1500); await Snap(a, "2b-ask-again");
                got = a.Prompts.Skip(k).ToList();
                if (got.Count > 0)
                {
                    var ls = Lines(got[0].prompt);
                    a.Note("   ask again:\n      " + string.Join("\n      ", ls));
                    a.Expect(ls.Count == 2 && ls.All(l => l.StartsWith("Asked before")), "Ask again re-sends only the two that didn't land, each saying what the page shows");
                }
                said = await Said(a); a.Note("   said: " + await SaidText(a));
                var p3 = await m.Js("getComputedStyle(document.querySelector('[data-t=c3p]')).fontSize");
                var f2Left = (await Screen(a)).Contains("f2=");
                var chipNow = await Chips(a);
                a.Note($"   after Ask again (the agent again does only the first): font {p3}, 'Cancel anytime' still there: {f2Left}; {chipNow}");
                a.Expect(p3 == "19px", $"Ask again: the first of the two landed (font {p3})");
                var lastAg = said.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
                a.Expect(!f2Left || chipNow.Contains("still there") || !lastAg.StartsWith("Done"),
                    $"asked again and \"Cancel anytime\" is still there: the canvas says so, not just \"{lastAg}\" ({chipNow})");
                a.Mode = "literal";
            }
            else a.Expect(false, "an Ask again chip to click");

            // 3. extra: asked a background for this one card only; the agent changes the shared .card rule (all three)
            await Clear(a); k = a.Prompts.Count;
            a.Mode = "extra";
            a.Extra = s => s.Replace(".card { background:#fff;", ".card { background:#ecfccb;").Replace(">Regular<", ">Regular plan<");
            await PickBox(m, "[data-t=c1]"); await Style(m, "background-color", "#ecfccb");
            await Idle(a, 1500); await Snap(a, "3-extra");
            said = await Said(a); a.Note("   said: " + await SaidText(a));
            got = a.Prompts.Skip(k).ToList();
            if (got.Count > 0) a.Note("   request: " + string.Join(" | ", Lines(got[0].prompt)));
            var bgs = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(' | ')");
            a.Note("   card backgrounds: " + bgs);
            a.Expect(said.Any(x => x.k == "again" || x.s.Contains("other")) ,
                "the user asked for this card only (\"the other 2 … stay as they are\"); the agent coloured all three: the canvas says so (" + bgs + ")");
            // 4. extra that's harmless: a text edit done, plus the agent tidies a heading elsewhere: no wolf
            await Clear(a); k = a.Prompts.Count;
            a.Extra = s => s.Replace(">Office<", ">Office pack<");
            await Retype(m, "[data-t=c1p]", "One bag, every month.");
            await Idle(a, 1500); await Snap(a, "4-extra-harmless");
            said = await Said(a); a.Note("   said: " + await SaidText(a));
            a.Expect(!said.Any(x => x.k is "again" or "spotchip"), "a text edit done (plus a change elsewhere): no verdict chip");
            a.Mode = "literal"; a.Extra = null;

            // 5. a move the agent makes elsewhere (to the top): Keep my spot, its request, the result
            await Clear(a); k = a.Prompts.Count;
            a.Mode = "elsewhere";
            await Esc(m); await m.Click(60, 600); await Task.Delay(200);
            var c1b = await m.Box("[data-t=c1]"); var c3b = await m.Box("[data-t=c3]");
            await Hold(m, (c1b.x + 30, c1b.y + 4), c3b.x + 60, c3b.y + 10); await m.Up(c3b.x + 60, c3b.y + 10, "ctrl"); await Task.Delay(300);
            var wanted = new List<string> { "c2", "c3", "c1" };   // Starter let go over the lower half of Office: after it (the move request says so)
            a.Note("   the user put the cards in this order: " + string.Join(",", wanted));
            await Idle(a, 1500); await Snap(a, "5-moved-elsewhere");
            said = await Said(a); a.Note("   said: " + await SaidText(a));
            var spot = said.LastOrDefault(x => x.k == "spotchip").s ?? "";
            a.Expect(spot.Contains("Keep my spot"), "a move made elsewhere offers Keep my spot: " + spot);
            a.Expect(!spot.Contains("You put \"\""), "Keep my spot names the moved card by its words: " + spot);
            a.Mode = "literal"; k = a.Prompts.Count;
            if (await m.Js("String(!!document.getElementById('__cz_spotchip'))") == "true")
            {
                var ch = await m.Box("#__cz_spotchip"); await m.Click(ch.x + 12, ch.y + ch.h / 2);
                await Idle(a, 1500); await Snap(a, "5b-kept");
                got = a.Prompts.Skip(k).ToList();
                if (got.Count > 0) a.Note($"   keep my spot: summary \"{got[0].summary}\"\n      " + string.Join("\n      ", Lines(got[0].prompt)));
                var kl = got.Count > 0 ? Lines(got[0].prompt).FirstOrDefault() ?? "" : "";
                a.Expect(!Regex.IsMatch(kl, @"\b0px (left|right|higher|lower)"), "the Keep my spot request doesn't speak of a 0px offset: " + kl);
                said = await Said(a); a.Note("   said: " + await SaidText(a));
                var now = Regex.Replace(await Screen(a), @"(c\d)[hpb]?=\S*", "$1").Split(' ').Where(x => Regex.IsMatch(x, @"^c\d$")).Distinct().ToList();
                a.Expect(now.SequenceEqual(wanted), $"after Keep my spot the cards are in the order the user made: {string.Join(",", now)} (wanted {string.Join(",", wanted)})");
                a.Expect(got.Count > 0 && !got[0].summary.Contains("where you placed"), $"the summary (sent to the agent after the request as \"The user, in the canvas: …\") doesn't say \"where you placed it\" (you = the agent) when the request says where the USER placed it: \"{(got.Count > 0 ? got[0].summary : "-")}\"");
            }
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. errors, slow and silent agents
    // =====================================================================================================================

    [Fact]
    public void D_errors_and_silence()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-errors", Page, async a =>
        {
            var m = a.M; int k;
            // 1. an error with no edit (as the app words it: "Couldn't do it: " + the error)
            await Clear(a);
            a.Mode = "nothing"; a.Reply = "Couldn't do it: the model is overloaded (529).";
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#dc2626");
            await Idle(a, 1500); await Snap(a, "1-error");
            var said = await Said(a); a.Note("   said: " + await SaidText(a));
            var st = said.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
            await Task.Delay(9000);   // the chip of this one goes before the next
            a.Expect(st.Contains("overloaded"), "the error is shown: " + st);
            a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=c2h]')).color") != "rgb(220, 38, 38)", "the preview went back (the file doesn't have it)");

            // 2. an error after a partial edit: an addition and a style in one request, only the style made
            await Clear(a);
            a.Mode = "noadd"; a.Reply = "Couldn't do it: the agent stopped.";
            var lead = await m.Box("[data-t=lead]");
            await Bake(a, "<p data-t=\"note\">Roasted in Lisbon since 1998</p>", lead.x, lead.y + lead.h + 2, 260, 24);
            await Pick(m, "[data-t=c1p]"); await Style(m, "font-size", "18px");
            await Idle(a, 1500); await Snap(a, "2-error-partial");
            said = await Said(a); a.Note("   said: " + await SaidText(a));
            st = said.Where(x => x.k == "status").Select(x => x.s).LastOrDefault() ?? "";
            a.Expect(st.Contains("stopped") && st.Contains("Not in the file yet"), "an error after a partial edit says the error and what's missing: " + st);
            a.Expect((await Layer(a)).Contains("Roasted"), "the addition that wasn't made is a sketch again: " + await Layer(a));

            // 3. a slow agent: 12 s, captions, the user tries Ctrl+Z and makes a change meanwhile
            await Clear(a); k = a.Prompts.Count;
            a.Mode = "literal"; a.Reply = null; a.Delay = 12000;
            await Pick(m, "[data-t=c1h]"); await Style(m, "color", "#7c3aed");
            await Task.Delay(2500);
            m.W.Caption("Reading beans.html"); await Task.Delay(1500);
            var c1 = await Chips(a); a.Note("   caption: " + c1);
            await Undo(m); await Task.Delay(300);
            var c2 = await Chips(a); a.Note("   Ctrl+Z while busy: " + c2);
            await Snap(a, "3a-slow-undo");
            await Task.Delay(3500);
            var c3 = await Chips(a); a.Note("   3.5 s after Ctrl+Z: " + c3);
            a.Expect(c3.Contains("asking") || c3.Contains("Reading") || c3.Contains("agent"), "after the 'still applying' note goes, the canvas still says the agent is working: " + c3);
            await Idle(a, 1500); a.Delay = 300;
            await Snap(a, "3b-slow-done");
            said = await Said(a); a.Note("   said: " + await SaidText(a));

            // 4. silence: the agent never answers (a hung turn). What does the user see after 30 s?
            await Clear(a); k = a.Prompts.Count;
            a.Never = true;
            await Pick(m, "[data-t=c3h]"); await Style(m, "color", "#0891b2");
            await Task.Delay(30000);
            var c4 = await Chips(a); a.Note("   30 s with no answer: " + c4 + " · pending " + await Pending(a));
            await Snap(a, "4-silent-30s");
            await Pick(m, "[data-t=foot]"); await Style(m, "color", "#16a34a"); await Task.Delay(400);
            var c5 = await Chips(a); a.Note("   a change then: " + c5);
            a.Expect(c4.Contains("asking") || c4.Contains("agent"), "30 s with no answer: the canvas still says it waits for the agent: " + c4);
            a.Never = false;
            if (a.Late is { } late) { a.Late = null; await Dispatcher.CurrentDispatcher.InvokeAsync(() => late("Done.")); }
            await Idle(a, 2000); await Snap(a, "4b-late-answer");
            said = await Said(a); a.Note("   said: " + await SaidText(a));

            // 5. a chatty agent (real ones often are): a long markdown answer
            await Clear(a);
            a.Mode = "literal";
            a.Reply = "**Done!** I changed the `color` of the `<h3>` in the second card to `#9333ea`.\n\n- It now uses an inline style; if you'd rather keep styles in `#cz-styles`, I can move it into a `.card h3.accent` rule instead.\n- I didn't touch the other cards.\n\nLet me know if you'd like the hover state to match, or if the purple should also apply to the **Learn more** links in each card, which currently use `--brand` blue.";
            await Pick(m, "[data-t=c2h]"); await Style(m, "color", "#9333ea");
            await Idle(a, 800); await Snap(a, "5-chatty-answer");
            var box = await m.Js("(() => { const s = document.getElementById('__cz_status'); if (!s) return 'none'; const r = s.getBoundingClientRect(); return Math.round(r.width) + 'x' + Math.round(r.height) + ' · ' + s.textContent.length + ' chars'; })()");
            a.Note("   chatty answer box: " + box + " · " + await Chips(a));
            var shownNow = await Chips(a);
            a.Expect(!shownNow.Contains("**") && !shownNow.Contains(". - "), "a markdown answer is shown as text (no raw ** and list dashes glued into the sentence): " + shownNow.Split(" || ")[0]);
            said = await Said(a);
            var ans = said.LastOrDefault(x => x.k == "status" && x.s.Contains("Done!"));
            var shownMs = ans.s == null ? 0 : (ans.end < 0 ? 99999 : ans.end - ans.at);
            a.Note($"   the 408-char answer stayed {shownMs} ms");
            a.Reply = null;
        });
        Done(a);
    }
}
