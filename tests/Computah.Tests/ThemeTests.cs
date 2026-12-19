using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Size = System.Windows.Size;

namespace Computah.Tests;

/// The dark menu theme (src/Theme.xaml) loads and lays out a real menu with a heading, items, a separator and a
/// submenu with a check. Off-screen: it never touches the screen. The picture is saved for a look
/// (%TEMP%\computah-theme-menu.png).
public class ThemeTests
{
    static string ThemeFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Theme.xaml"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "Theme.xaml");
    }

    [Fact]
    public void Menus_render_with_the_dark_theme()
    {
        Exception? error = null;
        string? saved = null;
        Color? card = null;
        var t = new Thread(() =>
        {
            try
            {
                using var f = File.OpenRead(ThemeFile());
                var theme = (ResourceDictionary)XamlReader.Load(f);
                var menu = new ContextMenu();
                menu.Resources.MergedDictionaries.Add(theme);
                menu.Items.Add(new MenuItem { Header = "Imagination: Access menu", IsEnabled = false });
                menu.Items.Add(new MenuItem { Header = "Chat about this" });
                menu.Items.Add(new MenuItem { Header = "Copy its HTML" });
                menu.Items.Add(new Separator());
                var effort = new MenuItem { Header = "Effort" };
                effort.Items.Add(new MenuItem { Header = "high", IsCheckable = true, IsChecked = true });
                menu.Items.Add(effort);
                menu.Items.Add(new MenuItem { Header = "Remove all imaginations" });
                menu.ApplyTemplate();
                menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                menu.Arrange(new Rect(menu.DesiredSize));
                menu.UpdateLayout();
                var bmp = new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth), (int)Math.Ceiling(menu.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bmp.Render(menu);
                // a pixel inside the card, left of the text: the dark background
                var px = new byte[4];
                bmp.CopyPixels(new Int32Rect(8, (int)(menu.ActualHeight / 2), 1, 1), px, 4, 0);
                card = Color.FromArgb(px[3], px[2], px[1], px[0]);
                saved = Path.Combine(Path.GetTempPath(), "computah-theme-menu.png");
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var o = File.Create(saved);
                enc.Save(o);
            }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(30_000);
        Assert.Null(error);
        Assert.NotNull(saved);
        Assert.True(card!.Value.R < 0x40 && card.Value.G < 0x40 && card.Value.B < 0x50 && card.Value.A > 0xC0, $"card colour {card}");
    }
}
