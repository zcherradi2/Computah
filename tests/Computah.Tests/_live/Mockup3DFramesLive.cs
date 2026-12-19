using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Frames of a 3D imagination as it grows (sphere, rough version, morphing, final) saved as PNGs on a dark backdrop,
/// to look at. CZ_3D_FRAMES=folder only.
public class Mockup3DFramesLive
{
    [Fact]
    public void Frames()
    {
        var dir = Environment.GetEnvironmentVariable("CZ_3D_FRAMES");
        if (string.IsNullOrEmpty(dir) || !Sculta.Installed) return;
        Directory.CreateDirectory(dir);
        var robot = File.ReadAllText(Path.Combine(dir, "robot.sculta"));
        const string rough = "body = box(0.6,0.45,0.6, z0=0.3) | color(0.2,0.4,0.8)\nhead = sphere(0.25) | move(0,0,1.15) | color(0.6,0.6,0.62)\nbase = box(0.8,0.6,0.25, z0=0.05) | color(0.5,0.5,0.52)";
        string? error = null;
        var t = new Thread(() =>
        {
            async void Run()
            {
                MockupWindow? w = null;
                try
                {
                    w = new MockupWindow("robot", "", "Robot", new System.Drawing.Rectangle(-3000, -3000, 300, 300), "3d");
                    w.Show();
                    void Snap(string name)
                    {
                        var c = (FrameworkElement)w.Content;
                        var rtb = new RenderTargetBitmap((int)c.ActualWidth, (int)c.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var g = dv.RenderOpen())
                        {
                            g.DrawRectangle(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x1F, 0x26)), null, new Rect(0, 0, c.ActualWidth, c.ActualHeight));
                            g.DrawRectangle(new VisualBrush(c), null, new Rect(0, 0, c.ActualWidth, c.ActualHeight));
                        }
                        rtb.Render(dv);
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                        using var f = File.Create(Path.Combine(dir, name + ".png")); enc.Save(f);
                    }
                    await Task.Delay(700); Snap("1-sphere");
                    int n = 0; w.Drawn += (_, _) => n++;
                    w.Update(rough, null, null);
                    for (int k = 0; k < 100 && n < 1; k++) await Task.Delay(50);
                    await Task.Delay(450); Snap("2-sphere-to-rough");
                    await Task.Delay(1000); Snap("3-rough");
                    w.Update(robot, null, null);
                    for (int k = 0; k < 100 && n < 2; k++) await Task.Delay(50);
                    await Task.Delay(500); Snap("4-rough-to-robot");
                    await Task.Delay(1000); Snap("5-robot");
                    // live mode: the model itself, from the same angle, then turning
                    var (model, _) = await Sculta.Load(robot);
                    var l = new Live3DWindow("Robot", new System.Drawing.Rectangle(-3000, -2600, 300, 300), new View3D(), stays: true);
                    l.Show();
                    l.Load(model!);
                    void SnapLive(string name)
                    {
                        var c = (FrameworkElement)l.Content;
                        var rtb = new RenderTargetBitmap((int)c.ActualWidth, (int)c.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        var dv = new DrawingVisual();
                        using (var g = dv.RenderOpen())
                        {
                            g.DrawRectangle(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x1F, 0x26)), null, new Rect(0, 0, c.ActualWidth, c.ActualHeight));
                            g.DrawRectangle(new VisualBrush(c), null, new Rect(0, 0, c.ActualWidth, c.ActualHeight));
                        }
                        rtb.Render(dv);
                        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                        using var f = File.Create(Path.Combine(dir, name + ".png")); enc.Save(f);
                    }
                    await Task.Delay(300); SnapLive("6-live");
                    await Task.Delay(4000); SnapLive("7-live-turned");
                    l.Close();
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { w?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(60_000);
        Assert.Null(error);
    }
}
