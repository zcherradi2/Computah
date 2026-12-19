using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The app canvas as the owner's model has it: Mirror(repo) = image0; the user's actions change the image at once (no
/// agent call per change); Commit sends image1 − image0 to the agent as one diff prompt; it makes the same effect in the
/// project; the app rebuilds (a new mirror) and the canvas checks it against the image; Keep or Restore (exactly).
/// On round 1's stand-in ng serve (App1). COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasAppMirror
{
    const string Ts = "src/app/dashboard/dashboard.component.ts";
    const string Header = "src/app/header/header.component.html";

    static async Task LogIn(App1.Session s)
    {
        await s.ClickBox("document.querySelector('[name=email]')"); await s.Type("zak@58elec.fr");
        await s.ClickBox("document.querySelector('.login button')");
        await s.Until(async () => await s.Js("document.querySelectorAll('.kpi').length") == "4", 5000);
    }
    static Task<int> Chips(App1.Session s) => s.Js($"({App1.Bar}) ? String({App1.Bar}.querySelectorAll('.chip').length) : '0'").ContinueWith(t => int.TryParse(t.Result, out var n) ? n : -1);
    static async Task Commit(App1.Session s, int ms = 25000)
    {
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
        await s.Until(async () => await s.Js($"{App1.BarBtn("keep")} && !({App1.Bar}).textContent.includes('rebuilds') ? 'y' : ''") == "y", ms);
        await Task.Delay(400);
    }

    [Fact]
    public void Actions_change_the_image_then_one_commit_reflects_them() => App1.Run("mirror-loop", "/login", async s =>
    {
        await LogIn(s);
        var header0 = App1.Read(s.Root, Header); var ts0 = App1.Read(s.Root, Ts);
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.brand')", "58ELEC Pilotage");
        await Task.Delay(2200);
        await App1.Retype(s, "document.querySelector('.brand')", "58ELEC Pilote");
        await Task.Delay(2200);
        await App1.Retype(s, "document.querySelectorAll('.kpi__label')[1]", "Heures pointées");
        await Task.Delay(2200);
        await App1.Pick(s, "document.querySelectorAll('.kpi')[3]", corner: true);
        await s.Key("Delete", "Delete", 46);
        await Task.Delay(2400);
        await s.Shot("m-01-image");
        s.Expect(s.Prompts.Count == 0, "no request goes to the agent while shaping (the image changes on its own)");
        s.Expect(await Chips(s) == 3, $"three changes on the bar (the brand retyped twice is one): {await Chips(s)}");
        s.Expect(await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilote", "the image shows the brand's last words");
        s.Expect(await s.Js("getComputedStyle(document.querySelectorAll('.kpi')[3]).display") == "none", "the deleted card is gone from the image");
        s.Expect(App1.Read(s.Root, Header) == header0 && App1.Read(s.Root, Ts) == ts0, "the project isn't touched while shaping");

        // the app re-renders and changes route: the image stays
        await s.Shape(false);
        await s.ClickBox("document.getElementById('refresh')"); await Task.Delay(900);
        await s.ClickBox("document.querySelector('a[href=\"/sites\"]')"); await Task.Delay(700);
        await s.ClickBox("document.querySelector('a[href=\"/dashboard\"]')"); await Task.Delay(1200);
        s.Expect(await s.Js("document.querySelectorAll('.kpi__label')[1].textContent") == "Heures pointées" && await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilote",
            "the image survives a re-render and a route change");

        // Commit: one diff prompt; a faithful agent makes it in the project
        s.Agent = async p =>
        {
            App1.WriteP(s.Root, Header, App1.Read(s.Root, Header).Replace("58ELEC Suivi", "58ELEC Pilote"));
            await Task.Delay(150);
            App1.WriteP(s.Root, Ts, App1.Read(s.Root, Ts).Replace("'Heures saisies'", "'Heures pointées'").Replace("  { label: 'Alertes', value: '3' },\r\n", ""));
            return "Changed the brand in header.component.html, and the KPI list in dashboard.component.ts.";
        };
        await Commit(s);
        var prompt = s.Prompts.LastOrDefault() ?? "";
        s.Note("DIFF PROMPT: " + prompt);
        s.Expect(s.Prompts.Count == 1, "one request for the whole commit");
        s.Expect(prompt.Contains("Make the identical effect") && prompt.Contains("from \"58ELEC Suivi\" to \"58ELEC Pilote\""), "the diff prompt says the brand from what the app had to the last words");
        s.Expect(prompt.Contains("Heures pointées") && prompt.Contains("Remove"), "it lists the other two changes");
        await s.Shot("m-02-committed");
        await s.Until(async () => (await s.Status()).Contains("as you wanted"), 4000);
        var said = await s.Status();
        s.Note("status: " + said.Replace("\n", " | ") + " / bar: " + (await s.BarText()).Replace("\n", " | "));
        s.Expect(said.Contains("as you wanted"), "the rebuilt app is checked against the image, then the user is asked");
        s.Expect(await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilote" && await s.Js("String(document.querySelectorAll('.kpi').length)") == "3", "the rebuilt app (no preview) shows what the user made");

        // Restore: exactly as before, the changes back on the image
        await s.ClickBox(App1.BarBtn("restore"));
        await s.Until(async () => App1.Read(s.Root, Header) == header0, 5000);
        s.Expect(App1.Read(s.Root, Header) == header0 && App1.Read(s.Root, Ts) == ts0, "Restore puts the project back exactly");
        await Task.Delay(3500);
        s.Expect(await Chips(s) == 3, "and the three changes are on the image again");
        s.Expect(await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilote", "showing as before the commit");

        // commit again, keep
        await Commit(s);
        await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(600);
        s.Expect(App1.Read(s.Root, Header).Contains("58ELEC Pilote") && !App1.Read(s.Root, Ts).Contains("Alertes"), "Keep leaves it in the project");
        s.Expect(await Chips(s) == 0 && await s.BarText() == "", "and the bar is clear");
        await s.Shot("m-03-kept");
    });

    [Fact]
    public void Half_done_commit_names_what_is_missing_and_ask_again_finishes_it() => App1.Run("mirror-again", "/login", async s =>
    {
        await LogIn(s);
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.dash__title')", "Vue d'ensemble");
        await Task.Delay(2200);
        await App1.Retype(s, "document.querySelectorAll('.kpi__label')[0]", "Coût moyen par jour");
        await Task.Delay(2200);
        int turn = 0;
        s.Agent = async p =>
        {
            turn++;
            const string html = "src/app/dashboard/dashboard.component.html";
            if (turn == 1) App1.WriteP(s.Root, html, App1.Read(s.Root, html).Replace("Tableau de bord</h2>", "Vue d'ensemble</h2>"));   // forgets the card
            else { s.Note("ASK AGAIN PROMPT: " + p); App1.WriteP(s.Root, Ts, App1.Read(s.Root, Ts).Replace("'Coût moyen / jour'", "'Coût moyen par jour'")); }
            await Task.Delay(100);
            return turn == 1 ? "Changed the title." : "Changed the card's label too.";
        };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await s.Until(async () => await s.Js($"{App1.BarBtn("again")} ? 'y' : ''") == "y", 25000);
        await s.Shot("m-04-missing");
        var bar = await s.BarText();
        s.Note("bar: " + bar.Replace("\n", " | ") + " / status: " + (await s.Status()).Replace("\n", " | "));
        s.Expect(bar.Contains("Not in the app yet") && bar.Contains("Coût moyen par jour") && !bar.Contains("Vue d'ensemble\""), "the change the agent forgot is named");
        await s.ClickBox(App1.BarBtn("again"));
        await s.Until(async () => (await s.Status()).Contains("as you wanted"), 25000);
        s.Expect(turn == 2 && s.Prompts[^1].Contains("doesn't show them yet") && s.Prompts[^1].Contains("Coût moyen par jour") && !s.Prompts[^1].Contains("Vue d'ensemble"), "Ask again sends only what's missing");
        s.Expect(await s.Js($"{App1.BarBtn("again")} ? 'y' : ''") == "", "and the rebuilt app now shows it all");
        // Restore takes back both turns' edits
        await s.ClickBox(App1.BarBtn("restore"));
        await Task.Delay(1200);
        s.Expect(App1.Read(s.Root, Ts) == App1.Files[Ts] && App1.Read(s.Root, "src/app/dashboard/dashboard.component.html") == App1.Files["src/app/dashboard/dashboard.component.html"], "Restore puts back both turns' edits");
    });

    [Fact]
    public void An_agent_that_changes_nothing_leaves_the_image_and_a_chat_change_joins_the_commit() => App1.Run("mirror-nothing", "/login", async s =>
    {
        await LogIn(s);
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.dash__title')", "Synthèse");
        await Task.Delay(2200);
        s.Agent = async p => { await Task.Delay(50); return "I couldn't find where the title comes from."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await s.Until(async () => (await s.Status()).Contains("didn't change the project"), 12000);
        s.Expect((await s.Status()).Contains("couldn't find"), "the agent's words are shown");
        s.Expect(await Chips(s) == 1 && await s.Js("document.querySelector('.dash__title').textContent") == "Synthèse", "the change stays on the image");

        // the agent showed a change from the chat (written into the canvas's file, as its message says)
        var st = s.StageNow();
        st.Changes.Add(new StageChange { Id = "violet", Label = "Violet first card", Note = "a kpi--first modifier in kpi-card.component.scss", Css = "app-kpi-card:first-child .kpi { background: rgb(243, 238, 254) !important; }" });
        File.WriteAllText(s.Stage, CanvasStage.Write(st));
        await Task.Delay(900);
        s.Expect(await Chips(s) == 2, "the agent's change shows on the bar");
        s.Expect(await s.Js("getComputedStyle(document.querySelector('.kpi')).backgroundColor") == "rgb(243, 238, 254)", "and on the image");
        s.Agent = async p => { await Task.Delay(50); return "Nothing done."; };
        await s.ClickBox(App1.BarBtn("commit"));
        await s.Until(async () => s.Prompts.Count >= 2, 8000);
        s.Expect(s.Prompts[^1].Contains("Violet first card: a kpi--first modifier") && s.Prompts[^1].Contains("rgb(243, 238, 254)"), "the chat change goes in the diff prompt with how it shows");
    });
}
