using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 (scorer): round 3's fix re-checked. Parts whose words differ only by a number (Lot 1…Lot 5: lots, steps,
/// invoices) are now all "the same words" (normLive), so when the app's list changes (a new lot on top) a change can
/// land on a neighbour again. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp4Regress
{
    static string Lot(int i) => $"document.querySelectorAll('.item')[{i}]";

    [Fact]
    public void A_change_on_Lot_3_stays_on_Lot_3_when_a_lot_is_added_on_top() => App4.Run("r4-i-lots", App4.Lots, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App4.Retype(s, Lot(2), "Lot 3 (urgent)");
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 6000);
        await App1.Pick(s, Lot(3));
        await App1.PanelColor(s, "color", "#dc2626");
        await App4.Time(s, async () => await App4.Chips(s) >= 2, 6000);
        await Task.Delay(500);
        s.Note("before: " + await s.Js("[...document.querySelectorAll('.item')].map(n => n.textContent + ' ' + getComputedStyle(n).color).join(' | ')"));
        // the app's data changes: a new lot on top (the user uses the app)
        await s.Shape(false);
        await s.ClickBox("document.querySelector('.prepend')");
        await Task.Delay(800);
        var after = await s.Js("[...document.querySelectorAll('.item')].map(n => n.textContent + ' ' + getComputedStyle(n).color).join(' | ')");
        s.Note("after a lot is added on top: " + after);
        await s.Shot("r4-i-01-lots");
        var items = after.Split(" | ");
        s.Expect(items.Any(x => x.StartsWith("Lot 2 rgb(17")), "Lot 2 is still there, as it was (not retyped, not recoloured)");
        s.Expect(items.Any(x => x.StartsWith("Lot 3 (urgent)")) && items.Count(x => x.StartsWith("Lot 3")) == 1, "Lot 3 still shows 'Lot 3 (urgent)'");
        s.Expect(items.Any(x => x.StartsWith("Lot 4 rgb(220, 38, 38)")), "Lot 4 is still the red one");
    }, buildMs: 600);
}
