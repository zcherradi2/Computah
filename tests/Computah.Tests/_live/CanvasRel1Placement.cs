using System.IO;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 1: placement consistency across real-world layouts. Sketches are baked (Ctrl+drop) and page parts
/// press-and-dragged (Ctrl+drop) in seven layouts; for each drop: where the violet preview is, what the request says,
/// where a faithful stand-in agent's edit puts it (and whether Keep my spot cries wolf), and, with an agent that puts it
/// elsewhere, whether Keep my spot shows and its request brings it back to the preview's spot. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel1Placement
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Rel</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; } " +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 } .nb { background:#a78bfa; color:#fff; padding:6px 10px; border-radius:8px; font-weight:600 } ";

    // ---------- the stand-in agent: edits the file as the request says ----------

    /// "faithful": does exactly what each line says. "elsewhere": puts what it adds or moves as the body's first element.
    internal static string Apply(string src, string prompt, string mode, List<string> log)
    {
        foreach (Match it in Regex.Matches(prompt, @"^\d+\. ([\s\S]*?)(?=^\d+\. |^Then reply)", RegexOptions.Multiline))
        {
            var t = it.Groups[1].Value.TrimEnd();
            string el, where;
            if (t.StartsWith("Add this element "))
            {
                int c = t.IndexOf(":\n", StringComparison.Ordinal);
                where = t[17..c];
                el = t[(c + 2)..].Split("\n   (the picture")[0].Trim();
                var word = Regex.Match(el, @"\bNEW[A-Z0-9]+\b").Value;
                if (word.Length > 0 && !el.Contains("data-cz-id")) el = Regex.Replace(el, @"^<(\w+)", m => $"<{m.Groups[1].Value} data-cz-id=\"{word.ToLowerInvariant()}\"");
            }
            else if (t.StartsWith("Move ") || t.StartsWith("Put "))
            {
                var id = Regex.Match(t, "data-cz-id=\"([^\"]+)\"").Groups[1].Value;
                if (id == "" || HtmlSource.Find(src, id) is not { } span) { log.Add("AGENT: can't find the element in: " + t); continue; }
                el = src[span.start..span.end];
                // positioned art: only its offsets change, in place (an agent putting it elsewhere leaves them)
                var off = Regex.Match(t, @"left (-?\d+)px → (-?\d+)px, top (-?\d+)px → (-?\d+)px");
                if (off.Success)
                {
                    if (mode == "elsewhere") { log.Add("AGENT: left the offsets"); continue; }
                    var st = $"left:{off.Groups[2].Value}px; top:{off.Groups[4].Value}px";
                    var moved = Regex.IsMatch(el, @"^<\w+[^>]*\sstyle=""")
                        ? Regex.Replace(el, @"^(<\w+[^>]*\sstyle="")([^""]*)""", m => m.Groups[1].Value + st + "\"")
                        : Regex.Replace(el, @"^<(\w+)", m => $"<{m.Groups[1].Value} style=\"{st}\"");
                    src = src[..span.start] + moved + src[span.end..];
                    continue;
                }
                src = src.Remove(span.start, span.end - span.start);
                if (t.StartsWith("Move ")) { int i = t.IndexOf(" in ", t.IndexOf("data-cz-id", StringComparison.Ordinal), StringComparison.Ordinal); where = t[(i + 1)..].Split(". If it then looks cramped")[0].Split("; the user also changed it")[0]; }
                else { int i = t.IndexOf("placed it: ", StringComparison.Ordinal); where = t[(i + 11)..].Split(". It ended up")[0]; }
                // an agent moving it into the flow drops the old absolute placement only when told to (it isn't): keep as is
            }
            else { log.Add("AGENT: unknown line: " + t); continue; }
            src = Insert(src, el, where, mode, log);
        }
        return src;
    }

    static string Insert(string src, string el, string where, string mode, List<string> log)
    {
        int bodyOpen = Regex.Match(src, @"<body\b[^>]*>").Index + Regex.Match(src, @"<body\b[^>]*>").Length;
        if (mode == "elsewhere") return src.Insert(bodyOpen, el);
        var pin = Regex.Match(where, @"position:absolute; left:(-?\d+)px; top:(-?\d+)px; margin:0");
        if (where.Contains("pinned") && pin.Success)
        {
            var st = pin.Value;
            el = Regex.IsMatch(el, @"^<\w+[^>]*\sstyle=""")
                ? Regex.Replace(el, @"^(<\w+[^>]*\sstyle="")([^""]*)""", m => m.Groups[1].Value + m.Groups[2].Value.TrimEnd().TrimEnd(';') + (m.Groups[2].Value.Trim().Length > 0 ? "; " : "") + st + "\"")
                : Regex.Replace(el, @"^<(\w+)", m => $"<{m.Groups[1].Value} style=\"{st}\"");
            return src.Insert(src.LastIndexOf("</body>", StringComparison.Ordinal), el);
        }
        var w = Regex.Match(where, @"^in (?<p>.*?), (?:right (?<side>after|before) (?<r>.*)|as its first child)", RegexOptions.Singleline);
        if (!w.Success) { log.Add("AGENT: can't read where: " + where); return src; }
        var refId = Regex.Match(w.Groups["r"].Value, "data-cz-id=\"([^\"]+)\"").Groups[1].Value;
        if (w.Groups["r"].Success && w.Groups["r"].Value.Length > 0)
        {
            if (refId == "" || HtmlSource.Find(src, refId) is not { } rs) { log.Add("AGENT: ambiguous ref: " + w.Groups["r"].Value); return src; }
            return w.Groups["side"].Value == "after" ? src.Insert(rs.end, el) : src.Insert(rs.start, el);
        }
        var pId = Regex.Match(w.Groups["p"].Value, "data-cz-id=\"([^\"]+)\"").Groups[1].Value;
        if (w.Groups["p"].Value.StartsWith("the page body")) return src.Insert(bodyOpen, el);
        if (pId == "" || HtmlSource.Find(src, pId) is not { } ps) { log.Add("AGENT: ambiguous parent: " + w.Groups["p"].Value); return src; }
        int open = src.IndexOf('>', ps.start) + 1;
        return src.Insert(open, el);
    }

    // ---------- driving ----------

    sealed class Ctx
    {
        public required CanvasMouse M;
        public string Mode = "faithful";
        public readonly List<string> Prompts = new(), Log = new();
        public string Name = "";
        public int N;
        public string HintSeen = "";
    }

    static async Task Wire(Ctx c)
    {
        c.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            c.Prompts.Add($"[{c.Name} #{c.N} agent={c.Mode}]\n" + ctx);
            var mode = c.Mode;
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                var log = new List<string>();
                File.WriteAllText(c.M.Path, Apply(File.ReadAllText(c.M.Path), ctx, mode, log));
                lock (c.Log) c.Log.AddRange(log.Select(l => $"  [{c.Name} #{c.N}] {l}"));
                await Task.Delay(300); reply("Done.");
            });
        };
        await Task.CompletedTask;
    }

    static async Task Idle(CanvasMouse m)
    {
        await Task.Delay(1700);
        for (int i = 0; i < 80; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break; await Task.Delay(150); }
        await Task.Delay(700);
    }

    const string RectJs = "(n => { if (!n) return 'none'; const r = n.getBoundingClientRect(); return [Math.round(r.left + scrollX), Math.round(r.top + scrollY), Math.round(r.width), Math.round(r.height)].join(','); })";
    static Task<string> PageRect(CanvasMouse m, string sel) => m.Js($"{RectJs}(document.querySelector({System.Text.Json.JsonSerializer.Serialize(sel)}))");

    static int[] P(string r) => r == "none" || r == "" ? Array.Empty<int>() : r.Split(',').Select(int.Parse).ToArray();
    static int Off(string a, string b) { var x = P(a); var y = P(b); return x.Length < 2 || y.Length < 2 ? 9999 : Math.Max(Math.Abs(x[0] - y[0]), Math.Abs(x[1] - y[1])); }

    /// One drop and its whole round trip. `grab` lifts: a sketch made at (sx,sy) or a page part (selector). Drag to the
    /// viewport point (tx,ty) (where the grabbed point ends). Returns a record line; adds asserts' facts to the log.
    static async Task<Drop> DoDrop(Ctx c, string step, string? sketchHtml, string? partSel, (int x, int y) target, int sw = 200, int sh = 40, string mods = "ctrl")
    {
        var m = c.M; c.N++;
        double gx, gy;
        if (sketchHtml != null)
        {
            var sid = "sk" + c.N;
            var sy0 = int.Parse(await m.Js("String(Math.round(scrollY))"));
            m.W.Add(sid, sketchHtml, 760, sy0 + 560, sw, sh, false);
            await Task.Delay(300);
            var b = await m.Box($"[data-cz-id={sid}]");
            gx = b.x + 8; gy = b.y + 8;
        }
        else
        {
            var b = await m.Box(partSel!);
            // a leaf is grabbed in its middle; a box with parts inside, by its own padding (not one of its parts)
            var leaf = await m.Js($"String(document.querySelector({System.Text.Json.JsonSerializer.Serialize(partSel)}).children.length === 0)") == "true";
            gx = leaf ? b.x + b.w / 2 : b.x + 5; gy = leaf ? b.y + b.h / 2 : b.y + 5;
        }
        // press, move like a hand, read the floating thing's box just before letting go, release (with Ctrl: placed at once)
        await m.Move(gx, gy); await m.Down(gx, gy, mods);
        for (int i = 1; i <= 14; i++) { await m.Move(gx + (target.x - gx) * i / 14, gy + (target.y - gy) * i / 14, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(target.x, target.y, mods, pressed: true); await Task.Delay(120);   // a hand pauses before letting go
        c.HintSeen = await m.Js("(document.getElementById('__cz_hint') || {}).textContent || ''");
        var dropped = await m.Js($"{RectJs}(document.querySelector('#__cz_layer > *:last-child') || null)");
        var dropLine = await m.Js($"{RectJs}(document.getElementById('__cz_drop'))");
        var sy = int.Parse(await m.Js("String(Math.round(scrollY))"));
        await m.Shot($"{c.Name}-{c.N:00}a-dragging");
        await m.Up(target.x, target.y, mods);
        await Task.Delay(300);
        var preview = await m.Js($"{RectJs}(document.querySelector('[data-cz-pending=add],[data-cz-pending=move]'))");
        var previewParent = await m.Js("(() => { const n = document.querySelector('[data-cz-pending=add],[data-cz-pending=move]'); if (!n) return 'none'; const p = n.parentElement; return (p.dataset.czId || p.tagName.toLowerCase()) + ' pos=' + getComputedStyle(n).position; })()");
        await m.Shot($"{c.Name}-{c.N:00}b-preview");
        var before = c.Prompts.Count;
        await Idle(m);
        var prompt = c.Prompts.Count > before ? c.Prompts[^1] : "(no request)";
        var d = new Drop { Sy = sy, Step = step, Dropped = dropped, DropLine = dropLine, Preview = preview, PreviewParent = previewParent, Prompt = prompt };
        d.Words = sketchHtml != null ? Regex.Match(sketchHtml, @"NEW[A-Z0-9]+").Value.ToLowerInvariant() : partSel!;
        var sel = sketchHtml != null ? $"[data-cz-id={d.Words}]" : partSel!;
        d.After = await PageRect(m, sel);
        d.Chip = await m.Js("!!document.getElementById('__cz_spotchip')") == "true";
        await m.Shot($"{c.Name}-{c.N:00}c-after-{c.Mode}");
        if (d.Chip)
        {
            d.ChipAt = await PageRect(m, "#__cz_spot");
            // Keep my spot, clicked: the request, then a faithful agent
            var mode0 = c.Mode; c.Mode = "faithful";
            var chip = await m.Box("#__cz_spotchip");
            await m.Click(chip.x + 10, chip.y + 6);
            var b2 = c.Prompts.Count;
            await Idle(m);
            d.SpotPrompt = c.Prompts.Count > b2 ? c.Prompts[^1] : "(no request)";
            d.Fixed = await PageRect(m, sel);
            d.ChipAgain = await m.Js("!!document.getElementById('__cz_spotchip')") == "true";
            await m.Shot($"{c.Name}-{c.N:00}d-kept");
            c.Mode = mode0;
        }
        c.Log.Add($"[{c.Name} #{c.N}] {step} | agent={c.Mode}\n   dropped(page)={dropped} dropLine(page)={dropLine} scrollY={d.Sy} hint=\"{c.HintSeen}\"\n   preview={preview} in {previewParent} (preview-vs-drop {Off(preview, dropped)}px)\n" +
                  $"   after agent={d.After} (after-vs-preview {Off(d.After, preview)}px) chip={d.Chip}" +
                  (d.Chip ? $"\n   chip spot={d.ChipAt}; after Keep my spot: {d.Fixed} (vs preview {Off(d.Fixed, preview)}px) chipAgain={d.ChipAgain}" : "") +
                  "\n   request: " + Regex.Match(prompt, @"^1\. .*$", RegexOptions.Multiline).Value +
                  (d.SpotPrompt != null ? "\n   spot request: " + Regex.Match(d.SpotPrompt, @"^1\. .*$", RegexOptions.Multiline).Value : ""));
        return d;
    }

    sealed class Drop
    {
        public string Step = "", Dropped = "", DropLine = "", Preview = "", PreviewParent = "", Prompt = "", After = "", Words = "";
        public bool Chip, ChipAgain; public int Sy; public string? ChipAt, SpotPrompt, Fixed;
    }

    static (List<Drop> drops, Ctx ctx) Scenario(string name, string html, Func<Ctx, List<Drop>, Task> act, int w = 1000, int h = 700)
    {
        var drops = new List<Drop>(); Ctx? cx = null;
        CanvasMouse.Run(html, async m =>
        {
            cx = new Ctx { M = m, Name = name };
            await Wire(cx);
            await m.Shot($"{name}-00-start");
            await act(cx, drops);
            File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path));
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", cx!.Log) + "\n\n----- prompts -----\n" + string.Join("\n\n", cx.Prompts));
        return (drops, cx);
    }

    static string Badge(string word, string extra = "") => $"<div class=\"nb\" style=\"{extra}\">{word}</div>";

    // ---------- 1. centred column inside a full-height wrapper (the owner's page, one level down) ----------

    const string Centred = Head + ".app { min-height:100vh; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:24px; padding:24px; background:#0b1124 } " +
        ".smiley { width:90px; height:90px; background:#34d399; border-radius:50% } .platform { width:240px; height:40px; background:#34d399 } " +
        ".terminal { width:440px; height:160px; background:#050a14; border:1px solid #27345a; border-radius:14px; color:#a5f3fc; padding:16px; font-family:Consolas,monospace }</style></head>" +
        "<body><div class=\"app\" data-cz-id=\"app\"><div class=\"smiley\" data-cz-id=\"smiley\"></div><div class=\"platform\" data-cz-id=\"platform\"></div>" +
        "<div class=\"terminal\" data-cz-id=\"terminal\">&gt; planning…</div></div></body></html>";

    [Fact]
    public void L1_centred_column_in_a_wrapper()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L1-centred", Centred, async (c, d) =>
        {
            d.Add(await DoDrop(c, "platform sketch to the empty top-left corner", Badge("NEWA", "width:200px;height:40px"), null, (70, 60)));
            d.Add(await DoDrop(c, "sketch just above the terminal", Badge("NEWB"), null, (420, 420)));
            c.Mode = "elsewhere";
            d.Add(await DoDrop(c, "sketch in the empty right side, agent puts it elsewhere", Badge("NEWC"), null, (820, 300)));
        });
        // the owner's pain, one level down: the corner of a centred page made of a wrapper is still "empty space"
        Assert.True(Off(d[0].Preview, d[0].Dropped) <= 12, "L1 corner drop: preview " + d[0].Preview + " vs dropped " + d[0].Dropped);
        Assert.True(Off(d[0].After, d[0].Preview) <= 4 && !d[0].Chip, "L1 corner drop: after " + d[0].After + " vs preview " + d[0].Preview);
        // an agent that put it at the top of the page, before the wrapper that holds the terminal: Keep my spot must show
        Assert.True(d[2].Chip, "L1 elsewhere: no Keep my spot though it is at " + d[2].After + ", not at " + d[2].Preview);
    }

    // ---------- 1b. a centred body that is itself positioned (max-width, margin auto, position:relative) ----------

    const string BodyBox = Head + "body { position:relative; max-width:640px; margin:0 auto; min-height:100vh; padding:40px 24px; background:#fff } " +
        "h1 { margin-bottom:16px } p { margin-bottom:12px; line-height:1.5 }</style></head><body>" +
        "<h1 data-cz-id=\"title\">A centred body</h1><p data-cz-id=\"p1\">First paragraph of words that wrap a little in the column.</p>" +
        "<p data-cz-id=\"p2\">Second paragraph, also in the column.</p></body></html>";

    [Fact]
    public void L1b_centred_positioned_body()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L1b-bodybox", BodyBox, async (c, d) =>
        {
            d.Add(await DoDrop(c, "sketch in the left margin outside the column", Badge("NEWE"), null, (40, 300)));
            d.Add(await DoDrop(c, "sketch in the empty lower part of the column", Badge("NEWF"), null, (400, 520)));
        });
        foreach (var x in d)
        {
            Assert.True(Off(x.Preview, x.Dropped) <= 12, x.Step + ": preview " + x.Preview + " vs dropped " + x.Dropped);
            Assert.False(x.Chip, x.Step + ": Keep my spot after a faithful agent");
            if (x.Chip) Assert.True(Off(x.Fixed!, x.Dropped) <= 12, x.Step + ": after Keep my spot it is at " + x.Fixed + ", not where dropped " + x.Dropped);
        }
    }

    // ---------- 2. a flex toolbar (space-between) ----------

    const string Toolbar = Head + ".bar { display:flex; justify-content:space-between; align-items:center; padding:14px 24px; background:#fff; border-bottom:1px solid #ddd } " +
        ".logo { font-weight:800; font-size:20px } .links { display:flex; gap:18px } .links a { color:#333; text-decoration:none } button { padding:8px 14px; border-radius:8px; border:0; background:#111; color:#fff } " +
        "main { padding:40px 24px } main h1 { font-size:36px }</style></head><body>" +
        "<header class=\"bar\" data-cz-id=\"bar\"><div class=\"logo\" data-cz-id=\"logo\">Acme</div><nav class=\"links\" data-cz-id=\"links\"><a data-cz-id=\"home\">Home</a><a data-cz-id=\"docs\">Docs</a><a data-cz-id=\"blog\">Blog</a></nav>" +
        "<button data-cz-id=\"signin\">Sign in</button></header><main data-cz-id=\"main\"><h1 data-cz-id=\"hero\">Build faster</h1><p data-cz-id=\"lede\">A tagline under it.</p></main></body></html>";

    [Fact]
    public void L2_flex_toolbar()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L2-toolbar", Toolbar, async (c, d) =>
        {
            var docs = await c.M.Box("[data-cz-id=docs]"); var blog = await c.M.Box("[data-cz-id=blog]");
            d.Add(await DoDrop(c, "small sketch link between Docs and Blog", Badge("NEWG", "padding:2px 6px"), null, ((int)(docs.x + docs.w + 4), (int)docs.y + 2), 60, 22));
            var logo = await c.M.Box("[data-cz-id=logo]");
            d.Add(await DoDrop(c, "Sign in button dragged to right after the logo", null, "[data-cz-id=signin]", ((int)(logo.x + logo.w + 20), (int)logo.y + 6)));
            c.Mode = "elsewhere";
            d.Add(await DoDrop(c, "sketch in the empty middle of the bar, agent puts it elsewhere", Badge("NEWH", "padding:2px 6px"), null, (330, 20), 60, 22));
        });
        Assert.Contains("right before <a> \"Blog\"", d[0].Prompt);
        Assert.True(d[2].Chip, "L2 elsewhere: no Keep my spot though it is at " + d[2].After + ", not at " + d[2].Preview);
    }

    // ---------- 3. a CSS grid of cards ----------

    static readonly string Cards = Head + ".grid { display:grid; grid-template-columns:repeat(3, 1fr); gap:24px; padding:32px; max-width:900px } " +
        ".card { background:#fff; border-radius:12px; padding:16px; box-shadow:0 1px 4px rgba(0,0,0,.1); min-height:140px } .card h3 { margin-bottom:8px }</style></head><body>" +
        "<section class=\"grid\" data-cz-id=\"grid\">" + string.Concat(Enumerable.Range(1, 5).Select(i => $"<div class=\"card\" data-cz-id=\"c{i}\"><h3 data-cz-id=\"h{i}\">Card {i}</h3><p data-cz-id=\"t{i}\">Some words for card {i}.</p></div>")) +
        "</section></body></html>";

    [Fact]
    public void L3_grid_of_cards()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L3-grid", Cards, async (c, d) =>
        {
            var c2 = await c.M.Box("[data-cz-id=c2]"); var c3 = await c.M.Box("[data-cz-id=c3]");
            d.Add(await DoDrop(c, "card-sized sketch in the gap between card 2 and card 3", Badge("NEWI", "height:140px"), null, ((int)(c2.x + c2.w + 2), (int)c2.y + 8), 260, 140));
            var c5 = await c.M.Box("[data-cz-id=c5]");
            d.Add(await DoDrop(c, "card-sized sketch in the empty cell after the last card", Badge("NEWJ", "height:140px"), null, ((int)(c5.x + c5.w + 40), (int)c5.y + 8), 260, 140));
            var c1 = await c.M.Box("[data-cz-id=c1]");
            d.Add(await DoDrop(c, "card 5 dragged onto card 1's left part", null, "[data-cz-id=c5]", ((int)c1.x + 10, (int)c1.y + 10)));
            c1 = await c.M.Box("[data-cz-id=c1]");
            d.Add(await DoDrop(c, "card 5 Shift+dragged onto card 1's left part", null, "[data-cz-id=c5]", ((int)c1.x + 10, (int)c1.y + 10), mods: "ctrlshift"));
            c.Mode = "elsewhere";
            var h2 = await c.M.Box("[data-cz-id=c2]");
            d.Add(await DoDrop(c, "small badge onto card 2's middle, agent puts it elsewhere", Badge("NEWK"), null, ((int)h2.x + 30, (int)(h2.y + h2.h / 2)), 80, 28));
        });
        // a card is a part, not "a whole section": it lifts on a plain press-and-drag (no text selection across cards)
        Assert.True(d[2].Preview != "none", "L3: card 5 didn't lift: " + c.Log[2]);
    }

    // ---------- 4. a two-column article with a sidebar ----------

    const string Article = Head + ".page { display:grid; grid-template-columns:1fr 260px; gap:32px; max-width:960px; margin:0 auto; padding:32px } " +
        "article p { margin-bottom:14px; line-height:1.6 } article h1 { margin-bottom:12px } aside .box { background:#fff; border-radius:10px; padding:14px; margin-bottom:14px }</style></head><body>" +
        "<div class=\"page\" data-cz-id=\"page\"><article data-cz-id=\"art\"><h1 data-cz-id=\"ah\">The article</h1>" +
        "<p data-cz-id=\"a1\">Paragraph one with a few lines of text that wrap across the column so it is tall enough to matter here.</p>" +
        "<p data-cz-id=\"a2\">Paragraph two with a few lines of text that wrap across the column so it is tall enough to matter here.</p>" +
        "<p data-cz-id=\"a3\">Paragraph three with a few lines of text that wrap across the column so it is tall enough to matter here.</p>" +
        "<p data-cz-id=\"a4\">Paragraph four with a few lines of text that wrap across the column so it is tall enough to matter here.</p></article>" +
        "<aside data-cz-id=\"side\"><div class=\"box\" data-cz-id=\"s1\">Newsletter</div><div class=\"box\" data-cz-id=\"s2\">Related posts</div></aside></div></body></html>";

    [Fact]
    public void L4_article_with_sidebar()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L4-article", Article, async (c, d) =>
        {
            var a2 = await c.M.Box("[data-cz-id=a2]");
            d.Add(await DoDrop(c, "sketch between paragraph 2 and 3", Badge("NEWL"), null, ((int)a2.x + 40, (int)(a2.y + a2.h - 4)), 300, 36));
            var s2 = await c.M.Box("[data-cz-id=s2]");
            d.Add(await DoDrop(c, "sketch in the empty space under the sidebar", Badge("NEWM"), null, ((int)s2.x + 10, (int)(s2.y + s2.h + 120)), 220, 36));
            var a1 = await c.M.Box("[data-cz-id=a1]");
            d.Add(await DoDrop(c, "sidebar box 1 dragged between paragraph 1 and 2", null, "[data-cz-id=s1]", ((int)a1.x + 40, (int)(a1.y + a1.h - 2))));
            c.Mode = "elsewhere";
            var a3 = await c.M.Box("[data-cz-id=a3]");
            d.Add(await DoDrop(c, "sketch under paragraph 3, agent puts it elsewhere", Badge("NEWN"), null, ((int)a3.x + 40, (int)(a3.y + a3.h - 4)), 300, 36));
        });
    }

    // ---------- 5. a hero with absolutely positioned art ----------

    const string Art = Head + ".hero { position:relative; height:420px; background:#0f172a; color:#fff; overflow:hidden; display:flex; align-items:center; justify-content:center } " +
        ".blob { position:absolute; border-radius:50%; } .b1 { width:120px; height:120px; left:60px; top:50px; background:#f472b6 } .b2 { width:80px; height:80px; right:90px; bottom:60px; background:#38bdf8 } " +
        ".hero h1 { font-size:42px; position:relative } .below { padding:30px }</style></head><body>" +
        "<section class=\"hero\" data-cz-id=\"hero\"><div class=\"blob b1\" data-cz-id=\"blob1\"></div><div class=\"blob b2\" data-cz-id=\"blob2\"></div><h1 data-cz-id=\"ht\">Hello art</h1></section>" +
        "<div class=\"below\" data-cz-id=\"below\"><p data-cz-id=\"bp\">Below the hero.</p></div></body></html>";

    [Fact]
    public void L5_absolutely_positioned_art()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L5-art", Art, async (c, d) =>
        {
            d.Add(await DoDrop(c, "pink blob (absolute) dragged to the right part of the hero", null, "[data-cz-id=blob1]", (700, 120)));
            d.Add(await DoDrop(c, "sketch dropped on the empty top-right of the hero", Badge("NEWO"), null, (760, 40), 120, 32));
        });
        // what a designer expects: the art goes where it was dropped
        Assert.True(Off(d[0].Preview, d[0].Dropped) <= 12, "L5 blob: preview " + d[0].Preview + " vs dropped " + d[0].Dropped);
        Assert.True(Off(d[0].After, d[0].Dropped) <= 12, "L5 blob: after agent " + d[0].After + " vs dropped " + d[0].Dropped);
        Assert.False(d[0].Chip, "L5 blob: Keep my spot after a faithful move (a false alarm)");
    }

    // ---------- 6. a long scrolled page ----------

    static readonly string Long = Head + "section { max-width:560px; margin:0 auto; padding:40px 0; min-height:560px; border-bottom:1px solid #ddd } section p { margin-bottom:14px }</style></head><body>" +
        string.Concat(Enumerable.Range(1, 5).Select(i => $"<section data-cz-id=\"sec{i}\"><h2 data-cz-id=\"sh{i}\">Section {i}</h2><p data-cz-id=\"sp{i}a\">First words of section {i}.</p><p data-cz-id=\"sp{i}b\">More words of section {i}.</p></section>")) +
        "</body></html>";

    [Fact]
    public void L6_long_scrolled_page()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L6-long", Long, async (c, d) =>
        {
            await c.M.Js("(scrollTo(0, document.querySelector('[data-cz-id=sec3]').offsetTop - 60), 'ok')"); await Task.Delay(300);
            var p = await c.M.Box("[data-cz-id=sp3a]");
            d.Add(await DoDrop(c, "scrolled 1500: sketch between the two paragraphs of section 3", Badge("NEWP"), null, ((int)p.x + 30, (int)(p.y + p.h - 2)), 260, 30));
            d.Add(await DoDrop(c, "scrolled: sketch in the empty left margin", Badge("NEWQ"), null, (40, 300), 120, 30));
            c.Mode = "elsewhere";
            var p4 = await c.M.Box("[data-cz-id=sp3b]");
            d.Add(await DoDrop(c, "scrolled: sketch after section 3's last paragraph, agent puts it elsewhere", Badge("NEWR"), null, ((int)p4.x + 30, (int)(p4.y + p4.h + 4)), 260, 30));
        });
        Assert.True(Off(d[1].Preview, d[1].Dropped) <= 12, "L6 margin drop: preview " + d[1].Preview + " vs dropped " + d[1].Dropped);
        // while dragging, the cyan line said where it would go: it must not show a flow slot for a drop that gets pinned
        var dl = P(d[1].DropLine);
        Assert.True(dl.Length == 4 && Math.Abs(dl[1] - P(d[1].Preview)[1]) <= 48 && Math.Abs(dl[0] - P(d[1].Preview)[0]) <= 48,
                    "L6 margin drop: the drag showed a line at " + d[1].DropLine + " (page) but it was placed at " + d[1].Preview);
    }

    // ---------- 7. nested flex ----------

    const string Nested = Head + ".row { display:flex; gap:20px; padding:24px } .col { display:flex; flex-direction:column; gap:14px; flex:1 } " +
        ".card { background:#fff; border-radius:10px; padding:12px; display:flex; flex-wrap:wrap; gap:8px; min-height:64px } .chip { background:#e0e7ff; padding:4px 10px; border-radius:999px }</style></head><body>" +
        "<div class=\"row\" data-cz-id=\"row\"><div class=\"col\" data-cz-id=\"colA\"><div class=\"card\" data-cz-id=\"cardA\"><span class=\"chip\" data-cz-id=\"ch1\">Alpha</span><span class=\"chip\" data-cz-id=\"ch2\">Beta</span></div>" +
        "<div class=\"card\" data-cz-id=\"cardB\"><span class=\"chip\" data-cz-id=\"ch3\">Gamma</span><span class=\"chip\" data-cz-id=\"ch4\">Delta</span><span class=\"chip\" data-cz-id=\"ch5\">Epsilon</span></div></div>" +
        "<div class=\"col\" data-cz-id=\"colB\"><div class=\"card\" data-cz-id=\"cardC\"><span class=\"chip\" data-cz-id=\"ch6\">Zeta</span></div></div></div></body></html>";

    [Fact]
    public void L7_nested_flex()
    {
        if (!CanvasMouse.Live) return;
        var (d, c) = Scenario("L7-nested", Nested, async (c, d) =>
        {
            var ch4 = await c.M.Box("[data-cz-id=ch4]");
            d.Add(await DoDrop(c, "chip Alpha dragged between Gamma's neighbours Delta and Epsilon", null, "[data-cz-id=ch1]", ((int)(ch4.x + ch4.w - 4), (int)ch4.y + 4)));
            var cc = await c.M.Box("[data-cz-id=cardC]");
            d.Add(await DoDrop(c, "chip sketch in the empty right part of card C", "<span class=\"chip\">NEWS</span>", null, ((int)(cc.x + cc.w - 80), (int)cc.y + 14), 60, 24));
            c.Mode = "elsewhere";
            var ch2 = await c.M.Box("[data-cz-id=ch2]");
            d.Add(await DoDrop(c, "chip Zeta dragged after Beta, agent puts it elsewhere", null, "[data-cz-id=ch6]", ((int)(ch2.x + ch2.w + 6), (int)ch2.y + 4)));
        });
    }
}
