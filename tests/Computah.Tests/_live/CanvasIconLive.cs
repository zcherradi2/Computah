using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The agent's SVG icon becomes a PNG next to the canvas file (drawn by the page, off-screen). COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasIconLive
{
    [Fact]
    public void An_svg_icon_becomes_a_png()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-icon.html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("Icon"));
        var r = new CanvasRef { Id = "icon", Title = "Icon", Path = path };
        if (File.Exists(r.IconImagePath)) File.Delete(r.IconImagePath);
        bool made = false;
        string? error = null;
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(r) { Left = -4000, Top = -4000, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            w.IconImageMade += () => made = true;
            async void Run()
            {
                try
                {
                    w.Show();
                    w.MakeIcon("<svg viewBox=\"0 0 64 64\"><circle cx=\"32\" cy=\"32\" r=\"30\" fill=\"#E53935\"/><path d=\"M26 20 L46 32 L26 44 Z\" fill=\"#fff\"/></svg>");
                    for (int i = 0; i < 100 && !made; i++) await Task.Delay(150);
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { w.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(60_000);
        Assert.Null(error);
        Assert.True(made);
        var dec = new PngBitmapDecoder(new Uri(r.IconImagePath), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var f = new FormatConvertedBitmap(dec.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
        Assert.Equal(128, f.PixelWidth);
        var px = new byte[4];
        f.CopyPixels(new System.Windows.Int32Rect(20, 64, 1, 1), px, 4, 0);       // the red disc
        Assert.True(px[2] > 200 && px[1] < 80 && px[0] < 80, $"{px[2]},{px[1]},{px[0]}");
        f.CopyPixels(new System.Windows.Int32Rect(64, 64, 1, 1), px, 4, 0);       // the white triangle
        Assert.True(px[2] > 230 && px[1] > 230 && px[0] > 230, $"{px[2]},{px[1]},{px[0]}");
    }
}
