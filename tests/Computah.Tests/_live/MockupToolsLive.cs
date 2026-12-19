using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The imagination's hover bar (Computah face + x) is in the page, off-screen. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class MockupToolsLive
{
    [Fact]
    public void The_hover_bar_has_the_face_and_the_x()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        string? error = null, tools = null;
        var shot = Path.Combine(Path.GetTempPath(), "computah-mockup-tools.png");
        var t = new Thread(() =>
        {
            var w = new LiveMockupWindow("t1", "<div style=\"width:100%;height:100%;background:#1a1f29;color:#8c8c96;font:12px Segoe UI;padding:8px\">draft</div>",
                                     "Test", new System.Drawing.Rectangle(-3000, -3000, 220, 80));
            async void Run()
            {
                try
                {
                    w.Show();
                    for (int i = 0; i < 80 && tools == null; i++)
                    {
                        await Task.Delay(150);
                        var r = await w.Eval("(() => { const t = document.getElementById('__computah_tools'); if (!t) return null; " +
                                             "t.style.display = 'flex'; return t.querySelectorAll('button').length + '|' + " +
                                             "(t.querySelector('img') ? t.querySelector('img').src.slice(0, 22) : 'noimg') + '|' + t.textContent; })()");
                        if (r != null && r != "null") tools = r;
                    }
                    await Task.Delay(300);
                    await w.Snapshot(shot);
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
        Assert.NotNull(tools);
        Assert.StartsWith("\"2|data:image/png;base64", tools);
        Assert.Contains("\u2715", tools);
    }
}
