using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 6 scorer: the journal of what the user did in the app, by mouse and keyboard (CDP), on the ERP stand-in.
/// Is each change's trail right, minimal and private (never a typed value)? Does the diff prompt carry it? Does a commit
/// reset it?
public class CanvasApp6Journal
{
    static string J(IList j) => string.Join(" | ", j.Cast<object>().Select(a => a.ToString()));

    [Fact]
    public void The_journal_by_mouse() => App5.Run("r6-journal", async c =>
    {
        var s = c.S; var w = s.W;
        string? commitPrompt = null;
        s.Agent = async ctx =>
        {
            commitPrompt = ctx;
            App5.Edit(c.Root, App5.Dash, "title=\"Tableau de bord\"", "title=\"Pilotage\"");
            App5.Edit(c.Root, App5.SitesTs, "'Lot 1',", "'Lot 1 (clos)',");
            await Task.Delay(100);
            return "Renamed the dashboard and closed Lot 1.";
        };
        var secrets = new[] { "zak@58elec.fr", "S3cret-Pa55", "Martin BTP", "Février 2026" };

        // log in: an e-mail and a password typed
        await s.ClickBox("document.querySelector('[name=email]')"); await s.Type("zak@58elec.fr");
        await s.ClickBox("document.querySelector('[name=pw]')"); await s.Type("S3cret-Pa55");
        await s.ClickBox("document.querySelector('.login button')");
        await s.Until(async () => await s.Js("document.querySelectorAll('.kpi').length") != "0", 6000);
        await Task.Delay(400);
        s.Note("journal after login: " + J(App5.Field<IList>(w, "journal")!));

        // use the dashboard: two buttons, then a filter row the app shows (tabs, a search, a period, a client link)
        await s.ClickBox(App5.Export); await s.ClickBox(App5.Refresh); await Task.Delay(300);
        await s.Js("(() => { document.querySelector('.actions').insertAdjacentHTML('afterend', '<div class=\"r6\"><div role=\"tablist\"><button role=\"tab\">Coûts</button> <button role=\"tab\">Heures</button></div><label>Recherche <input id=\"q\"></label> <label for=\"per\">Période</label> <select id=\"per\"><option>Janvier 2026</option><option>Février 2026</option></select> <a href=\"#c1\" class=\"client\" onclick=\"return false\">Dupont SARL</a></div>'); return 'ok'; })()");
        await s.ClickBox("document.querySelector('#q')"); await s.Type("Martin BTP");
        await s.Key("Tab", "Tab", 9);                     // to the period (the search's change fires)
        await s.Key("ArrowDown", "ArrowDown", 40);        // Février 2026
        await Task.Delay(150);
        await s.ClickBox("document.querySelector('.client')");
        await s.ClickBox("[...document.querySelectorAll('[role=tab]')].find(t => t.textContent === 'Coûts')");
        await Task.Delay(300);
        var j1 = J(App5.Field<IList>(w, "journal")!);
        s.Note("journal on the dashboard: " + j1);
        foreach (var x in secrets) s.Expect(!j1.Contains(x), "the journal never holds what was typed or chosen: " + x);
        s.Note("period chosen: " + await s.Js("document.querySelector('#per').value"));

        // shape: the title
        await s.Shape(true);
        await App5.Retype(s, App5.Title, "Pilotage");
        await s.Until(async () => s.StageNow().Changes.Count == 1, 5000);
        var t1 = s.StageNow().Changes.FirstOrDefault()?.Trail;
        s.Note("title change's trail: " + (t1 == null ? "(none)" : string.Join(" → ", t1)));
        s.Expect(t1 != null && t1.Count <= 4, "the title change keeps a few steps at most");
        await s.Shot("r6-j-01-dashboard");

        // /sites: a lot added, then Lot 1 retyped
        await App5.Go(s, "/sites");
        await s.Shape(false);
        await s.ClickBox("document.querySelector('.prepend')"); await Task.Delay(300);
        await s.Shape(true);
        await App5.Retype(s, App5.Lot("Lot 1"), "Lot 1 (clos)");
        await s.Until(async () => s.StageNow().Changes.Count == 2, 5000);
        var t2 = s.StageNow().Changes.FirstOrDefault(x => x.Route == "/sites")?.Trail;
        s.Note("Lot 1 change's trail: " + (t2 == null ? "(none)" : string.Join(" → ", t2)));
        s.Expect(t2 != null && t2.Contains("clicked “Nouveau lot”"), "the lot change says the user added a lot first");
        s.Note("journal before commit: " + J(App5.Field<IList>(w, "journal")!));

        // commit
        var v = await App5.CommitAndWait(c);
        s.Note("verdict: " + v);
        s.Note("DIFF PROMPT:\n" + commitPrompt);
        s.Expect(commitPrompt != null && commitPrompt.Contains("They went through"), "the diff prompt carries the pages gone through");
        s.Expect(commitPrompt != null && commitPrompt.Contains("On /dashboard, reached by:"), "the title's line says how it was reached");
        foreach (var x in secrets) s.Expect(commitPrompt == null || !commitPrompt.Contains(x), "the diff prompt never holds what was typed or chosen: " + x);
        s.Note("client name in the diff prompt (shown data, not typed): " + (commitPrompt?.Contains("Dupont SARL") == true));
        var jAfter = App5.Field<IList>(w, "journal")!;
        s.Note("journal after the commit: " + J(jAfter));
        s.Expect(jAfter.Cast<object>().All(a => a.ToString()!.Contains("Kind = route")), "a commit resets the journal (only the page the user is on)");
        await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(500);

        // after the commit: a new change on /sites carries no step from before it
        await App5.Retype(s, App5.Lot("Lot 2"), "Lot 2 (clos)");
        await s.Until(async () => s.StageNow().Changes.Count == 1, 5000);
        var t3 = s.StageNow().Changes.FirstOrDefault()?.Trail;
        s.Note("Lot 2 change's trail after the commit: " + (t3 == null ? "(none)" : string.Join(" → ", t3)));
        s.Expect(t3 == null || !t3.Contains("clicked “Nouveau lot”"), "a step before the commit doesn't follow a change after it");
        await s.Shot("r6-j-02-after");
    }, timeoutS: 300);
}
