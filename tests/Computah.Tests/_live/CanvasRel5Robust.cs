using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 5: the file and the page under real-world conditions. External saves racing the user (mid-drag,
/// mid-text-edit, style panel open, requests waiting in the pause; rapid saves; saves that remove or reorder the very
/// part being worked on; a save that changes nothing), odd files (malformed HTML, no body tag, svg/template/iframe,
/// <style> changes, a linked stylesheet, utility classes, a long page, a few hundred parts), page scripts that rebuild
/// their DOM, a file that disappears/is renamed/is empty for a moment (an editor's atomic save), encodings (BOM,
/// non-Latin, emoji), and scroll/selection/panel stability across morphs. The stand-in agent is round 3's literal
/// agent; the "external" saves are plain file writes (an editor, or the agent working on its own).
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel5Robust
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Mode = "literal", Name = "";
        public int Delay = 300;
        public readonly List<string> Prompts = new(), Log = new(), Hits = new(), Fails = new();
        public int Busy;
        public bool Finished;
        public void Note(string s) { lock (Log) { Log.Add(s); try { File.AppendAllText(Path.Combine(Dir, Name + ".live.txt"), s + "\n"); } catch { } } }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add($"[#{a.Prompts.Count + 1}] summary=\"{text}\"\n{ctx}"); n = a.Prompts.Count; }
            a.Note($"  [prompt #{n} sent] {text}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                var mode = a.Mode;
                try
                {
                    await Task.Delay(a.Delay);
                    var src = File.ReadAllText(a.M.Path); var now = src;
                    var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, {JsonSerializer.Serialize(mode)})");
                    using var jd = JsonDocument.Parse(raw);
                    foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (a.Hits) a.Hits.Add($"#{n} {h.GetString()}");
                    foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n} {mode}] {l.GetString()}");
                    now = jd.RootElement.GetProperty("src").GetString()!;
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    await Task.Delay(250);
                    reply("Done.");
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex.Message); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static async Task Idle(Ag a, int extra = 900)
    {
        await Task.Delay(1700);
        for (int i = 0; i < 80; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    // data-t=words of every marked element (on screen: visible ones, Computah's layer apart)
    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + [...n.textContent.trim().replace(/\\s+/g, ' ')].slice(0, 26).join('')).join(' | '))";
    static Task<string> Screen(CanvasMouse m) => m.Js(Outline + "(document)");
    static Task<string> FileView(CanvasMouse m) { string t; try { t = File.ReadAllText(m.Path); } catch { return Task.FromResult("(no file)"); } return m.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(t) + ", 'text/html'))"); }
    static Task<string> Layer(CanvasMouse m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => ([...n.textContent.trim()].slice(0, 20).join('') || n.innerHTML.slice(0, 30)) + (n.dataset.czOf ? '(lifted)' : '') + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");
    static Task<string> Chips(CanvasMouse m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip', '__cz_place'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Sel(CanvasMouse m) => m.Js("(() => { const s = [...document.querySelectorAll('.__cz_sel')]; return s.length ? s.map(n => (n.getAttribute('data-t') || n.tagName.toLowerCase()) + (n.closest('#__cz_layer') ? '(floating)' : '') + (n.isConnected ? '' : '(detached)')).join(',') : 'none'; })()");
    static Task<string> Ghosts(CanvasMouse m) => m.Js("[...document.querySelectorAll('.__cz_ghost,.__cz_gone')].map(n => (n.getAttribute('data-t') || n.tagName) + (n.classList.contains('__cz_ghost') ? '(ghost)' : '(gone)')).join(',') || 'none'");
    static Task<string> Pending(CanvasMouse m) => m.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> PanelTitle(CanvasMouse m) => m.Js("(() => { const p = document.getElementById('__cz_insp'); return p && p.isConnected ? p.shadowRoot.querySelector('.t').textContent : 'closed'; })()");
    static Task<string> Editing(CanvasMouse m) => m.Js("(() => { const e = document.querySelector('[contenteditable=true]'); return e ? (e.getAttribute('data-t') || e.tagName) + '=' + e.textContent.trim() + (document.activeElement === e ? '(focused)' : '(not focused)') : 'none'; })()");
    static async Task<double> ScrollY(CanvasMouse m) => double.Parse(await m.Js("String(Math.round(scrollY))"));

    static async Task<string> Snap(Ag a, string label)
    {
        var line = $"[{label}]\n   screen:   {await Screen(a.M)}\n   file:     {await FileView(a.M)}\n   sketches: {await Layer(a.M)}\n   selected: {await Sel(a.M)}   ghosts: {await Ghosts(a.M)}   pending: {await Pending(a.M)}   panel: {await PanelTitle(a.M)}   scrollY: {await ScrollY(a.M)}\n   {await Chips(a.M)}";
        a.Note(line);
        await a.M.Shot($"{a.Name}-{label}");
        return line;
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760, Action<string>? before = null)
    {
        Ag? ag = null;
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        CanvasMouse.Run(html, async m =>
        {
            ag = new Ag { M = m, Name = name };
            Wire(ag);
            // like the app (App.cs): a UI error is logged and the app carries on
            System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { ag.Fails.Add("UI ERROR (the app logs it and carries on): " + e.Exception.GetType().Name + ": " + e.Exception.Message); ag.Note("UI ERROR " + e.Exception); e.Handled = true; };
            try { await act(ag); }
            catch (Exception ex) { ag.Fails.Add("TEST ERROR " + ex.Message); ag.Note("TEST ERROR " + ex); }
            ag.Finished = true;
            try { File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path)); } catch { }
            return "";
        }, w, h, before);
        if (!ag!.Finished) ag.Fails.Add("TEST TIMEOUT: the scenario didn't finish in 120 s");
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", ag!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", ag.Fails) +
            "\n\n----- what the literal agent found -----\n" + string.Join("\n", ag.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", ag.Prompts));
        return ag;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // ---------- the hand and the outside world ----------

    static async Task<(double x, double y)> Mid(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h / 2); }
    static async Task Hold(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    /// a press on a card's top padding: the card, not its heading
    static async Task<(double x, double y)> Grab(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + 30, b.y + 4); }
    static async Task Select(CanvasMouse m, string sel) { var p = await Mid(m, sel); await m.Click(p.x, p.y); await Task.Delay(120); }
    static async Task Field(CanvasMouse m, string prop, string value)
    {
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); if (i.select) i.select(); return 'ok'; }})()");
        await m.Type(value);
        await m.Key("Enter", vk: 13);
        await Task.Delay(150);
    }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);

    /// Someone else saves the file (an editor, the agent on its own): the file now says this. Waits for the canvas.
    static async Task Save(Ag a, string html, string what, int wait = 700)
    {
        File.WriteAllText(a.M.Path, html);
        a.Note($"  [external save] {what}");
        await Task.Delay(wait);
    }
    static async Task SaveEdit(Ag a, string from, string to, string what, int wait = 700)
    {
        var src = File.ReadAllText(a.M.Path);
        if (!src.Contains(from)) { a.Note($"  [external save SKIPPED: '{from}' not in the file] {what}"); return; }
        await Save(a, src.Replace(from, to), what, wait);
    }

    /// The screen shows what the file says (the marked parts, in order, with their words) and nothing is left over.
    static async Task Consistent(Ag a, string what)
    {
        var s = await Screen(a.M); var f = await FileView(a.M); var g = await Ghosts(a.M); var l = await Layer(a.M); var p = await Pending(a.M);
        a.Expect(s == f && g == "none" && p == "none" && !l.Contains("(lifted)"), $"{what}: the screen is the file, nothing left over\n      screen: {s}\n      file:   {f}\n      ghosts {g}, pending {p}, layer '{l}'");
    }

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Robust</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; }\n" +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }\n" +
                        ".col{max-width:520px;margin:30px auto;display:flex;flex-direction:column;gap:14px}\n.card{background:#fff;border-radius:10px;padding:12px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px;margin-bottom:4px}\n.card p{font-size:13px;color:#555}\n</style></head>";

    static string Card(string t, string h, string p, string? id = null, string cls = "card") =>
        $"<div class=\"{cls}\"{(id != null ? $" data-cz-id=\"{id}\"" : "")} data-t=\"{t}\"><h3 data-t=\"{t}h\">{h}</h3><p data-t=\"{t}p\">{p}</p></div>\n";
    static string Col(params string[] cards) => Head + "<body>\n<main class=\"col\" data-t=\"col\">\n" + string.Concat(cards) + "</main>\n</body></html>";
    static readonly string C1 = Card("c1", "Alpha", "First card.", "alpha"), C2 = Card("c2", "Beta", "Second card."), C3 = Card("c3", "Gamma", "Third card.", "gamma"),
                           C4 = Card("c4", "Delta", "Fourth card."), C5 = Card("c5", "Epsilon", "Fifth card.", "eps");

    // ---------- A. a save while the user drags, or while a move waits in the pause ----------

    [Fact]
    public void A_saves_racing_a_drag_and_the_pause()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-drag-race", Col(C1, C2, C3, C4, C5), async a =>
        {
            var m = a.M;
            await Snap(a, "0-start");
            // 1. lift Beta, mid-air the agent saves an unrelated change that also shifts the layout (a new card at the top)
            var g = await Grab(m, "[data-t=c2]");
            var c5 = await m.Box("[data-t=c5]");
            await Hold(m, (g.x, g.y), g.x, c5.y - 30);
            await Save(a, Col(Card("c0", "Zero", "A new card from the agent.", "zero"), C1.Replace("Alpha", "Alpha 2"), C2, C3, C4, C5), "a new card at the top + Alpha -> Alpha 2, while Beta is held in the air");
            var midAir = await Layer(m);
            await Snap(a, "1-save-while-holding");
            a.Expect(midAir.Contains("(lifted)"), "the part held in the air is still held after a save: " + midAir);
            // the user aims between Delta and Epsilon as they are now on screen
            var c4b = await m.Box("[data-t=c4]"); var c5b = await m.Box("[data-t=c5]");
            var ty = (c4b.y + c4b.h + c5b.y) / 2;
            await m.Move(g.x, ty, "ctrl", pressed: true); await Task.Delay(150);
            await m.Up(g.x, ty, "ctrl"); await Task.Delay(300);
            await Snap(a, "1b-dropped");
            await Idle(a);
            await Snap(a, "1c-after-agent");
            var order = await FileView(m);
            a.Expect(order.IndexOf("c2=") > order.IndexOf("c4=") && order.IndexOf("c2=") < order.IndexOf("c5=") && order.Contains("c0=") && order.Contains("Alpha 2"),
                     "Beta lands between Delta and Epsilon and the agent's own save (Zero, Alpha 2) is kept: " + order);
            await Consistent(a, "after a drag with a save in the middle");

            // 2. lift Gamma; mid-air the agent's save removes Gamma itself
            var g3 = await Grab(m, "[data-t=c3]");
            await Hold(m, (g3.x, g3.y), g3.x + 40, g3.y + 120);
            var src = File.ReadAllText(m.Path);
            await Save(a, src.Replace(C3, ""), "Gamma removed from the file while the user holds it");
            await Snap(a, "2-gamma-removed-while-held");
            await m.Up(g3.x + 40, g3.y + 120, "ctrl"); await Task.Delay(400);
            await Snap(a, "2b-gamma-dropped");
            var chips = await Chips(m);
            a.Note("   chips after dropping a part the file no longer has: " + chips);
            await Idle(a);
            await Snap(a, "2c-after");
            var s2 = await Screen(m);
            a.Expect(!s2.Contains("c3="), "a part the file removed doesn't come back on screen after the user drops it: " + s2);
            await Consistent(a, "after dropping a part the file removed");

            // 3. a drop, then within the 1.4 s pause an editor reorders the column (Epsilon to the top): the request must name
            //    the right part and the right neighbour
            var d = await Grab(m, "[data-t=c4]"); var c1b = await m.Box("[data-t=c1]"); var c0b = await m.Box("[data-t=c0]");
            await Hold(m, d, d.x, (c0b.y + c0b.h + c1b.y) / 2);
            await m.Up(d.x, (c0b.y + c0b.h + c1b.y) / 2, "ctrl"); await Task.Delay(250);
            await Snap(a, "3-delta-dropped-between-zero-and-alpha");
            src = File.ReadAllText(m.Path);
            var eps = System.Text.RegularExpressions.Regex.Match(src, "<div class=\"card\" data-cz-id=\"eps\"[\\s\\S]*?</div>\n").Value;
            await Save(a, src.Replace(eps, "").Replace("<main class=\"col\" data-t=\"col\">\n", "<main class=\"col\" data-t=\"col\">\n" + eps), "in the pause: Epsilon moved to the top by an editor", 400);
            await Snap(a, "3b-reordered-in-the-pause");
            await Idle(a);
            await Snap(a, "3c-after");
            order = await FileView(m);
            a.Expect(order.IndexOf("c4=") > order.IndexOf("c0=") && order.IndexOf("c4=") < order.IndexOf("c1=") && order.IndexOf("c5=") < order.IndexOf("c0="),
                     "Delta lands between Zero and Alpha as dropped, the editor's reorder (Epsilon first) stays: " + order);
            await Consistent(a, "after a reorder in the pause");

            // 4. the agent inserts a card at the top (its own turn); then the user retypes the heading INSIDE an unchanged,
            //    unnamed card (Beta's): the request must name Beta's heading in the file as it is now
            src = File.ReadAllText(m.Path);
            await Save(a, src.Replace("<main class=\"col\" data-t=\"col\">\n", "<main class=\"col\" data-t=\"col\">\n" + Card("c9", "Nine", "Inserted on top.")), "a new unnamed card inserted at the top");
            var bh = await m.Box("[data-t=c2h]");
            await m.DoubleClick(bh.x + 8, bh.y + bh.h / 2); await Task.Delay(150);
            await m.Type("Beta retitled"); await m.Key("Enter", vk: 13);
            await Idle(a);
            await Snap(a, "4-text-in-unchanged-card-after-insert");
            var f4 = await FileView(m);
            a.Expect(f4.Contains("c2h=Beta retitled") && !f4.Contains("Beta retitledretitled"), "the retyped heading is Beta's in the file (not a neighbour's): " + f4);
            a.Note("   the literal agent: " + string.Join(" ; ", a.Hits.Where(x => x.StartsWith("#" + a.Prompts.Count + " "))));
        });
        Done(a);
    }

    // ---------- B. a save while the user types words or styles a part; rapid saves; a save that changes nothing ----------

    [Fact]
    public void B_saves_racing_text_edit_style_panel_rapid_and_noop()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-edit-race", Col(C1, C2, C3, C4, C5), async a =>
        {
            var m = a.M;
            // 1. mid text edit: a save changes another part and the edited card's paragraph
            var h = await m.Box("[data-t=c1h]");
            await m.DoubleClick(h.x + 8, h.y + h.h / 2); await Task.Delay(150);
            await m.Type("Brand new title");
            await SaveEdit(a, "Second card.", "Second card, edited by the agent.", "Beta's paragraph changed while the user types in Alpha's heading");
            await SaveEdit(a, "First card.", "First card, edited.", "Alpha's own paragraph changed while the user types in Alpha's heading");
            var ed = await Editing(m);
            await Snap(a, "1-saves-while-typing");
            a.Expect(ed.Contains("Brand new title") && ed.Contains("(focused)"), "the words being typed stay, still being edited, after saves elsewhere: " + ed);
            var s = await Screen(m);
            a.Expect(s.Contains("c2p=Second card, edited by") && s.Contains("c1p=First card, edited"), "the saves elsewhere show while typing: " + s);
            await m.Type(" now"); await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Idle(a);
            await Snap(a, "1b-after");
            var f = await FileView(m);
            a.Expect(f.Contains("c1h=Brand new title now") && f.Contains("c1p=First card, edited"), "the typed words reach the file, the agent's save stays: " + f);
            await Consistent(a, "after a text edit with saves in the middle");

            // 2. mid text edit: a save changes the very words being edited
            h = await m.Box("[data-t=c2h]");
            await m.DoubleClick(h.x + 8, h.y + h.h / 2); await Task.Delay(150);
            await m.Type("Beta by the user");
            await SaveEdit(a, ">Beta<", ">Beta from the editor<", "Beta's heading changed in the file while the user retypes it");
            ed = await Editing(m);
            a.Note("   while editing after the save of the same heading: " + ed);
            await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Snap(a, "2-same-words-saved-while-typing");
            await Idle(a);
            await Snap(a, "2b-after");
            f = await FileView(m);
            var again = await m.Js("(document.getElementById('__cz_again') || {}).textContent || ''");
            a.Note("   the user's words vs the file's after the turn: " + f);
            var s2 = await Screen(m);
            a.Expect(s2.Contains("c2h=" + System.Text.RegularExpressions.Regex.Match(f, @"c2h=([^|]*)").Groups[1].Value.Trim()), "the screen shows Beta's heading as the file has it (no drift): screen " + s2 + " || file " + f);
            a.Note("   chip: " + again);
            await Consistent(a, "after a same-part save during a text edit");
            // (the next steps start in sync: one more save of that heading)
            var cur = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(m.Path), "<h3 data-t=\"c2h\">([^<]*)</h3>").Value;
            await SaveEdit(a, cur, "<h3 data-t=\"c2h\">Beta</h3>", "resync Beta's heading");

            // 3. the style panel is open on Gamma; a style change waits; saves change Gamma's class and Delta's words
            await Select(m, "[data-t=c3p]");
            var c3 = await m.Box("[data-t=c3]"); await m.Click(c3.x + c3.w - 6, c3.y + 4); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var t0 = await PanelTitle(m); var sel0 = await Sel(m);
            await Field(m, "font-size", "22px");
            await SaveEdit(a, "data-cz-id=\"gamma\"", "data-cz-id=\"gamma\" title=\"g\"", "Gamma gets an attribute (panel open)", 400);
            await SaveEdit(a, "Fourth card.", "Fourth card, edited.", "Delta's words (panel open)", 400);
            var t1 = await PanelTitle(m); var sel1 = await Sel(m);
            await Snap(a, "3-saves-while-panel-open");
            a.Expect(t1 == t0 && sel1 == sel0 && t0 != "closed", $"the open panel and the selection stay on Gamma across saves: panel '{t0}' -> '{t1}', selected {sel0} -> {sel1}");
            await Idle(a);
            var t2 = await PanelTitle(m); var sel2 = await Sel(m);
            await Snap(a, "3b-after-agent");
            a.Expect(t2 == t0 && sel2 == sel0, $"after the agent's turn the panel and selection are still on Gamma: panel '{t2}', selected {sel2}");
            var fs = await m.Js("getComputedStyle(document.querySelector('[data-t=c3]')).fontSize");
            var ttl = await m.Js("document.querySelector('[data-t=c3]').title");
            a.Expect(ttl == "g", "the save to Gamma while its style waited shows after the turn (title=g): '" + ttl + "'");
            a.Expect(fs == "22px", "Gamma's font size is 22px after the turn: " + fs);
            await Esc(m); await Esc(m);
            await Consistent(a, "after a style change with saves in the middle");

            // 4. a burst of saves (an editor's autosave, a formatter): the page ends on the last one, nothing doubled
            var baseSrc = File.ReadAllText(m.Path);
            var sw = Stopwatch.StartNew();
            for (int i = 1; i <= 6; i++) { File.WriteAllText(m.Path, baseSrc.Replace("Epsilon", "Epsilon v" + i)); await Task.Delay(i % 2 == 0 ? 60 : 220); }
            a.Note($"  [external save] 6 saves of Epsilon v1..v6 in {sw.ElapsedMilliseconds} ms");
            await Task.Delay(900);
            await Snap(a, "4-burst-of-saves");
            s = await Screen(m);
            a.Expect(s.Contains("c5h=Epsilon v6") && s.Split("c5=").Length == 2, "after a burst of saves the page shows the last one, once: " + s);
            // 5. a save that changes nothing (same text written again, a touch): nothing glows, nothing moves
            var flashBefore = await m.Js("String(document.querySelectorAll('.__cz_flash').length)");
            await Task.Delay(1500);
            var src = File.ReadAllText(m.Path);
            File.WriteAllText(m.Path, src); File.SetLastWriteTimeUtc(m.Path, DateTime.UtcNow);
            await Task.Delay(250);
            var flashAfter = await m.Js("String(document.querySelectorAll('.__cz_flash').length)");
            a.Expect(flashAfter == "0", $"a save that changes nothing makes nothing glow ({flashBefore} -> {flashAfter})");
            // the same text with Windows line ends (an editor's setting): nothing changed for the person
            File.WriteAllText(m.Path, src.Replace("\r\n", "\n").Replace("\n", "\r\n")); await Task.Delay(250);
            var flashCrlf = await m.Js("String(document.querySelectorAll('.__cz_flash').length)");
            await Snap(a, "5-noop-saves");
            a.Note($"   glowing after a CRLF-only save: {flashCrlf}");
            await Consistent(a, "after no-op saves");
        });
        Done(a);
    }

    // ---------- C. odd files ----------

    [Fact]
    public void C_odd_files_malformed_bodyless_trailing_svg_template_iframe()
    {
        if (!CanvasMouse.Live) return;
        // 1. malformed: unclosed <p>, a stray </div>, an unclosed <span>
        var bad = Head + "<body>\n<main class=\"col\" data-t=\"col\">\n<div class=\"card\" data-t=\"m1\"><h3 data-t=\"m1h\">Loose</h3><p data-t=\"m1p\">no end tag\n<p data-t=\"m1q\">another one\n</div></div>\n" +
                  "<div class=\"card\" data-t=\"m2\"><h3 data-t=\"m2h\">Stray</h3><span data-t=\"m2s\">open span</div>\n" + Card("m3", "Fine", "A proper card.") + "</main>\n</body></html>";
        var a = Scenario("C1-malformed", bad, async a =>
        {
            var m = a.M;
            await Snap(a, "0-start");
            await Consistent(a, "a malformed file opens as the browser parses it");
            await SaveEdit(a, "no end tag", "no end tag, edited", "an edit inside the malformed part");
            await SaveEdit(a, "A proper card.", "A proper card, edited.", "an edit after the malformed parts");
            await Snap(a, "1-after-saves");
            await Consistent(a, "after saves to a malformed file");
            // a move of the proper card to the top
            // the lifted card's middle in the gap between Loose and Stray (the drop goes by the part's middle)
            var g = await Grab(m, "[data-t=m3]"); var t = await m.Box("[data-t=m1]"); var t2 = await m.Box("[data-t=m2]"); var me = await m.Box("[data-t=m3]");
            var y = (t.y + t.h + t2.y) / 2 - me.h / 2 + 4;
            await Hold(m, g, g.x, y); await m.Up(g.x, y, "ctrl"); await Task.Delay(300);
            await Idle(a);
            await Snap(a, "2-moved");
            var f = await FileView(m);
            a.Expect(f.IndexOf("m3=") > f.IndexOf("m1q=") && f.IndexOf("m3=") < f.IndexOf("m2="), "the proper card moved between Loose and Stray in the file: " + f);
            await Consistent(a, "after a move in a malformed file");
        });
        // 2. no <html>/<head>/<body> tags at all, then a save that drops optional end tags, then one with a comment after </html>
        var bare = "<!doctype html>\n<meta charset=\"utf-8\"><title>Bare</title>\n<h1 data-t=\"h\">Bare page</h1>\n<p data-t=\"p\">No body tag here.</p>\n<p data-t=\"q\">Second.</p>\n";
        var b = Scenario("C2-bodyless", bare, async a =>
        {
            var m = a.M;
            await Snap(a, "0-start");
            await SaveEdit(a, "No body tag here.", "No body tag, edited.", "an edit in a page with no body tag");
            await Snap(a, "1-edited");
            a.Expect((await Screen(m)).Contains("p=No body tag, edited."), "a page with no body tag follows saves: " + await Screen(m));
            // the user edits words: the request must be doable
            var h = await m.Box("[data-t=q]"); await m.DoubleClick(h.x + 8, h.y + h.h / 2); await Task.Delay(150);
            await m.Type("Second, by the user"); await m.Key("Enter", vk: 13);
            await Idle(a);
            await Snap(a, "2-user-edit");
            await Consistent(a, "after a user edit in a page with no body tag");
        });
        var withEnd = Col(C1, C2, C3);
        var c = Scenario("C3-trailing", withEnd, async a =>
        {
            var m = a.M;
            // an editor/tool appends a comment after </html>
            await Save(a, File.ReadAllText(m.Path).Replace("Alpha", "Alpha after-comment") + "\n<!-- saved by a formatter -->\n", "Alpha changed + a comment after </html>", 900);
            await Snap(a, "1-comment-after-html");
            var s = await Screen(m);
            a.Expect(s.Contains("Alpha after-comment"), "a save with a comment after </html> shows: " + s);
            // an agent rewrites the page without the optional </body></html>
            var src = File.ReadAllText(m.Path);
            src = src.Replace("<!-- saved by a formatter -->", "").Replace("</body></html>", "").Replace("Beta", "Beta no-end-tags");
            await Save(a, src, "Beta changed, optional </body></html> left out", 900);
            await Snap(a, "2-no-end-tags");
            s = await Screen(m);
            a.Expect(s.Contains("Beta no-end-tags"), "a save that leaves out the optional </body></html> shows: " + s);
            // a script block after </html> (some generators do it)
            await Save(a, File.ReadAllText(m.Path).Replace("Gamma", "Gamma last") + "</body></html>\n<script>/* analytics */</script>\n", "Gamma changed + a script after </html>", 1200);
            await Snap(a, "3-script-after-html");
            s = await Screen(m);
            a.Expect(s.Contains("Gamma last"), "a save with a script after </html> shows: " + s);
        });
        // 4. svg, template, iframe srcdoc
        var rich = Head + "<body>\n<main class=\"col\" data-t=\"col\">\n<div class=\"card\" data-t=\"art\"><svg data-t=\"svg\" width=\"120\" height=\"60\" viewBox=\"0 0 120 60\"><circle data-t=\"dot\" cx=\"30\" cy=\"30\" r=\"20\" fill=\"red\"/><text x=\"60\" y=\"35\">logo</text></svg></div>\n" +
                   "<template id=\"row\"><li class=\"row\">template row v1</li></template>\n" +
                   "<iframe data-t=\"fr\" srcdoc=\"&lt;p&gt;frame old&lt;/p&gt;\" style=\"height:60px;border:1px solid #ccc\"></iframe>\n" + Card("t1", "After", "After the odd parts.") + "</main>\n</body></html>";
        var d = Scenario("C4-svg-template-iframe", rich, async a =>
        {
            var m = a.M;
            await Snap(a, "0-start");
            var src = File.ReadAllText(m.Path)
                .Replace("fill=\"red\"/>", "fill=\"blue\"/><rect data-t=\"box\" x=\"90\" y=\"10\" width=\"20\" height=\"20\" fill=\"green\"/>")
                .Replace("template row v1", "template row v2").Replace("frame old", "frame new");
            await Save(a, src, "svg circle red->blue + a new <rect>, template v2, iframe srcdoc changed", 1200);
            await Snap(a, "1-after-save");
            var dot = await m.Js("getComputedStyle(document.querySelector('[data-t=dot]')).fill");
            var rect = await m.Js("(() => { const r = document.querySelector('[data-t=box]'); return r ? r.namespaceURI + ' ' + r.getBoundingClientRect().width : 'missing'; })()");
            var tpl = await m.Js("document.getElementById('row').content.textContent.trim()");
            var fr = await m.Js("(() => { try { return document.querySelector('iframe').contentDocument.body.textContent.trim(); } catch (e) { return 'err ' + e.message; } })()");
            a.Note($"   circle fill {dot}; rect {rect}; template '{tpl}'; iframe '{fr}'");
            a.Expect(dot.Contains("0, 0, 255"), "the svg circle turned blue: " + dot);
            a.Expect(rect.StartsWith("http://www.w3.org/2000/svg") && !rect.EndsWith(" 0"), "the new <rect> is a real SVG element, drawn: " + rect);
            a.Expect(tpl == "template row v2", "the template's content follows the file: " + tpl);
            a.Expect(fr == "frame new", "the iframe's srcdoc follows the file: " + fr);
            // a drag of the card after them to the top still works
            var g = await Grab(m, "[data-t=t1]"); var t = await m.Box("[data-t=art]");
            await Hold(m, g, g.x, t.y - 6); await m.Up(g.x, t.y - 6, "ctrl"); await Task.Delay(300);
            await Idle(a);
            await Snap(a, "2-moved");
            var f = await FileView(m);
            a.Expect(f.IndexOf("t1=") < f.IndexOf("art="), "the card moved above the svg card: " + f);
            await Consistent(a, "after a move on a page with svg/template/iframe");
        });
        Done(a); Done(b); Done(c); Done(d);
    }

    // ---------- D. styles: <style> changes, a linked stylesheet, utility classes ----------

    [Fact]
    public void D_styles_inline_linked_and_utility_classes()
    {
        if (!CanvasMouse.Live) return;
        string? css = null;
        var page = Head.Replace("</style></head>", "</style><link rel=\"stylesheet\" href=\"CSSNAME\"></head>") + "<body>\n<main class=\"col\" data-t=\"col\">\n" +
                   "<div class=\"card tile\" data-t=\"k1\"><h3 data-t=\"k1h\">Linked</h3><p data-t=\"k1p\">Styled by a linked sheet.</p></div>\n" + C2 + "</main>\n</body></html>";
        var a = Scenario("D1-styles", page, async a =>
        {
            var m = a.M;
            await Snap(a, "0-start");
            var bg0 = await m.Js("getComputedStyle(document.querySelector('[data-t=k1]')).backgroundColor");
            a.Note("   linked sheet applied at start: " + bg0);
            // 1. the <style> block changes
            await SaveEdit(a, ".card{background:#fff;", ".card{background:#fef3c7;", "the <style> block: .card background -> #fef3c7");
            var bg1 = await m.Js("getComputedStyle(document.querySelector('[data-t=c2]')).backgroundColor");
            a.Expect(bg1 == "rgb(254, 243, 199)", "a change in the page's <style> shows: " + bg1);
            // 2. the linked stylesheet changes (the agent keeps its CSS in its own file)
            File.WriteAllText(css!, ".tile{background:rgb(220, 252, 231) !important;border:3px solid rgb(22, 163, 74)}");
            a.Note("  [external save] the linked stylesheet: .tile green with a border");
            await Task.Delay(1500);
            var bg2 = await m.Js("getComputedStyle(document.querySelector('[data-t=k1]')).backgroundColor");
            await Snap(a, "2-linked-sheet-changed");
            a.Expect(bg2 == "rgb(220, 252, 231)", "a change in the page's linked stylesheet shows on the canvas: background " + bg2);
            // 3. the style panel + Tab on a part styled by the linked sheet: is the shared rule named?
            await Select(m, "[data-t=k1h]");
            var k1 = await m.Box("[data-t=k1]"); await m.Click(k1.x + k1.w - 6, k1.y + 4); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            await Field(m, "padding", "30px");
            var status = await m.Js("(document.getElementById('__cz_status') || {}).textContent || ''");
            a.Note("   status after a padding change on the linked-sheet tile: " + status);
            await Esc(m); await Esc(m);
            await Idle(a);
            await Snap(a, "3-padding");
            var pad = await m.Js("getComputedStyle(document.querySelector('[data-t=k1]')).paddingTop");
            a.Expect(pad == "30px", "the padding asked is the padding shown after the turn: " + pad);
        }, before: p =>
        {
            css = Path.ChangeExtension(p, ".css");
            File.WriteAllText(css, ".tile{background:rgb(224, 231, 255) !important}");
            File.WriteAllText(p, File.ReadAllText(p).Replace("CSSNAME", Path.GetFileName(css)));
        });
        // utility classes (Tailwind-like, written in a <style>)
        var util = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Util</title><style>*{box-sizing:border-box;margin:0}\n.p-4{padding:16px}.p-2{padding:8px}.bg-white{background:#fff}.rounded-lg{border-radius:8px}.shadow{box-shadow:0 1px 3px #0002}.text-sm{font-size:14px}.text-lg{font-size:18px}.font-bold{font-weight:700}.flex{display:flex}.flex-col{flex-direction:column}.gap-3{gap:12px}.mx-auto{margin-left:auto;margin-right:auto}.max-w-md{max-width:28rem}.mt-6{margin-top:24px}.text-gray-600{color:#4b5563}\n</style></head>" +
                   "<body class=\"bg-gray-50\">\n<div class=\"flex flex-col gap-3 max-w-md mx-auto mt-6\" data-t=\"wrap\">\n" +
                   string.Concat(Enumerable.Range(1, 4).Select(i => $"<div class=\"p-4 bg-white rounded-lg shadow\" data-t=\"u{i}\"><h3 class=\"text-lg font-bold\" data-t=\"u{i}h\">Item {i}</h3><p class=\"text-sm text-gray-600\" data-t=\"u{i}p\">Utility styled text {i}.</p></div>\n")) +
                   "</div>\n</body></html>";
        var b = Scenario("D2-utility", util, async a =>
        {
            var m = a.M;
            // font size of one item's paragraph (a utility class shared by all four)
            await Select(m, "[data-t=u2p]");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            await Field(m, "font-size", "17px");
            var status = await m.Js("(document.getElementById('__cz_status') || {}).textContent || ''");
            a.Note("   status: " + status);
            await Esc(m); await Esc(m);
            await Idle(a);
            await Snap(a, "1-font-size-on-a-utility-part");
            var fs = await m.Js("[1,2,3,4].map(i => getComputedStyle(document.querySelector('[data-t=u' + i + 'p]')).fontSize).join(',')");
            a.Expect(fs == "14px,17px,14px,14px", "only the part styled changes, the shared utility class isn't changed for all: " + fs);
            // a move inside the utility flex column
            var g = await Grab(m, "[data-t=u4]"); var t = await m.Box("[data-t=u1]");
            await Hold(m, g, g.x, t.y - 6); await m.Up(g.x, t.y - 6, "ctrl"); await Task.Delay(300);
            await Idle(a);
            await Snap(a, "2-moved");
            var f = await FileView(m);
            a.Expect(f.IndexOf("u4=") < f.IndexOf("u1="), "Item 4 moved to the top: " + f);
            await Consistent(a, "utility-class page after a style and a move");
            a.Note("   prompts:\n" + string.Join("\n", a.Prompts.Select(p => p.Split('\n').FirstOrDefault(l => l.Contains("font-size")) ?? "")));
        });
        Done(a); Done(b);
    }

    // ---------- E. a long page and a few hundred parts: scroll kept, responsive ----------

    [Fact]
    public void E_long_page_scroll_and_many_parts_speed()
    {
        if (!CanvasMouse.Live) return;
        var longPage = Col(Enumerable.Range(1, 60).Select(i => Card("s" + i, "Section " + i, "Body of section " + i + ".", i % 3 == 0 ? "sec" + i : null)).ToArray());
        var a = Scenario("E1-long-page", longPage, async a =>
        {
            var m = a.M;
            await m.Js("(scrollTo(0, 3000), 'ok')"); await Task.Delay(300);
            var target = await m.Js("(() => { const n = [...document.querySelectorAll('[data-t^=s]')].filter(x => /^s\\d+$/.test(x.dataset.t)).find(x => x.getBoundingClientRect().top > 200); return n.dataset.t; })()");
            await Select(m, $"[data-t={target}]");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var y0 = await ScrollY(m); var top0 = (await m.Box($"[data-t={target}]")).y; var p0 = await PanelTitle(m);
            await Snap(a, "0-scrolled-selected-panel");
            // (a) a change far above the view that adds height (a paragraph appended to Section 2)
            await SaveEdit(a, "Body of section 2.</p>", "Body of section 2.</p><p data-t=\"extra\" style=\"height:240px\">A tall addition far above.</p>", "240 px added far above the view");
            var top1 = (await m.Box($"[data-t={target}]")).y; var y1 = await ScrollY(m);
            await Snap(a, "1-added-above");
            a.Expect(Math.Abs(top1 - top0) < 4, $"what the user looks at stays put when the file grows above it: {target} at {top0} -> {top1} (scrollY {y0} -> {y1})");
            // (b) a change to the selected part's own words
            await SaveEdit(a, $">Body of section {target[1..]}.<", $">Body of section {target[1..]}, rewritten by the agent.<", "the selected part's words");
            var top2 = (await m.Box($"[data-t={target}]")).y; var sel2 = await Sel(m); var p2 = await PanelTitle(m);
            await Snap(a, "2-selected-part-changed");
            a.Expect(Math.Abs(top2 - top0) < 4 && sel2 == target && p2 == p0, $"after a save to the selected part: still in view at {top2}, selected {sel2}, panel '{p2}' (was '{p0}')");
            // (c) a part removed above the view
            await SaveEdit(a, Card("s5", "Section 5", "Body of section 5."), "", "Section 5 removed above the view");
            var top3 = (await m.Box($"[data-t={target}]")).y;
            await Snap(a, "3-removed-above");
            a.Expect(Math.Abs(top3 - top0) < 4, $"a removal above the view doesn't jump the page: {target} at {top0} -> {top3}");
            // (d) a style change waits in the pause and the agent's save lands: scroll kept through settle
            await Field(m, "padding", "24px");
            await Idle(a);
            var top4 = (await m.Box($"[data-t={target}]")).y; var sel4 = await Sel(m); var p4 = await PanelTitle(m);
            await Snap(a, "4-after-own-request");
            a.Expect(Math.Abs(top4 - top0) < 30 && sel4 == target && p4 == p0, $"after the user's own request and the agent's save: {target} at {top4} (was {top0}), selected {sel4}, panel '{p4}'");
        });
        // a few hundred parts: a morph and a drag stay quick
        var many = Head.Replace(".col{max-width:520px;", ".grid{display:grid;grid-template-columns:repeat(6,1fr);gap:8px;padding:12px}.col{max-width:520px;") + "<body>\n<div class=\"grid\" data-t=\"grid\">\n" +
                   string.Concat(Enumerable.Range(1, 360).Select(i => Card("g" + i, "Tile " + i, "Text " + i + ".", i % 2 == 0 ? "t" + i : null))) + "</div>\n</body></html>";
        var b = Scenario("E2-many-parts", many, async a =>
        {
            var m = a.M;
            await m.Js("(window.__lt = [], new PerformanceObserver(l => l.getEntries().forEach(e => window.__lt.push(Math.round(e.duration)))).observe({ type: 'longtask', buffered: false }), 'ok')");
            // morph timing: the canvas's own morph of a one-word change
            var src = File.ReadAllText(m.Path);
            var ms = await m.Js($"(() => {{ const t = performance.now(); __czApi.morph({JsonSerializer.Serialize(src.Replace("Tile 200<", "Tile 200 x<"))}); return String(Math.round(performance.now() - t)); }})()");
            await m.Js($"(__czApi.morph({JsonSerializer.Serialize(src)}), 'ok')");
            a.Note($"   morph of a one-word change in 360 cards: {ms} ms");
            // save -> on screen
            var sw = Stopwatch.StartNew();
            File.WriteAllText(m.Path, src.Replace("Tile 7<", "Tile 7 saved<"));
            for (int i = 0; i < 60 && !(await m.Js("document.querySelector('[data-t=g7h]').textContent")).Contains("saved"); i++) await Task.Delay(25);
            var saveMs = sw.ElapsedMilliseconds;
            a.Note($"   a save to the screen: {saveMs} ms (150 ms of it is the watcher's debounce)");
            // a drag across the grid
            var g = await Grab(m, "[data-t=g8]"); var t = await Mid(m, "[data-t=g26]");
            sw.Restart();
            await m.Move(g.x, g.y); await m.Down(g.x, g.y, "ctrl");
            var moves = new List<long>();
            for (int i = 1; i <= 20; i++) { var s1 = Stopwatch.StartNew(); await m.Move(g.x + (t.x - g.x) * i / 20, g.y + (t.y - g.y) * i / 20, "ctrl", pressed: true); await m.Js("1"); moves.Add(s1.ElapsedMilliseconds); }
            await m.Up(t.x, t.y, "ctrl"); await Task.Delay(300);
            var lt = await m.Js("JSON.stringify(window.__lt)");
            a.Note($"   drag: per move (dispatch + round trip) {string.Join(",", moves)} ms; long tasks during morph+drag: {lt}");
            await Snap(a, "1-dragged");
            a.Expect(int.Parse(ms) < 120, $"a morph of 360 parts takes under 120 ms: {ms} ms");
            var sorted = moves.OrderBy(x => x).ToList();
            a.Expect(sorted[sorted.Count / 2] < 40 && sorted[^1] < 250, $"drag steps stay quick on 360 parts: median {sorted[sorted.Count / 2]} ms, worst {sorted[^1]} ms (the lift itself)");
            await Idle(a);
            await Snap(a, "2-after");
            await Consistent(a, "360 parts after a drag");
        }, 1200, 800);
        Done(a); Done(b);
    }

    // ---------- F. page scripts that rebuild their DOM ----------

    const string AppHead = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Live</title><style>*{box-sizing:border-box;margin:0}body{font:15px Segoe UI,sans-serif;padding:24px;background:#f6f7fb}" +
                           "ul{list-style:none;padding:0;display:flex;flex-direction:column;gap:8px;max-width:420px}li{background:#fff;padding:10px;border-radius:8px}.big li{font-size:18px}.sp{height:1400px}</style></head>";
    static string App(string h1 = "Live list", string ulAttr = "", string tail = "") => AppHead + "<body>\n<h1 data-t=\"h\">" + h1 + "</h1>\n<p data-t=\"note\">The list below is drawn by the page's script.</p>\n" +
        "<ul id=\"list\" data-t=\"list\"" + ulAttr + "><li>Placeholder A</li><li>Placeholder B</li></ul>\n<button id=\"add\" data-t=\"add\">Add</button> <span id=\"clock\" data-t=\"clock\">0</span>\n" +
        "<div class=\"sp\" data-t=\"spacer\"></div>\n<p data-t=\"end\">End of the page.</p>" + tail + "\n" +
        "<script>\nconst items = ['One', 'Two', 'Three'];\nlet tick = 0;\nfunction render() { document.getElementById('list').innerHTML = items.map(x => '<li data-t=\"i-' + x + '\">' + x + ' <small>' + tick + '</small></li>').join(''); }\n" +
        "render();\ndocument.getElementById('add').addEventListener('click', () => { items.push('Item ' + (items.length + 1)); render(); });\n" +
        "setInterval(() => { tick++; document.getElementById('clock').textContent = tick; if (window.__live) render(); }, 400);\n</script>\n</body></html>";

    [Fact]
    public void F_page_scripts_rebuild_their_dom()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-script-dom", App(), async a =>
        {
            var m = a.M;
            if ((await m.Js("document.getElementById('__cz_mode').textContent")).Contains("Using")) { await m.Click(600, 40); await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200); }
            var items0 = await m.Js("[...document.querySelectorAll('#list li')].map(l => l.textContent.trim()).join(',')");
            await Snap(a, "0-start");
            a.Note("   list at start: " + items0);
            // 1. the agent changes the heading: the script-drawn list stays as the script drew it
            await SaveEdit(a, ">Live list<", ">Live list (renamed)<", "the heading's words");
            var items1 = await m.Js("[...document.querySelectorAll('#list li')].map(l => l.textContent.trim()).join(',')");
            await Snap(a, "1-heading-saved");
            a.Expect(items1 == items0, $"a save elsewhere leaves the script-drawn list alone: {items0} -> {items1}");
            // 2. the agent changes the list element itself (a class): the placeholders mustn't come back beside the drawn items
            await SaveEdit(a, "data-t=\"list\">", "data-t=\"list\" class=\"big\">", "the list gets class=big", 900);
            var items2 = await m.Js("[...document.querySelectorAll('#list li')].map(l => l.textContent.trim()).join(',')");
            var big = await m.Js("document.getElementById('list').className");
            await Snap(a, "2-list-class-saved");
            a.Note($"   list after the class save: '{items2}' class '{big}'");
            a.Expect(!items2.Contains("Placeholder") && items2.Split(',').Length == 3 && big.Contains("big"),
                     $"the list's own change lands and the file's placeholder items don't come back next to the script's items: '{items2}' class '{big}'");
            // 3. the user selects a drawn item and styles it; while the change waits, the page redraws the list (new data)
            await Select(m, "[data-t=i-Two]");
            var s0 = await Sel(m);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var p0 = await PanelTitle(m);
            if (p0 != "closed") await Field(m, "font-size", "20px");
            var pend0 = await Pending(m);
            await m.Js("(items.push('Four'), render(), 'ok')"); await Task.Delay(200);
            var s1 = await Sel(m); var p1 = await PanelTitle(m); var pend1 = await Pending(m);
            await Snap(a, "3-redrawn-while-style-waits");
            a.Note($"   selected {s0}, panel '{p0}', pending {pend0} -> after the page redrew the list: selected {s1}, panel '{p1}', pending {pend1}");
            a.Expect(!(p1 != "closed" && s1 == "none"), $"after the page redraws the item being styled, the panel isn't left open on nothing: selected {s1}, panel '{p1}'");
            // the live redraw: clicking an item of a list redrawn every 400 ms
            await Esc(m); await Esc(m);
            await Idle(a);
            await Snap(a, "3b-after");
            var stuck = await m.Js("String([...document.querySelectorAll('[data-cz-pending]')].length)");
            a.Expect(stuck == "0", "nothing is left waiting (violet) after the turn: " + stuck);
            a.Note("   chips after the turn: " + await Chips(m));
            await m.Js("(window.__live = true, 'ok')"); await Task.Delay(500);
            await Select(m, "[data-t=i-One]"); var sl0 = await Sel(m); await Task.Delay(900); var sl1 = await Sel(m);
            a.Note($"   a list redrawn every 400 ms: a click selects {sl0}, a second later {sl1}");
            await m.Js("(window.__live = false, 'ok')"); await Esc(m);
            // 4. scrolled down, the agent removes a part of the page (the canvas reloads an app page): the scroll and the mode stay
            await m.Js("(scrollTo(0, 900), 'ok')"); await Task.Delay(300);
            var y0 = await ScrollY(m);
            await SaveEdit(a, "<p data-t=\"note\">The list below is drawn by the page's script.</p>\n", "", "the note paragraph removed (an app page: the canvas reloads)", 2000);
            var y1 = await ScrollY(m); var md = await m.Js("document.getElementById('__cz_mode').textContent");
            await Snap(a, "4-after-removal-reload");
            a.Expect(Math.Abs(y1 - y0) < 60, $"the scroll position is kept when the agent's removal reloads an app page: {y0} -> {y1}");
            a.Expect(md.Contains("Shaping"), "still shaping: " + md);
            // 5. the agent changes the script (the canvas must reload): scroll again
            await m.Js("(scrollTo(0, 900), 'ok')"); await Task.Delay(300); y1 = await ScrollY(m);
            await SaveEdit(a, "const items = ['One', 'Two', 'Three'];", "const items = ['One', 'Two', 'Three', 'Four'];", "the script's data changed (reload)", 2000);
            var y2 = await ScrollY(m); var items5 = await m.Js("[...document.querySelectorAll('#list li')].map(l => l.textContent.trim()).join(',')");
            await Snap(a, "5-after-script-change");
            a.Note($"   after the script change: scrollY {y2}, list '{items5}'");
            a.Expect(Math.Abs(y2 - y1) < 60, $"the scroll position is kept when a script change reloads the page: {y1} -> {y2}");
        });
        Done(a);
    }

    // ---------- G. the file gone for a moment, renamed into place, empty; encodings ----------

    [Fact]
    public void G_atomic_saves_empty_moments_and_encodings()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("G1-atomic", Col(C1, C2, C3), async a =>
        {
            var m = a.M;
            // 1. write a temp file, delete the page, rename the temp into place (vim/many editors)
            var src = File.ReadAllText(m.Path);
            var tmp = m.Path + ".tmp1";
            File.WriteAllText(tmp, src.Replace("Alpha", "Alpha renamed-in"));
            File.Delete(m.Path); await Task.Delay(120);
            File.Move(tmp, m.Path);
            a.Note("  [external save] temp + delete + rename into place");
            await Task.Delay(900);
            await Snap(a, "1-rename-into-place");
            var s = await Screen(m);
            a.Expect(s.Contains("Alpha renamed-in"), "a save by rename into place shows: " + s);
            // 2. File.Replace-like: move over the existing file
            src = File.ReadAllText(m.Path);
            File.WriteAllText(tmp, src.Replace("Beta", "Beta moved-over"));
            File.Move(tmp, m.Path, true);
            a.Note("  [external save] temp moved over the page");
            await Task.Delay(900);
            s = await Screen(m);
            a.Expect(s.Contains("Beta moved-over"), "a save by moving a temp over the page shows: " + s);
            // 3. the page is missing for 1.5 s, then comes back changed
            src = File.ReadAllText(m.Path);
            File.Delete(m.Path); await Task.Delay(1500);
            var during = await Screen(m);
            await Snap(a, "3-file-missing");
            a.Expect(during.Contains("c1=") && during.Contains("c3="), "while the file is missing the page stays as it was: " + during);
            File.WriteAllText(m.Path, src.Replace("Gamma", "Gamma is back"));
            await Task.Delay(900);
            s = await Screen(m);
            a.Expect(s.Contains("Gamma is back"), "the file coming back shows: " + s);
            // 4. empty for a moment (truncate, then the content 400 ms later)
            src = File.ReadAllText(m.Path);
            File.WriteAllText(m.Path, ""); await Task.Delay(450);
            var blank = await m.Js("String(!!document.getElementById('__cz_blank'))"); var emptyScreen = await Screen(m);
            await Snap(a, "4-file-empty-for-a-moment");
            File.WriteAllText(m.Path, src.Replace("Gamma is back", "Gamma after empty"));
            await Task.Delay(900);
            s = await Screen(m);
            a.Expect(blank == "false" && emptyScreen.Contains("c1="), $"an empty file for a moment doesn't blank the page: blank form {blank}, screen '{emptyScreen}'");
            a.Expect(s.Contains("Gamma after empty"), "after the empty moment the page follows: " + s);
            // 5. the user's Ctrl+Z after these outside saves: one step back is the last save, never an empty page
            await m.Click(900, 700);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(700);
            var u1 = await Screen(m); var f1 = File.ReadAllText(m.Path).Length;
            await Snap(a, "5-ctrl-z-after-outside-saves");
            a.Note("   after one Ctrl+Z: " + u1 + " (file " + f1 + " chars)");
            a.Expect(u1.Contains("c1=") && f1 > 100, "Ctrl+Z after an outside save never lands on the empty moment: " + u1);
            await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(700);
            a.Expect((await Screen(m)).Contains("Gamma after empty"), "Ctrl+Y brings it back: " + await Screen(m));
        });
        // a page without </html> (bodyless) empty for a moment
        var bare = "<!doctype html>\n<meta charset=\"utf-8\"><title>Bare</title>\n<h1 data-t=\"h\">Bare page</h1>\n<p data-t=\"p\">Text.</p>\n";
        var b = Scenario("G2-bare-empty", bare, async a =>
        {
            var m = a.M;
            var src = File.ReadAllText(m.Path);
            File.WriteAllText(m.Path, ""); await Task.Delay(450);
            var blank = await m.Js("String(!!document.getElementById('__cz_blank'))"); var sc = await Screen(m);
            await Snap(a, "1-empty-moment");
            File.WriteAllText(m.Path, src.Replace("Text.", "Text again.")); await Task.Delay(900);
            await Snap(a, "2-back");
            a.Expect(blank == "false" && sc.Contains("h="), $"an empty moment of a page without </html> doesn't blank it (the 'What should this page be?' prompt): blank {blank}, screen '{sc}'");
            a.Expect((await Screen(m)).Contains("Text again."), "then it follows: " + await Screen(m));
        });
        Done(a); Done(b);
    }

    [Fact]
    public void G3_encodings_bom_non_latin_emoji()
    {
        if (!CanvasMouse.Live) return;
        // encodings: BOM, Arabic, Chinese, emoji
        var intl = Col(Card("e1", "🚀 Launch day", "Ready to go 🎉.", "launch"), Card("e2", "مرحبا بالعالم", "نص عربي قصير.", null), Card("e3", "你好，世界", "中文段落。", "zh"));
        var c = Scenario("G3-encoding", intl, async a =>
        {
            var m = a.M;
            a.Note("   started; __czApi: " + await m.Js("typeof __czApi") + "; title: " + await m.Js("document.title"));
            a.Note("   screen: " + await Screen(m));
            await Snap(a, "0-start");
            await Consistent(a, "a UTF-8 file with a BOM opens with its words");
            // an outside save that keeps the BOM
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace("中文段落。", "中文段落，已更新。"), new UTF8Encoding(true));
            await Task.Delay(800);
            a.Expect((await Screen(m)).Contains("已更新"), "a BOM save with Chinese shows: " + await Screen(m));
            // the user edits the emoji heading and the Arabic heading
            var h = await m.Box("[data-t=e1h]"); await m.DoubleClick(h.x + 8, h.y + h.h / 2); await Task.Delay(150);
            await m.Type("🛸 Lift-off ✨"); await m.Key("Enter", vk: 13);
            await Idle(a);
            h = await m.Box("[data-t=e2h]"); await m.DoubleClick(h.x + h.w - 8, h.y + h.h / 2); await Task.Delay(150);
            await m.Type("أهلا وسهلا"); await m.Key("Enter", vk: 13);
            await Idle(a);
            await Snap(a, "1-edited");
            var f = await FileView(m); var again = await m.Js("(document.getElementById('__cz_again') || {}).textContent || ''");
            a.Expect(f.Contains("e1h=🛸 Lift-off ✨") && f.Contains("e2h=أهلا وسهلا"), "emoji and Arabic words reach the file as typed: " + f);
            a.Expect(again == "", "no false 'Not as asked' on emoji / Arabic: " + again);
            var bytes = File.ReadAllBytes(m.Path);
            a.Note($"   file starts with a BOM after the agent's save: {bytes.Length > 2 && bytes[0] == 0xEF && bytes[1] == 0xBB}");
            // a move of the Chinese card to the top
            var g = await Grab(m, "[data-t=e3]"); var t = await m.Box("[data-t=e1]");
            await Hold(m, g, g.x, t.y - 6); await m.Up(g.x, t.y - 6, "ctrl"); await Task.Delay(300);
            await Idle(a);
            await Snap(a, "2-moved");
            f = await FileView(m);
            a.Expect(f.IndexOf("e3=") < f.IndexOf("e1="), "the Chinese card moved to the top: " + f);
            await Consistent(a, "after edits and a move with non-Latin words");
            // an emoji right where the canvas cuts a part's words (60 UTF-16 units): the request still goes and names it
            var longWords = "Fifty-nine characters of plain words before the rocket here" ;
            longWords = longWords.PadRight(59, '.')[..59] + "🚀 and more words after it";
            await SaveEdit(a, ">你好，世界<", ">" + longWords + "<", "the Chinese heading becomes 59 characters + an emoji");
            int before = a.Prompts.Count;
            await Select(m, "[data-t=e3h]");
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            await Field(m, "font-size", "21px");
            await Esc(m); await Esc(m);
            await Idle(a);
            await Snap(a, "3-emoji-at-the-cut");
            var sent = a.Prompts.Count - before;
            var last = sent > 0 ? a.Prompts[^1] : "";
            // a click on a heading that is most of a small named card selects the card (one thing): the size goes to what was named
            var named = last.Contains("<div class=\"card\">") ? "[data-t=e3]" : "[data-t=e3h]";
            var fs3 = await m.Js($"getComputedStyle(document.querySelector('{named}')).fontSize");
            a.Note("   the request: " + (last.Split('\n').FirstOrDefault(l => l.StartsWith("1.")) ?? "(none)"));
            a.Expect(sent == 1 && !last.Contains((char)0xFFFD) && fs3 == "21px", $"a style change on a heading with an emoji at the 60th character is sent ({sent}), its words are whole (no U+FFFD), and it lands ({fs3})");
        }, before: p => File.WriteAllText(p, File.ReadAllText(p), new UTF8Encoding(true)));
        Done(c);
    }
}
