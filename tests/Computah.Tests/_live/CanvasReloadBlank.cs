using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Live, on screen: the app reloading itself after a source change (Angular reloads the whole page for a data file)
/// never shows a blank page. The window's pixels are grabbed from the screen ~30 times a second; a frame with almost no
/// dark pixels (no words) is blank. (The browser keeps the old page on screen until the new one paints: a cover of
/// the canvas's own isn't needed; this guards that it stays so.)
public class CanvasReloadBlank
{
    [Fact]
    public void A_reload_never_shows_a_blank_page()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_BRIDGE_ROOT") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "reload-report.txt");
        var log = new List<string>(); var blanks = new Dictionary<bool, int>();
        foreach (var cover in new[] { true })
        {
            var stage = Path.Combine(Path.GetTempPath(), "czrl-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
            File.WriteAllText(stage, CanvasStage.Empty);
            var t = new Thread(() =>
            {
                var w = new CanvasWindow(new CanvasRef { Id = "reload-test", Title = "Reload", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
                { Left = 60, Top = 60, Width = 900, Height = 640, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, Topmost = true };
                T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
                async void Go()
                {
                    try
                    {
                        w.Show();
                        for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                        var m = F<CanvasMirror>("mirror");
                        for (var i = 0; i < 80 && await w.Eval("document.querySelector('h1') ? 1 : 0") != "1"; i++) await Task.Delay(250);
                        await Task.Delay(2500);
                        var web = F<Microsoft.Web.WebView2.Wpf.WebView2>("web");
                        var tl = web.PointToScreen(new System.Windows.Point(0, 0)); var br = web.PointToScreen(new System.Windows.Point(web.ActualWidth, web.ActualHeight));
                        var area = new System.Drawing.Rectangle((int)tl.X, (int)tl.Y, (int)(br.X - tl.X), (int)(br.Y - tl.Y));
                        // the screen sampled on a thread of its own while the page reloads
                        var frames = new List<(double ms, int dark)>(); var stop = false; var sw = Stopwatch.StartNew();
                        var sampler = new Thread(() =>
                        {
                            using var bmp = new System.Drawing.Bitmap(area.Width, area.Height);
                            using var g = System.Drawing.Graphics.FromImage(bmp);
                            while (!stop)
                            {
                                g.CopyFromScreen(area.Location, System.Drawing.Point.Empty, area.Size);
                                int dark = 0;
                                for (var y = 0; y < bmp.Height; y += 4) for (var x = 0; x < bmp.Width; x += 4) { var c = bmp.GetPixel(x, y); if (c.R + c.G + c.B < 300) dark++; }
                                lock (frames) frames.Add((sw.Elapsed.TotalMilliseconds, dark));
                                Thread.Sleep(25);
                            }
                        }) { IsBackground = true };
                        sampler.Start();
                        await Task.Delay(800);
                        var data = m.Read("src/app/data.ts")!;
                        m.Write("src/app/data.ts", data.Replace("{ name: 'Annecy Centre' },", "{ name: 'Annecy Centre' },\n  { name: 'Chambéry Nord' },"));
                        for (var i = 0; i < 100 && await w.Eval("document.body && document.body.innerText.includes('Chambéry') ? 1 : 0") != "1"; i++) await Task.Delay(100);
                        await Task.Delay(2500);
                        stop = true; sampler.Join();
                        m.Write("src/app/data.ts", data);
                        var typical = frames.Take(20).Select(f => f.dark).DefaultIfEmpty(0).Max();
                        var blank = frames.Count(f => f.dark < typical / 5);
                        blanks[cover] = blank;
                        log.Add($"reload: {frames.Count} frames, text pixels normally {typical}, blank frames {blank}" +
                                (blank > 0 ? " at " + string.Join(", ", frames.Where(f => f.dark < typical / 5).Select(f => $"{f.ms / 1000:0.00}s")) : ""));
                        await Task.Delay(3000);
                    }
                    catch (Exception ex) { log.Add("TEST ERROR " + ex); }
                    finally { try { w.Close(); } catch { } Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                }
                Dispatcher.CurrentDispatcher.BeginInvoke(Go);
                Dispatcher.Run();
            });
            t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(6));
        }
        File.WriteAllText(report, string.Join("\n", log));
        Assert.True(blanks.GetValueOrDefault(true, -1) == 0, string.Join("\n", log));
    }
}
