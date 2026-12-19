using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Live: an app canvas opened on a project folder (no url): the preparing page shows each step, the Server tab lists
/// them and the dev server's output, and the canvas comes up on the image. Pictures of both tabs in COMPUTAH_SHOTS.
public class CanvasServerTab
{
    [Fact]
    public void Project_canvas_shows_its_steps_and_server_output()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_TAB_ROOT") ?? Path.Combine(Path.GetTempPath(), "czfix", "react");
        var shots = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        var stage = Path.Combine(Path.GetTempPath(), "cztab-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var fails = new List<string>(); var seen = new List<string>();
        string term = "", state = "";
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "tab-test", Title = "Tab test", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            void Shot(string name)
            {
                var rtb = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                rtb.Render((Visual)w.Content);
                var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(Path.Combine(shots, name)); enc.Save(fs);
            }
            async void Go()
            {
                try
                {
                    w.Show();
                    var web = F<Microsoft.Web.WebView2.Wpf.WebView2>("web");
                    for (var i = 0; i < 400 && F<string>("mirrorState") is not ("on" or "off"); i++)
                    {
                        await Task.Delay(300);
                        if (web.CoreWebView2 != null && F<string>("mirrorState") == "starting")
                        {
                            var st = await web.CoreWebView2.ExecuteScriptAsync("document.getElementById('st')?.textContent || ''");
                            if (st.Length > 2 && (seen.Count == 0 || seen[^1] != st)) seen.Add(st);
                        }
                    }
                    state = F<string>("mirrorState");
                    typeof(CanvasWindow).GetMethod("ShowServer", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, new object[] { true });
                    await Task.Delay(1500);
                    term = F<System.Windows.Controls.TextBox>("term").Text;
                    Shot("tab-server.png");
                    typeof(CanvasWindow).GetMethod("ShowServer", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, new object[] { false });
                    await Task.Delay(4000);
                    var marks = await web.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('[data-cz-src]').length");
                    if (marks == "0") fails.Add("no marked elements on the canvas");
                    // ↻ Restart server: the canvas comes back on a new server, its marks with it
                    var before = web.Source?.ToString();
                    typeof(CanvasWindow).GetMethod("RestartServer", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, null);
                    await Task.Delay(500);
                    for (var i = 0; i < 300 && F<string>("mirrorState") != "on"; i++) await Task.Delay(300);
                    await Task.Delay(4000);
                    var after = web.Source?.ToString();
                    if (F<string>("mirrorState") != "on") fails.Add("not on after restart: " + F<string>("mirrorState"));
                    if (after == before) fails.Add("same address after restart: " + after);
                    marks = await web.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('[data-cz-src]').length");
                    if (marks == "0") fails.Add("no marked elements after restart");
                    seen.Add("restart: " + before + " -> " + after + ", marks " + marks);
                }
                catch (Exception ex) { fails.Add("TEST ERROR " + ex); }
                finally { try { w.Close(); } catch { } Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(5));
        File.WriteAllText(Path.Combine(shots, "tab-report.txt"), $"state: {state}\npage steps:\n  {string.Join("\n  ", seen)}\n\nserver tab:\n{term}\n\nfails: {string.Join("; ", fails)}");
        Assert.Equal("on", state);
        Assert.True(seen.Count >= 2, "the preparing page showed " + seen.Count + " steps");
        Assert.Contains("dev server output", term);
        Assert.Empty(fails);
    }
}
