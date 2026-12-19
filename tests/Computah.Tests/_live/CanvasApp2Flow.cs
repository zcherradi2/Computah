using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 2 (scorer): styles (one part vs Tab to its rule, a colour from an SCSS variable) and a long commit (many
/// changes, a change made while the agent works, an agent that also touches an unrelated file, the app's own state).
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp2Flow
{
    const string Ts = "src/app/dashboard/dashboard.component.ts";
    const string I18n = "src/assets/i18n/fr.json";
    const string DashHtml = "src/app/dashboard/dashboard.component.html";
    const string DashScss = "src/app/dashboard/dashboard.component.scss";

    [Fact]
    public void Style_on_a_rule_and_on_one_card_and_the_check() => App2.Run("r2-e-style", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        await App1.Pick(s, "document.getElementById('refresh')");
        await App1.PanelColor(s, "background-color", "#b91c1c");
        await s.Key("Tab", "Tab", 9);
        await Task.Delay(300);
        s.Note("after Tab: " + (await s.Status()).Replace("\n", " | "));
        await App2.Settle(s, 1);
        await App1.Pick(s, "document.querySelectorAll('.kpi__value')[0]");
        await App1.PanelColor(s, "color", "#7c3aed");
        await App2.Settle(s, 2);
        await s.Shape(false);
        string Bg(string q) => $"getComputedStyle({q}).backgroundColor";
        s.Note("chips: " + await App2.ChipLabels(s));
        s.Note($"image: export {await s.Js(Bg("document.querySelector('[data-do=export]')"))}, refresh {await s.Js(Bg("document.getElementById('refresh')"))}, topbar {await s.Js(Bg("document.querySelector('.topbar')"))}, " +
               $"value0 {await s.Js("getComputedStyle(document.querySelectorAll('.kpi__value')[0]).color")}, value1 {await s.Js("getComputedStyle(document.querySelectorAll('.kpi__value')[1]).color")}");
        s.Expect(await s.Js(Bg("document.querySelector('[data-do=export]')")) == "rgb(185, 28, 28)", "Tab widened the fill to both buttons of the rule");
        await s.ClickBox("document.getElementById('refresh')"); await Task.Delay(900);
        s.Expect(await s.Js("getComputedStyle(document.querySelectorAll('.kpi__value')[0]).color") == "rgb(124, 58, 237)", "the one card's colour survives a re-render");
        await s.Shot("r2-e-01-image");
        var image = await App2.Snap(s);
        string prompt = "";
        // the agent does the rule, forgets the one card
        s.Agent = async p =>
        {
            prompt = p;
            App2.Edit(s.Root, DashScss, ".btn { background: $brand;", ".btn { background: #b91c1c;");
            await Task.Delay(100);
            return "Made the dashboard buttons red.";
        };
        await App2.Commit(s, 60000);
        s.Note("DIFF PROMPT:\n" + prompt);
        var said = await s.Status(); var bar = await s.BarText();
        s.Note("status: " + said.Replace("\n", " | ") + " / bar: " + bar.Replace("\n", " | "));
        await s.Shot("r2-e-02-judged");
        s.Note("IMAGE vs RESULT:\n" + App2.Diff(image, await App2.Snap(s)));
        s.Expect(bar.Contains("Not in the app yet") && bar.Contains("7c3aed") || bar.Contains("Not in the app yet") && bar.Contains("color"), "the card colour the agent forgot is named as missing");
        s.Expect(!said.Contains("shows what you made") && !said.Contains("Is it as you wanted"), "the canvas doesn't ask 'as you wanted?' over a missing change as if it were all there");
    });

    [Fact]
    public void Many_changes_a_change_during_the_commit_an_unrelated_file_and_the_apps_state() => App2.Run("r2-f-many", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        // the app's own state: a half-written note
        await s.ClickBox("document.querySelector('.note input')"); await s.Type("brouillon du jour");
        await s.Shape(true);
        var edits = new (string el, string to)[]
        {
            ("document.querySelector('.brand')", "58ELEC Pilote"),
            ("document.querySelector('.dash__title')", "Synthèse"),
            ("document.querySelector('.dash__updated')", "Mis à jour ce matin"),
            ("document.querySelector('[data-do=export]')", "Exporter (CSV)"),
            ("document.getElementById('refresh')", "Rafraîchir"),
            ("document.querySelectorAll('.kpi__label')[0]", "Coût / jour"),
            ("document.querySelectorAll('.kpi__label')[1]", "Heures"),
            ("document.querySelectorAll('.kpi__label')[2]", "Chantiers"),
            ("document.querySelectorAll('.kpi__label')[3]", "Alertes ouvertes"),
            ("document.querySelectorAll('.kpi__value')[0]", "415 €"),
            ("document.querySelectorAll('.kpi__value')[1]", "1 300 h"),
        };
        foreach (var (el, to) in edits) { await App1.Retype(s, el, to); await Task.Delay(450); }
        await App2.Settle(s, 11);
        s.Note("chips (" + await App2.Chips(s) + "): " + await App2.ChipLabels(s));
        s.Expect(await App2.Chips(s) == 11, "eleven changes on the image");
        s.Note("churn with 11 previews: " + await App2.Churn(s, 1500));
        await s.Shot("r2-f-01-eleven");
        var image = await App2.Snap(s);

        string prompt = "";
        s.Agent = async p =>
        {
            prompt = p;
            await Task.Delay(5000);   // a real agent takes a while
            App2.Edit(s.Root, I18n, "\"TITLE\": \"58ELEC Suivi\"", "\"TITLE\": \"58ELEC Pilote\"");
            App2.Edit(s.Root, DashHtml, "<h2 class=\"dash__title\">{{ 'NAV.DASHBOARD' | translate }}</h2>", "<h2 class=\"dash__title\">Synthèse</h2>");
            App2.Edit(s.Root, DashHtml, "Dernière mise à jour : aujourd'hui", "Mis à jour ce matin");
            App2.Edit(s.Root, DashHtml, ">Exporter<", ">Exporter (CSV)<");
            App2.Edit(s.Root, DashHtml, ">Actualiser<", ">Rafraîchir<");
            App2.WriteP(s.Root, Ts, App2.Read(s.Root, Ts).Replace("'Coût moyen / jour', value: '412 €'", "'Coût / jour', value: '415 €'").Replace("'Heures saisies', value: '1 284 h'", "'Heures', value: '1 300 h'")
                .Replace("'Chantiers actifs'", "'Chantiers'").Replace("'Alertes'", "'Alertes ouvertes'"));
            App2.WriteP(s.Root, "README.md", "# 58ELEC\r\n\r\nDashboard wording updated.\r\n");   // an unrelated file, as agents do
            await Task.Delay(100);
            return "Updated the 11 texts (fr.json, dashboard template, KPI data) and noted it in the README.";
        };
        var loads0 = dev.Loads;
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit (11)");
        await Task.Delay(1800);
        // while the agent works: one more change
        await App1.Retype(s, "document.querySelectorAll('.kpi__value')[2]", "18 chantiers");
        await Task.Delay(2500);
        s.Note("during the commit: bar " + (await s.BarText()).Replace("\n", " | ") + " / value2 shows " + await s.Js("document.querySelectorAll('.kpi__value')[2].textContent"));
        await s.Until(async () => await s.Js($"{App1.BarBtn("keep")} && !({App1.Bar}).textContent.includes('rebuilds') ? 'y' : ''") == "y", 60000);
        await Task.Delay(1500);
        var said = await s.Status(); var bar = await s.BarText();
        s.Note($"{dev.Loads - loads0} loads; status: " + said.Replace("\n", " | ") + " / bar: " + bar.Replace("\n", " | "));
        s.Note("PROMPT (first 600): " + prompt[..Math.Min(600, prompt.Length)].Replace("\n", " | "));
        await s.Shot("r2-f-02-judged");
        s.Expect(said.Contains("shows what you made"), "the eleven are judged all there");
        s.Expect(bar.Contains("README.md"), "the bar names the unrelated file the agent wrote too");
        var v2 = await s.Js("document.querySelectorAll('.kpi__value')[2].textContent");
        s.Note("after the commit, value2 shows: " + v2 + " / staged: " + string.Join(", ", s.StageNow().Changes.Select(c => c.Label)));
        s.Expect(v2 == "18 chantiers", "the change made while the agent worked is still on the image");
        s.Expect(s.StageNow().Changes.Any(c => c.Label.Contains("18 chantiers")), "and it is a change of the image (for the next commit)");
        var note = await s.Js("document.querySelector('.note input') ? document.querySelector('.note input').value : '(no form)'");
        s.Note("the half-written note after the commit: '" + note + "'; logged in: " + await s.Js("localStorage.getItem('token') || 'no'"));
        // (this stand-in dev server reloads the page itself after each build, as ng serve does without HMR: the form goes with
        // that reload whatever the canvas does; the canvas now checks in place first and reloads only if that doesn't settle it)
        s.Note("form state across the commit: " + (note == "brouillon du jour" ? "kept" : "lost to the dev server's own reload"));

        // Ctrl+Z now: the user's last action was the value retype
        var ts1 = App2.Read(s.Root, Ts);
        await s.Js("document.activeElement && document.activeElement.blur && document.activeElement.blur(); 'ok'");
        await s.Key("z", "KeyZ", 90, 2);
        await Task.Delay(1500);
        s.Note("Ctrl+Z after the commit -> status: " + (await s.Status()).Replace("\n", " | ") + " / project .ts restored: " + (App2.Read(s.Root, Ts) != ts1) + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        s.Expect(App2.Read(s.Root, Ts) == ts1, "Ctrl+Z takes back the user's last change, not the whole commit of eleven");
        await s.Shot("r2-f-03-ctrlz");
    });
}
