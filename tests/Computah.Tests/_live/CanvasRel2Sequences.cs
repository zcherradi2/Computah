using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 2: time and sequences. What people do fast and out of order: several changes on one part before
/// the agent answers, a change while a request is in flight, undo/redo across previews, queued requests and saves, a
/// slow / failing / half-done agent, a save landing mid-drag or mid-typing, a reload or script change mid-request, the
/// chips clicked late or twice. For each: is the screen the file plus the user's pending intents? Anything lost,
/// duplicated, stuck violet or silently dropped? COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel2Sequences
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    const string Page = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Seq</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; } " +
        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 } .col { max-width:520px; margin:40px auto; display:flex; flex-direction:column; gap:14px } " +
        ".card { background:#fff; border-radius:10px; padding:14px 16px; box-shadow:0 1px 3px rgba(0,0,0,.1) } .nb { background:#a78bfa; color:#fff; padding:6px 10px; border-radius:8px; font-weight:600 }</style></head>" +
        "<body><main class=\"col\" data-cz-id=\"col\"><h2 data-cz-id=\"title\">Sequences</h2><p class=\"card\" data-cz-id=\"p1\">Alpha card words</p>" +
        "<p class=\"card\" data-cz-id=\"p2\">Bravo card words</p><p class=\"card\" data-cz-id=\"p3\">Charlie card words</p><p class=\"card\" data-cz-id=\"p4\">Delta card words</p></main></body></html>";

    // ---------- the stand-in agent ----------

    /// Edits the file as the request says. "faithful": every line; "half": only the first line; "fail": nothing.
    internal static string Agent(string src, string prompt, string mode, List<string> log)
    {
        var lines = Regex.Matches(prompt, @"^\d+\. ([\s\S]*?)(?=^\d+\. |^Then reply)", RegexOptions.Multiline).Select(x => x.Groups[1].Value.TrimEnd()).ToList();
        if (mode == "half") lines = lines.Take(1).ToList();
        if (mode == "fail") return src;
        foreach (var t0 in lines)
        {
            var t = t0;
            if (t.StartsWith("Asked before")) t = t[(t.IndexOf("why not: ", StringComparison.Ordinal) + 9)..];
            var id = Regex.Match(t, "data-cz-id=\"([^\"]+)\"").Groups[1].Value;
            if (t.StartsWith("Set "))
            {
                var m = Regex.Match(t, @"^Set ([a-z-]+) to (.+?) on ");
                if (id == "" || HtmlSource.Find(src, id) is not { } sp) { log.Add("AGENT: style target not found: " + t); continue; }
                var el = src[sp.start..sp.end];
                var decl = m.Groups[1].Value + ":" + m.Groups[2].Value;
                el = Regex.IsMatch(el, @"^<\w+[^>]*\sstyle=""")
                    ? Regex.Replace(el, @"^(<\w+[^>]*\sstyle="")([^""]*)""", x => x.Groups[1].Value + (x.Groups[2].Value.Trim().TrimEnd(';') is { Length: > 0 } o ? o + "; " : "") + decl + "\"")
                    : Regex.Replace(el, @"^<(\w+)", x => $"<{x.Groups[1].Value} style=\"{decl}\"");
                src = src[..sp.start] + el + src[sp.end..];
            }
            else if (t.StartsWith("Change the text of "))
            {
                var m = Regex.Match(t, "from \"(.*?)\" to \"(.*?)\"\\.");
                if (id == "" || HtmlSource.Find(src, id) is not { } sp) { log.Add("AGENT: text target not found: " + t); continue; }
                var el = src[sp.start..sp.end];
                if (!el.Contains(m.Groups[1].Value)) { log.Add("AGENT: words not found: " + m.Groups[1].Value); continue; }
                src = src[..sp.start] + el.Replace(m.Groups[1].Value, m.Groups[2].Value) + src[sp.end..];
            }
            else if (t.StartsWith("Remove "))
            {
                if (id == "" || HtmlSource.Find(src, id) is not { } sp) { log.Add("AGENT: remove target not found: " + t); continue; }
                src = src.Remove(sp.start, sp.end - sp.start);
            }
            else src = CanvasRel1Placement.Apply(src, "1. " + t + "\nThen reply", "faithful", log);
        }
        return src;
    }

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Mode = "faithful", Name = "";
        public int Delay = 300;
        public Func<string, string>? Extra;       // a further edit the agent makes in the same turn
        public TaskCompletionSource? Gate;          // held: the agent doesn't save or answer until released
        public readonly List<string> Prompts = new(), Log = new();
        public int Busy;
        public void Note(string s) { lock (Log) Log.Add(s); }
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            lock (a.Prompts) a.Prompts.Add($"[#{a.Prompts.Count + 1} mode={a.Mode}] summary=\"{text}\"\n{ctx}");
            var mode = a.Mode; var delay = a.Delay; var extra = a.Extra; var gate = a.Gate;
            Interlocked.Increment(ref a.Busy);
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay);
                if (gate != null) await gate.Task;
                var log = new List<string>();
                var src = File.ReadAllText(a.M.Path);
                var now = Agent(src, ctx, mode, log);
                if (extra != null && mode != "fail") now = extra(now);
                if (now != src) File.WriteAllText(a.M.Path, now);
                foreach (var l in log) a.Note("  " + l);
                await Task.Delay(250);
                reply(mode == "fail" ? "Couldn't do it: the agent stopped." : "Done.");
                Interlocked.Decrement(ref a.Busy);
            });
        };
    }

    static async Task Idle(Ag a, int extra = 900)
    {
        await Task.Delay(1700);
        for (int i = 0; i < 100; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    // ---------- what the screen shows, what the file says ----------

    const string Kids = "(root => [...root.querySelectorAll('main > *, body > *')].filter(n => n.tagName !== 'MAIN' && n.tagName !== 'SCRIPT' && !/^__cz_/.test(n.id) && (root !== document || getComputedStyle(n).display !== 'none'))" +
                        ".map(n => (n.dataset.czId || n.tagName.toLowerCase()) + '=' + n.textContent.trim().replace(/\\s+/g, ' ').slice(0, 26) + (n.style.fontSize ? '/' + n.style.fontSize : '') + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | '))";

    static Task<string> Screen(CanvasMouse m) => m.Js(Kids + "(document)");
    static Task<string> FileView(CanvasMouse m) => m.Js(Kids + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(File.ReadAllText(m.Path)) + ", 'text/html'))");
    static Task<string> Layer(CanvasMouse m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => n.textContent.trim().slice(0, 20) + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");
    static Task<string> Chips(CanvasMouse m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n ? n.textContent : '-'); }).join(' || ')");

    static async Task<string> Snap(Ag a, string label, bool shot = true)
    {
        var s = await Screen(a.M); var f = await FileView(a.M); var l = await Layer(a.M); var c = await Chips(a.M);
        var line = $"[{label}]\n   screen: {s}\n   file:   {f}\n   sketches: {l}\n   {c}";
        a.Note(line);
        if (shot) await a.M.Shot($"{a.Name}-{label}");
        return s;
    }

    // ---------- the hand ----------

    static async Task Lift(CanvasMouse m, string sel, double tx, double ty, string mods = "ctrl")
    {
        var b = await m.Box(sel);
        double gx = b.x + b.w / 2, gy = b.y + b.h / 2;
        await m.Move(gx, gy); await m.Down(gx, gy, mods);
        for (int i = 1; i <= 14; i++) { await m.Move(gx + (tx - gx) * i / 14, gy + (ty - gy) * i / 14, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(120);
    }
    static async Task Release(CanvasMouse m, double tx, double ty, string mods = "ctrl") { await m.Up(tx, ty, mods); await Task.Delay(300); }
    static async Task DragTo(CanvasMouse m, string sel, double tx, double ty, string mods = "ctrl") { await Lift(m, sel, tx, ty, mods); await Release(m, tx, ty, mods); }

    static async Task EditText(CanvasMouse m, string sel, string words, bool enter = true)
    {
        var b = await m.Box(sel);
        await m.DoubleClick(b.x + 30, b.y + b.h / 2); await Task.Delay(150);
        await m.Type(words);
        if (enter) { await m.Key("Enter", vk: 13); await Task.Delay(150); }
    }

    static async Task Style(CanvasMouse m, string sel, string prop, string value)
    {
        var b = await m.Box(sel);
        await m.Click(b.x + b.w - 40, b.y + b.h / 2);
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(150);
        await m.Js($"(document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop={prop}]').focus(), 'ok')");
        await m.Type(value);
        await m.Key("Enter", vk: 13);
        await m.Key("Escape", vk: 27);
        await Task.Delay(100);
    }

    static Task Undo(CanvasMouse m) => m.Key("z", "ctrl", "KeyZ", 90);
    static Task Redo(CanvasMouse m) => m.Key("y", "ctrl", "KeyY", 89);

    static async Task<(double x, double y)> Below(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h - 3); }
    static async Task<(double x, double y)> Above(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y - 5); }

    static async Task Sketch(CanvasMouse m, string id, string word, double x, double y)
    {
        m.W.Add(id, $"<div class=\"nb\">{word}</div>", x, y, 200, 36, false);
        await Task.Delay(250);
    }

    static Ag Scenario(string name, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        Ag? ag = null;
        CanvasMouse.Run(Page, async m =>
        {
            ag = new Ag { M = m, Name = name };
            Wire(ag);
            await act(ag);
            File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path));
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", ag!.Log) + "\n\n----- prompts -----\n" + string.Join("\n\n", ag.Prompts));
        return ag;
    }

    static string Last(Ag a, string label) => a.Log.LastOrDefault(l => l.StartsWith("[" + label + "]")) ?? "";
    static string Part(string snap, string which) => Regex.Match(snap, which + @":\s+(.*)").Groups[1].Value.Trim();

    // ---------- A. three changes on one part inside the pause, then undo / redo ----------

    [Fact]
    public void A_three_changes_on_one_part_then_undo_redo()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-three", async a =>
        {
            var m = a.M;
            await Snap(a, "00-start");
            await EditText(m, "[data-cz-id=p2]", "Bravo renamed");
            await Style(m, "[data-cz-id=p2]", "font-size", "24px");
            var to = await Above(m, "[data-cz-id=p1]");
            await DragTo(m, "[data-cz-id=p2]", to.x, to.y);
            await Snap(a, "01-three-previews");
            await Idle(a);
            await Snap(a, "02-after-agent");
            await Undo(m); await Task.Delay(900);
            await Snap(a, "03-undo");
            await Redo(m); await Task.Delay(900);
            await Snap(a, "04-redo");
        });
        var after = Last(a, "02-after-agent");
        Assert.Equal(1, a.Prompts.Count);
        Assert.Equal(Part(after, "file"), Part(after, "screen"));
        Assert.Contains("p2=Bravo renamed/24px | p1=", Part(after, "file"));
        var undo = Last(a, "03-undo");
        Assert.Equal(Part(undo, "file"), Part(undo, "screen"));
        Assert.StartsWith("title=Sequences | p1=Alpha card words | p2=Bravo card words", Part(undo, "file"));
        var redo = Last(a, "04-redo");
        Assert.Equal(Part(redo, "file"), Part(redo, "screen"));
    }

    // ---------- B. a change on a part whose earlier request is in flight ----------

    [Fact]
    public void B_change_while_the_same_part_is_in_flight()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-inflight", async a =>
        {
            var m = a.M;
            a.Delay = 3500;
            await Style(m, "[data-cz-id=p1]", "font-size", "24px");
            await Task.Delay(1700);   // sent: the agent is working
            await Snap(a, "01-style-in-flight");
            await EditText(m, "[data-cz-id=p1]", "Alpha typed while busy");
            var to = await Below(m, "[data-cz-id=p4]");
            await DragTo(m, "[data-cz-id=p1]", to.x, to.y);
            await Snap(a, "02-text-and-move-queued");
            // the first answer lands: the queued text and move must still show
            for (int i = 0; i < 60 && a.Prompts.Count < 2; i++) await Task.Delay(100);
            await Task.Delay(200);
            await Snap(a, "03-first-answer-landed");
            await Idle(a);
            await Snap(a, "04-all-done");
        });
        var mid = Last(a, "03-first-answer-landed");
        Assert.True(Part(mid, "screen").Contains("Alpha typed while busy") && Part(mid, "screen").EndsWith("*move"),
            "B: after the first answer, the queued text and move vanished from the screen though they are still being sent: " + mid);
        var end = Last(a, "04-all-done");
        Assert.Equal(Part(end, "file"), Part(end, "screen"));
        Assert.EndsWith("p1=Alpha typed while busy/24px", Part(end, "file"));
    }

    // ---------- C. two sketches baked in a row; Ctrl+Z in the pause; Ctrl+Z after the agent ----------

    [Fact]
    public void C_bake_two_undo_one_then_undo_after_agent()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-bake2", async a =>
        {
            var m = a.M;
            await Sketch(m, "s1", "NEWONE", 760, 560); await Sketch(m, "s2", "NEWTWO", 760, 620);
            var t1 = await Below(m, "[data-cz-id=p1]");
            await DragTo(m, "[data-cz-id=s1]", t1.x, t1.y);
            var t2 = await Below(m, "[data-cz-id=p3]");
            await DragTo(m, "[data-cz-id=s2]", t2.x, t2.y);
            await Snap(a, "01-two-baked");
            await Undo(m); await Task.Delay(300);
            await Snap(a, "02-undo-in-pause");
            await Idle(a);
            await Snap(a, "03-after-agent");
            await Undo(m); await Task.Delay(900);
            await Snap(a, "04-undo-after-agent");
            await Undo(m); await Task.Delay(900);
            await Snap(a, "05-undo-again");
            await Redo(m); await Task.Delay(900);
            await Snap(a, "06-redo");
        });
        var p = Last(a, "02-undo-in-pause");
        Assert.Contains("NEWONE*add", Part(p, "screen"));
        Assert.DoesNotContain("NEWTWO", Part(p, "screen"));
        Assert.Contains("NEWTWO", Part(p, "sketches"));
        var after = Last(a, "03-after-agent");
        Assert.Equal(1, a.Prompts.Count);
        Assert.DoesNotContain("NEWTWO", a.Prompts[0]);
        // one Ctrl+Z after the agent: the bake is taken back as one step (the element leaves the file, the sketch returns);
        // never the element in the page AND its sketch again
        var u = Last(a, "04-undo-after-agent");
        bool both = Part(u, "screen").Contains("NEWONE") && Part(u, "sketches").Contains("NEWONE");
        Assert.False(both, "C: one Ctrl+Z after the agent shows NEWONE twice (in the page and as a sketch): " + u);
    }

    // ---------- D. the same part dragged twice before the agent answers ----------

    [Fact]
    public void D_drag_a_part_twice()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-twice", async a =>
        {
            var m = a.M;
            // (1) inside the pause: down to the bottom, then up between p2 and p3
            var t = await Below(m, "[data-cz-id=p4]");
            await DragTo(m, "[data-cz-id=p1]", t.x, t.y);
            await Snap(a, "01-first-drag");
            var t2 = await Below(m, "[data-cz-id=p2]");
            await Lift(m, "[data-cz-id=p1][data-cz-pending=move]", t2.x, t2.y);
            await Snap(a, "02-second-drag-lifted");
            await Release(m, t2.x, t2.y);
            await Snap(a, "03-second-drop");
            await Idle(a);
            await Snap(a, "04-after-agent");
            // (2) in flight: p4 to the top, then (while the agent works) to between p2 and p3
            a.Delay = 3500;
            var t3 = await Above(m, "[data-cz-id=title]");
            t3 = await Below(m, "[data-cz-id=title]");
            await DragTo(m, "[data-cz-id=p4]", t3.x, t3.y);
            await Task.Delay(1800);
            await Snap(a, "05-p4-in-flight");
            var t4 = await Below(m, "[data-cz-id=p3]");
            await Lift(m, "[data-cz-id=p4][data-cz-pending=move]", t4.x, t4.y);
            await Snap(a, "06-p4-lifted-again");
            await Release(m, t4.x, t4.y);
            await Snap(a, "07-p4-dropped-again");
            await Idle(a);
            await Snap(a, "08-after-agent");
        });
        var s1 = Last(a, "03-second-drop");
        Assert.True(Regex.Matches(Part(s1, "screen"), "p1=").Count == 1, "D: after the second drag p1 shows more or less than once: " + s1);
        var e1 = Last(a, "04-after-agent");
        Assert.Equal(Part(e1, "file"), Part(e1, "screen"));
        Assert.Contains("p2=Bravo card words | p1=", Part(e1, "file"));
        var e2 = Last(a, "08-after-agent");
        Assert.Equal(Part(e2, "file"), Part(e2, "screen"));
        Assert.Contains("p3=Charlie card words | p4=", Part(e2, "file"));
    }

    // ---------- E. an agent that fails; Ask again clicked late and twice ----------

    [Fact]
    public void E_agent_fails_then_ask_again_twice()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-fail", async a =>
        {
            var m = a.M;
            a.Mode = "fail";
            await Sketch(m, "s1", "NEWFAIL", 760, 600);
            var t = await Below(m, "[data-cz-id=p1]");
            await DragTo(m, "[data-cz-id=s1]", t.x, t.y);
            await EditText(m, "[data-cz-id=p2]", "Bravo wanted");
            await Style(m, "[data-cz-id=p3]", "font-size", "22px");
            var b4 = await m.Box("[data-cz-id=p4]");
            await m.Click(b4.x + b4.w - 30, b4.y + b4.h / 2); await m.Key("Delete", code: "Delete", vk: 46);
            await Snap(a, "01-four-previews");
            await Idle(a);
            await Snap(a, "02-after-failure");
            a.Mode = "faithful";
            await Task.Delay(8000);   // late
            if (await m.Js("!!document.getElementById('__cz_again')") == "true")
            {
                var c = await m.Box("#__cz_again");
                await m.Click(c.x + 20, c.y + 10); await m.Click(c.x + 20, c.y + 10);   // twice
            }
            await Idle(a);
            await Snap(a, "03-after-ask-again");
        });
        var f = Last(a, "02-after-failure");
        // nothing changed in the file: the screen is the file again plus the sketch back as a sketch
        Assert.Equal(Part(f, "file"), Part(f, "screen"));
        Assert.Contains("NEWFAIL", Part(f, "sketches"));
        // what failed is said; the text/style/removal are offered again
        Assert.Matches("Not as asked|Not done: .*Try again", f);   // an agent that changed nothing: "Try again"
        Assert.Equal(2, a.Prompts.Count);
        var e = Last(a, "03-after-ask-again");
        Assert.Equal(Part(e, "file"), Part(e, "screen"));
        Assert.Contains("p2=Bravo wanted", Part(e, "file"));
        Assert.Contains("p3=Charlie card words/22px", Part(e, "file"));
        Assert.DoesNotContain("p4=", Part(e, "file"));
    }

    // ---------- F. an agent that does only the first of three ----------

    [Fact]
    public void F_agent_does_half()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-half", async a =>
        {
            var m = a.M;
            a.Mode = "half";
            await Style(m, "[data-cz-id=p1]", "font-size", "22px");
            await EditText(m, "[data-cz-id=p2]", "Bravo half");
            var to = await Above(m, "[data-cz-id=p1]");
            await DragTo(m, "[data-cz-id=p4]", to.x, to.y);
            await Snap(a, "01-previews");
            await Idle(a);
            await Snap(a, "02-after-half");
            a.Mode = "faithful";
            if (await m.Js("!!document.getElementById('__cz_again')") == "true") { var c = await m.Box("#__cz_again"); await m.Click(c.x + 20, c.y + 10); await Idle(a); }
            if (await m.Js("!!document.getElementById('__cz_spotchip')") == "true") { var c = await m.Box("#__cz_spotchip"); await m.Click(c.x + 10, c.y + 6); await Idle(a); }
            await Snap(a, "03-after-chips");
        });
        var h = Last(a, "02-after-half");
        Assert.Equal(Part(h, "file"), Part(h, "screen"));
        // the words and the move didn't land: both must be named (Ask again / Keep my spot)
        Assert.Contains("Bravo half", h[h.IndexOf("again:", StringComparison.Ordinal)..]);
        Assert.Contains("Keep my spot", h);
        var e = Last(a, "03-after-chips");
        Assert.Contains("p4=Delta card words | p1=Alpha card words/22px | p2=Bravo half", Part(e, "file"));
    }

    // ---------- G. an agent save while the user is typing in a part ----------

    [Fact]
    public void G_save_lands_mid_typing()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("G-typing", async a =>
        {
            var m = a.M;
            await EditText(m, "[data-cz-id=p2]", "Bravo being typed", enter: false);
            await Snap(a, "01-typing");
            // another turn of the agent (the chat) saves meanwhile: p1's words change
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace("Alpha card words", "Alpha from the agent"));
            await Task.Delay(900);
            await Snap(a, "02-save-landed");
            await m.Type(" more");
            await m.Key("Enter", vk: 13);
            await Idle(a);
            await Snap(a, "03-after");
        });
        var s = Last(a, "02-save-landed");
        Assert.Contains("p1=Alpha from the agent", Part(s, "screen"));
        Assert.Contains("p2=Bravo being typed", Part(s, "screen"));
        var e = Last(a, "03-after");
        Assert.Equal(Part(e, "file"), Part(e, "screen"));
        Assert.Contains("p2=Bravo being typed more", Part(e, "file"));
    }

    // ---------- H. an agent save while the user is dragging that very part ----------

    [Fact]
    public void H_save_lands_mid_drag_of_that_part()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("H-drag", async a =>
        {
            var m = a.M;
            var t = await Below(m, "[data-cz-id=p4]");
            await Lift(m, "[data-cz-id=p2]", t.x, t.y);
            await Snap(a, "01-lifted");
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace("Bravo card words", "Bravo from the agent").Replace("Alpha card words", "Alpha from the agent"));
            await Task.Delay(900);
            await m.Move(t.x, t.y + 2, "ctrl", pressed: true);
            await Snap(a, "02-save-landed-while-dragging");
            await Release(m, t.x, t.y + 2);
            await Snap(a, "03-dropped");
            await Idle(a);
            await Snap(a, "04-after");
        });
        // the user only moved it: the request must not ask to put the old words back
        Assert.True(a.Prompts.Count == 1, "H: no request");
        Assert.DoesNotContain("text: \"Bravo from the agent\" → \"Bravo card words\"", a.Prompts[0]);
        var d = Last(a, "03-dropped");
        Assert.Contains("Bravo from the agent", Part(d, "screen"));
        var e = Last(a, "04-after");
        Assert.Equal(Part(e, "file"), Part(e, "screen"));
    }

    // ---------- I. Reload from the file while a bake is in flight ----------

    [Fact]
    public void I_reload_while_a_bake_is_in_flight()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("I-reload", async a =>
        {
            var m = a.M;
            a.Delay = 3500;
            await Sketch(m, "s1", "NEWRELOAD", 760, 600);
            var t = await Below(m, "[data-cz-id=p2]");
            await DragTo(m, "[data-cz-id=s1]", t.x, t.y);
            await Task.Delay(1800);   // sent
            await Snap(a, "01-in-flight");
            await m.Js("__czApi.flush && __czApi.flush(), 'ok'");
            m.W.Reload();
            for (int i = 0; i < 40 && await m.Js("typeof __czApi") != "object"; i++) await Task.Delay(150);
            await Task.Delay(800);
            await Snap(a, "02-reloaded-in-flight");
            await Idle(a);
            await Snap(a, "03-after-agent");
        });
        var e = Last(a, "03-after-agent");
        int inPage = Regex.Matches(Part(e, "screen"), "NEWRELOAD").Count, asSketch = Regex.Matches(Part(e, "sketches"), "NEWRELOAD").Count;
        Assert.True(inPage + asSketch == 1, $"I: after a reload mid-request NEWRELOAD shows {inPage}× in the page and {asSketch}× as a sketch: " + e);
    }

    // ---------- J. the agent's answer changes the page's scripts while a bake waits in the queue ----------

    [Fact]
    public void J_script_change_with_a_queued_bake()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("J-script", async a =>
        {
            var m = a.M;
            a.Delay = 3500;
            a.Extra = src => src.Replace("</body>", "<script>document.title = 'Seq';</script></body>");
            await Style(m, "[data-cz-id=p1]", "font-size", "22px");
            await Task.Delay(1700);   // sent
            a.Extra = null;
            await Sketch(m, "s1", "NEWQUEUED", 760, 600);
            var t = await Below(m, "[data-cz-id=p3]");
            await DragTo(m, "[data-cz-id=s1]", t.x, t.y);
            await Snap(a, "01-bake-queued");
            for (int i = 0; i < 80 && a.Prompts.Count < 2; i++) await Task.Delay(100);
            for (int i = 0; i < 40 && await m.Js("typeof __czApi") != "object"; i++) await Task.Delay(150);
            await Task.Delay(500);
            await Snap(a, "02-reloaded-second-sent");
            await Idle(a);
            await Snap(a, "03-after");
        });
        var e = Last(a, "03-after");
        int inPage = Regex.Matches(Part(e, "screen"), "NEWQUEUED").Count, asSketch = Regex.Matches(Part(e, "sketches"), "NEWQUEUED").Count;
        Assert.True(inPage + asSketch == 1, $"J: after a script reload with a queued bake, NEWQUEUED shows {inPage}× in the page and {asSketch}× as a sketch: " + e);
        Assert.Equal(Part(e, "file"), Part(e, "screen"));
    }

    // ---------- K. undo / redo across a pause, a request in flight, a save ----------

    [Fact]
    public void K_undo_redo_across_states()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("K-undo", async a =>
        {
            var m = a.M;
            await Style(m, "[data-cz-id=p1]", "font-size", "22px");
            await Undo(m); await Task.Delay(300);
            await Snap(a, "01-undo-in-pause");
            await Task.Delay(1800);
            a.Note("prompts after undo in pause: " + a.Prompts.Count);
            // text edit then style on another, then Ctrl+Z twice in the pause
            await EditText(m, "[data-cz-id=p2]", "Bravo two");
            await Style(m, "[data-cz-id=p3]", "font-size", "20px");
            await Undo(m); await Task.Delay(200); await Undo(m); await Task.Delay(300);
            await Snap(a, "02-two-undos-in-pause");
            await Task.Delay(1800);
            a.Note("prompts after two undos in pause: " + a.Prompts.Count);
            // in flight: Ctrl+Z only says it waits
            a.Delay = 3000;
            await Style(m, "[data-cz-id=p4]", "font-size", "26px");
            await Task.Delay(1700);
            await Undo(m); await Task.Delay(300);
            await Snap(a, "03-undo-in-flight");
            await Idle(a);
            await Snap(a, "04-after-agent");
            await Undo(m); await Task.Delay(900);
            await Snap(a, "05-undo");
            // an outside save after the undo: redo must not lose it
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace("Delta card words", "Delta outside"));
            await Task.Delay(600);
            await Redo(m); await Task.Delay(900);
            await Snap(a, "06-redo-after-outside-save");
            await Undo(m); await Task.Delay(900);
            await Snap(a, "07-undo-again");
        });
        Assert.Contains("prompts after undo in pause: 0", a.Log);
        var u2 = Last(a, "02-two-undos-in-pause");
        Assert.Equal(Part(u2, "file"), Part(u2, "screen"));
        Assert.Contains("prompts after two undos in pause: 0", a.Log);
        var e = Last(a, "04-after-agent");
        Assert.Equal(Part(e, "file"), Part(e, "screen"));
        var u = Last(a, "05-undo");
        Assert.Equal(Part(u, "file"), Part(u, "screen"));
        Assert.Contains("p4=Delta card words |", Part(u, "file") + " |");
        var r = Last(a, "06-redo-after-outside-save");
        Assert.Equal(Part(r, "file"), Part(r, "screen"));
        Assert.Contains("Delta outside", Part(r, "file"));
    }

    // ---------- L. Keep my spot clicked twice and late; round 1's pins / art re-checked with a slow agent ----------

    [Fact]
    public void L_keep_my_spot_twice_and_late()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("L-spot", async a =>
        {
            var m = a.M;
            a.Mode = "fail";   // ignores the move: the part stays where it was
            var t = await Below(m, "[data-cz-id=p4]");
            await DragTo(m, "[data-cz-id=p1]", t.x, t.y);
            await Idle(a);
            await Snap(a, "01-chip");
            a.Mode = "faithful";
            if (await m.Js("!!document.getElementById('__cz_spotchip')") == "true")
            {
                var c = await m.Box("#__cz_spotchip");
                await m.Click(c.x + 10, c.y + 6); await m.Click(c.x + 10, c.y + 6);
            }
            await Idle(a);
            await Snap(a, "02-kept");
            // a second time, and the chip left alone for 10 s: it goes; nothing is sent by itself
            a.Mode = "fail";
            var t2 = await Above(m, "[data-cz-id=p2]");
            await DragTo(m, "[data-cz-id=p4]", t2.x, t2.y);
            await Idle(a);
            await Snap(a, "03-chip-again");
            var n = a.Prompts.Count;
            await Task.Delay(10000);
            await Snap(a, "04-chip-left-alone");
            a.Note("prompts while left alone: " + (a.Prompts.Count - n));
            // a pin with a slow agent, and art: the corner of the page
            a.Mode = "faithful"; a.Delay = 2500;
            await Sketch(m, "s9", "NEWPIN", 760, 600);
            await DragTo(m, "[data-cz-id=s9]", 90, 30);
            await Snap(a, "05-pin-preview");
            await Idle(a);
            await Snap(a, "06-pin-after");
        });
        // the agent didn't move it: the screen is the file (the part where it was), and Keep my spot offers the user's spot
        var c0 = Last(a, "01-chip");
        Assert.True(Part(c0, "screen") == Part(c0, "file") && c0.Contains("Keep my spot"),
            "L: after an agent that didn't make the move, the page shows it moved anyway and nothing says so: " + c0);
        var k = Last(a, "02-kept");
        Assert.Equal(Part(k, "file"), Part(k, "screen"));
        Assert.EndsWith("p1=Alpha card words", Part(k, "file"));
        Assert.Equal(1, a.Prompts.Count(p => p.Contains("back where the user placed it")));   // clicked twice: asked once
        Assert.Contains("prompts while left alone: 0", a.Log);
        var pin = Last(a, "06-pin-after");
        Assert.Contains("NEWPIN", pin);
        Assert.DoesNotContain("Keep my spot", pin);
    }
}
