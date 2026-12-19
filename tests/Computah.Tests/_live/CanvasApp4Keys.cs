using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 (scorer): the keyboard alone, and Use vs Shape on an app the user logs into and clicks around in.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp4Keys
{
    const string Title = "document.querySelector('.title')";
    static Task<string> Focused(App1.Session s) => s.Js($"(() => {{ const r = {App1.Bar}; const a = r && r.activeElement; if (a) return 'layer:' + (a.dataset.czDo || a.className); const d = document.activeElement; return d ? d.tagName + (d.className ? '.' + String(d.className).split(' ')[0] : '') + (d.id ? '#' + d.id : '') : '-'; }})()");
    static Task Tab(App1.Session s, bool shift = false) => s.Key("Tab", "Tab", 9, shift ? 8 : 0);

    /// how many Tabs until the layer's button `what` has the focus (or -1 within max)
    static async Task<int> TabTo(App1.Session s, string what, int max, List<string> path)
    {
        for (int i = 1; i <= max; i++)
        {
            await Tab(s); await Task.Delay(60);
            var f = await Focused(s); path.Add(f);
            if (f == "layer:" + what) return i;
        }
        return -1;
    }

    [Fact]
    public void Keyboard_only_reaches_take_back_commit_keep_restore() => App4.Run("r4-g-keys", App4.Light, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        // Shape: Tab picks parts; Enter types in the picked one
        int tabs = 0; string sel = "";
        for (; tabs < 12; tabs++)
        {
            await Tab(s); await Task.Delay(80);
            sel = await s.Js("(() => { const n = document.querySelector('.__cz_sel'); return n ? n.className.split(' ')[0] : ''; })()");
            if (sel == "title") break;
        }
        s.Note($"Shape: {tabs + 1} Tab(s) to pick the title ({sel})");
        await s.Enter(); await Task.Delay(300);
        await s.Key("a", "KeyA", 65, 2);   // Ctrl+A: all its words
        await s.Type("Chantiers actifs"); await s.Enter();
        var chip = await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        s.Note($"typed by keyboard: title '{await s.Js(Title + ".textContent")}', chip after {chip} ms");
        s.Expect(chip >= 0, "a change made by keyboard alone");

        // the bar by keyboard, while shaping
        var path = new List<string>();
        // (shaping, Tab picks the page's parts: F6 is the key to the bar)
        await s.Key("F6", "F6", 117); await Task.Delay(120);
        var n = await Focused(s) == "layer:commit" ? 1 : await TabTo(s, "commit", 40, path);
        s.Note($"Shape: F6 / Tab reaches Commit after {n} (path: {string.Join(" ", path.Distinct().Take(12))})");
        s.Expect(n > 0, "while shaping, the keyboard reaches Commit (Tab, or a key for it)");

        // Use: the page's own Tab order
        await s.Shape(false);
        path.Clear();
        await s.Key("F6", "F6", 117); await Task.Delay(120);   // the bar's key works using too
        n = await Focused(s) == "layer:commit" ? 1 : await TabTo(s, "commit", 60, path);
        s.Note($"Use: Tab reaches Commit after {n} Tab(s) (path: {string.Join(" ", path)})");
        var markFirst = path.Any(p => p == "layer:drop");
        s.Note($"a ↶ is on the way: {markFirst}");
        s.Expect(n > 0 && n <= 4, $"Commit is a few keys away ({n} Tabs)");
        if (n > 0)
        {
            s.Agent = async p => { App4.Edit(c.Root, App4.Tpl, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title."; };
            await s.Enter();
            var ask = await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 30000);
            var f = await Focused(s);
            s.Note($"Enter on Commit → 'as you wanted?' {ask} ms; focus then: {f}");
            await s.Shot("r4-g-01-asked");
            path.Clear();
            var k = f == "layer:keep" ? 0 : await TabTo(s, "keep", 60, path);   // (already on Keep: no key needed)
            s.Note($"then Tab to Keep: {k} (path: {string.Join(" ", path)})");
            s.Expect(k >= 0 && k <= 3, $"Keep is a few keys away after the commit ({k} Tabs; focus was on {f})");
            var r = await TabTo(s, "restore", 3, path);
            s.Expect(r > 0, "Restore by keyboard");
        }
    }, buildMs: 600);

    /// The owner's real flow: log in, click around, then shape, then try the button they changed, then commit.
    [Fact]
    public void Use_and_shape_on_an_app_with_a_login() => App4.Run("r4-h-modes", App4.Light with { Login = true }, async c =>
    {
        var s = c.S; int toggles = 0, clicks = 0;
        s.Note("opens in: " + await s.Js("document.getElementById('__cz_mode').textContent"));
        await s.Shot("r4-h-00-login");
        // Use: log in
        await s.ClickBox("document.querySelector('[name=email]')"); clicks++;
        await s.Type("chef@58elec.fr");
        await s.ClickBox("document.querySelector('[name=pw]')"); clicks++;
        await s.Type("secret");
        await s.ClickBox("document.querySelector('.go')"); clicks++;
        await s.Until(async () => await s.Js("document.querySelector('.title') ? 'y' : ''") == "y", 4000);
        s.Expect(await s.Js("document.querySelector('.title') ? 'y' : ''") == "y", "logged in by using the app");
        // click around
        await s.ClickBox("document.querySelector('.export')"); clicks++;
        s.Expect(await s.Js("document.querySelector('.msg').textContent") == "Exporté ✓", "the app's own button works in Use");
        // shape: the title
        await s.Shape(true); toggles++;
        await App4.Retype(s, Title, "Chantiers actifs"); clicks += 2;
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        // in Shape, a click on the app's button picks it (doesn't press it)
        await s.Js("document.querySelector('.msg').textContent = ''");
        await s.ClickBox("document.querySelector('.export')"); clicks++;
        var pressedInShape = await s.Js("document.querySelector('.msg').textContent") == "Exporté ✓";
        s.Note($"a click on the app's button while shaping presses it: {pressedInShape}");
        // back to Use to try it
        await s.Shape(false); toggles++;
        await s.ClickBox("document.querySelector('.refresh')"); clicks++;   // the app re-renders
        await Task.Delay(400);
        s.Expect(await s.Js(Title + ".textContent") == "Chantiers actifs", "the image stays through the app's re-render in Use");
        // commit from Use (the bar works in both)
        s.Agent = async p => { App4.Edit(c.Root, App4.Tpl, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title."; };
        await s.ClickBox(App1.BarBtn("commit")); clicks++;
        var ask = await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 30000);
        s.Note($"commit from Use → 'as you wanted?' {ask} ms; mode now: {await s.Js("document.getElementById('__cz_mode').textContent")}; still logged in: {await s.Js("document.querySelector('.title') ? 'y' : 'n'")}");
        s.Expect(await s.Js("document.querySelector('.title') ? 'y' : 'n'") == "y", "after the commit's reload the user is still in the app (not back at the login)");
        await s.ClickBox(App1.BarBtn("keep")); clicks++;
        await s.Shot("r4-h-01-done");
        // a tip that says the opposite of the mode
        var tip = await s.Js("(() => { const h = document.getElementById('__cz_hint'); return h && h.isConnected && h.getClientRects().length ? h.textContent : ''; })()");
        s.Note($"toggles {toggles}, clicks {clicks}; tip on screen now: '{tip}'");
    }, buildMs: 600);
}
