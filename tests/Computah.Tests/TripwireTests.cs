using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

public class TripwireTests
{
    static Bitmap Img(Color c, Action<Graphics>? draw = null)
    {
        var b = new Bitmap(400, 200);
        using var g = Graphics.FromImage(b);
        g.Clear(c);
        draw?.Invoke(g);
        return b;
    }

    [Fact]
    public void A_black_capture_is_blank_and_a_real_window_is_not()
    {
        using var black = Img(Color.Black);
        using var window = Img(Color.White, g => { g.FillRectangle(Brushes.SteelBlue, 0, 0, 400, 30); g.DrawString("Build #42 running", SystemFonts.DefaultFont, Brushes.Black, 10, 60); g.FillRectangle(Brushes.LightGray, 10, 120, 380, 60); });
        Assert.True(ScreenDiff.Blank(black));
        Assert.False(ScreenDiff.Blank(window));
    }

    [Fact]
    public void A_mostly_empty_dark_terminal_is_not_blank()
    {
        using var term = new Bitmap(1200, 700);
        using (var g = Graphics.FromImage(term))
        {
            g.Clear(Color.FromArgb(12, 12, 12));
            g.FillRectangle(new SolidBrush(Color.FromArgb(40, 40, 40)), 0, 0, 1200, 30);   // tab bar
            g.DrawString("PS C:\build> dotnet build", SystemFonts.DefaultFont, Brushes.Gainsboro, 8, 40);
        }
        Assert.False(ScreenDiff.Blank(term));
    }

    [Fact]
    public void Cell_indexes_say_where_the_change_is()
    {
        using var a = Img(Color.White);
        using var b = Img(Color.White, g => g.FillRectangle(Brushes.Black, 60, 30, 10, 10));   // column 1, row 1 of an 8x8 grid on 400x200
        Assert.Equal(new[] { 1 * 8 + 1 }, ScreenDiff.ChangedIndexes(a, b, 8)!);
    }

    [Fact]
    public void A_change_must_hold_on_two_checks_in_a_row()
    {
        Assert.False(Tripwires.Confirm(null, new[] { 3 }));            // first sighting: wait for the next check
        Assert.True(Tripwires.Confirm(new[] { 3, 4 }, new[] { 4 }));   // the same cell still differs: fire
        Assert.False(Tripwires.Confirm(new[] { 3 }, new[] { 9 }));     // a different flicker: not yet
        Assert.False(Tripwires.Confirm(new[] { 3 }, Array.Empty<int>()));
    }

    [Fact]
    public void The_paused_message_says_why() =>
        Assert.Equal("⏸ Paused, waiting for you: it asks for access to C:/x. Open the session on the PC to continue.",
                     BubbleWindow.PausedText("it asks for access to C:/x"));
}
