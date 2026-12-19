using System.IO;
using System.Net;
using System.Text;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Do mirrors get streamed frames (not only stills) from a browser window that's off the screens? (FRAMES_PROBE=1)
[Collection("browser widgets")]
public class FramesOffScreenLive
{
    [Fact]
    public async Task Frames_from_an_off_screen_browser()
    {
        if (Environment.GetEnvironmentVariable("FRAMES_PROBE") != "1") return;
        var port = new Random().Next(42000, 48000);
        var l = new HttpListener(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); l.Start();
        const string page = "<!doctype html><body style='margin:0'><div id='box' style='width:300px;height:200px;background:#246;color:#fff;font:40px sans-serif'>0</div>" +
                            "<script>let n=0;(function f(){document.getElementById('box').textContent=++n;requestAnimationFrame(f)})()</script></body>";
        _ = Task.Run(async () => { while (l.IsListening) { HttpListenerContext c; try { c = await l.GetContextAsync(); } catch { return; } var b = Encoding.UTF8.GetBytes(page); c.Response.ContentType = "text/html"; await c.Response.OutputStream.WriteAsync(b); c.Response.Close(); } });
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        try
        {
            await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", false);
            BrowserWindow.Composer = (_, _) => Task.FromResult<string?>(null);
            await Task.Delay(2000);
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            await Task.Delay(1000);
            var a = PartMockup.StreamedForTest;
            var f0 = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Sum(m => m.Frames));
            await Task.Delay(3000);
            var b = PartMockup.StreamedForTest;
            var f1 = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Sum(m => m.Frames));
            File.WriteAllText(Environment.GetEnvironmentVariable("FRAMES_OUT")!, $"widgets {await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Count)}, found {await ui.InvokeAsync(() => BrowserWindow.Current!.LastWidgets?.ToJsonString())}, error {await ui.InvokeAsync(() => BrowserWindow.Current!.LastError)}; streamed in 3 s: {b - a}, frames drawn: {f1 - f0} (total {f1})");
        }
        finally { await ui.InvokeAsync(() => BrowserWindow.Current?.Close()); BrowserWindow.Composer = null; l.Stop(); }
    }
}
