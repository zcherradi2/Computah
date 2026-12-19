using System.IO;
using System.Text.Json;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 5 (scorer): ONE AFTERNOON on the ERP, end to end, 30+ actions by mouse and keyboard (CDP), with faithful,
/// partial, slow, build-breaking and over-eager agents, a chat-asked look, a window closed mid-commit and reopened, and a
/// dev server restart. Every verdict the canvas gives is audited against what the agent really did; the project's bytes
/// are compared between steps (nothing outside a commit), Restore against the bytes before the commit, chips against
/// what was made (nothing lost or doubled); endurance is measured at checkpoints. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp5Session
{
    static async Task<string> Reads(App1.Session s) => (await s.Status()).Replace("\n", " | ") + " || " + (await s.BarText()).Replace("\n", " | ");
    static bool SaysAll(string r) => r.Contains("✓ In the project") || r.Contains("shows what you made") || r.Contains("shows it all");
    static bool SaysMissing(string r) => r.Contains("Not in the app yet") || r.Contains("doesn't show");

    [Fact]
    public void An_afternoon_on_the_ERP() => App5.Run("r5-session", async c =>
    {
        var s = c.S;
        await App5.Metrics(c, "opened");
        await s.Shot("r5-s-00-open");

        // ---------- the morning: log in, use the app ----------
        c.Act("log in (Use mode)");
        s.Expect(await s.Js("location.pathname") == "/login", "the guard sends to /login");
        await s.ClickBox("document.querySelector('[name=email]')"); await s.Type("zak@58elec.fr");
        await s.ClickBox("document.querySelector('.login button')");
        await s.Until(async () => await s.Js("document.querySelectorAll('.kpi').length") == "4", 6000);
        s.Expect(await s.Js("location.pathname") == "/dashboard", "logged in, on the dashboard");
        c.Act("use the app: Exporter, Chantiers, back");
        await s.ClickBox(App5.Export); await Task.Delay(300);
        await App5.Go(s, "/sites"); await App5.Go(s, "/dashboard");
        App5.Guard(c, "using the app");

        // ---------- batch 1: shape the dashboard, then a lot on /sites ----------
        c.Act("Ctrl+E: shape"); await s.Shape(true);
        c.Act("retype the page title → Pilotage");
        await App5.Retype(s, App5.Title, "Pilotage");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        c.Act("delete the first note");
        await App1.Pick(s, App5.Note(0)); await s.Key("Delete", "Delete", 46);
        await App5.Time(s, async () => await App5.Chips(s) >= 2, 5000);
        c.Act("colour the first KPI value red (style panel)");
        await App1.Pick(s, App5.KpiValue(0)); await App1.PanelColor(s, "color", "#b91c1c");
        await App5.Time(s, async () => await App5.Chips(s) >= 3, 6000);
        await Task.Delay(1500);
        s.Note("chips: " + await App5.ChipLabels(s));
        await s.Shot("r5-s-01-dashboard-shaped");
        App5.Guard(c, "shaping the dashboard");

        c.Act("go to /sites (Use, nav, Shape)");
        await App5.Go(s, "/sites");
        var sitesTitle = await App5.Text(s, App5.Title); var sitesNote = await App5.Shown(s, App5.Note(0));
        s.Note($"on /sites with the dashboard's changes staged: title «{sitesTitle}», its note {sitesNote}");
        await s.Shot("r5-s-02-sites-with-dashboard-changes");
        s.Expect(sitesTitle == "Chantiers", $"the dashboard's title change stays on the dashboard (on /sites the title reads «{sitesTitle}»)");
        s.Expect(sitesNote == "shown", "the dashboard's deleted note doesn't hide /sites' own note («Les lots se mettent à jour en direct.»)");
        c.Act("retype Lot 1 → Lot 1 (clos)");
        await App5.Retype(s, App5.Lot("Lot 1"), "Lot 1 (clos)");
        await App5.Time(s, async () => await App5.Chips(s) >= 4 || (await s.BarText()).Contains("4 changes"), 5000);
        await Task.Delay(500);
        var lots0 = await App5.Lots(s);
        s.Note("lots: " + lots0);
        c.Act("Use: Nouveau lot (Lot 13 on top)");
        await s.Shape(false); await s.ClickBox("document.querySelector('.prepend')"); await Task.Delay(700); await s.Shape(true);
        var lots1 = await App5.Lots(s);
        s.Note("lots after Nouveau lot: " + lots1);
        await s.Shot("r5-s-03-lots");
        s.Expect(lots1.StartsWith("Lot 13 | Lot 12 | Lot 11 | Lot 10 | Lot 9") && lots1.EndsWith("Lot 2 | Lot 1 (clos)"), "after a lot is added on top, «Lot 1 (clos)» stays on Lot 1 and Lot 12 still reads Lot 12: " + lots1);
        await App5.Metrics(c, "/sites, 4 changes, 300-row table");
        App5.Guard(c, "shaping /sites");

        // the faithful agent makes all four
        c.Act("Commit (4 changes, from /sites) — faithful agent, build 1.5 s");
        c.Dev.BuildMs = 1500;
        s.Agent = async p =>
        {
            s.Note("DIFF PROMPT 1:\n" + p);
            await Task.Delay(1500);
            App5.Edit(c.Root, App5.Dash, "title=\"Tableau de bord\"", "title=\"Pilotage\"");
            App5.Edit(c.Root, App5.Dash, "    <p class=\"note\">Données consolidées chaque nuit.</p>\r\n", "");
            App5.Edit(c.Root, App5.Styles, ".kpi__value { font-size: 20px; }\r\n", ".kpi__value { font-size: 20px; }\r\n.kpis app-kpi-card:first-child .kpi__value { color: #b91c1c; }\r\n");
            App5.Edit(c.Root, App5.SitesTs, "'Lot 1',", "'Lot 1 (clos)',");
            return "Renamed the dashboard title, removed the nightly note, made the first KPI value red and closed Lot 1.";
        };
        var v1 = await App5.CommitAndWait(c);
        App5.Settled(c);
        await s.Shot("r5-s-04-verdict1");
        c.Verdict("commit 1 (all 4 made; checked from /sites)", v1, SaysAll(v1) && !SaysMissing(v1), "the agent made all four changes");

        c.Act("go back to the dashboard");
        await App5.Go(s, "/dashboard");
        await Task.Delay(1500);
        var r10 = await Reads(s);
        s.Note("on the dashboard after commit 1: " + r10 + $" / title «{await App5.Text(s, App5.Title)}», notes {await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' ; ')")}, kpi0 {await s.Js($"getComputedStyle({App5.KpiValue(0)}).color")}");
        if (SaysMissing(r10)) c.Verdict("commit 1, seen on the dashboard (no reload)", r10, false, "still 'not in the app' though the dashboard shows all of it");
        await s.Shot("r5-s-05-dashboard-after-commit1");
        if (await s.Js($"{App1.BarBtn("keep")} ? 'y' : ''") == "y")
        {
            c.Act("Keep");
            await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(1200);
            var rk = await Reads(s);
            s.Note("after Keep: " + rk + " / chips: " + await App5.ChipLabels(s));
            var notes = await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' ; ')");
            s.Note("notes now: " + notes);
            await s.Shot("r5-s-06-kept");
            s.Expect(!notes.Contains("HT.:none"), "Keep doesn't hide «Les montants sont HT.» (the deleted note's change, put back on the canvas, lands on its neighbour): " + notes);
            if (rk.Contains("back on the canvas")) c.Verdict("Keep after commit 1", rk, false, "says changes aren't in the app and puts them back on the canvas, though the agent made them");
            // the owner takes back what is already in the project
            for (int i = 0; i < 6 && await App5.Chips(s) > 0; i++)
            {
                c.Act("↶ a change that is already in the project");
                await s.ClickBox($"{App1.Bar}.querySelector('.chip button')"); await Task.Delay(500);
            }
        }
        App5.Guard(c, "keep and ↶");
        await App5.Metrics(c, "after batch 1");

        // ---------- batch 2: a move, a copy, a widened style; a dev server restart; a partial agent; Ask again ----------
        c.Act("Ctrl+Up on the Alertes card");
        await App1.Pick(s, App5.Kpi(3), corner: true); await s.Key("ArrowUp", "ArrowUp", 38, 2); await Task.Delay(700); await s.Key("Escape", "Escape", 27);
        c.Act("Ctrl+D on the first card (a copy)");
        await App1.Pick(s, App5.Kpi(0), corner: true); await s.Key("d", "KeyD", 68, 2); await Task.Delay(900); await s.Key("Escape", "Escape", 27);
        c.Act("Exporter's fill green, Tab: all buttons of the rule");
        await App1.Pick(s, App5.Export); await App1.PanelColor(s, "background-color", "#047857"); await s.Key("Tab", "Tab", 9);
        await App5.Time(s, async () => await App5.Count(s) >= 3, 8000);
        await Task.Delay(1800);
        var image2 = $"labels {await App5.KpiLabels(s)}; export {await s.Js($"getComputedStyle({App5.Export}).backgroundColor")}, refresh {await s.Js($"getComputedStyle({App5.Refresh}).backgroundColor")}";
        s.Note("image 2: " + image2 + " / bar: " + await s.BarText());
        await s.Shot("r5-s-07-batch2");
        s.Expect(await App5.Count(s) == 3, $"three changes on the bar (move, copy, widened fill): {await s.BarText()}");
        App5.Guard(c, "batch 2 shaping");

        c.Act("ng serve restarts (down 6 s)");
        c.Dev.Stop();
        await Task.Delay(6000);
        var downSays = await s.Js("document.body ? document.body.innerText.slice(0, 160) : ''");
        s.Note("while the server is down the canvas shows: " + downSays.Replace("\n", " "));
        c.Dev.Start();
        var back = await App5.Time(s, async () => await s.Js("document.querySelectorAll('.kpi').length") != "0" && await s.Js("typeof __czApp") == "object", 20000);
        await Task.Delay(1500);
        var image2b = $"labels {await App5.KpiLabels(s)}; export {await s.Js($"getComputedStyle({App5.Export}).backgroundColor")}, refresh {await s.Js($"getComputedStyle({App5.Refresh}).backgroundColor")}";
        s.Note($"server back after {back} ms; image now: {image2b} / bar: {await s.BarText()} / path {await s.Js("location.pathname")}");
        s.Expect(back >= 0, "the app comes back after the restart");
        s.Expect(image2b == image2, "the image is the same after the restart: " + image2b);
        await s.Shot("r5-s-08-after-restart");
        App5.Guard(c, "dev server restart");
        await App5.Metrics(c, "after the restart");

        c.Act("Commit (3) — partial agent: the move and the fill, not the copy");
        c.Dev.BuildMs = 600;
        s.Agent = async p =>
        {
            s.Note("DIFF PROMPT 2:\n" + p);
            await Task.Delay(800);
            App5.Edit(c.Root, App5.DashTs, "  { label: 'Chantiers actifs', value: '17' },\r\n  { label: 'Alertes', value: '3' },\r\n", "  { label: 'Alertes', value: '3' },\r\n  { label: 'Chantiers actifs', value: '17' },\r\n");
            App5.Edit(c.Root, App5.Styles, ".btn { background: $brand;", ".btn { background: #047857;");
            return "Moved Alertes before Chantiers actifs and made the buttons green.";
        };
        var v2 = await App5.CommitAndWait(c);
        App5.Settled(c);
        await s.Shot("r5-s-09-verdict2");
        var miss2 = v2.Contains("Not in the app yet:") ? v2[(v2.IndexOf("Not in the app yet:") + 19)..] : "";
        miss2 = miss2.Contains(" | ") ? miss2[..miss2.IndexOf(" | ")] : miss2;
        c.Verdict("commit 2 (copy forgotten)", v2, SaysMissing(v2) && miss2.Contains("Add") && !miss2.Contains("Alertes") && !miss2.Contains("background"), "only the copy is missing (named: " + miss2 + ")");

        c.Act("Ask again — the agent adds the copy");
        s.Agent = async p =>
        {
            s.Note("ASK AGAIN PROMPT:\n" + p);
            await Task.Delay(600);
            App5.Edit(c.Root, App5.DashTs, "  { label: 'Coût moyen / jour', value: '412 €' },\r\n", "  { label: 'Coût moyen / jour', value: '412 €' },\r\n  { label: 'Coût moyen / jour', value: '412 €' },\r\n");
            return "Added a copy of the first KPI.";
        };
        if (await s.ClickBox(App1.BarBtn("again")))
        {
            var v3 = await App5.Verdict(c);
            App5.Settled(c);
            await s.Shot("r5-s-10-verdict3");
            c.Verdict("Ask again (copy made)", v3, SaysAll(v3) && !SaysMissing(v3), "all three are in the app now");
            s.Note("labels now: " + await App5.KpiLabels(s));
        }
        else s.Expect(false, "Ask again is offered after commit 2");

        // ---------- batch 3: words + a chat-asked look; a slow agent; the window closed mid-commit ----------
        c.Act("retype Exporter → Exporter (CSV)");
        await App5.Retype(s, App5.Export, "Exporter (CSV)");
        await App5.Time(s, async () => await App5.Count(s) >= 1, 5000);
        s.Note("bar after a change while commit 2 waits: " + await s.BarText());
        c.Act("Alt chat: «make Actualiser an outlined button» — the agent shows it on the canvas");
        var head = await App5.Chat(c, async h =>
        {
            await Task.Delay(500);
            var st = s.StageNow();
            st.Changes.Add(new StageChange
            {
                Id = "outline-refresh", Label = "Actualiser as an outlined button", Note = "styles.scss: a .btn.refresh rule (white fill, brand border and text)",
                Previews = new() { new StagePreview { Selector = "button.refresh", Style = new() { ["background-color"] = "#ffffff", ["color"] = "#1d4ed8", ["border"] = "1px solid #1d4ed8" } } }
            });
            File.WriteAllText(c.Stage, CanvasStage.Write(st));
        });
        s.Note("CHAT HEAD:\n" + head);
        await App5.Time(s, async () => await App5.Count(s) >= 2, 5000);
        await Task.Delay(600);
        var refreshBg = await s.Js($"getComputedStyle({App5.Refresh}).backgroundColor");
        s.Note($"after the chat: bar {await s.BarText()}; Actualiser fill {refreshBg}");
        s.Expect(refreshBg == "rgb(255, 255, 255)", "the chat-asked look shows on the canvas: " + refreshBg);
        await s.Shot("r5-s-11-chat-look");
        App5.Guard(c, "words + chat look");
        var before3 = App5.Print(c.Root);

        c.Act("Commit (2) — slow agent (6 s) that only does the words; build 3 s");
        c.Dev.BuildMs = 3000;
        s.Agent = async p =>
        {
            s.Note("DIFF PROMPT 3:\n" + p);
            await Task.Delay(6000);
            App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<");
            return "Renamed the export button. (Didn't get to the outline.)";
        };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit 3");
        await Task.Delay(2000);
        c.Act("close the window mid-commit");
        await c.Close!();
        await s.Until(async () => { await Task.Yield(); return App5.Read(c.Root, App5.Dash).Contains("Exporter (CSV)"); }, 15000);
        await Task.Delay(5500);   // the agent's reply, the 3 s build
        c.Act("reopen the canvas");
        await c.Reopen();
        await Task.Delay(3000);
        s.Note("the reopened canvas is in " + (await s.Js("document.body.classList.contains('__cz_use') ? 'Use' : 'Shape'")) + " mode");
        var v4 = await Reads(s);
        await s.Shot("r5-s-12-reopened");
        s.Note($"reopened at {await s.Js("location.pathname")}; reads: {v4}; chips {await App5.ChipLabels(s)}; Exporter «{await App5.Text(s, App5.Export)}», Actualiser fill {await s.Js($"getComputedStyle({App5.Refresh}).backgroundColor")}");
        var commitFile = Path.ChangeExtension(c.Stage, ".commit.json");
        s.Expect(File.Exists(commitFile), "the commit made while the window was closed is recorded");
        if (SaysAll(v4) || v4.Contains("as you wanted")) c.Verdict("reopened after a commit closed mid-turn (outline not made)", v4, false, "the outline isn't in the app, yet the bar says ✓ … as you wanted? (never checked)");
        else c.Verdict("reopened after a commit closed mid-turn", v4, SaysMissing(v4), "the outline isn't in the app");
        var stage3 = s.StageNow();
        s.Note($"image file: {string.Join(", ", stage3.Changes.Select(x => x.Label))}");

        c.Act("Restore");
        await s.ClickBox(App1.BarBtn("restore"));
        await s.Until(async () => { await Task.Yield(); return App5.Diff(before3, App5.Print(c.Root)).Length == 0; }, 6000);
        var dr = App5.Diff(before3, App5.Print(c.Root));
        s.Expect(dr.Length == 0, "Restore puts the project back exactly as before commit 3: " + dr);
        await Task.Delay(5500);
        App5.Settled(c);
        var chips3 = await App5.ChipLabels(s);
        s.Note($"after Restore: reads {await Reads(s)}; chips {chips3}");
        s.Expect(await App5.Count(s) == 2, "both changes are back on the canvas, once each: " + chips3 + " / " + await s.BarText());
        await s.Shot("r5-s-13-restored");

        c.Act("Ctrl+E: shape again"); await s.Shape(true);
        c.Act("↶ the outline (its chip)");
        await s.ClickBox($"[...{App1.Bar}.querySelectorAll('.chip')].find(x => x.textContent.includes('outlined')).querySelector('button')");
        await Task.Delay(600);
        c.Act("Ctrl+Z (takes back the words)"); await s.Key("z", "KeyZ", 90, 2); await Task.Delay(600);
        s.Note($"after ↶ and Ctrl+Z: bar «{await s.BarText()}», Exporter «{await App5.Text(s, App5.Export)}»");
        s.Expect(await App5.Count(s) == 0 && await App5.Text(s, App5.Export) == "Exporter", "↶ and Ctrl+Z take both back");
        c.Act("Ctrl+Y (brings the words back)"); await s.Key("y", "KeyY", 89, 2); await Task.Delay(600);
        s.Expect(await App5.Count(s) == 1 && await App5.Text(s, App5.Export) == "Exporter (CSV)", $"Ctrl+Y brings the words back (only them): {await s.BarText()}");
        App5.Guard(c, "↶ / Ctrl+Z / Ctrl+Y");

        c.Act("Commit (1) — an agent that breaks the build");
        c.Dev.BuildMs = 600;
        s.Agent = async p =>
        {
            await Task.Delay(700);
            App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<");
            App5.Edit(c.Root, App5.Dash, "  <div class=\"kpis\"></div>\r\n", "  <div class=\"kpis\"></div>\r\n  <div class=\"totals\">\r\n");
            return "Renamed the export button.";
        };
        var v5 = await App5.CommitAndWait(c);
        App5.Settled(c);
        await s.Shot("r5-s-14-broken");
        c.Verdict("commit 4 (the build broke)", v5, v5.Contains("doesn't build") && v5.Contains("NG5002"), "the build is broken; the error is NG5002");
        c.Act("Ask again — the agent fixes the build");
        s.Agent = async p => { s.Note("ASK AGAIN (build) PROMPT:\n" + p); await Task.Delay(600); App5.Edit(c.Root, App5.Dash, "  <div class=\"totals\">\r\n", ""); return "Removed the unclosed div."; };
        if (await s.ClickBox(App1.BarBtn("again")))
        {
            var v6 = await App5.Verdict(c);
            App5.Settled(c);
            c.Verdict("Ask again after the broken build", v6, SaysAll(v6) && !SaysMissing(v6), "fixed; the words are there");
        }
        else s.Expect(false, "Ask again is offered on a broken build");
        c.Act("Keep");
        await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(800);
        s.Note("after Keep: " + await Reads(s));
        App5.Guard(c, "keep");
        await Task.Delay(3000);   // the build after Keep's commit settles (a live reload)
        await App5.Metrics(c, "after batch 3");

        // ---------- batch 4: an over-eager agent; Restore ----------
        c.Act("retype the KPI label Heures saisies → Heures pointées");
        await App5.Retype(s, "[...document.querySelectorAll('.kpi__label')].find(n => n.textContent.trim() === 'Heures saisies')", "Heures pointées");
        await App5.Time(s, async () => await App5.Count(s) >= 1, 5000);
        await Task.Delay(400);
        App5.Guard(c, "batch 4 shaping");
        var before4 = App5.Print(c.Root);
        c.Act("Commit — an over-eager agent (also tidies styles.scss and deletes a spec file)");
        s.Agent = async p =>
        {
            await Task.Delay(700);
            App5.Edit(c.Root, App5.DashTs, "'Heures saisies'", "'Heures pointées'");
            App5.Edit(c.Root, App5.Styles, "$muted: #6b7280;\r\n", "$muted: #6b7280; // tidied\r\n");
            File.Delete(App5.P(c.Root, App5.Spec));
            return "Renamed the KPI; tidied styles.scss and removed an outdated spec.";
        };
        var v7 = await App5.CommitAndWait(c);
        await s.Shot("r5-s-15-overeager");
        s.Note("over-eager commit reads: " + v7);
        c.Verdict("commit 5 (over-eager: the label + 2 files it wasn't asked to touch)", v7, SaysAll(v7) && v7.Contains("spec"), "the label shows; the bar should name every file the agent touched (incl. the deleted spec)");
        c.Act("Restore");
        await s.ClickBox(App1.BarBtn("restore"));
        await s.Until(async () => { await Task.Yield(); return App5.Diff(before4, App5.Print(c.Root)).Length == 0; }, 6000);
        var dr4 = App5.Diff(before4, App5.Print(c.Root));
        var r4 = await Reads(s);
        s.Note("after Restore: " + r4 + " / diff " + dr4);
        await s.Shot("r5-s-16-restore-overeager");
        s.Expect(dr4.Length == 0, "Restore puts back the over-eager commit exactly (the deleted spec too): " + dr4 + " / " + r4);
        if (dr4.Length > 0 && await s.Js($"{App1.BarBtn("keep")} ? 'y' : ''") == "y") { c.Act("Keep (Restore refused)"); await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(800); }
        await Task.Delay(4000);
        App5.Settled(c);

        // ---------- the end of the afternoon ----------
        c.Act("close and reopen");
        await c.Reopen();
        await Task.Delay(2500);
        var endImg = s.StageNow();
        s.Note($"end: reads {await Reads(s)}; image file changes {endImg.Changes.Count}: {string.Join(", ", endImg.Changes.Select(x => x.Label))}; commit file {File.Exists(commitFile)}");
        s.Expect(endImg.Changes.Select(x => x.Label).Distinct().Count() == endImg.Changes.Count, "nothing doubled in the image");
        await App5.Metrics(c, "end (after reopen)");
        App5.Guard(c, "end");
        s.Note($"ACTIONS: {c.Actions}");
        await s.Shot("r5-s-17-end");
    }, buildMs: 600, timeoutS: 480);
}
