using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 5 (scorer): the session's findings, one by one, short (they become regression tests once fixed).
/// Routes and lists: a change that knows neither its page nor its exact words. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp5Repro
{
    static async Task<string> Reads(App1.Session s) => (await s.Status()).Replace("\n", " | ") + " || " + (await s.BarText()).Replace("\n", " | ");

    /// Every page uses a shared <app-page-header> inside Bootstrap-like containers (the selector's 6 levels don't reach
    /// the page's component): the dashboard's retyped title shows on /sites' title too.
    [Fact]
    public void A_change_on_the_dashboard_stays_on_the_dashboard() => App5.Run("r5-r-route", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Title, "Pilotage");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await App5.Go(s, "/sites");
        var t = await App5.Text(s, App5.Title);
        s.Note("the image's change: " + s.StageNow().Changes[0].Previews[0].Selector + " / words " + s.StageNow().Changes[0].Previews[0].Words);
        s.Note($"/sites title: «{t}»; bar {await s.BarText()}");
        await s.Shot("r5-r-route");
        s.Expect(t == "Chantiers", $"/sites keeps its own title (it reads «{t}»)");
    }, timeoutS: 120);

    /// The same, committed from /sites by a faithful agent: the canvas checks the dashboard's change on /sites.
    [Fact]
    public void A_commit_made_from_another_page_is_not_called_missing() => App5.Run("r5-r-route-commit", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Note(0), "Données consolidées chaque heure.");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await Task.Delay(500);
        await App5.Go(s, "/sites");
        s.Agent = async p => { await Task.Delay(500); App5.Edit(c.Root, App5.Dash, "chaque nuit.", "chaque heure."); return "Changed the note."; };
        var v = await App5.CommitAndWait(c);
        s.Note("verdict from /sites: " + v);
        await s.Shot("r5-r-route-commit");
        s.Expect(!v.Contains("Not in the app yet") && !v.Contains("doesn't show"), "a change made on the dashboard isn't called missing because the user committed from /sites: " + v);
        await App5.Go(s, "/dashboard");
        await Task.Delay(2500);
        var v2 = await Reads(s);
        s.Note($"back on the dashboard (the note reads «{await App5.Text(s, App5.Note(0))}»): {v2}");
        s.Expect(!v2.Contains("Not in the app yet"), "back on the dashboard, where the new words show, the canvas no longer says it's missing: " + v2);
    }, timeoutS: 150);

    /// A list newest first (Lot 12 … Lot 1), "Lot 1" retyped; a lot added on top: "Lot 1" is a prefix of Lot 10…13, so
    /// targets() takes "several with these words", the positional selector moved, and it falls to the first of them.
    [Fact]
    public void Lot_1_stays_on_Lot_1_in_a_newest_first_list() => App5.Run("r5-r-lots", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await App5.Go(s, "/sites");
        await s.Shape(true);
        await App5.Retype(s, App5.Lot("Lot 1"), "Lot 1 (clos)");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await Task.Delay(400);
        s.Note("before: " + await App5.Lots(s));
        await s.Shape(false); await s.ClickBox("document.querySelector('.prepend')"); await Task.Delay(800);
        var after = await App5.Lots(s);
        s.Note("after Nouveau lot: " + after);
        await s.Shot("r5-r-lots");
        s.Expect(after == "Lot 13 | Lot 12 | Lot 11 | Lot 10 | Lot 9 | Lot 8 | Lot 7 | Lot 6 | Lot 5 | Lot 4 | Lot 3 | Lot 2 | Lot 1 (clos)", "the change stays on Lot 1; the new Lot 13 keeps its words: " + after);
    }, timeoutS: 120);

    /// Delete the first of two notes; a faithful agent removes it from the template. The deleted part's selector
    /// (p:nth-of-type(1)) now names the other note, the only one of its kind: the check calls the deletion missing and the
    /// preview hides the other note while the app rebuilds.
    [Fact]
    public void Deleting_one_of_two_notes_is_checked_on_the_right_one() => App5.Run("r5-r-delete", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App1.Pick(s, App5.Note(0)); await s.Key("Delete", "Delete", 46);
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await Task.Delay(500);
        s.Note("preview: " + s.StageNow().Changes[0].Previews[0].Selector + " / words " + s.StageNow().Changes[0].Previews[0].Words);
        c.Dev.BuildMs = 1500;
        s.Agent = async p => { await Task.Delay(500); App5.Edit(c.Root, App5.Dash, "    <p class=\"note\">Données consolidées chaque nuit.</p>\r\n", ""); return "Removed the nightly note."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        // while it rebuilds and after: is «Les montants sont HT.» ever hidden?
        var hidden = 0; var t0 = DateTime.UtcNow;
        while ((DateTime.UtcNow - t0).TotalSeconds < 9) { if (await s.Js("[...document.querySelectorAll('.note')].some(n => n.textContent.includes('HT') && getComputedStyle(n).display === 'none') ? 'y' : ''") == "y") hidden++; await Task.Delay(150); }
        var v = await App5.Verdict(c);
        s.Note($"«Les montants sont HT.» seen hidden {hidden}× (150 ms samples); verdict: {v}");
        await s.Shot("r5-r-delete");
        s.Expect(hidden == 0, $"the other note is never hidden (seen hidden {hidden}×)");
        s.Expect(!v.Contains("Not in the app yet") && !v.Contains("doesn't show"), "the deletion the agent made isn't called missing: " + v);
        if (await s.Js($"{App1.BarBtn("keep")} ? 'y' : ''") == "y") { await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(1000); }
        var notes = await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' ; ')");
        s.Note("after Keep: " + await Reads(s) + " / notes " + notes);
        s.Expect(notes == "Les montants sont HT.:block", "after Keep the remaining note shows: " + notes);
    }, timeoutS: 120);
}
