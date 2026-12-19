using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The file-first canvas by mouse: what the user does becomes a request; a stand-in agent edits the file; the canvas
/// follows. Screenshots at each step (COMPUTAH_SHOTS).
[Collection("webview2")]
public class CanvasTour2Live
{
    [Fact]
    public void Tour()
    {
        if (!CanvasMouse.Live) return;
        var prompts = new List<string>();
        var log = CanvasMouse.Run(CanvasTourLive.Landing, async m =>
        {
            var notes = new List<string>();
            var edits = new Queue<Func<string, string>>();
            m.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
            {
                prompts.Add(ctx);
                var edit = edits.Count > 0 ? edits.Dequeue() : null;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(500);
                    if (edit != null) File.WriteAllText(m.Path, edit(File.ReadAllText(m.Path)));
                    await Task.Delay(300);
                    reply(edit != null ? "Done: it's in the file." : "Nothing to do.");
                });
            };
            async Task<bool> Until(Func<Task<bool>> ok) { for (int i = 0; i < 40; i++) { if (await ok()) return true; await Task.Delay(150); } return false; }

            // 1. a sketch, dragged by mouse next to the button and baked with Ctrl+drop
            m.W.Add("badge", "<span style=\"display:inline-block;background:#fde68a;padding:4px 10px;border-radius:999px;font-size:13px\">New</span>", 600, 120, null, null, false);
            await Task.Delay(300);
            var b = await m.Box("[data-cz-id=badge]"); var cta = await m.Box("[data-cz-id=cta]");
            edits.Enqueue(f => f.Replace("Get started</button>", "Get started</button> <span class=\"badge\" style=\"margin-left:10px;display:inline-block;background:#fde68a;padding:4px 10px;border-radius:999px;font-size:13px\">New</span>"));
            await m.Drag(b.x + 8, b.y + 8, cta.x + cta.w + 30, cta.y + cta.h / 2, "ctrl");
            await m.Shot("u01-baked-pending");
            notes.Add("pending: " + await m.Js("document.querySelectorAll('[data-cz-pending]').length"));
            await Until(async () => await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0");
            await m.Shot("u02-applied");
            notes.Add("badges: " + await m.Js("document.querySelectorAll('.badge').length + '/' + document.querySelectorAll('[data-cz-id=badge]').length"));

            // 2. double-click the heading, type, Enter
            var h1 = await m.Box("h1");
            edits.Enqueue(f => f.Replace("Build faster", "Ship faster"));
            await m.DoubleClick(h1.x + 20, h1.y + h1.h / 2);
            await m.Key("a", "ctrl", "KeyA", 65);
            await m.Type("Ship faster");
            await m.Shot("u03-typing");
            await m.Key("Enter", code: "Enter", vk: 13);
            await Until(async () => await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0");
            notes.Add("h1: " + await m.Js("document.querySelector('h1').textContent") + " file: " + File.ReadAllText(m.Path).Contains("Ship faster"));

            // 3. the style panel: padding of a card
            var c2 = await m.Box("[data-cz-id=c2]");
            await m.Click(c2.x + 30, c2.y + 30);
            await m.Key("s", code: "KeyS", vk: 83);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"padding\"]'); i.focus(); return 1; })()");
            edits.Enqueue(f => f.Replace("data-cz-id=\"c2\"", "data-cz-id=\"c2\" style=\"padding:36px\""));
            await m.Key("a", "ctrl", "KeyA", 65); await m.Type("36px");
            await m.Shot("u04-panel-preview");
            await m.Key("Escape", code: "Escape", vk: 27);
            await Task.Delay(1700);
            await Until(async () => await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0");
            await m.Shot("u05-style-applied");

            // 4. lift the third card, drag it before the first, Ctrl+drop
            await m.Js("__czApi.unbake('c3')");
            var c3 = await m.Box("#__cz_layer [data-cz-id=c3]"); var c1 = await m.Box("[data-cz-id=c1]");
            edits.Enqueue(f =>
            {
                var a = f.IndexOf("<div class=\"card\" data-cz-id=\"c3\">"); var e = f.IndexOf("</div>", a) + 6; var card = f[a..e];
                f = f.Remove(a, e - a); return f.Replace("<div class=\"card\" data-cz-id=\"c1\">", card + "<div class=\"card\" data-cz-id=\"c1\">");
            });
            await m.Drag(c3.x + 40, c3.y + 40, c1.x + 20, c1.y + 40, "ctrl", 16);
            await m.Shot("u06-moved-pending");
            await Until(async () => await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0");
            await m.Shot("u07-moved-applied");
            notes.Add("grid: " + await m.Js("[...document.querySelector('[data-cz-id=grid]').children].filter(n => getComputedStyle(n).display !== 'none').map(n => n.dataset.czId).join(',')"));

            // 5. the agent saves the file on its own (a chat request): the page follows, the change glows
            File.WriteAllText(m.Path, File.ReadAllText(m.Path).Replace("No setup.", "Zero setup, really."));
            await Task.Delay(400);
            await m.Shot("u08-agent-edit-glow");
            notes.Add("p: " + await m.Js("document.querySelector('[data-cz-id=c2] p').textContent"));

            // 6. Ctrl+Z: back before the agent's last change
            await m.Click(900, 600);
            await m.Key("z", "ctrl", "KeyZ", 90);
            await Task.Delay(500);
            notes.Add("after undo: " + await m.Js("document.querySelector('[data-cz-id=c2] p').textContent"));
            await m.Shot("u09-undo");
            return string.Join("\n", notes);
        }, 1100, 720);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "tour2.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        Assert.Contains("badges: 1/0", log);                 // the preview went, the agent's element is there
        Assert.Contains("h1: Ship faster file: True", log);
        Assert.Contains("grid: c3,c1,c2", log);              // the lifted card went before the first, one of it
        Assert.Contains("p: Zero setup, really.", log);      // the agent's own save shows
        Assert.Contains("after undo: No setup.", log);
        Assert.Contains(prompts, p => p.Contains("Add this element") && p.Contains("right after <button class=\"btn\"> \"Get started\" (data-cz-id=\"cta\")"));
        Assert.Contains(prompts, p => p.Contains("Set padding to 36px") && p.Contains("(it was 20px)"));
        Assert.DoesNotContain(prompts, p => p.Contains("<html") || p.Contains("<style"));   // never the page
    }
}
