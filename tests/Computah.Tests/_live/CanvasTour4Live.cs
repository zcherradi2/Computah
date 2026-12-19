using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 3 by mouse: the blank page asks (with drawn boxes as a layout); a pasted picture becomes a file in assets/;
/// Tab makes a style change for all the cards sharing its rule; a baked card with a title and a body isn't "missed".
[Collection("webview2")]
public class CanvasTour4Live
{
    [Fact]
    public void Tour()
    {
        if (!CanvasMouse.Live) return;
        var prompts = new List<string>();
        string? assetsDir = null;
        var log = CanvasMouse.Run(CanvasBoard.EmptyPage("Blank"), async m =>
        {
            var notes = new List<string>();
            assetsDir = Path.Combine(Path.GetDirectoryName(m.Path)!, "assets");
            var edits = new Queue<Func<string, string>?>();
            m.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
            {
                prompts.Add(ctx + "\n>> " + text);
                var edit = edits.Count > 0 ? edits.Dequeue() : null;
                _ = Task.Run(async () => { await Task.Delay(400); if (edit != null) File.WriteAllText(m.Path, edit(File.ReadAllText(m.Path))); await Task.Delay(300); reply("Done."); });
            };
            async Task Idle() { for (int i = 0; i < 50; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") return; await Task.Delay(150); } }

            // 1. blank: a box drawn first (a sketch), then the question answered
            notes.Add("blank: " + await m.Js("!!document.getElementById('__cz_blank')"));
            m.W.Add("box", "<div style=\"padding:20px;background:#e0e7ff\">Hero</div>", 100, 80, 600, 160, false);
            await Task.Delay(300);
            await m.Shot("w01-blank");
            var inp = await m.Box("#__cz_blank input");
            await m.Click(inp.x + 20, inp.y + inp.h / 2);
            await m.Type("A pricing page");
            edits.Enqueue(f => f.Replace("<body></body>", "<body><section class=\"grid\" data-cz-id=\"grid\"><div class=\"card\" data-cz-id=\"a\"><h3>Basic</h3><p>Free</p></div><div class=\"card\" data-cz-id=\"b\"><h3>Pro</h3><p>$9</p></div><div class=\"card\" data-cz-id=\"c\"><h3>Team</h3><p>$29</p></div></section></body>")
                                  .Replace("<style id=\"cz-styles\"></style>", "<style id=\"cz-styles\">.grid{display:flex;gap:16px;padding:40px}.card{background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:16px;width:200px}</style>"));
            await m.Key("Enter", code: "Enter", vk: 13);
            for (int i = 0; i < 40 && await m.Js("document.querySelectorAll('.card').length") != "3"; i++) await Task.Delay(150);
            await Task.Delay(400);
            notes.Add("after start: cards=" + await m.Js("document.querySelectorAll('.card').length") + " blank=" + await m.Js("!!document.getElementById('__cz_blank')") + " sketches=" + await m.Js("document.getElementById('__cz_layer').children.length"));
            await m.Shot("w02-page");

            // 2. a picture pasted: it becomes assets/logo.png and a sketch
            await m.Move(500, 350);
            await m.Js("(() => { const c = document.createElement('canvas'); c.width = 64; c.height = 32; c.getContext('2d').fillRect(0, 0, 64, 32); " +
                       "c.toBlob(b => { const dt = new DataTransfer(); dt.items.add(new File([b], 'logo.png', { type: 'image/png' })); " +
                       "document.body.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true })); }); return 1; })()");
            for (int i = 0; i < 30 && await m.Js("document.querySelectorAll('#__cz_layer img').length") == "0"; i++) await Task.Delay(150);
            var src = await m.Js("(() => { const i = document.querySelector('#__cz_layer img'); return i ? i.getAttribute('src') : 'none'; })()");
            notes.Add("picture: " + (src.StartsWith("assets/logo") ? "assets/logo…" : src) + " file=" + File.Exists(Path.Combine(Path.GetDirectoryName(m.Path)!, src)));
            await m.Shot("w03-picture");

            // 3. a card's radius in the panel, then Tab: all three cards
            var b = await m.Box("[data-cz-id=b]");
            await m.Click(b.x + 40, b.y + 10);
            await m.Key("s", code: "KeyS", vk: 83);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"border-radius\"]'); i.value = '24px'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 1; })()");
            await m.Key("Escape", code: "Escape", vk: 27);
            await m.Key("Tab", code: "Tab", vk: 9);
            await m.Shot("w04-all-three");
            notes.Add("radii: " + await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).borderTopLeftRadius).join(',')"));
            edits.Enqueue(f => f.Replace("border-radius:12px", "border-radius:24px"));
            await Task.Delay(1700); await Idle();
            notes.Add("after: " + await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).borderTopLeftRadius + (c.getAttribute('style') ? '*' : '')).join(',')"));

            // 4. a card sketch (title + body) baked and added by the agent: not reported as missed
            m.W.Add("new", "<div class=\"card\"><h3>Enterprise</h3><p>Call us</p></div>", 700, 400, 200, null, false);
            await Task.Delay(300);
            var nw = await m.Box("[data-cz-id=new]"); var c = await m.Box("[data-cz-id=c]");
            edits.Enqueue(f => f.Replace("<p>$29</p></div>", "<p>$29</p></div><div class=\"card\"><h3>Enterprise</h3><p>Call us</p></div>"));
            await m.Drag(nw.x + 10, nw.y + 10, c.x + c.w + 20, c.y + 20, "ctrl");
            await Task.Delay(1700); await Idle(); await Task.Delay(300);
            notes.Add("enterprise: cards=" + await m.Js("document.querySelectorAll('.card').length") + " sketch back=" + await m.Js("!!document.querySelector('#__cz_layer [data-cz-id=new]')") + " note=" + await m.Js("(document.getElementById('__cz_status') || {}).textContent || ''"));
            await m.Shot("w05-enterprise");
            return string.Join("\n", notes);
        }, 1000, 600);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "tour4.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        try { if (assetsDir != null) Directory.Delete(assetsDir, true); } catch { }
        Assert.Contains("blank: true", log);
        Assert.Contains("after start: cards=3 blank=false sketches=0", log);
        Assert.Contains("picture: assets/logo… file=True", log);
        Assert.Contains("radii: 24px,24px,24px", log);
        Assert.Contains("after: 24px,24px,24px", log);   // from the rule now, no inline styles left
        Assert.Contains("enterprise: cards=4 sketch back=false", log);
        Assert.Contains(prompts, p => p.Contains("\"Hero\" at") && p.Contains(">> A pricing page"));
        Assert.Contains(prompts, p => p.Contains("in the rule `.card`") && p.Contains("all 3 elements"));
    }
}
