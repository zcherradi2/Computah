using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A form submit doesn't freeze the canvas for the agent, and a page's script content isn't added twice after a
/// save and reload. Off-screen. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRobustLive
{
    [Fact]
    public void Submit_then_agent_change_and_no_duplicates()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-robust.html");
        File.WriteAllText(path, "<!doctype html><html><head><title>R</title></head><body><form><button data-cz-id=\"add\">Add</button></form>" +
            "<script>const d = document.createElement('div'); d.className = 'card'; d.textContent = 'card'; document.body.appendChild(d);</script></body></html>");
        var log = new List<string>();
        string? error = null;
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "r", Title = "R", Path = path })
            { Left = -4000, Top = -4000, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Run()
            {
                try
                {
                    w.Show();
                    for (int i = 0; i < 80 && await w.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    await w.Eval("document.forms[0].requestSubmit()");
                    await Task.Delay(800);
                    w.Add("note", "<p>hi</p>", 10, 10, 80, 30, false);
                    string? o = null;
                    for (int i = 0; i < 30 && (o == null || !o.Contains("note")); i++) { await Task.Delay(150); o = await w.Eval("JSON.stringify(__czApi.outline().items.map(i => i.id))"); }
                    log.Add("after submit " + o);
                    await Task.Delay(800);
                    var file = File.ReadAllText(path);
                    log.Add("scripts in file " + file.Contains("<script"));
                    w.Reload();
                    for (int i = 0; i < 80 && await w.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    log.Add("cards after reload " + await w.Eval("document.querySelectorAll('.card').length"));
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { w.Close(); MockupRenderer.Shutdown(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(90_000);
        Assert.Null(error);
        Assert.Contains(log, l => l.StartsWith("after submit") && l.Contains("note"));
        Assert.Contains("scripts in file True", log);   // apps keep their scripts; what they built is not saved (no second card)
        Assert.Contains("cards after reload 1", log);
    }
}
