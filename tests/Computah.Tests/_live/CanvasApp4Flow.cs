using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 (scorer): the loop as the owner lives it, timed. Every step by mouse (CDP), every note the user reads logged
/// with its time, every frame of the changed parts recorded (flicker). COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp4Flow
{
    const string Title = "document.querySelector('.title')";
    const string Lead = "document.querySelector('.lead')";
    const string Export = "document.querySelector('.export')";

    /// change → image; Commit → agent → "as you wanted?"; Keep; delete + ↶; another commit → Restore. Timed, with the
    /// frames of the title, the button and the bar recorded (task by task, across reloads).
    [Fact]
    public void The_loop_by_mouse_timed() => App4.Run("r4-a-loop", App4.Light, async c =>
    {
        var s = c.S; int clicks = 0, keys = 0;
        await s.Shape(true); keys++;
        await s.Shot("r4-a-00-open");

        // 1. retype the title
        var t0 = App4.UnixMs;
        await App4.Retype(s, Title, "Chantiers actifs"); clicks += 2; keys++;
        var chipMs = await App4.Time(s, async () => await App4.Chips(s) >= 1, 8000);
        s.Note($"retype → chip and ↶: {chipMs} ms (the words show at once, typed in place)");
        s.Expect(chipMs >= 0 && chipMs < 1600, $"the image takes the change ({chipMs} ms)");
        await Task.Delay(1200);
        var f1 = await App4.Frames(s, t0); var e1 = App4.UnixMs;
        var old1 = App4.Showed(f1.SkipWhile(f => f.words[0]?.StartsWith("Chantiers actifs") != true).ToList(), 0, "Chantiers en cours", e1);
        s.Note("title after the retype:" + App4.Seq(f1, 0));
        s.Expect(old1.times == 0 || old1.ms < 8,   // (a DOM state no frame painted: under a frame)
             $"no flicker when the image takes over from the typing (the old title came back {old1.times}× for {old1.ms} ms)");
        await s.Shot("r4-a-01-changed");

        // 2. commit; the agent makes it (2.5 s); the app rebuilds (1.5 s)
        s.Agent = async p => { await Task.Delay(2500); App4.Edit(c.Root, App4.Tpl, ">Chantiers en cours<", ">Chantiers actifs<"); return "Changed the title in app.component.html."; };
        var loads0 = c.Dev.Loads; var t1 = App4.UnixMs; c.Dev.Events.Clear();
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit"); clicks++;
        var askMs = await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 40000);
        await Task.Delay(2500);
        var f2 = await App4.Frames(s, t1); var e2 = App4.UnixMs;
        s.Note($"Commit → 'as you wanted?': {askMs} ms (agent 2.5 s + 0.6 s, build 1.5 s); page loads {c.Dev.Loads - loads0}: {string.Join(" ; ", c.Dev.Events)}");
        s.Note("title from Commit on:" + App4.Seq(f2, 0));
        s.Note("bar from Commit on:" + App4.Seq(f2, 2));
        s.Expect(askMs > 0 && askMs < 7000, $"'as you wanted?' comes soon after the build ({askMs} ms)");
        s.Expect(App4.Showed(f2, 0, "Chantiers en cours", e2).times == 0, "the old title never shows while the app rebuilds and reloads");
        var gone = App4.Showed(f2, 2, null, e2);
        s.Expect(c.Dev.Loads - loads0 <= 1, $"one page load for one rebuild ({c.Dev.Loads - loads0}): each load loses what the user had open");
        s.Note($"the bar was gone {gone.times}× for {gone.ms} ms in all");
        await s.Shot("r4-a-02-asked");

        // 3. keep: the note says so (not the question any more)
        s.Expect(await s.ClickBox(App1.BarBtn("keep")), "Keep"); clicks++;
        await Task.Delay(700);
        var afterKeep = await s.Status();
        s.Note("note after Keep: " + afterKeep);
        s.Expect(!afterKeep.Contains("as you wanted"), "after Keep the note no longer asks 'Is it as you wanted? Keep it, or Restore…'");
        await s.Shot("r4-a-03-kept");

        // 4. delete the lead, take it back with its ↶
        await App1.Pick(s, Lead); clicks++;
        await s.Key("Delete", "Delete", 46); keys++;
        var hideMs = await App4.Time(s, async () => await s.Js($"getComputedStyle({Lead}).display") == "none", 4000);
        var chip2 = await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        s.Note($"delete → part gone: {hideMs} ms; chip: +{chip2} ms");
        await s.Shot("r4-a-04-deleted");
        var mark = await s.Box($"{App1.Bar}.querySelector('.mark')");
        s.Expect(mark != null, "the deleted part's ↶ is on the page");
        if (mark != null)
        {
            await s.Click(mark[0] + mark[2] / 2, mark[1] + mark[3] / 2); clicks++;
            var backMs = await App4.Time(s, async () => await s.Js($"getComputedStyle({Lead}).display !== 'none' ? 'y' : ''") == "y", 4000);
            s.Note($"↶ → the part is back: {backMs} ms; chips {await App4.Chips(s)}");
            s.Expect(backMs >= 0 && backMs < 600, $"↶ puts it back at once ({backMs} ms)");
        }

        // 5. retype the button, commit, restore
        await App4.Retype(s, Export, "Exporter (CSV)"); clicks += 2; keys++;
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        s.Agent = async p => { await Task.Delay(1500); App4.Edit(c.Root, App4.Tpl, ">Exporter<", ">Exporter (CSV)<"); return "Renamed the export button."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit 2"); clicks++;
        await Task.Delay(400);
        var during = await s.Status();
        s.Note("note while the agent works: " + during);
        var ask2 = await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 40000);
        s.Note($"Commit 2 → 'as you wanted?': {ask2} ms");
        await Task.Delay(1500);
        var t3 = App4.UnixMs;
        s.Expect(await s.ClickBox(App1.BarBtn("restore")), "Restore"); clicks++;
        await Task.Delay(700);
        var afterRestore = await s.Status();
        s.Note("note after Restore: " + afterRestore);
        s.Expect(afterRestore.Contains("Restored"), "after Restore the note says it's restored (not 'as you wanted?')");
        var fileMs = await App4.Time(s, async () => { await Task.Yield(); return App4.Read(c.Root, App4.Tpl).Contains(">Exporter<"); }, 5000);
        await Task.Delay(6000);   // the restore's own reload and the build after it
        var f3 = await App4.Frames(s, t3); var e3 = App4.UnixMs;
        var old3 = App4.Showed(f3, 1, "Exporter", e3);
        s.Note("button from Restore on:" + App4.Seq(f3, 1));
        s.Expect(old3.times == 0 || old3.ms / Math.Max(1, old3.times) < 16,   // (under a frame each: the reload's first render, before the image is put back)
             $"after Restore the canvas shows the user's change throughout (the project's old words flashed {old3.times}× for {old3.ms} ms)");
        s.Expect(await s.Js($"{Export}.textContent.trim()") == "Exporter (CSV)", "after Restore the change is on the canvas again");
        await s.Shot("r4-a-05-restored");
        s.Note($"clicks {clicks}, keys {keys} for: retype, commit, keep, delete, ↶, retype, commit, restore");
    }, buildMs: 1500, record: new[] { ".title", ".export", "#bar" });

    /// After a commit (waiting for Keep or Restore), the user goes on shaping: what's only on the canvas must still be
    /// shown as such (its chip, its ↶), apart from what's in the project.
    [Fact]
    public void A_change_made_while_a_commit_waits_shows_as_canvas_only() => App4.Run("r4-b-after", App4.Light, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App4.Retype(s, Title, "Chantiers actifs");
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        s.Agent = async p => { App4.Edit(c.Root, App4.Tpl, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title."; };
        await s.ClickBox(App1.BarBtn("commit"));
        await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 30000);
        // the user doesn't answer yet: they go on shaping
        await App4.Retype(s, Lead, "Les chantiers de la semaine");
        await Task.Delay(2500);
        var bar = await s.BarText();
        s.Note("bar: " + bar.Replace("\n", " | ") + $"; chips {await App4.Chips(s)}; marks {await s.Marks()}; stage changes {s.StageNow().Changes.Count}");
        await s.Shot("r4-b-01-after-commit-change");
        s.Expect(bar.Contains("Les chantiers de la semaine"), "the new change is named on the bar (canvas only)");
        s.Expect(await App4.Chips(s) == 1, "it has its chip (with its ↶), apart from the commit");
        // Keep: the new change is then committable
        await s.ClickBox(App1.BarBtn("keep"));
        await Task.Delay(800);
        s.Expect(await s.Js($"{App1.BarBtn("commit")} ? 'y' : ''") == "y", "after Keep, Commit is offered for it");
    }, buildMs: 600);

    /// The agent makes one of two changes; the canvas names the other ("Not in the app yet"); the user clicks Keep (what
    /// the agent did is right). The missing change is the user's: it mustn't silently vanish.
    [Fact]
    public void Keep_with_a_missing_change_keeps_it_on_the_canvas() => App4.Run("r4-c-keepmissing", App4.Light, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App4.Retype(s, Title, "Chantiers actifs");
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        await App4.Retype(s, Lead, "Les chantiers de la semaine");
        await App4.Time(s, async () => await App4.Chips(s) >= 2, 6000);
        s.Agent = async p => { App4.Edit(c.Root, App4.Tpl, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title; I couldn't find the lead text."; };
        await s.ClickBox(App1.BarBtn("commit"));
        var miss = await App4.Time(s, async () => (await s.BarText()).Contains("Not in the app yet"), 40000);
        s.Note($"'Not in the app yet' after {miss} ms; bar: {(await s.BarText()).Replace("\n", " | ")}");
        await s.Shot("r4-c-01-missing");
        s.Expect(await s.ClickBox(App1.BarBtn("keep")), "Keep");
        await Task.Delay(1500);
        var lead = await s.Js($"{Lead}.textContent.trim()");
        var stage = s.StageNow();
        s.Note($"after Keep: lead shows '{lead}'; stage changes: {string.Join(", ", stage.Changes.Select(x => x.Label))}; bar: {(await s.BarText()).Replace("\n", " | ")}");
        await s.Shot("r4-c-02-kept");
        s.Expect(lead == "Les chantiers de la semaine" || stage.Changes.Any(x => x.Label.Contains("Les chantiers")), "the change the app doesn't show is still on the canvas (to commit again or take back), not silently gone");
    }, buildMs: 600);
}
