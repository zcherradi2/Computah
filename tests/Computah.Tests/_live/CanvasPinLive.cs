using System.IO;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The owner's case (2026-12-02): a centred, one-column page (smiley over a platform over a terminal). A platform sketch
/// dropped in the empty top-left corner was baked "right before the terminal" every time, under the smiley. Now a drop
/// on empty space the layout can't honour is pinned there: the preview shows it there, the request asks for exactly
/// that, and an agent that does it leaves nothing to correct. A drop next to a part still goes into the flow.
[Collection("webview2")]
public class CanvasPinLive
{
    const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><title>Terminal X</title>
        <style id="cz-styles">* { box-sizing:border-box; margin:0; padding:0; }
        body { min-height:100vh; display:grid; place-items:center; align-content:center; gap:24px; padding:24px; background:#0b1124; font-family:Consolas,monospace; }
        .terminal { width:min(440px,100%); height:160px; background:#050a14; border:1px solid #27345a; border-radius:14px; color:#a5f3fc; padding:16px }
        .smiley { width:90px; height:90px; background:#34d399; border-radius:50% }
        .platform { width:240px; height:40px; background:#34d399; margin-top:-24px; }</style></head>
        <body><div class="smiley" data-cz-id="smiley"></div><div class="platform" data-cz-id="platform"></div>
        <div class="terminal" data-cz-id="terminal">&gt; planning…</div></body></html>
        """;

    [Fact]
    public void A_drop_in_an_empty_corner_stays_there()
    {
        if (!CanvasMouse.Live) return;
        var prompts = new List<string>();
        var log = CanvasMouse.Run(Page, async m =>
        {
            var notes = new List<string>();
            // a faithful agent: does what the request says (pinned: absolute at the given spot; otherwise before the terminal)
            m.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
            {
                prompts.Add(ctx);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(400);
                    var f = File.ReadAllText(m.Path);
                    var pin = Regex.Match(ctx, @"position:absolute; left:(\d+)px; top:(\d+)px");
                    var el = "<div class=\"platform\" data-cz-id=\"p2\"" + (pin.Success ? $" style=\"position:absolute; left:{pin.Groups[1].Value}px; top:{pin.Groups[2].Value}px; margin:0\"" : "") + "></div>";
                    f = pin.Success ? f.Replace("</body>", el + "</body>") : f.Replace("<div class=\"terminal\"", el + "<div class=\"terminal\"");
                    File.WriteAllText(m.Path, f);
                    await Task.Delay(300); reply("Done.");
                });
            };
            async Task Idle() { for (int i = 0; i < 60; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break; await Task.Delay(150); } await Task.Delay(600); }

            // 1. the owner's drop: a platform sketch dragged to the empty top-left corner and baked there (Ctrl+drop)
            m.W.Add("sk", "<div class=\"platform\" style=\"margin:0\"></div>", 700, 520, 240, 40, false);
            await Task.Delay(300);
            var sk = await m.Box("[data-cz-id=sk]");
            await m.Drag(sk.x + 20, sk.y + 10, 80, 60, "ctrl", 14);
            await Task.Delay(250);
            notes.Add("preview at " + await m.Js("(() => { const n = document.querySelector('[data-cz-pending]'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top); })()"));
            await m.Shot("pin01-preview");
            await Task.Delay(1700); await Idle();
            notes.Add("after agent: " + await m.Js("(() => { const n = document.querySelector('[data-cz-id=p2]'); if (!n) return 'missing'; const r = n.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top); })()") +
                      " chip=" + await m.Js("!!document.getElementById('__cz_spotchip')"));
            await m.Shot("pin02-after");

            // 2. a drop right above the terminal still goes into the flow (not pinned)
            m.W.Add("sk2", "<div class=\"platform\" style=\"margin:0\"></div>", 700, 600, 240, 40, false);
            await Task.Delay(300);
            var sk2 = await m.Box("[data-cz-id=sk2]"); var term = await m.Box("[data-cz-id=terminal]");
            await m.Drag(sk2.x + 20, sk2.y + 10, term.x + 120, term.y + 4, "ctrl", 14);
            await Task.Delay(1700); await Idle();
            return string.Join("\n", notes);
        }, 1000, 700);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "pin.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        Assert.Contains("chip=false", log);
        Assert.Matches(@"preview at (\d{2}),(\d{2})", log);
        Assert.Matches(@"after agent: (\d{2}),(\d{2}) ", log);
        Assert.Contains(prompts, p => p.Contains("pinned exactly where the user dropped it"));
        Assert.Contains(prompts, p => p.Contains("right before <div class=\"terminal\">") && !p.Contains("pinned"));
    }
}
