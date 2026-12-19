using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 2 (scorer): is the IMAGE what the repo becomes, for each kind of action, and does the canvas judge the rebuilt
/// app truthfully? Each fact: shape on the image, snapshot what the user sees, Commit with a stand-in agent that does
/// what a real agent would do with the diff prompt it got, snapshot the rebuilt app, compare. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp2Image
{
    const string Ts = "src/app/dashboard/dashboard.component.ts";
    const string Card = "src/app/kpi-card/kpi-card.component.html";
    const string I18n = "src/assets/i18n/fr.json";
    const string DashHtml = "src/app/dashboard/dashboard.component.html";
    const string DashScss = "src/app/dashboard/dashboard.component.scss";

    /// Words that the template of a repeated card has (the same in every card), and words from a translation key that
    /// two parts share: the image changes the one part the user retyped; what does the diff prompt say, and what does the
    /// repo become?
    [Fact]
    public void Template_words_of_one_card_and_shared_translation_words() => App2.Run("r2-a-template", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        await App1.Retype(s, "document.querySelectorAll('.kpi__more')[1]", "Voir plus");
        await Task.Delay(700);
        await App1.Retype(s, "document.querySelector('.dash__title')", "Vue d'ensemble");
        await Task.Delay(700);
        await App1.Retype(s, "document.querySelectorAll('.kpi__label')[2]", "Chantiers en cours");
        await App2.Settle(s, 3);
        await s.Shape(false);
        await s.Shot("r2-a-01-image");
        var image = await App2.Snap(s);
        s.Note("chips: " + await App2.ChipLabels(s));
        s.Expect(await App2.Chips(s) == 3, "three changes on the image");

        string prompt = "";
        s.Agent = async p =>
        {
            prompt = p;
            // what a real agent does with each line: the words are in the card's template / in fr.json / in the .ts data
            var oneOnly = System.Text.RegularExpressions.Regex.IsMatch(p, @"only (this|that) (one|card)|other \d+ cards?|just (this|that)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            s.Note("agent reads 'only this one' in the prompt: " + oneOnly);
            App2.Edit(s.Root, Card, ">Détails<", ">Voir plus<");
            App2.Edit(s.Root, I18n, "\"DASHBOARD\": \"Tableau de bord\"", "\"DASHBOARD\": \"Vue d'ensemble\"");
            App2.Edit(s.Root, Ts, "'Chantiers actifs'", "'Chantiers en cours'");
            await Task.Delay(100);
            return "Changed the card's link text in kpi-card.component.html, the dashboard title in fr.json, and the KPI label in dashboard.component.ts.";
        };
        await App2.Commit(s);
        s.Note("DIFF PROMPT:\n" + prompt);
        var said = await s.Status();
        s.Note("status: " + said.Replace("\n", " | ") + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        await s.Shot("r2-a-02-result");
        var result = await App2.Snap(s);
        var diff = App2.Diff(image, result);
        s.Note("IMAGE vs RESULT:\n" + (diff.Length == 0 ? "(same)" : diff));
        // (owner default: the image's "this one" stays this one; the prompt says the words are shared and asks for this one
        // only; an agent that changes the shared source anyway is caught by the check)
        s.Expect(said.Contains("as you wanted") ? diff.Length == 0 : said.Contains("doesn't show"), "the canvas asks 'as you wanted?' only when the rebuilt app is the image, else names what differs");
        s.Expect(diff.Length == 0 || prompt.Contains("other place") && (said.Contains("doesn't show") || said.Contains("Not in the app")),
            "what the user saw on the image is what the repo became (or the prompt told the agent the words are shared): " + diff.Replace("\n", " / "));
    });

    /// One card deleted, the next one retyped: the selectors count places (nth-of-type), so after the agent removes the
    /// card from the data, do the previews / the check still point at the right cards?
    [Fact]
    public void Delete_a_card_then_retype_the_next_one() => App2.Run("r2-b-delete", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        await App1.Pick(s, "document.querySelectorAll('.kpi')[1]", corner: true);
        s.Note("selected: " + await s.Js("(() => { const n = document.querySelector('.__cz_sel'); return n ? n.tagName + '.' + n.className : 'none'; })()"));
        await s.Key("Delete", "Delete", 46);
        await Task.Delay(700);
        await App1.Retype(s, "document.querySelectorAll('.kpi__label')[2]", "Chantiers en cours");
        await App2.Settle(s, 2);
        await s.Shape(false);
        s.Note("image labels: " + await App2.Labels(s));
        s.Expect(await App2.Labels(s) == "Coût moyen / jour | Chantiers en cours | Alertes", "the image: card 2 gone, card 3 retyped");
        var image = await App2.Snap(s);
        await s.Shot("r2-b-01-image");
        string prompt = "";
        s.Agent = async p =>
        {
            prompt = p;
            App2.Edit(s.Root, Ts, "  { label: 'Heures saisies', value: '1 284 h' },\r\n", "");
            App2.Edit(s.Root, Ts, "'Chantiers actifs'", "'Chantiers en cours'");
            await Task.Delay(100);
            return "Removed the 'Heures saisies' KPI and renamed 'Chantiers actifs' in dashboard.component.ts.";
        };
        var loads0 = dev.Loads;
        var t0 = DateTime.UtcNow;
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        // while it rebuilds: what does the canvas show?
        await Task.Delay(3500);
        s.Note("during the rebuild, labels shown: " + await App2.Labels(s) + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        await s.Shot("r2-b-02-rebuilding");
        await s.Until(async () => await s.Js($"{App1.BarBtn("keep")} && !({App1.Bar}).textContent.includes('rebuilds') ? 'y' : ''") == "y", 100000);
        await Task.Delay(500);
        s.Note("DIFF PROMPT:\n" + prompt);
        var said = await s.Status();
        s.Note($"judged after {(DateTime.UtcNow - t0).TotalSeconds:0} s, {dev.Loads - loads0} page loads; status: " + said.Replace("\n", " | ") + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        await s.Shot("r2-b-03-judged");
        var result = await App2.Snap(s);
        s.Note("result labels: " + await App2.Labels(s));
        var diff = App2.Diff(image, result);
        s.Note("IMAGE vs RESULT:\n" + (diff.Length == 0 ? "(same)" : diff));
        s.Expect(diff.Length == 0, "the agent made exactly the image");
        s.Expect(said.Contains("shows what you made"), "so the canvas says the rebuilt app shows what the user made (no false 'missing')");
        s.Expect(dev.Loads - loads0 <= 3, $"and it doesn't reload the app over and over ({dev.Loads - loads0} loads)");
    });

    /// Ctrl+D on a card (a copy), retyped; and a colour on one part from the style panel. An agent that does only one of
    /// the two: does the canvas see what's missing?
    [Fact]
    public void A_copy_or_a_colour_the_agent_forgot_is_named() => App2.Run("r2-c-unchecked", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        await App1.Pick(s, "document.querySelectorAll('.kpi')[0]", corner: true);
        await s.Key("d", "KeyD", 68, 2);
        await Task.Delay(900);
        await s.Key("Escape", "Escape", 27);
        s.Note("kpis now: " + await s.Js("String(document.querySelectorAll('.kpi').length)"));
        await App1.Pick(s, "document.querySelector('.dash__title')");
        await App1.PanelColor(s, "color", "#b91c1c");
        await App2.Settle(s, 2);
        await Task.Delay(2500);
        await s.Shape(false);
        s.Note("chips: " + await App2.ChipLabels(s));
        s.Note("image labels: " + await App2.Labels(s) + " / title colour " + await s.Js("getComputedStyle(document.querySelector('.dash__title')).color"));
        await s.Shot("r2-c-01-image");
        var image = await App2.Snap(s);

        // 1) the agent does the colour, forgets the copy
        s.Agent = async p =>
        {
            s.Note("DIFF PROMPT:\n" + p);
            App2.Edit(s.Root, DashScss, ".dash__title { color: #111827;", ".dash__title { color: #b91c1c;");
            await Task.Delay(100);
            return "Made the dashboard title red.";
        };
        await App2.Commit(s);
        var said = await s.Status(); var bar = await s.BarText();
        s.Note("forgot the copy -> status: " + said.Replace("\n", " | ") + " / bar: " + bar.Replace("\n", " | "));
        await s.Shot("r2-c-02-copy-forgotten");
        s.Expect(bar.Contains("Not in the app yet") && !said.Contains("shows what you made"), "the copy the agent didn't make is named as missing (not 'shows what you made')");

        // 2) restore; the agent makes the copy, forgets the colour
        await s.ClickBox(App1.BarBtn("restore"));
        await s.Until(async () => App2.Read(s.Root, DashScss) == App2.Files[DashScss], 6000);
        await Task.Delay(3500);
        s.Note("after Restore: chips " + await App2.ChipLabels(s));
        s.Agent = async p =>
        {
            App2.Edit(s.Root, Ts, "  { label: 'Heures saisies'", "  { label: 'Nouveau KPI', value: '412 €' },\r\n  { label: 'Heures saisies'");
            await Task.Delay(100);
            return "Added a copy of the first KPI after it in dashboard.component.ts.";
        };
        await App2.Commit(s);
        said = await s.Status(); bar = await s.BarText();
        s.Note("forgot the colour -> status: " + said.Replace("\n", " | ") + " / bar: " + bar.Replace("\n", " | "));
        await s.Shot("r2-c-03-colour-forgotten");
        var result = await App2.Snap(s);
        s.Note("IMAGE vs RESULT:\n" + App2.Diff(image, result));
        s.Expect(bar.Contains("Not in the app yet") && !said.Contains("shows what you made"), "the colour the agent didn't make is named as missing (not 'shows what you made')");
    });

    /// Ctrl+D on a card, then the copy's words retyped (as the canvas's own hint says): the image must change the copy only.
    [Fact]
    public void Retyping_a_copy_leaves_the_original() => App2.Run("r2-c2-copytext", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        await App1.Pick(s, "document.querySelectorAll('.kpi')[0]", corner: true);
        await s.Key("d", "KeyD", 68, 2);
        await Task.Delay(900);
        s.Note("status: " + await s.Status());
        await App1.Retype(s, "document.querySelectorAll('.kpi__label')[1]", "Nouveau KPI");
        await App2.Settle(s, 2);
        await Task.Delay(1500);
        s.Note("chips: " + await App2.ChipLabels(s));
        s.Note("image labels: " + await App2.Labels(s));
        await s.Shot("r2-c2-01-copy-retyped");
        s.Expect(await App2.Labels(s) == "Coût moyen / jour | Nouveau KPI | Heures saisies | Chantiers actifs | Alertes", "the copy says Nouveau KPI, the original still says Coût moyen / jour");
        await s.Shape(false);
        await s.ClickBox("document.getElementById('refresh')"); await Task.Delay(900);
        s.Note("after a re-render: " + await App2.Labels(s));
        s.Agent = async p => { s.Note("DIFF PROMPT: " + p); await Task.Delay(50); return "Nothing done."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await s.Until(async () => s.Prompts.Count > 0, 8000);
        await Task.Delay(1500);
        s.Expect(!s.Prompts.LastOrDefault()!.Contains("from \"Coût moyen / jour\" to \"Nouveau KPI\""),"the prompt doesn't tell the agent to rename the original card");
    });

    /// Moves: Ctrl+Up on a repeated card and on a button; the image keeps the order through re-renders, a route change,
    /// a reload and a window resize, with no fight; a moved part retyped; and the commit is judged right.
    [Fact]
    public void Moves_are_stable_and_reflected() => App2.Run("r2-d-move", "/login", async (s, dev) =>
    {
        await App2.LogIn(s);
        await s.Shape(true);
        // a *ngFor card (the host <app-kpi-card> wraps each card)
        await App1.Pick(s, "document.querySelectorAll('.kpi')[3]", corner: true);
        s.Note("selected card: " + await s.Js("(() => { const n = document.querySelector('.__cz_sel'); return n ? n.tagName + '.' + n.className : 'none'; })()"));
        await s.Key("ArrowUp", "ArrowUp", 38, 2);
        await Task.Delay(900);
        var said = await s.Status();
        s.Note("Ctrl+Up on a card -> labels " + await App2.Labels(s) + " / status: " + said);
        s.Expect((await App2.Labels(s)).StartsWith("Coût moyen / jour | Heures saisies | Alertes"), "Ctrl+Up moves a repeated card up one place");
        await s.Key("Escape", "Escape", 27);
        // the buttons (plain siblings)
        await App1.Pick(s, "document.getElementById('refresh')");
        await s.Key("ArrowUp", "ArrowUp", 38, 2);
        await Task.Delay(900);
        await s.Key("ArrowUp", "ArrowUp", 38, 2);   // already first: nothing
        await Task.Delay(500);
        await s.Key("Escape", "Escape", 27);
        await App1.Retype(s, "document.querySelector('[data-do=export]')", "Exporter (CSV)");
        await App2.Settle(s, 2);
        string Order() => "[...document.querySelectorAll('.dash__actions .btn')].map(b => b.textContent).join(' | ')";
        s.Note("chips: " + await App2.ChipLabels(s));
        s.Note("buttons: " + await s.Js(Order()));
        await Task.Delay(1500);   // the last edit's own settling (its preview handed to the image, the note) is over: then nothing may move
        var churn = await App2.Churn(s);
        s.Note("mutations of the app in 2 s (still): " + churn);
        s.Expect(churn < 10, $"the image is still (no preview fight): {churn} mutations in 2 s");
        s.Expect(await s.Js(Order()) == "Actualiser | Exporter (CSV)", "the image: Actualiser first, Exporter retyped");
        await s.Shape(false);
        // re-render, route change, resize
        await s.ClickBox("document.getElementById('refresh')"); await Task.Delay(900);
        s.Note("after a re-render: " + await s.Js(Order()) + " / churn " + await App2.Churn(s, 1500));
        s.Expect(await s.Js(Order()) == "Actualiser | Exporter (CSV)", "the image survives a re-render");
        await s.ClickBox("document.querySelector('a.nav__sites')"); await Task.Delay(700);
        await s.ClickBox("document.querySelector('a.nav__dash')"); await Task.Delay(1200);
        s.W.Width = 760; await Task.Delay(1200);
        s.Note("after a route change and a resize: " + await s.Js(Order()) + " / churn " + await App2.Churn(s, 1500));
        s.Expect(await s.Js(Order()) == "Actualiser | Exporter (CSV)", "the image survives a route change and a resize");
        await s.Shot("r2-d-01-image-narrow");
        s.W.Width = 1100; await Task.Delay(800);
        var image = await App2.Snap(s);
        string prompt = "";
        s.Agent = async p =>
        {
            prompt = p;
            App2.Edit(s.Root, DashHtml, "<button class=\"btn\" data-do=\"export\">Exporter</button> <button class=\"btn\" id=\"refresh\">Actualiser</button>",
                "<button class=\"btn\" id=\"refresh\">Actualiser</button> <button class=\"btn\" data-do=\"export\">Exporter (CSV)</button>");
            if (p.Contains("Alertes"))
                App2.Edit(s.Root, Ts, "  { label: 'Chantiers actifs', value: '17' },\r\n  { label: 'Alertes', value: '3' },", "  { label: 'Alertes', value: '3' },\r\n  { label: 'Chantiers actifs', value: '17' },");
            await Task.Delay(100);
            return "Put Actualiser first and renamed Exporter.";
        };
        var loads0 = dev.Loads;
        await App2.Commit(s, 100000);
        s.Note("DIFF PROMPT:\n" + prompt);
        var st = await s.Status();
        s.Note($"{dev.Loads - loads0} loads; status: " + st.Replace("\n", " | ") + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        await s.Shot("r2-d-02-judged");
        var diff = App2.Diff(image, await App2.Snap(s));
        s.Note("IMAGE vs RESULT:\n" + (diff.Length == 0 ? "(same)" : diff));
        s.Expect(diff.Length == 0, "the agent made exactly the image");
        s.Expect(st.Contains("shows what you made"), "and the canvas says so");
    });
}
