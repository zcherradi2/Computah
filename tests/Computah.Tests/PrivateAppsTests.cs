using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Private apps: greyed out where they show, whatever covers them; names from the settings or the preset.
public class PrivateAppsTests
{
    static readonly Rectangle Screen = new(0, 0, 1000, 800);

    [Fact]
    public void An_uncovered_private_window_is_greyed_whole_and_cut_to_the_screen()
    {
        var parts = PrivateApps.Visible(new List<(Rectangle, string?)> { (new Rectangle(900, 700, 300, 300), "KeePass") }, Screen);
        Assert.Equal(new Rectangle(900, 700, 100, 100), Assert.Single(parts).Rect);
    }

    [Fact]
    public void What_is_in_front_of_it_stays_and_what_is_behind_it_is_irrelevant()
    {
        var parts = PrivateApps.Visible(new List<(Rectangle, string?)>
        {
            (new Rectangle(0, 0, 200, 800), null),          // an editor in front, over its left part
            (new Rectangle(100, 100, 400, 300), "1Password"),
            (new Rectangle(0, 0, 1000, 800), null),         // the desktop behind
        }, Screen);
        long area = parts.Sum(p => (long)p.Rect.Width * p.Rect.Height);
        Assert.Equal(300L * 300, area);                     // x 200..500, y 100..400
        Assert.All(parts, p => Assert.True(p.Rect.Left >= 200));
    }

    [Fact]
    public void A_fully_covered_or_offscreen_private_window_shows_nothing()
    {
        Assert.Empty(PrivateApps.Visible(new List<(Rectangle, string?)> { (Screen, null), (new Rectangle(10, 10, 50, 50), "bitwarden") }, Screen));
        Assert.Empty(PrivateApps.Visible(new List<(Rectangle, string?)> { (new Rectangle(2000, 0, 300, 300), "bitwarden") }, Screen));
    }

    [Fact]
    public void Painting_leaves_one_flat_colour_where_the_app_was()
    {
        using var bmp = new Bitmap(400, 300);
        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.White); g.DrawString("hunter2", SystemFonts.DefaultFont, Brushes.Black, 120, 120); }
        PrivateApps.Paint(bmp, new Point(1000, 0), new() { (new Rectangle(1100, 100, 60, 60), "keepass") });   // too small for the label
        for (int x = 100; x < 160; x += 7)
            for (int y = 100; y < 160; y += 7)
                Assert.Equal(PrivateApps.Fill.ToArgb(), bmp.GetPixel(x, y).ToArgb());
        Assert.Equal(Color.White.ToArgb(), bmp.GetPixel(50, 50).ToArgb());
    }

    [Fact]
    public void Names_come_from_the_settings_or_the_preset()
    {
        Assert.True(PrivateApps.IsPrivate("KeePassXC", new Settings()));
        Assert.True(PrivateApps.IsPrivate("1Password.exe", new Settings()));
        Assert.False(PrivateApps.IsPrivate("notepad", new Settings()));
        var mine = new Settings { PrivateApps = new() { "Notepad.exe" } };
        Assert.True(PrivateApps.IsPrivate("notepad", mine));
        Assert.False(PrivateApps.IsPrivate("keepass", mine));
        Assert.Empty(PrivateApps.Names(new Settings { PrivateApps = new() }));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);

    [Fact]
    public void A_real_window_is_greyed_where_it_shows()
    {
        // the taskbar belongs to explorer: listing explorer as private greys it in a grab of its monitor
        var bar = FindWindow("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero || !Native.GetWindowRect(bar, out var r)) return;
        var area = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        using var bmp = new Bitmap(area.Width, area.Height);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        var shown = PrivateApps.Mask(bmp, area.Location, new Settings { PrivateApps = new() { "explorer" } });
        Assert.Contains(shown, n => n.Equals("explorer", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(PrivateApps.Fill.ToArgb(), bmp.GetPixel(area.Width / 2, area.Height / 2).ToArgb());
    }

    [Fact]
    public void A_see_through_overlay_in_front_does_not_unmask_it()
    {
        var parts = PrivateApps.Visible(new List<(Rectangle, string?, bool)>
        {
            (Screen, null, false),                                 // a full-screen click-through overlay
            (new Rectangle(100, 100, 300, 200), "bitwarden", true),
        }, Screen);
        Assert.Equal(new Rectangle(100, 100, 300, 200), Assert.Single(parts).Rect);
        Assert.Empty(PrivateApps.Visible(new List<(Rectangle, string?, bool)> { (Screen, null, true), (new Rectangle(100, 100, 300, 200), "bitwarden", true) }, Screen));
    }
}
