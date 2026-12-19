using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 5 by mouse: a faithful move shows nothing extra (no Keep my spot); an unfaithful one does; a sketch's box size
/// stays out of the request; a style the agent didn't apply offers "Ask again", which asks once with the fact; the
/// agent's edit is aimed at its part; clicks point at things while the chat is open; words built by the app's script
/// point at the data line; Ctrl+D copies drop ids.
[Collection("webview2")]
public class CanvasTour6Live
{
    const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><title>Shop</title>
        <style id="cz-styles">body{margin:0;font:16px 'Segoe UI',sans-serif;background:#f8fafc}main{padding:30px;width:560px}
        ul{list-style:none;padding:0;margin:0 0 20px}li{background:#fff;border:1px solid #e5e7eb;border-radius:10px;padding:12px 16px;margin:0 0 10px}
        .card{background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:16px;margin:0 0 12px}</style></head>
        <body><main data-cz-id="main"><ul data-cz-id="menu"><li>Soup</li><li>Pasta bake</li><li>Salad</li></ul>
        <div class="card" id="promo" data-cz-id="promo"><b>Promo</b> 10% off</div>
        <ol id="plans" data-cz-id="plans"></ol></main>
        <script>for (const p of ["Basic plan", "Team plan"]) { const li = document.createElement('li'); li.textContent = p; plans.appendChild(li); }</script></body></html>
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
            async Task Idle() { for (int i = 0; i < 50; i++) { if (await m.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break; await Task.Delay(150); } await Task.Delay(500); }
            string Items = "[...document.querySelectorAll('[data-cz-id=menu] > li')].filter(n => getComputedStyle(n).display !== 'none').map(n => n.textContent).join(',')";
            await m.Key("e", "ctrl", "KeyE", 69);   // the page has a script and no controls: it opens in Shape; make sure
            if (await m.Js("document.body.classList.contains('__cz_use')") == "true") await m.Key("e", "ctrl", "KeyE", 69);

            // 1. a faithful move (drag Salad above Soup): nothing extra shows
            var soup = await m.Box("[data-cz-id=menu] > li:nth-child(1)"); var salad = await m.Box("[data-cz-id=menu] > li:nth-child(3)");
            edits.Enqueue(f => f.Replace("<li>Salad</li>", "").Replace("<li>Soup</li>", "<li>Salad</li><li>Soup</li>"));
            await m.Drag(salad.x + 200, salad.y + 10, soup.x + 200, soup.y + 4, "ctrl", 14);
            await Task.Delay(1700); await Idle();
            notes.Add("faithful: " + await m.Js(Items) + " chip=" + await m.Js("!!document.getElementById('__cz_spotchip')"));
            // and a shove (Ctrl+Down on Soup), faithful too, then the selection still holds Soup
            var s2 = await m.Box("[data-cz-id=menu] > li:nth-child(2)");
            await m.Click(s2.x + 200, s2.y + 10);
            edits.Enqueue(f => f.Replace("<li>Soup</li><li>Pasta bake</li>", "<li>Pasta bake</li><li>Soup</li>"));
            await m.Key("ArrowDown", "ctrl", "ArrowDown", 40);
            await Task.Delay(1700); await Idle();
            notes.Add("shove: " + await m.Js(Items) + " chip=" + await m.Js("!!document.getElementById('__cz_spotchip')") + " selected=" + await m.Js("(document.querySelector('.__cz_sel') || {}).textContent || ''"));

            // 2. a sketch placed after "Pasta bake"; the agent puts it at the end: Keep my spot shows; its size isn't in the request
            m.W.Add("special", "<li>Chef's special</li>", 640, 300, 300, null, false);
            await Task.Delay(300);
            var sp = await m.Box("[data-cz-id=special]"); var pasta = await m.Box("[data-cz-id=menu] > li:nth-child(2)");
            edits.Enqueue(f => f.Replace("</ul>", "<li>Chef's special</li></ul>"));
            await m.Drag(sp.x + 20, sp.y + 10, pasta.x + 40, pasta.y + pasta.h - 4, "ctrl", 14);
            await Task.Delay(1700); await Idle();
            notes.Add("unfaithful: chip=" + await m.Js("!!document.getElementById('__cz_spotchip')"));
            await m.Shot("y01-keep-my-spot");

            // 3. a style the agent doesn't apply: "Ask again" (once, with the fact)
            var promo = await m.Box("#promo");
            await m.Click(promo.x + 200, promo.y + 10);
            await m.Key("s", code: "KeyS", vk: 83);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"border-radius\"]'); i.value = '20px'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 1; })()");
            await m.Key("Escape", code: "Escape", vk: 27);
            edits.Enqueue(null);   // the agent does nothing
            await Task.Delay(1700); await Idle(); await Task.Delay(500);
            notes.Add("again chip: " + await m.Js("(document.getElementById('__cz_again') || {}).textContent || 'none'"));
            await m.Shot("y02-ask-again");
            var again = await m.Box("#__cz_again");
            edits.Enqueue(f => f.Replace("border-radius:12px;padding:16px", "border-radius:20px;padding:16px"));
            await m.Click(again.x + 20, again.y + 10);
            await Task.Delay(800); await Idle();
            notes.Add("after again: " + await m.Js("getComputedStyle(document.getElementById('promo')).borderTopLeftRadius"));

            // 4. the agent's edit about to land on the promo card: outlined
            m.W.Aim("<b>Promo</b> 10% off");
            await Task.Delay(200);
            notes.Add("aim: " + await m.Js("document.getElementById('promo').classList.contains('__cz_aim')"));
            await m.Shot("y03-aim");

            // 5. pointing (as while the Alt chat is open): clicks number things
            await m.Js("__czApi.pointing(true)");
            var soupNow = await m.Box("[data-cz-id=menu] > li:nth-child(3)");
            await m.Click(soupNow.x + 100, soupNow.y + 10); await m.Click(promo.x + 100, promo.y + 10);
            notes.Add("points: " + await m.Js("document.querySelectorAll('.__cz_pt').length"));
            await m.Shot("y04-pointing");
            await m.Js("__czApi.pointing(false)");

            // 6. words built by the app's script: the request points at the data line
            var basic = await m.Box("#plans > li:nth-child(1)");
            await m.DoubleClick(basic.x + 20, basic.y + basic.h / 2);
            await m.Key("a", "ctrl", "KeyA", 65); await m.Type("Starter plan");
            await m.Key("Enter", "", "Enter", 13);
            edits.Enqueue(null);
            await Task.Delay(1700); await Idle();

            // 7. Ctrl+D on the promo card: the copy has no id
            await m.Click(promo.x + 300, promo.y + 10);
            await m.Key("d", "ctrl", "KeyD", 68);
            notes.Add("copy ids: " + await m.Js("document.querySelectorAll('#promo').length"));
            return string.Join("\n", notes);
        }, 900, 760);
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        File.WriteAllText(Path.Combine(dir, "tour6.txt"), log + "\n\n----- prompts -----\n" + string.Join("\n\n-----\n", prompts));
        Assert.Contains("faithful: Salad,Soup,Pasta bake chip=false", log);
        Assert.Contains("shove: Salad,Pasta bake,Soup chip=false selected=Soup", log);
        Assert.Contains("unfaithful: chip=true", log);
        Assert.Matches("again chip: (Not as asked|Not done: .*Try again)", log);   // the agent did nothing: Try again
        Assert.Contains("after again: 20px", log);
        Assert.Contains("aim: true", log);
        Assert.Contains("points: 2", log);
        Assert.Contains("copy ids: 1", log);
        Assert.DoesNotContain(prompts, p => p.Contains("width: 300px"));
        Assert.Contains(prompts, p => p.StartsWith("[Computah]") && p.Contains("Asked before"));
        Assert.Contains(prompts, p => p.Contains("script data, line"));
    }
}
