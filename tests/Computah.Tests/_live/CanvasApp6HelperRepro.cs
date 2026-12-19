using System.IO;
using System;
using System.Linq;
using System.Threading.Tasks;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 6 scorer: the helper's changes, as Claude Haiku really answered them (captured in CanvasApp6Helper and by
/// `claude -p --model haiku` on the same prompt), put on the canvas the way MiniChat does, then committed.
public class CanvasApp6HelperRepro
{
    static async Task Helper(App1.Session s, string raw)
    {
        var (_, change, _) = CanvasWindow.ParseMini(raw);
        Assert.NotNull(change);
        change!.Id = "h" + DateTime.UtcNow.Ticks.ToString()[^8..]; change.Route = "/dashboard"; change.At = DateTime.UtcNow;
        // as MiniChat does since round 6's fix: pinned to its part (by its words) and measured, before it's staged
        await (Task)App5.Call(s.W, "Pin", change, null)!;
        Assert.True(change.Previews.Count > 0 || !string.IsNullOrWhiteSpace(change.Css), "nothing the canvas can show");
        s.Stage1(change);
        App5.Call(s.W, "LoadStage"); App5.Call(s.W, "PushStage", new object?[] { null });
        await Task.Delay(800);
    }

    // Haiku's answer to «supprime cette note» on the first of the two notes (CanvasApp6Helper, step 4)
    const string HideNote = """{"reply":"La note est masquée sur le canvas.","change":{"label":"Masquer la note de consolidation nocturne","note":"src/app/dashboard/dashboard.component.html : supprimer <p class=\"note\">Données consolidées chaque nuit.</p>.","previews":[{"selector":"main > app-dashboard > div > div > section:nth-of-type(2) > p:nth-of-type(1)","hide":true}],"css":"main > app-dashboard > div > div > section:nth-of-type(2) > p:nth-of-type(1) { display: none; }"},"callParent":null}""";

    [Fact]
    public void A_note_the_helper_hid_is_checked_on_the_right_one() => App5.Run("r6-hr-note", async c =>
    {
        var s = c.S;
        s.Agent = async ctx => { App5.Edit(c.Root, App5.Dash, "    <p class=\"note\">Données consolidées chaque nuit.</p>\r\n", ""); await Task.Delay(100); return "Removed the nightly note."; };
        await App5.LogIn(s); await s.Shape(true);
        await Helper(s, HideNote);
        s.Note("notes on the canvas: " + await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' | ')"));
        var v = await App5.CommitAndWait(c);
        var notes = await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' | ')");
        s.Note("verdict: " + v); s.Note("notes after: " + notes);
        await s.Shot("r6-hr-note");
        s.Expect(notes == "Les montants sont HT.:block", "the other note still shows: " + notes);
        s.Expect(v.Contains("✓") || v.Contains("shows what you made"), "the deletion the agent made is seen as done: " + v);
        if (v.Contains("Keep")) { await s.ClickBox(App1.BarBtn("keep")); await Task.Delay(600); }
        var after = await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' | ')");
        s.Note("notes after Keep: " + after);
        s.Expect(after == "Les montants sont HT.:block", "after Keep, the other note still shows: " + after);
    });

    // Haiku's answer to «ajoute un bouton Imprimer juste à côté» pointed at Exporter (claude -p --model haiku), with the insert
    // preview the helper's format has had since round 6's fix (the verbatim answer, from before, had no way to add a part)
    const string AddPrint = """{"reply": "Je peux ajouter un bouton Imprimer à côté d'Exporter pour l'aperçu.", "change": {"label": "Bouton Imprimer à côté d'Exporter", "note": "src/app/dashboard/dashboard.component.ts : ajouter un bouton <button class=\"btn print\">Imprimer</button> juste après le bouton export dans le template, et son handler (window.print() ou équivalent) dans la classe du composant.", "previews": [{"selector": "main > app-dashboard > div > div > div:nth-of-type(1) > button:nth-of-type(1)", "style": {"margin-right": "8px"}}, {"insert": "<button class=\"btn print\">Imprimer</button>", "after": "main > app-dashboard > div > div > div:nth-of-type(1) > button:nth-of-type(1)"}], "css": ".btn.print { color: rgb(255, 255, 255); background: rgb(29, 78, 216); font-size: 13.3333px; font-weight: 400; padding: 6px 12px; border: 0; border-radius: 6px; margin-left: 8px; }"}, "callParent": null}""";

    [Fact]
    public void A_button_the_helper_adds_shows_and_is_checked() => App5.Run("r6-hr-add", async c =>
    {
        var s = c.S;
        // a sloppy agent: only the margin it can see in the previews
        s.Agent = async ctx => { App5.Edit(c.Root, App5.Styles, ".btn { ", ".export { margin-right: 8px; }\r\n.btn { "); await Task.Delay(100); return "Added the spacing."; };
        await App5.LogIn(s); await s.Shape(true);
        await Helper(s, AddPrint);
        var shown = await s.Js("[...document.querySelectorAll('button')].some(b => b.textContent.trim() === 'Imprimer') ? 'yes' : 'no'");
        s.Note("an Imprimer button on the canvas: " + shown + "; bar: " + await s.BarText());
        await s.Shot("r6-hr-add-canvas");
        s.Expect(shown == "yes", "the canvas shows the Imprimer button the helper says it added");
        var v = await App5.CommitAndWait(c);
        s.Note("verdict: " + v);
        var inApp = await s.Js("[...document.querySelectorAll('button')].some(b => b.textContent.trim() === 'Imprimer') ? 'yes' : 'no'");
        s.Note("Imprimer in the rebuilt app: " + inApp);
        s.Expect(!(inApp == "no" && (v.Contains("✓") || v.Contains("shows what you made"))), "no ✓ when the button isn't in the app: " + v);
        await s.Shot("r6-hr-add-verdict");
    });
}
