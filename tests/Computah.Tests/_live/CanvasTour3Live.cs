using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 2 by mouse: an app is usable (Use mode) and keeps its state when the agent saves; Ctrl+Z takes a request back
/// before it leaves; what the agent didn't do comes back; a restyled lifted card sends its new HTML.
[Collection("webview2")]
public class CanvasTour3Live
{
    const string App = """
        <!doctype html><html><head><meta charset="utf-8"><title>Counter</title>
        <style id="cz-styles">body{margin:0;font:16px 'Segoe UI',sans-serif;background:#f8fafc}main{padding:40px;display:flex;gap:16px;align-items:center}
        .btn{background:#4f46e5;color:#fff;border:0;border-radius:8px;padding:10px 16px;font:inherit}.card{background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:16px;width:180px}</style></head>
        <body><main data-cz-id="main"><h2 data-cz-id="title">Counter</h2><button class="btn" id="inc" data-cz-id="inc">+1</button><span id="count" data-cz-id="count">0</span></main>
        <section style="display:flex;gap:16px;padding:0 40px" data-cz-id="row"><div class="card" data-cz-id="k1">One</div><div class="card" data-cz-id="k2">Two</div></section>
        <script>let n = 0; inc.onclick = () => { count.textContent = ++n; };</script></body></html>
        """;

    [Fact]
    public void Tour()
    {
        if (!CanvasMouse.Live) return;
        var prompts = new List<string>();
        var log = CanvasMouse.Run(App, async m =>
        {
            var notes = new List<string>();
            var edits = new Queue<Func<string, string>?>();
            m.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
            {
                prompts.Add(ctx);
                var edit = edits.Count > 0 ? edits.Dequeue() : null;
                _ = Task.Run(async () => { await Task.Delay(400); if (edit != null) File.WriteAllText(m.Path, edit(File.ReadAllText(m.Path))); await Task.Delay(300); reply(edit != null ? "Done." : "I left it as is."); });
            };
            async Task Idle() { for (int i = 0; i < 50; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") return; await Task.Delay(150); } }

            // 1. the app opens in Use mode: clicking +1 counts
            notes.Add("mode: " + await m.Js("document.getElementById('__cz_mode').textContent"));
            var inc = await m.Box("#inc");
            await m.Click(inc.x + 10, inc.y + 10); await m.Click(inc.x + 10, inc.y + 10); await m.Click(inc.x + 10, inc.y + 10);
            notes.Add("count: " + await m.Js("count.textContent"));
            await m.Shot("v01-use-mode");
            // 2. the agent saves a change elsewhere: the count stays 3
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace(">Counter</h2>", ">Clicks</h2>"));
            await Task.Delay(500);
            notes.Add("after agent save: " + await m.Js("document.querySelector('[data-cz-id=title]').textContent + ' ' + count.textContent"));
            await m.Shot("v02-state-kept");
            // 3. Ctrl+E: shape. Style a card's padding, then Ctrl+Z inside the pause: nothing is sent
            await m.Key("e", "ctrl", "KeyE", 69);
            notes.Add("mode2: " + await m.Js("document.getElementById('__cz_mode').textContent"));
            var k1 = await m.Box("[data-cz-id=k1]");
            await m.Click(k1.x + 20, k1.y + 20);
            await m.Key("s", code: "KeyS", vk: 83);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"padding\"]'); i.value = '40px'; i.dispatchEvent(new Event('input')); return 1; })()");
            await m.Key("Escape", code: "Escape", vk: 27);
            await m.Shot("v03-pause-chip");
            await m.Key("z", "ctrl", "KeyZ", 90);
            await Task.Delay(1800);
            notes.Add("taken back: sent=" + prompts.Count + " padding=" + await m.Js("getComputedStyle(document.querySelector('[data-cz-id=k1]')).paddingTop"));
            // 4. a sketch baked, but the agent doesn't add it: the sketch comes back, the note says so
            m.W.Add("tag", "<b style=\"background:#fde68a;padding:4px 8px;border-radius:6px\">Beta tag</b>", 500, 300, null, null, false);
            await Task.Delay(300);
            edits.Enqueue(null);
            var tg = await m.Box("[data-cz-id=tag]"); var title = await m.Box("[data-cz-id=title]");
            await m.Drag(tg.x + 5, tg.y + 5, title.x + title.w + 10, title.y + 10, "ctrl");
            await Task.Delay(1700); await Idle();
            notes.Add("missed: sketch back=" + await m.Js("!!document.querySelector('#__cz_layer [data-cz-id=tag]')") + " note=" + await m.Js("(document.getElementById('__cz_status') || {}).textContent || ''"));
            await m.Shot("v04-not-applied");
            // 5. lift card Two, restyle it (radius), drop it before One with a plain drop and the Place chip
            await m.Js("__czApi.unbake('k2')");
            await m.Js("__czApi.inspect('k2')");
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"border-radius\"]'); i.value = '24px'; i.dispatchEvent(new Event('input')); return 1; })()");
            await m.Key("Escape", code: "Escape", vk: 27);
            var k2 = await m.Box("#__cz_layer [data-cz-id=k2]"); k1 = await m.Box("[data-cz-id=k1]");
            await m.Drag(k2.x + 20, k2.y + 20, k1.x + 10, k1.y + 20);
            await m.Shot("v05-place-chip");
            var chip = await m.Box("#__cz_place");
            edits.Enqueue(f => f.Replace("<div class=\"card\" data-cz-id=\"k2\">Two</div>", "").Replace("<div class=\"card\" data-cz-id=\"k1\">", "<div class=\"card\" data-cz-id=\"k2\" style=\"border-radius:24px\">Two</div><div class=\"card\" data-cz-id=\"k1\">"));
            await m.Click(chip.x + 10, chip.y + 8);
            await Task.Delay(1700); await Idle();
            notes.Add("row: " + await m.Js("[...document.querySelector('[data-cz-id=row]').children].filter(n => getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_ghost')).map(n => n.dataset.czId).join(',')"));
            await m.Shot("v06-moved");
            return string.Join("\n", notes);
        }, 1000, 600);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "tour3.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        Assert.Contains("mode: ▶ Using the app", log);
        Assert.Contains("count: 3", log);
        Assert.Contains("after agent save: Clicks 3", log);
        Assert.Contains("taken back: sent=0 padding=16px", log);
        Assert.Contains("missed: sketch back=true", log);
        Assert.Contains("row: k2,k1", log);
        Assert.Contains(prompts, p => p.Contains("As they made it") && p.Contains("border-radius: 24px"));
    }
}
