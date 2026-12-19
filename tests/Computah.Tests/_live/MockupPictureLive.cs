using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Imaginations as pictures, off-screen: five at once share at most two hidden browsers, each picture has its size
/// and keeps transparency. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class MockupPictureLive
{
    [Fact]
    public void Five_imaginations_two_browsers_transparent_pictures()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var log = new List<string>();
        string? error = null;
        var t = new Thread(() =>
        {
            async void Run()
            {
                var wins = new List<MockupWindow>();
                try
                {
                    for (int i = 0; i < 5; i++)
                    {
                        var w = new MockupWindow("m" + i, "<button style=\"width:100%;height:100%;border:0;border-radius:18px;background:#E53935;color:#fff\">Go " + i + "</button>",
                                                 "B" + i, new System.Drawing.Rectangle(-3000, -3000 + i * 60, 160, 44));
                        w.Show();
                        wins.Add(w);
                    }
                    for (int k = 0; k < 100 && wins.Any(w => w.Picture == null); k++) await Task.Delay(150);
                    log.Add("workers " + MockupRenderer.Workers);
                    foreach (var w in wins)
                    {
                        var p = w.Picture;
                        if (p == null) { log.Add(w.Id + " none"); continue; }
                        var f = new FormatConvertedBitmap(p, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                        var corner = new byte[4]; f.CopyPixels(new System.Windows.Int32Rect(1, 1, 1, 1), corner, 4, 0);
                        var mid = new byte[4]; f.CopyPixels(new System.Windows.Int32Rect(f.PixelWidth / 2, 4, 1, 1), mid, 4, 0);
                        log.Add($"{w.Id} {f.PixelWidth}x{f.PixelHeight} corner a{corner[3]} mid r{mid[2]} a{mid[3]}");
                    }
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { foreach (var w in wins) w.Close(); MockupRenderer.Shutdown(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(90_000);
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "cz-picture.log"), log);
        Assert.Null(error);
        Assert.Contains("workers 2", log);
        for (int i = 0; i < 5; i++) Assert.Contains($"m{i} 160x44 corner a0 mid r229 a255", log);
    }
}
