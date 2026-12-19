using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 4: direct manipulation fidelity, the moment-to-moment feel. Selection (click, nested parts, Esc,
/// empty space), the 6 px press threshold and Shift for sections, the drop line against where the part lands (also
/// after scrolling and at another zoom), the resize grip, every field of the style panel (invalid values, Esc mid-edit,
/// the preview against what the file then gives), double-click text editing (Enter, Esc, Shift+Enter, inside a link, a
/// button, a strong), Delete, Ctrl+D, Ctrl+Up/Down at the ends, keys and clicks not reaching an app page in Shape mode,
/// Use mode on a real app page (clicks work, no requests; switching modes mid-drag), and hints/panels not covering the
/// part being worked on. The stand-in agent is round 3's literal agent (it applies exactly what the request says).
/// Every step logs what the screen, the file and the agent saw (<scenario>.txt) and takes a screenshot.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel4Manipulation
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Mode = "literal", Name = "";
        public int Delay = 300;
        public double Z = 1;
        public Func<string, string>? After;   // the agent's own formatting after the literal edit (src -> src)
        public readonly List<string> Prompts = new(), Log = new(), Hits = new(), Fails = new();
        public int Busy;
        public void Note(string s) { lock (Log) Log.Add(s); }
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
                    if (a.After != null) now = a.After(now);
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    await Task.Delay(250);
                    reply(mode == "decline" ? "Couldn't do it." : "Done.");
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

    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_gone'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + n.textContent.trim().replace(/\\s+/g, ' ').slice(0, 22) + (n.getAttribute('style') ? '{' + n.getAttribute('style').replace(/\\s+/g, '').slice(0, 70) + '}' : '') + (n.dataset && n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | '))";
    static Task<string> Screen(CanvasMouse m) => m.Js(Outline + "(document)");
    static Task<string> FileView(CanvasMouse m) => m.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(File.ReadAllText(m.Path)) + ", 'text/html'))");
    static Task<string> Layer(CanvasMouse m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => (n.textContent.trim().slice(0, 20) || n.innerHTML.slice(0, 30)) + (n.dataset.czOf ? '(lifted)' : '') + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");
    static Task<string> Chips(CanvasMouse m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint', '__cz_toast', '__cz_place'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Sel(CanvasMouse m) => m.Js("(() => { const s = [...document.querySelectorAll('.__cz_sel')]; return s.length ? s.map(n => (n.getAttribute('data-t') || n.tagName.toLowerCase()) + (n.closest('#__cz_layer') ? '(floating)' : '')).join(',') : 'none'; })()");
    static Task<string> Ghosts(CanvasMouse m) => m.Js("[...document.querySelectorAll('.__cz_ghost,.__cz_gone')].map(n => (n.getAttribute('data-t') || n.tagName) + (n.classList.contains('__cz_ghost') ? '(ghost)' : '(gone)')).join(',') || 'none'");

    static async Task<string> Snap(Ag a, string label)
    {
        var line = $"[{label}]\n   screen:   {await Screen(a.M)}\n   file:     {await FileView(a.M)}\n   sketches: {await Layer(a.M)}\n   selected: {await Sel(a.M)}   ghosts: {await Ghosts(a.M)}\n   {await Chips(a.M)}";
        a.Note(line);
        await a.M.Shot($"{a.Name}-{label}");
        return line;
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        Ag? ag = null;
        // the hints show twice per app lifetime: each scenario starts like a fresh app
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        CanvasMouse.Run(html, async m =>
        {
            ag = new Ag { M = m, Name = name };
            Wire(ag);
            try { await act(ag); }
            catch (Exception ex) { ag.Fails.Add("TEST ERROR " + ex.Message); ag.Note("TEST ERROR " + ex); }
            File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path));
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", ag!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", ag.Fails) +
            "\n\n----- what the literal agent found -----\n" + string.Join("\n", ag.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", ag.Prompts));
        return ag;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // ---------- the hand ----------

    static Task Cdp(CanvasMouse m, string method, object args) => m.W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
    static async Task<(double x, double y)> Mid(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h / 2); }
    static async Task<(double x, double y)> Pad(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + 4, b.y + 4); }
    static async Task Hold(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task Panel(CanvasMouse m, string prop)
    {
        // a click into the style panel's field, like a hand (it lives in a shadow root)
        var raw = await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); const r = i.getBoundingClientRect(); return r.left + r.width / 2 + ',' + (r.top + r.height / 2); }})()");
        var p = raw.Split(',').Select(double.Parse).ToArray();
        await m.Click(p[0], p[1]); await Task.Delay(80);
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); if (i.select) i.select(); return 'ok'; }})()");
    }
    static async Task Field(CanvasMouse m, string prop, string value, string end = "Enter")
    {
        await Panel(m, prop);
        await m.Type(value);
        if (end == "Enter") await m.Key("Enter", vk: 13);
        else if (end == "Escape") await m.Key("Escape", vk: 27);
        await Task.Delay(120);
    }
    static async Task ShiftEnter(CanvasMouse m)
    {
        await Cdp(m, "Input.dispatchKeyEvent", new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, modifiers = 8, text = "\r" });
        await Cdp(m, "Input.dispatchKeyEvent", new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, modifiers = 8 });
        await Task.Delay(60);
    }
    static async Task Space(CanvasMouse m)
    {
        await Cdp(m, "Input.dispatchKeyEvent", new { type = "keyDown", key = " ", code = "Space", windowsVirtualKeyCode = 32, text = " " });
        await Cdp(m, "Input.dispatchKeyEvent", new { type = "keyUp", key = " ", code = "Space", windowsVirtualKeyCode = 32 });
        await Task.Delay(60);
    }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static Task Del(CanvasMouse m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task<double[]> Rect(CanvasMouse m, string sel)
    {
        var raw = await m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round).join(','); }})()");
        return raw == "" ? Array.Empty<double>() : raw.Split(',').Select(double.Parse).ToArray();
    }
    static double Overlap(double[] a, double[] b)
    {
        if (a.Length < 4 || b.Length < 4) return 0;
        var w = Math.Max(0, Math.Min(a[0] + a[2], b[0] + b[2]) - Math.Max(a[0], b[0]));
        var h = Math.Max(0, Math.Min(a[1] + a[3], b[1] + b[3]) - Math.Max(a[1], b[1]));
        return w * h / Math.Max(1, b[2] * b[3]);
    }
    static Task<string> Cs(CanvasMouse m, string sel, string props) =>
        m.Js($"(() => {{ const n = [...document.querySelectorAll({JsonSerializer.Serialize(sel)})].find(x => !x.closest('#__cz_layer') && !x.classList.contains('__cz_gone')); if (!n) return 'missing'; const c = getComputedStyle(n); return {JsonSerializer.Serialize(props)}.split(',').map(p => p + '=' + c.getPropertyValue(p)).join('; '); }})()");

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Hand</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; }\n" +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }\n" +
                        ".col{max-width:520px;margin:40px auto;display:flex;flex-direction:column;gap:14px}\n.card{background:#fff;border-radius:10px;padding:14px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px;margin-bottom:4px}\n.card p{font-size:13px;color:#555}\n";

    // ---------- A. selection ----------

    [Fact]
    public void A_selection_click_nested_esc_empty_space()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n<h2 data-t=\"title\">Plans</h2>\n" +
            "<div class=\"card\" data-cz-id=\"basic\" data-t=\"c1\"><h3 data-t=\"c1h\">Basic</h3><p data-t=\"c1p\">For one person, <span data-t=\"c1s\">free</span> forever.</p></div>\n" +
            "<div class=\"card\" data-cz-id=\"pro\" data-t=\"c2\"><h3 data-t=\"c2h\">Pro</h3><p data-t=\"c2p\">For teams.</p></div>\n" +
            "<div class=\"card\" data-t=\"c3\"><h3 data-t=\"c3h\">Studio</h3><p data-t=\"c3p\">For studios.</p></div>\n</main>\n</body></html>";
        var a = Scenario("A-select", page, async a =>
        {
            var m = a.M;
            // 1. a click on the heading of a named card
            var h = await Mid(m, "[data-t=c1h]");
            await m.Click(h.x, h.y); await Task.Delay(150);
            var s1 = await Sel(m); await Snap(a, "1-click-heading-of-named-card");
            // 2. a second click on the same heading: Figma-like click-through into the part under the pointer
            await m.Click(h.x, h.y); await Task.Delay(400);
            var s2 = await Sel(m); await Snap(a, "2-second-click-same-heading");
            a.Expect(s1 == "c1h" || s2 == "c1h", $"the heading of a small named card can be selected by clicking it (once or twice): 1st click selects {s1}, 2nd click {s2}");
            // 3. S then: whose style is it?
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var title = await m.Js("(() => { const p = document.getElementById('__cz_insp'); return p ? p.shadowRoot.querySelector('.t').textContent : 'no panel'; })()");
            a.Note("   panel title: " + title);
            await Field(m, "font-size", "24px");
            var hfs = await Cs(m, "[data-t=c1h]", "font-size"); var pfs = await Cs(m, "[data-t=c1p]", "font-size");
            await Snap(a, "3-font-size-24-after-clicking-heading");
            a.Expect(hfs.Contains("24px"), $"Font size 24px typed after clicking the heading changes the heading (heading {hfs}, paragraph {pfs}, panel '{title}')");
            await Esc(m); await Task.Delay(100);
            var afterEsc1 = await Sel(m);
            await Esc(m); await Task.Delay(100);
            var afterEsc2 = await Sel(m);
            a.Expect(afterEsc2 == "none", $"Esc (panel closed first) then Esc clears the selection: after 1st {afterEsc1}, after 2nd {afterEsc2}");
            await Idle(a);
            // 4. the unnamed card: its heading selects the heading, its padding the card
            var h3 = await Mid(m, "[data-t=c3h]"); await m.Click(h3.x, h3.y); await Task.Delay(120);
            var s4 = await Sel(m);
            var p3 = await Pad(m, "[data-t=c3]"); await m.Click(p3.x, p3.y); await Task.Delay(120);
            var s5 = await Sel(m);
            a.Note($"   unnamed card: heading click -> {s4}, padding click -> {s5}");
            a.Expect(s4 == "c3h" && s5 == "c3", $"in an unnamed card the heading and the card are each selectable ({s4}, {s5})");
            // 5. a word inside a paragraph (an inline span) selects the paragraph block
            var sp = await Mid(m, "[data-t=c1s]"); await m.Click(sp.x, sp.y); await Task.Delay(120);
            a.Note("   click on inline span -> " + await Sel(m));
            // 6. empty space deselects
            await m.Click(40, 600); await Task.Delay(150);
            var s6 = await Sel(m); await Snap(a, "6-click-empty-space");
            a.Expect(s6 == "none", "a click on empty space clears the selection: " + s6);
        });
        Done(a);
    }

    // ---------- B. press-and-drag thresholds, Shift for sections, a plain drop ----------

    [Fact]
    public void B_press_threshold_sections_and_plain_drop()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + ".hero{height:520px;background:#e0e7ff;padding:30px}</style></head><body>\n" +
            "<section class=\"hero\" data-t=\"hero\"><h1 data-t=\"hh\">Welcome</h1></section>\n<main class=\"col\" data-t=\"col\">\n" +
            "<div class=\"card\" data-t=\"c1\"><h3>One</h3><p>first</p></div>\n<div class=\"card\" data-t=\"c2\"><h3>Two</h3><p>second</p></div>\n<div class=\"card\" data-t=\"c3\"><h3>Three</h3><p>third</p></div>\n</main>\n</body></html>";
        var a = Scenario("B-threshold", page, async a =>
        {
            var m = a.M;
            // 1. a 4 px wobble: a click, not a drag
            var c = await Pad(m, "[data-t=hero]"); c = (c.x + 300, c.y + 300);
            await m.Move(c.x, c.y); await m.Down(c.x, c.y); await m.Move(c.x + 3, c.y + 2, pressed: true); await m.Move(c.x + 4, c.y + 1, pressed: true); await m.Up(c.x + 4, c.y + 1); await Task.Delay(200);
            var l1 = await Layer(m);
            a.Expect(l1 == "" && await Ghosts(m) == "none", "a 4 px wobble lifts nothing: " + l1);
            // 2. the hero (a whole section) without Shift: stays, a hint says Shift
            await Hold(m, c, c.x + 200, c.y + 60); await m.Up(c.x + 200, c.y + 60); await Task.Delay(200);
            var l2 = await Layer(m); await Snap(a, "2-section-without-shift");
            a.Expect(l2 == "", "a section dragged without Shift stays put: " + l2);
            // 3. a card scrolled into view, pressed and moved 5 px then 7 px
            await m.Js("scrollTo(0, 400), 'ok'"); await Task.Delay(200);
            var k = await Pad(m, "[data-t=c2]"); k = (k.x + 40, k.y + 2);
            await m.Move(k.x, k.y); await m.Down(k.x, k.y); await m.Move(k.x + 5, k.y, pressed: true); await Task.Delay(60);
            var l3 = await Layer(m);
            await m.Move(k.x + 8, k.y, pressed: true); await Task.Delay(60);
            var l4 = await Layer(m);
            await m.Up(k.x + 8, k.y); await Task.Delay(250);
            a.Expect(l3 == "" && l4.Contains("(lifted)"), $"5 px doesn't lift, 8 px does ({l3} / {l4})");
            var after = await Snap(a, "3-moved-8px-and-let-go-plain");
            // 4. a plain drop 8 px away: the part floats with a chip; a click elsewhere
            await m.Click(60, 300); await Task.Delay(300);
            var s4 = await Snap(a, "4-click-elsewhere-after-plain-drop");
            a.Note("   after the click elsewhere: layer " + await Layer(m) + ", ghosts " + await Ghosts(m));
            a.Expect(await Ghosts(m) == "none" || (await Chips(m)).Contains("Place here"),
                "after a plain drop and a click elsewhere the part is either placed or put back, never left floating with its original faded and no way shown to place it: layer " + await Layer(m) + ", ghosts " + await Ghosts(m));
            await Idle(a, 600);
            a.Note("   prompts sent: " + a.Prompts.Count);
            // 5. Shift lifts the hero
            await m.Js("scrollTo(0, 0), 'ok'"); await Task.Delay(200);
            await Hold(m, c, c.x + 120, c.y + 40, "shift"); var l5 = await Layer(m); await Snap(a, "5-shift-section-held");
            await Esc(m); await m.Up(c.x + 120, c.y + 40, "shift"); await Task.Delay(200);
            a.Expect(l5.Contains("(lifted)"), "Shift+drag lifts a section: " + l5);
            var l6 = await Layer(m); var g6 = await Ghosts(m); l6 = l6.Replace("Twosecond(lifted)", "").Trim('|', ' '); g6 = g6.Replace("c2(ghost)", "").Trim(',') is "" ? "none" : g6.Replace("c2(ghost)", "").Trim(',');
            a.Expect(l6 == "" && g6 == "none", $"Esc mid-drag puts it back whole ({l6}; {g6})");
        });
        Done(a);
    }

    // ---------- C. the drop line against where the part lands: column, grid, after scrolling, at zoom ----------

    static async Task<string> DropAndCompare(Ag a, string label, string from, string between1, string between2, bool rowish)
    {
        var m = a.M;
        var g = await Pad(m, from); g = (g.x + 30, g.y + 8);
        var b1 = await Rect(m, between1); var b2 = await Rect(m, between2);
        // aim at the gap between the two
        double tx = rowish ? (b1[0] + b1[2] + b2[0]) / 2 : b1[0] + b1[2] / 2, ty = rowish ? b1[1] + b1[3] / 2 : (b1[1] + b1[3] + b2[1]) / 2;
        var fr = await Rect(m, from);
        // the pointer holds the part at its corner: aim the part's centre at the gap
        double px = tx - fr[2] / 2 + 30, py = ty - fr[3] / 2 + 8;
        var z = a.Z;
        await Hold(m, (g.x * z, g.y * z), px * z, py * z, "ctrl");
        var line = await Rect(m, "#__cz_drop");
        var lineStyle = await m.Js("(() => { const d = document.getElementById('__cz_drop'); return d ? (d.style.border ? 'outline' : 'line') : 'none'; })()");
        await m.Shot($"{a.Name}-{label}-held");
        await m.Up(px * z, py * z, "ctrl"); await Task.Delay(500);
        var land = await m.Js($"(() => {{ const n = [...document.querySelectorAll({JsonSerializer.Serialize(from)})].find(x => !x.closest('#__cz_layer') && !x.classList.contains('__cz_gone') && !x.classList.contains('__cz_ghost')); const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round).join(','); }})()");
        var order = await m.Js($"(() => {{ const n = [...document.querySelectorAll({JsonSerializer.Serialize(from)})].find(x => !x.closest('#__cz_layer') && !x.classList.contains('__cz_gone') && !x.classList.contains('__cz_ghost')); return [...n.parentElement.children].filter(k => k.dataset.t && !k.classList.contains('__cz_gone')).map(k => k.dataset.t).join(' '); }})()");
        a.Note($"   [{label}] line {lineStyle} at {string.Join(",", line)} (gap between {string.Join(",", b1)} and {string.Join(",", b2)}); landed at {land}; order {order}");
        await Snap(a, label + "-dropped");
        if (line.Length < 4) { a.Expect(false, $"{label}: a drop line shows while dragging"); return land; }
        // the line sat in the gap the user aimed at, and the part landed in that gap
        var lineInGap = rowish ? line[0] >= b1[0] + b1[2] - 6 && line[0] <= b2[0] + 6 : line[1] >= b1[1] + b1[3] - 6 && line[1] <= b2[1] + 6;
        a.Expect(lineInGap, $"{label}: the drop line shows in the gap aimed at (line {string.Join(",", line)})");
        var t1 = between1.Split('=')[1].TrimEnd(']'); var t2 = between2.Split('=')[1].TrimEnd(']'); var t0 = from.Split('=')[1].TrimEnd(']');
        a.Expect(order.Contains(t1 + " " + t0 + " " + t2), $"{label}: the part lands between {t1} and {t2}, where the line was: {order}");
        return land;
    }

    [Fact]
    public void C_drop_line_vs_landing_column_grid_scroll_zoom()
    {
        if (!CanvasMouse.Live) return;
        string cards = string.Concat(Enumerable.Range(1, 8).Select(i => $"<div class=\"card\" data-t=\"k{i}\"><h3>Card {i}</h3><p>words of card {i}</p></div>\n"));
        string grid = string.Concat(Enumerable.Range(1, 6).Select(i => $"<div class=\"card\" data-t=\"g{i}\"><h3>Tile {i}</h3><p>tile {i}</p></div>\n"));
        var page = Head + ".grid{max-width:760px;margin:30px auto;display:grid;grid-template-columns:repeat(3,1fr);gap:16px}</style></head><body>\n" +
            "<main class=\"col\" data-t=\"col\">\n" + cards + "</main>\n<section class=\"grid\" data-t=\"grid\">\n" + grid + "</section>\n</body></html>";
        var a = Scenario("C-dropline", page, async a =>
        {
            var m = a.M;
            await DropAndCompare(a, "1-column-k1-to-between-k3-k4", "[data-t=k1]", "[data-t=k3]", "[data-t=k4]", false);
            await Idle(a);
            a.Note("   file now: " + await FileView(m));
            // 2. scrolled: the grid
            await m.Js("document.querySelector('[data-t=grid]').scrollIntoView({block:'center'}), 'ok'"); await Task.Delay(250);
            await DropAndCompare(a, "2-scrolled-grid-g1-between-g2-g3", "[data-t=g1]", "[data-t=g2]", "[data-t=g3]", true);
            await Idle(a);
            var f2 = await FileView(m); var s2 = await Screen(m);
            a.Expect(Regex.Match(f2, @"g\d").Value == Regex.Match(s2, @"g\d").Value && f2.IndexOf("g1=") > f2.IndexOf("g2="), "the grid drop: the file's order is the screen's order: file " + f2);
            // 3. zoomed in (Ctrl+wheel in the canvas): 150 %
            var web = (Microsoft.Web.WebView2.Wpf.WebView2)typeof(CanvasWindow).GetField("web", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m.W)!;
            web.ZoomFactor = 1.5; await Task.Delay(500);
            // the pointer's coordinates at this zoom: where a DevTools point lands in the page
            await m.Js("(window.__t4 = [], addEventListener('mousemove', e => __t4.push(e.clientX + ',' + e.clientY), true), 'ok')");
            await m.Move(300, 200); await Task.Delay(80);
            var at = await m.Js("__t4.pop() || ''");
            a.Note($"   zoom 1.5: dpr {await m.Js("devicePixelRatio")}, a DevTools point 300,200 arrives at {at}, inner {await m.Js("innerWidth + 'x' + innerHeight")}");
            if (at.Contains(",")) a.Z = 300 / double.Parse(at.Split(',')[0]);
            await m.Js("document.querySelector('[data-t=k6]').scrollIntoView({block:'center'}), 'ok'"); await Task.Delay(250);
            await DropAndCompare(a, "3-zoom150-column-k7-between-k5-k6", "[data-t=k7]", "[data-t=k5]", "[data-t=k6]", false);
            await Idle(a);
            web.ZoomFactor = 1.0; await Task.Delay(300);
            var f3 = await FileView(m);
            a.Note("   file after zoomed drop: " + f3);
            a.Expect(f3.IndexOf("k7=") > f3.IndexOf("k5=") && f3.IndexOf("k7=") < f3.IndexOf("k6="), "at 150 % zoom the dropped card goes between k5 and k6 in the file: " + f3);
        });
        Done(a);
    }

    // ---------- D. resize from the grip ----------

    [Fact]
    public void D_resize_grip_preview_vs_request()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n" +
            "<div class=\"card\" data-t=\"c1\"><h3>One</h3><p>first</p></div>\n<div class=\"card\" data-t=\"c2\"><h3>Two</h3><p>second</p></div>\n<div class=\"card\" data-t=\"c3\"><h3>Three</h3><p>third</p></div>\n</main>\n</body></html>";
        var a = Scenario("D-resize", page, async a =>
        {
            var m = a.M;
            // 1. a page part selected: is there a grip to resize it?
            var c = await Pad(m, "[data-t=c2]"); await m.Click(c.x + 40, c.y + 2); await Task.Delay(150);
            var grip = await m.Js("getComputedStyle(document.getElementById('__cz_grip')).display");
            a.Note("   grip on a selected page part: " + grip);
            await Snap(a, "1-selected-page-part");
            // 2. lift it a little and back (plain), then the grip
            await Hold(m, (c.x + 40, c.y + 2), c.x + 52, c.y + 2); await m.Up(c.x + 52, c.y + 2); await Task.Delay(200);
            var gr = await Rect(m, "#__cz_grip");
            a.Note("   grip after lifting: " + string.Join(",", gr));
            var before = await Rect(m, "#__cz_layer > *");
            await Hold(m, (gr[0] + 5, gr[1] + 5), gr[0] + 5 - 120, gr[1] + 5 + 50); await m.Up(gr[0] + 5 - 120, gr[1] + 5 + 50); await Task.Delay(200);
            var after = await Rect(m, "#__cz_layer > *");
            a.Note($"   floating copy {string.Join(",", before)} -> {string.Join(",", after)}");
            await Snap(a, "2-resized-floating");
            await m.Key("Enter", vk: 13); await Task.Delay(400);
            var prev = await Rect(m, "[data-t=c2]:not(.__cz_gone)");
            await Snap(a, "3-placed-preview");
            await Idle(a);
            var real = await Rect(m, "[data-t=c2]");
            await Snap(a, "4-after-agent");
            a.Note($"   preview {string.Join(",", prev)}; after the agent {string.Join(",", real)}");
            a.Expect(a.Prompts.Any(p => p.Contains("resized") || System.Text.RegularExpressions.Regex.IsMatch(p, @"Resize .* to \d+×\d+ px")), "the request says it was resized");
            var ch = await Chips(m); a.Note("   after an agent that moved it but ignored the size: " + ch);
            a.Expect(Math.Abs(real[2] - after[2]) <= 2 || ch.Contains("Not as asked") || ch.Contains("Keep my spot"), $"a resize the agent didn't make is noticed (size now {string.Join(",", real)}, asked {string.Join(",", after)}; {ch})");
            a.Expect(prev.Length == 4 && Math.Abs(prev[2] - after[2]) <= 2 && Math.Abs(prev[3] - after[3]) <= 2, $"the preview keeps the size the user dragged ({string.Join(",", after)} -> preview {string.Join(",", prev)})");
        });
        Done(a);
    }

    // ---------- E. the style panel: every field, invalid values, Esc mid-edit, preview vs file ----------

    [Fact]
    public void E_style_panel_fields_invalid_esc_preview_vs_file()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + ".row{display:flex;gap:8px}</style></head><body>\n<main class=\"col\" data-t=\"col\">\n" +
            "<div class=\"card\" data-t=\"c1\"><h3>One</h3><p>first</p></div>\n<div class=\"card\" data-t=\"c2\"><h3>Two</h3><p>second</p></div>\n<div class=\"card row\" data-t=\"c3\"><h3>Three</h3><p>third</p></div>\n" +
            "<p data-t=\"note\">A note under the cards.</p>\n</main>\n</body></html>";
        var a = Scenario("E-style", page, async a =>
        {
            var m = a.M;
            var c = await Pad(m, "[data-t=c2]"); await m.Click(c.x + 40, c.y + 2); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            await Snap(a, "1-panel-open");
            var fields = await m.Js("[...document.getElementById('__cz_insp').shadowRoot.querySelectorAll('[data-prop]')].map(i => i.dataset.prop + ':' + i.type).join(' ')");
            a.Note("   fields: " + fields);
            // 2. the text fields, each typed and Enter, the way a hand does
            var want = new (string prop, string val)[] { ("width", "300px"), ("height", "110px"), ("padding", "24px"), ("border-radius", "18px"), ("font-size", "18px"), ("border", "2px solid rgb(225, 29, 72)") };
            foreach (var (p, v) in want) await Field(m, p, v);
            // the selects: by keyboard (a closed select changes with arrows)
            await Panel(m, "font-weight"); for (int i = 0; i < 6; i++) await m.Key("ArrowDown", code: "ArrowDown", vk: 40); await m.Key("Enter", vk: 13);
            await Panel(m, "box-shadow"); await m.Key("ArrowDown", code: "ArrowDown", vk: 40); await m.Key("ArrowDown", code: "ArrowDown", vk: 40); await m.Key("Enter", vk: 13);
            // the colours: the picker's value (a native dialog can't be driven), then a swatch click for the fill
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=color]'); i.value = '#1d4ed8'; i.dispatchEvent(new Event('input', {bubbles:true})); i.dispatchEvent(new Event('change', {bubbles:true})); return 'ok'; })()");
            var sw = await m.Js("(() => { const s = document.getElementById('__cz_insp').shadowRoot.querySelectorAll('.sw i'); if (s.length < 2) return ''; const r = s[s.length - 1].getBoundingClientRect(); return r.left + 7 + ',' + (r.top + 7) + ',' + s.length; })()");
            a.Note("   swatches: " + sw);
            if (sw != "") { var q = sw.Split(',').Select(double.Parse).ToArray(); await m.Click(q[0], q[1]); }
            await Task.Delay(200);
            const string Props = "width,height,padding-top,border-top-left-radius,font-size,border-top-width,border-top-color,font-weight,box-shadow,color,background-color";
            var preview = await Cs(m, "[data-t=c2]", Props);
            await Snap(a, "2-all-fields-preview");
            a.Note("   preview: " + preview);
            await Esc(m); await Task.Delay(100);
            await Idle(a, 1200);
            var file = await Cs(m, "[data-t=c2]", Props);
            await Snap(a, "3-after-agent");
            a.Note("   after the agent: " + file);
            var pv = preview.Split("; ").ToList(); var fv = file.Split("; ").ToList();
            var diff = pv.Where((x, i) => i >= fv.Count || fv[i] != x).Select((x, i) => x + " â†’ " + fv.ElementAtOrDefault(pv.IndexOf(x))).ToList();
            a.Expect(diff.Count == 0, "what the panel previewed is what the file then gives: " + string.Join(" | ", diff));
            a.Expect(!(await Chips(m)).Contains("Not as asked"), "no 'Not as asked' after a faithful agent: " + await Chips(m));
            // 4. invalid and unit-less values
            var n = await Pad(m, "[data-t=c1]"); await m.Click(n.x + 40, n.y + 2); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            int before = a.Prompts.Count;
            await Field(m, "font-size", "20");          // a bare number, as one types in Figma
            await Task.Delay(100);
            var fs = await Cs(m, "[data-t=c1]", "font-size"); var pend = await m.Js("document.querySelector('[data-t=c1]').dataset.czPending || ''");
            await Snap(a, "4-font-size-20-without-unit");
            await Field(m, "width", "abc");
            await Task.Delay(1800);
            var pend2 = await m.Js("document.querySelector('[data-t=c1]').dataset.czPending || ''");
            var chips = await Chips(m);
            await Snap(a, "5-width-abc");
            a.Note($"   '20' -> font-size {fs}, pending '{pend}'; 'abc' -> pending '{pend2}'; prompts {a.Prompts.Count - before}; {chips}");
            a.Expect(fs.Contains("20px") || chips.Contains("20"), $"typing 20 into Font size (no unit) gives 20px or says why not (font-size {fs})");
            a.Expect(pend2 == "" || a.Prompts.Count > before, $"an invalid value leaves no violet 'waiting' outline that nothing will ever answer (pending '{pend2}', prompts sent {a.Prompts.Count - before})");
            await Esc(m); await Task.Delay(300);
            await Task.Delay(2500);
            var pend3 = await m.Js("document.querySelector('[data-t=c1]').dataset.czPending || ''");
            a.Expect(pend3 == "", "after closing the panel the card isn't left marked as waiting: '" + pend3 + "'");
            await Snap(a, "6-after-closing-panel");
            // 5. Esc mid-edit
            await m.Click(n.x + 40, n.y + 2); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            int b2 = a.Prompts.Count;
            await Field(m, "border-radius", "40px", end: "Escape");
            await Task.Delay(2200);
            var rad = await Cs(m, "[data-t=c1]", "border-top-left-radius");
            a.Note($"   Esc mid-edit (40px typed in Radius): radius now {rad}, prompts {a.Prompts.Count - b2}");
            await Snap(a, "7-esc-mid-edit");
            await Idle(a);
            // 6. Gap: only for a flex box; the panel of c3 (flex) shows it
            await m.Click((await Pad(m, "[data-t=c3]")).x + 40, (await Pad(m, "[data-t=c3]")).y + 6); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var hasGap = await m.Js("!!document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=gap]')");
            a.Expect(hasGap == "true", "Gap shows for a flex card");
            // 7. the panel's place: does it cover the part being styled?
            var pr = await Rect(m, "#__cz_insp > *");
            var panel = await m.Js("(() => { const r = document.getElementById('__cz_insp').shadowRoot.querySelector('.p').getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round).join(','); })()");
            var cr = await Rect(m, "[data-t=c3]");
            var ov = Overlap(panel.Split(',').Select(double.Parse).ToArray(), cr);
            a.Note($"   panel {panel}, card {string.Join(",", cr)}: covers {ov:P0} of it");
            await Snap(a, "8-panel-place");
            await Esc(m);
        });
        Done(a);
    }

    // ---------- F. double-click text editing ----------

    [Fact]
    public void F_text_editing_enter_esc_shift_enter_links_buttons_strong()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + ".btn{display:inline-block;background:#4f46e5;color:#fff;border:0;border-radius:8px;padding:8px 14px;font:inherit}</style></head><body>\n<main class=\"col\" data-t=\"col\">\n" +
            "<h1 data-t=\"h1\">Ship faster</h1>\n<p data-t=\"lead\">Plans for <strong data-t=\"st\">every</strong> team.</p>\n" +
            "<p data-t=\"more\">Read the <a href=\"pricing.html\" data-t=\"lnk\">pricing details</a> first.</p>\n" +
            "<div><button class=\"btn\" data-t=\"buy\">Buy now</button></div>\n<p data-t=\"note\">Cancel anytime.</p>\n</main>\n</body></html>";
        var a = Scenario("F-text", page, async a =>
        {
            var m = a.M;
            async Task Dbl(string sel, double dx = 6) { var b = await m.Box(sel); await m.DoubleClick(b.x + dx, b.y + b.h / 2); await Task.Delay(150); }
            // 1. Enter keeps
            await Dbl("[data-t=h1]"); await m.Type("Ship it today"); await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Snap(a, "1-h1-enter");
            // 2. Esc puts back, no request
            await Dbl("[data-t=note]"); await m.Type("Never mind"); await Esc(m); await Task.Delay(150);
            var note = await m.Js("document.querySelector('[data-t=note]').textContent");
            a.Expect(note == "Cancel anytime.", "Esc puts the words back: " + note);
            await Idle(a);
            a.Expect(!a.Prompts.Any(p => p.Contains("Never mind")), "Esc sends nothing");
            var h1 = await m.Js("document.querySelector('[data-t=h1]').textContent");
            a.Expect(h1 == "Ship it today", "the heading's new words are in the file: " + h1);
            // 3. Shift+Enter: two lines; the agent writes the <br> on its own line, as people format HTML
            a.After = s => s.Replace("<br>", "<br>\n    ");
            await Dbl("[data-t=h1]"); await m.Type("Line one"); await ShiftEnter(m); await m.Type("Line two"); await Task.Delay(100);
            var editing = await m.Js("document.querySelector('[data-t=h1]').innerHTML");
            await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Snap(a, "3-shift-enter-preview");
            a.Note("   while editing: " + editing);
            await Idle(a, 1500);
            a.After = null;
            var p3 = a.Prompts.LastOrDefault() ?? "";
            a.Note("   prompt: " + p3.Split('\n').FirstOrDefault(l => l.StartsWith("1.")));
            a.Expect(!p3.Contains("\"Line oneLine two\""), "the request doesn't glue the two lines into one word (\"Line oneLine two\")");
            var ch3 = await Chips(m); await Snap(a, "3-shift-enter-after-agent");
            a.Expect(!ch3.Contains("Not as asked"), "a line break written on its own line isn't 'Not as asked': " + ch3);
            // 4. inside a strong
            await Dbl("[data-t=st]", 4); await m.Type("each"); await m.Key("Enter", vk: 13); await Task.Delay(150);
            var lead = await m.Js("document.querySelector('[data-t=lead]').innerHTML");
            await Idle(a);
            var leadF = await m.Js("document.querySelector('[data-t=lead]').innerHTML");
            a.Note($"   strong: preview {lead}; after {leadF}");
            a.Expect(leadF.Contains("<strong") && leadF.Contains("each") && leadF.Contains("Plans for"), "editing the bold word changes only it: " + leadF);
            // 5. inside a link
            await Dbl("[data-t=lnk]", 10); await m.Type("all prices"); await m.Key("Enter", vk: 13); await Task.Delay(150);
            var url = await m.Js("location.href");
            await Idle(a);
            var more = await m.Js("document.querySelector('[data-t=more]').innerHTML");
            await Snap(a, "5-link-edited");
            a.Note($"   link: {more}; page {url}");
            a.Expect(more.Contains("href=\"pricing.html\"") && more.Contains(">all prices<") && more.Contains("Read the"), "a link's words change, its href stays: " + more);
            // 6. a button's words with a space
            await Dbl("[data-t=buy]", 10); await m.Type("Get"); await Space(m); await m.Type("started"); await Task.Delay(100);
            var bt = await m.Js("document.querySelector('[data-t=buy]').textContent");
            await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Snap(a, "6-button-edited");
            await Idle(a);
            var btF = await m.Js("document.querySelector('[data-t=buy]').textContent");
            a.Note($"   button while typing: '{bt}', after: '{btF}'");
            a.Expect(btF == "Get started", "a button's words with a space: " + btF);
            // 7. a click away keeps
            await Dbl("[data-t=note]"); await m.Type("Cancel whenever"); await m.Click(40, 650); await Task.Delay(150);
            await Idle(a);
            a.Expect(await m.Js("document.querySelector('[data-t=note]').textContent") == "Cancel whenever", "a click away keeps the words");
            // 8. pasted rich text (as the browser pastes HTML from a web page into editable text)
            await Dbl("[data-t=note]");
            // a paste as Chromium delivers it: a paste event carrying the rich HTML and its plain text
            await m.Js("(() => { const dt = new DataTransfer(); dt.setData('text/html', '<span style=\"color: rgb(32, 33, 36); font-family: Arial; font-size: 22px; background-color: rgb(255, 255, 255);\">Pasted words</span>'); dt.setData('text/plain', 'Pasted words'); const ev = new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }); document.activeElement.dispatchEvent(ev); if (!ev.defaultPrevented) document.execCommand('insertHTML', false, dt.getData('text/html')); return 'ok'; })()");
            await m.Key("Enter", vk: 13); await Task.Delay(150);
            await Snap(a, "8-rich-paste-preview");
            await Idle(a);
            var noteF = await m.Js("document.querySelector('[data-t=note]').innerHTML");
            a.Note("   after a rich paste: " + noteF);
            a.Expect(!noteF.Contains("font-family"), "pasting words from another page doesn't bring its fonts and colours into the file: " + noteF);
        });
        Done(a);
    }

    // ---------- G. Delete, Ctrl+D, Ctrl+Up/Down at the ends ----------

    [Fact]
    public void G_delete_copy_and_shove_at_the_ends()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + "ul{margin:0 0 0 20px} li{padding:6px 0}</style></head><body>\n" +
            "<h1 data-t=\"title\">Todo</h1>\n<ul data-t=\"list\">\n<li data-t=\"i1\">Milk</li>\n<li data-t=\"i2\">Eggs</li>\n<li data-t=\"i3\">Bread</li>\n<li data-t=\"i4\">Tea</li>\n</ul>\n" +
            "<button data-t=\"btn\">Add item</button>\n<p data-t=\"foot\">Four things.</p>\n</body></html>";
        var a = Scenario("G-keys", page, async a =>
        {
            var m = a.M;
            async Task Pick(string sel) { var b = await m.Box(sel); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120); }
            // 1. first item, Ctrl+Up: it is already first
            await Pick("[data-t=i1]"); await m.Key("ArrowUp", "ctrl", "ArrowUp", 38); await Task.Delay(200);
            var c1 = await Chips(m); a.Note("   Ctrl+Up on the first: " + c1);
            a.Expect(c1.Contains("already the first"), "Ctrl+Up on the first item says so");
            // 2. Ctrl+Down three times quickly: to the end, one copy
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Task.Delay(200);
            var s2 = await Screen(m); var sel2 = await Sel(m); await Snap(a, "2-ctrl-down-x3");
            a.Note($"   after 3x Ctrl+Down: {s2}; selected {sel2}");
            a.Expect(Regex.Matches(s2, "i1=").Count == 1 && s2.IndexOf("i1=") > s2.IndexOf("i4="), "three Ctrl+Down take Milk to the end, one copy: " + s2);
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Task.Delay(200);
            var c2 = await Chips(m);
            a.Expect(c2.Contains("already the last"), "a fourth Ctrl+Down says it's already the last: " + c2);
            await Idle(a);
            var f2 = await FileView(m);
            a.Expect(f2.IndexOf("i1=") > f2.IndexOf("i4=") && Regex.Matches(f2, "i1=").Count == 1, "the file has Milk last, once: " + f2);
            await Snap(a, "2-after-agent");
            // 3. Ctrl+D on an item, and on a button that sits right in the body
            await Pick("[data-t=i2]"); await m.Key("d", "ctrl", "KeyD", 68); await Task.Delay(200);
            var s3 = await Screen(m); a.Note("   Ctrl+D on Eggs: " + s3);
            a.Expect(Regex.Matches(s3, "i2=").Count == 2, "Ctrl+D on a list item shows a second one");
            await Pick("[data-t=btn]"); await m.Key("d", "ctrl", "KeyD", 68); await Task.Delay(200);
            var s4 = await Screen(m); var c4 = await Chips(m); await Snap(a, "3-ctrl-d-button-in-body");
            a.Note($"   Ctrl+D on the button in the body: {c4}");
            a.Expect(Regex.Matches(s4, "btn=").Count == 2, "Ctrl+D copies a button that sits right in the page body (it's not a section): " + c4);
            await Idle(a);
            // 4. Delete with nothing selected: nothing; Delete an item; Ctrl+Z
            await Esc(m); await Esc(m); var before = await Screen(m);
            await Del(m); await Task.Delay(200);
            a.Expect(await Screen(m) == before, "Delete with nothing selected does nothing");
            await Pick("[data-t=i3]"); await Del(m); await Task.Delay(200);
            var s5 = await Screen(m); await Snap(a, "4-deleted-bread");
            a.Expect(!s5.Contains("i3="), "Delete hides the item at once");
            var sel5 = await Sel(m);
            a.Note("   selected after Delete: " + sel5);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400);
            var s6 = await Screen(m); await Snap(a, "5-ctrl-z");
            a.Expect(s6.Contains("i3="), "Ctrl+Z in the pause brings it back: " + s6);
            await Idle(a);
            var f6 = await FileView(m);
            a.Expect(f6.Contains("i3="), "and it's still in the file: " + f6);
        });
        Done(a);
    }

    [Fact]
    public void G2_delete_then_ctrl_z_in_the_pause()
    {
        if (!CanvasMouse.Live) return;
        var page = Head + "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n<h2 data-t=\"title\">Notes</h2>\n<p data-t=\"p1\">First note.</p>\n<p data-t=\"p2\">Second note.</p>\n<p data-t=\"p3\">Third note.</p>\n</main>\n</body></html>";
        var a = Scenario("G2-undo-delete", page, async a =>
        {
            var m = a.M;
            // 1. a style change then Ctrl+Z (the known-good path)
            var b = await m.Box("[data-t=p1]"); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(150);
            await Field(m, "font-size", "22px"); await Esc(m); await Task.Delay(200);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400);
            a.Note("   style then Ctrl+Z: " + await Chips(m) + " | " + await Screen(m));
            await Task.Delay(2500);
            a.Expect(a.Prompts.Count == 0, "a style change taken back with Ctrl+Z is never sent: " + a.Prompts.Count);
            // 2. Delete then Ctrl+Z 300 ms later
            b = await m.Box("[data-t=p2]"); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120);
            await Del(m); await Task.Delay(300);
            var mid = await Screen(m);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400);
            var ch = await Chips(m); var sc = await Screen(m);
            await Snap(a, "2-delete-then-ctrl-z");
            a.Note($"   after Delete: {mid}\n   after Ctrl+Z: {sc} || {ch}");
            await Task.Delay(2500); await Idle(a);
            var f = await FileView(m);
            await Snap(a, "3-after-the-pause");
            a.Expect(a.Prompts.Count == 0 && f.Contains("Second note"), $"a removal taken back with Ctrl+Z in the pause is never sent (prompts {a.Prompts.Count}; file {f})");
            // 3. the same through the menu's Undo (C#) to tell the key from the logic
            b = await m.Box("[data-t=p3]"); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(120);
            int before = a.Prompts.Count;
            await Del(m); await Task.Delay(300);
            m.W.Undo(); await Task.Delay(500);
            a.Note("   after Undo(): " + await Screen(m) + " || " + await Chips(m));
            await Task.Delay(2500); await Idle(a);
            a.Expect(a.Prompts.Count == before, $"Undo() in the pause takes the removal back (prompts {a.Prompts.Count - before})");
        });
        Done(a);
    }

    // ---------- H. an app page: Use mode works like the app; Shape mode never lets clicks or keys reach it ----------

    const string App = "<!doctype html><html><head><meta charset=\"utf-8\"><title>App</title><style>body{font:15px Segoe UI,sans-serif;margin:30px} .card{background:#fff;border:1px solid #ddd;border-radius:8px;padding:12px;margin:10px 0;width:360px} button{padding:6px 12px}</style></head><body>\n" +
        "<h1 data-t=\"h\">Counter</h1>\n<p data-t=\"count\">Count: <b id=\"n\">0</b></p>\n<button id=\"inc\" data-t=\"inc\" onclick=\"bump()\">Add one</button>\n<button id=\"reset\" data-t=\"reset\">Reset</button>\n" +
        "<form id=\"f\" data-t=\"form\"><input id=\"name\" data-t=\"name\" placeholder=\"Your name\"><button data-t=\"go\">Say hi</button></form>\n<p id=\"out\" data-t=\"out\">-</p>\n" +
        "<div class=\"card\" data-t=\"card\"><h3>A card</h3><p>with words</p></div>\n<p data-t=\"keys\">keys: <span id=\"k\"></span></p>\n" +
        "<script>let n = 0; function bump() { n++; document.getElementById('n').textContent = n; }\n" +
        "document.getElementById('reset').addEventListener('click', () => { n = 0; document.getElementById('n').textContent = n; });\n" +
        "document.getElementById('f').addEventListener('submit', e => { e.preventDefault(); document.getElementById('out').textContent = 'Hi ' + document.getElementById('name').value; });\n" +
        "document.addEventListener('keydown', e => { document.getElementById('k').textContent += e.key + ' '; if (e.key === 'Delete') { n = 0; document.getElementById('n').textContent = n; } });</script>\n</body></html>";

    [Fact]
    public void H_use_mode_is_the_app_shape_mode_doesnt_leak()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("H-app", App, async a =>
        {
            var m = a.M;
            var mode = await m.Js("document.getElementById('__cz_mode').textContent");
            a.Note("   opens in: " + mode);
            a.Expect(mode.Contains("Using"), "an app page opens in Use mode");
            // Use mode: clicks, typing, a form
            var inc = await Mid(m, "[data-t=inc]"); await m.Click(inc.x, inc.y); await m.Click(inc.x, inc.y); await Task.Delay(100);
            var nm = await Mid(m, "[data-t=name]"); await m.Click(nm.x, nm.y); await m.Type("Ana"); await m.Key("Enter", vk: 13); await Task.Delay(200);
            var h = await Mid(m, "[data-t=h]"); await m.DoubleClick(h.x, h.y); await Task.Delay(200);
            await Snap(a, "1-use-mode");
            var n1 = await m.Js("document.getElementById('n').textContent"); var o1 = await m.Js("document.getElementById('out').textContent");
            a.Expect(n1 == "2" && o1 == "Hi Ana", $"Use mode works like the app (count {n1}, form '{o1}')");
            await Task.Delay(2000);
            a.Expect(a.Prompts.Count == 0 && await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0", "Use mode makes no requests: " + a.Prompts.Count);
            // Shape mode
            await m.Click(500, 650);
            await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200);
            await m.Js("(document.getElementById('k').textContent = '', 'ok')");
            var n0 = await m.Js("document.getElementById('n').textContent");
            await m.Click(inc.x, inc.y); await Task.Delay(150);
            var n2 = await m.Js("document.getElementById('n').textContent");
            await Snap(a, "2-shape-click-button");
            a.Expect(n2 == n0, $"in Shape mode a click on the app's button selects it and doesn't run it (count {n0} -> {n2})");
            await m.Key("Enter", vk: 13); await Space(m); await Task.Delay(150);
            var n3 = await m.Js("document.getElementById('n').textContent");
            a.Expect(n3 == n0, $"Enter / Space on the selected button don't press it in Shape mode (count {n0} -> {n3})");
            var rs = await Mid(m, "[data-t=reset]"); await m.Click(rs.x, rs.y); await Task.Delay(150);
            var n4 = await m.Js("document.getElementById('n').textContent");
            a.Expect(n4 == n0, $"a listener-wired button (Reset) doesn't run in Shape mode either (count {n0} -> {n4})");
            // keys meant for the canvas: S, arrows, Ctrl+D, Delete
            var card = await Pad(m, "[data-t=card]"); await m.Click(card.x + 30, card.y + 2); await Task.Delay(100);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(150); await Esc(m);
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40); await Task.Delay(100);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(300);
            var k = await m.Js("document.getElementById('k').textContent");
            await Snap(a, "3-shape-keys");
            a.Note("   the app's keydown saw: '" + k + "'");
            a.Expect(k.Trim() == "", "the canvas's own keys (S, Esc, Ctrl+Down, Ctrl+Z) don't reach the app's key handlers in Shape mode: '" + k + "'");
            await Idle(a);
            // Delete on a selected part: the app's own Delete handler mustn't fire too
            await m.Js("(document.getElementById('k').textContent = '', 'ok')");
            var nb = await m.Js("document.getElementById('n').textContent");
            var cnt = await Mid(m, "[data-t=h]"); await m.Click(cnt.x, cnt.y); await Del(m); await Task.Delay(200);
            var k2 = await m.Js("document.getElementById('k').textContent"); var na = await m.Js("document.getElementById('n').textContent");
            a.Note($"   Delete on the selected heading: app keydown saw '{k2}', count {nb} -> {na}");
            a.Expect(k2.Trim() == "" && na == nb, $"Delete on a selected part doesn't also trigger the app's Delete shortcut (keys '{k2}', count {nb} -> {na})");
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(300);
            await Idle(a);
            // the mode after an agent turn that replaced elements of an app page (the canvas reloads it)
            var modeAfter = await m.Js("document.getElementById('__cz_mode').textContent");
            await Snap(a, "3b-mode-after-agent-turn");
            a.Expect(modeAfter.Contains("Shaping"), "the user was shaping: after the agent's turn the canvas is still in Shape mode (" + modeAfter + ")");
            if (!modeAfter.Contains("Shaping")) { await m.Click(500, 650); await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200); }
            // switching modes mid-drag
            card = await Pad(m, "[data-t=card]");
            await Hold(m, (card.x + 30, card.y + 2), card.x + 230, card.y + 48);
            await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(150);
            await m.Move(card.x + 260, card.y + 80, pressed: true); await Task.Delay(100);
            await m.Up(card.x + 260, card.y + 80); await Task.Delay(300);
            var l = await Layer(m); var g = await Ghosts(m); var md = await m.Js("document.getElementById('__cz_mode').textContent");
            await Snap(a, "4-ctrl-e-mid-drag");
            a.Note($"   after Ctrl+E mid-drag and release: mode '{md}', layer '{l}', ghosts '{g}'");
            a.Expect(l == "" && g == "none", $"switching to Use mode mid-drag puts the part back (no faded original, no floating copy): layer '{l}', ghosts '{g}'");
            // the app still works (the faded copy doesn't eat clicks)
            await m.Click(inc.x, inc.y); await Task.Delay(100);
            a.Note("   count after a click in Use mode: " + await m.Js("document.getElementById('n').textContent"));
            await Task.Delay(1800);
            a.Note("   prompts in all: " + a.Prompts.Count);
        });
        Done(a);
    }

    // ---------- I. hints and panels at a small window: never over what's being worked on ----------

    [Fact]
    public void I_small_window_hints_and_panel_dont_cover_the_work()
    {
        if (!CanvasMouse.Live) return;
        string cards = string.Concat(Enumerable.Range(1, 6).Select(i => $"<div class=\"card\" data-t=\"k{i}\"><h3>Card {i}</h3><p>words of card {i}</p></div>\n"));
        var page = Head + "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n" + cards + "</main>\n</body></html>";
        var a = Scenario("I-small", page, async a =>
        {
            var m = a.M;
            a.Note("   view " + await m.Js("innerWidth + 'x' + innerHeight"));
            // 1. style a card: does the panel sit on it?
            var c = await Pad(m, "[data-t=k2]"); await m.Click(c.x + 30, c.y + 2); await Task.Delay(120);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            var panel = (await m.Js("(() => { const r = document.getElementById('__cz_insp').shadowRoot.querySelector('.p').getBoundingClientRect(); return [r.left, r.top, r.width, r.height].map(Math.round).join(','); })()")).Split(',').Select(double.Parse).ToArray();
            await Field(m, "border-radius", "24px");
            var cr = await Rect(m, "[data-t=k2]");
            var ov = Overlap(panel, cr);
            await Snap(a, "1-panel-over-card");
            a.Note($"   panel {string.Join(",", panel)} over card {string.Join(",", cr)}: {ov:P0}");
            a.Expect(ov < 0.25, $"the style panel doesn't cover the part being styled (covers {ov:P0} of it)");
            await Esc(m); await Esc(m);
            await Idle(a);
            // 2. drag a card to the bottom-left: the hint sits where the user is dropping
            var k5 = await Pad(m, "[data-t=k5]"); await m.Js("scrollTo(0, document.body.scrollHeight), 'ok'"); await Task.Delay(200);
            k5 = await Pad(m, "[data-t=k5]");
            var vh = double.Parse(await m.Js("innerHeight"));
            await Hold(m, (k5.x + 20, k5.y + 6), 60, vh - 50);
            var hint = await Rect(m, "#__cz_hint"); var fl = await Rect(m, "#__cz_layer > *");
            var hov = Overlap(hint, fl);
            await Snap(a, "2-hint-while-dragging-bottom-left");
            a.Note($"   hint {string.Join(",", hint)}; dragged part {string.Join(",", fl)}; overlap {hov:P0}; mode pill {string.Join(",", await Rect(m, "#__cz_mode"))}");
            await Esc(m); await m.Up(60, vh - 50); await Task.Delay(200);
            // 3. the waiting note (bottom right) over a part being changed at the bottom right
            var k6 = await Pad(m, "[data-t=k6]"); await m.Click(k6.x + 30, k6.y + 2); await Del(m); await Task.Delay(300);
            var st = await Rect(m, "#__cz_status");
            var k4 = await Rect(m, "[data-t=k4]");
            a.Note($"   status note {string.Join(",", st)}; k4 {string.Join(",", k4)}");
            await Snap(a, "3-status-note");
            await Idle(a);
        }, 640, 560);
        Done(a);
    }
}
