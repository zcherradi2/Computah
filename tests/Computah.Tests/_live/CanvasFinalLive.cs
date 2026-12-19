using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// After the final canvas score: an overlay wider than everything under it still lands where it was dropped; a
/// duplicated padded element bakes at the original's size. Off-screen WebView2. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasFinalLive
{
    const string Css = "<style>body{margin:0;font:15px sans-serif}main{width:640px;margin:0 auto;padding:20px 0}main>p{margin:0 0 10px;height:30px}" +
                       ".card{padding:20px;border:2px solid #999;margin:0 0 10px}</style>";

    static string Page(string body, Func<CanvasWindow, Task<string?>> act)
    {
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-fin-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("Fin").Replace("<body></body>", "<body>" + Css + body + "</body>"));
        string? result = null, error = null;
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "fin", Title = "Fin", Path = path })
            { Left = -4000, Top = -4000, Width = 1100, Height = 700, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Run()
            {
                try
                {
                    win.Show();
                    for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    result = await act(win);
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { win.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(60_000);
        try { File.Delete(path); } catch { }
        Assert.Null(error);
        return System.Text.Json.JsonSerializer.Deserialize<string>(result ?? "\"\"") ?? "";
    }

    static bool Live => Environment.GetEnvironmentVariable("COMPUTAH_LIVE") == "1";

    [Fact]
    public void A_wide_overlay_dropped_in_a_centred_column_lands_there_not_at_the_page_ends()
    {
        if (!Live) return;
        // main is 640px wide, centred; p1 20..50, p2 60..90, p3 100..130; a 900px-wide overlay centred on y 95 (between p2 and p3)
        var r = Page("<main data-cz-id=\"main\"><p data-cz-id=\"p1\">a</p><p data-cz-id=\"p2\">b</p><p data-cz-id=\"p3\">c</p></main><footer data-cz-id=\"foot\">f</footer>", async w =>
        {
            w.Add("new", "<div style=\"height:100%;background:#09f\"></div>", 100, 80, 900, 30, false);
            await Task.Delay(200);
            await w.Eval("__czApi.bake('new')");
            return await w.Eval("(() => { const n = document.querySelector('[data-cz-id=new]'); return n.parentElement.dataset.czId + ':' + [...n.parentElement.children].map(c => c.dataset.czId).join(',') + '|' + (n.getBoundingClientRect().width <= 640); })()");
        });
        Assert.Equal("main:p1,p2,new,p3|true", r);
    }

    [Fact]
    public void A_duplicated_padded_card_bakes_at_the_originals_size()
    {
        if (!Live) return;
        var r = Page("<main data-cz-id=\"main\"><div class=\"card\" data-cz-id=\"card\">card</div><p data-cz-id=\"p2\">b</p></main>", async w =>
        {
            var before = await w.Eval("document.querySelector('[data-cz-id=card]').getBoundingClientRect().width");
            var id = System.Text.Json.JsonSerializer.Deserialize<string>((await w.Eval("__czApi.duplicate('card')"))!);
            await w.Eval($"__czApi.bake('{id}')");
            await Task.Delay(300);   // it settles in
            var after = await w.Eval($"document.querySelector('[data-cz-id={id}]').offsetWidth");   // its layout size (the settle-in scale aside)
            return System.Text.Json.JsonSerializer.Serialize(before + "|" + after);
        });
        Assert.Equal("640|640", r);
    }
}
