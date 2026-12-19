using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 3 (scorer): the app around the loop. Live words on the page, a slow rebuild, a build that breaks after the
/// commit (an error overlay over the last good app), a dev server that is down at open and restarts mid-session.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp3Mess
{
    [Fact]
    public void A_part_with_live_words_keeps_its_new_look() => App3.Run("r3-a-live", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Pick(s, "document.querySelector('.ago')");
        await App1.PanelColor(s, "color", "#dc2626");
        await App3.Settle(s, 1);
        await s.Shape(false);
        var at0 = await s.Js("getComputedStyle(document.querySelector('.ago')).color");
        await Task.Delay(3500);   // its words tick ("il y a 3 s" → "il y a 6 s")
        var at1 = await s.Js("getComputedStyle(document.querySelector('.ago')).color");
        s.Note($"colour right after: {at0}; 3.5 s later: {at1}; marks {await s.Marks()}; stage: {File.ReadAllText(c.Ref.Path)}");
        await s.Shot("r3-a-01-live");
        s.Expect(at0 == "rgb(220, 38, 38)", "the new colour shows at once");
        s.Expect(at1 == "rgb(220, 38, 38)", "and stays once the part's words tick (it's the same part)");
        s.Expect(await s.Marks() == "1", "its ↶ stays on it");
    });

    [Fact]
    public void A_slow_rebuild_on_a_page_with_live_words_is_not_called_missing() => App3.Run("r3-b-slow", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 1);
        await s.Shape(false);
        s.Agent = async p => { App3.Edit(c.Mono, App3.Home, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title in home.component.html."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        var seen = await App3.Watch(s, x => x.Contains("as you wanted"), 45000);
        s.Note("DIFF PROMPT: " + s.Prompts.LastOrDefault());
        await s.Shot("r3-b-01-after");
        s.Expect(!seen.Any(x => x.Contains("doesn't show") || x.Contains("Not in the app yet")), "while the 9 s build comes, nothing is called missing");
        s.Expect(seen.Any(x => x.Contains("as you wanted")), "once it's there: as you wanted?");
        s.Expect(await App3.HasBtn(s, "again") == "", "no Ask again over a change the app shows");
    }, buildMs: 9000);

    /// The same with a rebuild as long as a big Angular monorepo's (16 s): the page's ticking words make the canvas
    /// take the old app for the rebuilt one.
    [Fact]
    public void A_16s_rebuild_on_a_page_with_live_words_is_not_called_missing() => App3.Run("r3-b2-slow16", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 1);
        await s.Shape(false);
        s.Agent = async p => { App3.Edit(c.Mono, App3.Home, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title in home.component.html."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        var seen = await App3.Watch(s, x => x.Contains("as you wanted"), 40000);
        await s.Shot("r3-b2-01-after");
        s.Expect(!seen.Any(x => x.Contains("doesn't show") || x.Contains("Not in the app yet")), "while the 16 s build comes, nothing is called missing");
        s.Expect(seen.Any(x => x.Contains("as you wanted")), "once it's there: as you wanted?");
        s.Expect(await s.Js("document.querySelector('.home__title').textContent") == "Chantiers actifs" && await App3.HasBtn(s, "again") == "", "the app shows it and no Ask again is left over it");
    }, buildMs: 16000);

    [Fact]
    public void A_build_that_breaks_after_the_commit_is_said_with_its_error() => App3.Run("r3-c-broken", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__lead')", "Suivi des chantiers du mois");
        await App3.Settle(s, 1);
        await s.Shape(false);
        // the agent's edit compiles nowhere: an unterminated interpolation
        s.Agent = async p => { App3.Edit(c.Mono, App3.Home, ">Suivi des chantiers de la semaine<", ">Suivi des chantiers du {{ periode }<"); await Task.Delay(100); return "Changed the lead to use the period."; };
        var t0 = DateTime.UtcNow;
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await s.Until(async () => c.Dev.Err != null, 8000);
        s.Note("dev server: " + c.Dev.Err);
        await Task.Delay(1500);
        await s.Shot("r3-c-01-overlay");
        var seen = await App3.Watch(s, x => x.Contains("build may have failed") || x.Contains("Ask again") || x.Contains("as you wanted"), 110000);
        var took = (DateTime.UtcNow - t0).TotalSeconds;
        s.Note($"first word on the failed build after {took:0} s; page loads {c.Dev.Loads}");
        await s.Shot("r3-c-02-said");
        s.Expect(seen.Any(x => x.Contains("build") && (x.Contains("NG5002") || x.Contains("Unterminated") || x.Contains("failed"))), "the user is told the BUILD failed (the page shows its error), not that the change is merely missing");
        s.Expect(seen.Any(x => x.Contains("NG5002") || x.Contains("Unterminated")), "with the error the page shows");
        if (await App3.HasBtn(s, "again") == "y")
        {
            s.Agent = async p => { await Task.Delay(50); return "ok"; };
            int n = s.Prompts.Count;
            await s.ClickBox(App1.BarBtn("again"));
            await s.Until(async () => s.Prompts.Count > n, 6000);
            var again = s.Prompts.Count > n ? s.Prompts[^1] : "";
            s.Note("ASK AGAIN PROMPT: " + again);
            s.Expect(again.Contains("NG5002") || again.Contains("Unterminated"), "Ask again tells the agent the build broke, with the error");
        }
        else s.Expect(false, "Ask again is offered");
    }, timeoutS: 240);

    [Fact]
    public void A_dev_server_down_at_open_then_restarting_mid_session() => App3.Run("r3-d-down", async c =>
    {
        var s = c.S;
        await Task.Delay(3000);
        await s.Shot("r3-d-01-down");
        var down = await s.Js("document.body ? document.body.innerText : ''");
        s.Note("down page: " + down.Replace("\n", " | "));
        s.Expect(down.Contains("isn't answering"), "the canvas says the app isn't answering");
        c.Dev.Start();
        await s.Until(async () => await s.Js("document.querySelectorAll('.item').length ? 'y' : ''") == "y", 15000);
        s.Expect(await s.Js("typeof __czApp") == "object" && await s.Js("String(document.querySelectorAll('.item').length)") == "3", "once the server answers, the app shows by itself");
        // the server restarts while the user shapes (ng serve restarted after a package change)
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.brand')", "58ELEC Pilotage");
        await App3.Settle(s, 1);
        c.Dev.Stop(); await Task.Delay(4000); c.Dev.Start(); await Task.Delay(1500);
        s.Expect(await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilotage" && await App3.Chips(s) == 1, "the image is still there after the restart");
        await s.Shape(false);
        s.Agent = async p => { App3.Edit(c.Mono, App3.Header, "58ELEC Suivi", "58ELEC Pilotage"); await Task.Delay(100); return "Renamed."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        var seen = await App3.Watch(s, x => x.Contains("as you wanted"), 30000);
        s.Expect(seen.Any(x => x.Contains("as you wanted")), "the loop works after a restart");
        await s.Shot("r3-d-02-after");
    }, startDown: true);
}
