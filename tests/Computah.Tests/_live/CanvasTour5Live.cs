using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 by mouse: press and drag a page part lifts it (Esc puts it back); Ctrl+Down moves it one place; Ctrl+D adds
/// one more right after; Keep my spot when the agent puts it elsewhere; the words of an uppercase button as written;
/// a "for all" style change carries the exact old → new from the file.
[Collection("webview2")]
public class CanvasTour5Live
{
    const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><title>Menu</title>
        <style id="cz-styles">body{margin:0;font:16px 'Segoe UI',sans-serif;background:#f8fafc}main{padding:30px;width:520px}
        ul{list-style:none;padding:0;margin:0}li{background:#fff;border:1px solid #e5e7eb;border-radius:10px;padding:12px 16px;margin:0 0 10px}
        .cta{text-transform:uppercase;background:#4f46e5;color:#fff;border:0;border-radius:8px;padding:10px 16px}</style></head>
        <body><main data-cz-id="main"><ul data-cz-id="menu"><li>Soup</li><li>Pasta bake</li><li>Salad</li></ul>
        <button class="cta" data-cz-id="order">Order now</button></main></body></html>
        """;

    [Fact]
    public void Tour()
    {
        if (!CanvasMouse.Live) return;
        var prompts = new List<string>();
        var log = CanvasMouse.Run(Page, async m =>
        {
            var notes = new List<string>();
            var edits = new Queue<Func<string, string>?>();
            m.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
            {
                prompts.Add(ctx);
                var edit = edits.Count > 0 ? edits.Dequeue() : null;
                _ = Task.Run(async () => { await Task.Delay(400); if (edit != null) File.WriteAllText(m.Path, edit(File.ReadAllText(m.Path))); await Task.Delay(300); reply("Done."); });
            };
            async Task Idle() { for (int i = 0; i < 50; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break; await Task.Delay(150); } await Task.Delay(350); }   // and the glide
            string Items = "[...document.querySelectorAll('[data-cz-id=menu] > li')].filter(n => getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_ghost')).map(n => n.textContent).join(',')";

            // 1. press on "Salad" and drag a bit, then Esc: nothing changes, nothing is sent
            var salad = await m.Box("li:nth-child(3)");
            await m.Move(salad.x + 30, salad.y + 10); await m.Down(salad.x + 30, salad.y + 10);
            for (int i = 1; i <= 6; i++) { await m.Move(salad.x + 30 + i * 6, salad.y + 10 - i * 8, pressed: true); await Task.Delay(16); }
            await m.Shot("x01-lifting");
            notes.Add("lifted: " + await m.Js("document.querySelectorAll('#__cz_layer > li').length"));
            await m.Key("Escape", code: "Escape", vk: 27);
            await m.Up(salad.x + 66, salad.y - 38);
            await Task.Delay(300);
            notes.Add("after esc: " + await m.Js(Items) + " sketches=" + await m.Js("document.getElementById('__cz_layer').children.length") + " sent=" + prompts.Count);

            // 2. drag "Salad" by its box above "Soup" and Ctrl+drop: a move request
            var soup = await m.Box("li:nth-child(1)");
            salad = await m.Box("li:nth-child(3)");
            edits.Enqueue(f => f.Replace("<li>Salad</li>", "").Replace("<li>Soup</li>", "<li>Salad</li><li>Soup</li>"));
            await m.Drag(salad.x + 200, salad.y + 10, soup.x + 200, soup.y + 4, "ctrl", 14);
            await m.Shot("x02-dropped");
            await Task.Delay(1700); await Idle();
            notes.Add("after drag: " + await m.Js(Items));

            // 3. select "Soup", Ctrl+Down: one place down
            var s2 = await m.Box("li:nth-child(2)");
            await m.Click(s2.x + 200, s2.y + 10);
            edits.Enqueue(f => f.Replace("<li>Soup</li><li>Pasta bake</li>", "<li>Pasta bake</li><li>Soup</li>"));
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40);
            await Task.Delay(1700); await Idle();
            notes.Add("after shove: " + await m.Js(Items));

            // 4. Ctrl+D on "Salad": one more right after it
            var first = await m.Box("li:nth-child(1)");
            await m.Click(first.x + 200, first.y + 10);
            edits.Enqueue(f => f.Replace("<li>Salad</li>", "<li>Salad</li><li>Salad</li>"));
            await m.Key("d", "ctrl", "KeyD", 68);
            await m.Shot("x03-copy");
            await Task.Delay(1700); await Idle();
            notes.Add("after copy: " + await m.Js(Items));

            // 5. the uppercase button: double-click, type; the request has the words as written, with the exact line
            var btn = await m.Box("[data-cz-id=order]");
            edits.Enqueue(f => f.Replace(">Order now<", ">Order today<"));
            await m.DoubleClick(btn.x + 20, btn.y + btn.h / 2);
            await m.Key("a", "ctrl", "KeyA", 65); await m.Type("Order today");
            await m.Key("Enter", "", "Enter", 13);
            await Task.Delay(1700); await Idle();
            notes.Add("button: " + await m.Js("document.querySelector('[data-cz-id=order]').textContent"));

            // 6. Keep my spot: a sketch placed after "Pasta bake", the agent puts it at the end instead
            m.W.Add("special", "<li>Chef's special</li>", 600, 300, 300, null, false);
            await Task.Delay(300);
            var sp = await m.Box("[data-cz-id=special]"); var pasta = await m.Box("li:nth-child(1)");
            edits.Enqueue(f => f.Replace("</ul>", "<li>Chef's special</li></ul>"));
            await m.Drag(sp.x + 20, sp.y + 10, pasta.x + 40, pasta.y + pasta.h + 2, "ctrl", 14);
            await Task.Delay(1700); await Idle(); await Task.Delay(300);
            notes.Add("spot chip: " + await m.Js("!!document.getElementById('__cz_spotchip')"));
            await m.Shot("x04-keep-my-spot");
            return string.Join("\n", notes);
        }, 900, 620);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "tour5.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        Assert.Contains("lifted: 1", log);
        Assert.Contains("after esc: Soup,Pasta bake,Salad sketches=0 sent=0", log);
        Assert.Contains("after drag: Salad,Soup,Pasta bake", log);
        Assert.Contains("after shove: Salad,Pasta bake,Soup", log);
        Assert.Contains("after copy: Salad,Salad,Pasta bake,Soup", log);
        Assert.Contains("button: Order today", log);
        Assert.Contains("spot chip: true", log);
        Assert.Contains(prompts, p => p.Contains("from \"Order now\" to \"Order today\"") && p.Contains("In the file, line"));
        Assert.Contains(prompts, p => p.Contains("Add one more"));
    }
}
