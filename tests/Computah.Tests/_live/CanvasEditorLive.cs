using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The canvas editor's own logic in a real (off-screen) page: column drops, adding at a point, duplicates, edits of an
/// overlay given as the whole element, undo/redo. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasEditorLive
{
    const string Css = "<style>body{margin:0;font:14px sans-serif}main{display:flex;gap:20px;padding:20px;align-items:flex-start}" +
                       "#profile{width:200px}#profile>*{display:block;height:40px;margin:0 0 10px}#repos{width:500px;height:600px;background:#eee}</style>";
    const string Github = "<main data-cz-id=\"main\"><div id=\"profile\" data-cz-id=\"profile\"><div data-cz-id=\"avatar\">A</div><p data-cz-id=\"bio\">bio</p></div>" +
                          "<div id=\"repos\" data-cz-id=\"repos\">repos</div></main>";

    static string Page(string body, Func<CanvasWindow, Task<string?>> act)
    {
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-ed-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("Ed").Replace("<body></body>", "<body>" + Css + body + "</body>"));
        string? result = null, error = null;
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "ed", Title = "Ed", Path = path })
            { Left = -4000, Top = -4000, Width = 1000, Height = 800, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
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

    const string Where = "(() => { const n = document.querySelector('[data-cz-id=new]'); const p = n.parentElement; " +
                         "return (p.dataset.czId || p.tagName.toLowerCase()) + ':' + [...p.children].filter(c => c.dataset.czId).map(c => c.dataset.czId).join(','); })()";

    static bool Live => Environment.GetEnvironmentVariable("COMPUTAH_LIVE") == "1";

    [Fact]
    public void Dropped_in_the_empty_space_under_a_column_goes_into_that_column()
    {
        if (!Live) return;
        // profile x 20..220: avatar y 20..60, bio 70..110; dropped at y 160..200 under it (empty space)
        var r = Page(Github, async w =>
        {
            w.Add("new", "<div style=\"height:100%;background:#09f\"></div>", 30, 160, 180, 40, false);
            await Task.Delay(300);
            await w.Eval("__czApi.bake('new')");
            return await w.Eval(Where);
        });
        Assert.Equal("profile:avatar,bio,new", r);
    }

    [Fact]
    public void Added_baked_at_a_point_goes_into_that_slot()
    {
        if (!Live) return;
        var r = Page(Github, async w =>
        {
            w.Add("new", "<span>hi</span>", 120, 65, null, null, true);   // the point between avatar (20..60) and bio (70..110)
            await Task.Delay(300);
            return await w.Eval(Where);
        });
        Assert.Equal("profile:avatar,new,bio", r);
    }

    [Fact]
    public void A_duplicate_gets_new_ids_inside_too()
    {
        if (!Live) return;
        var r = Page(Github, async w =>
        {
            await w.Eval("__czApi.duplicate('profile')");
            await Task.Delay(200);
            return await w.Eval("JSON.stringify([...document.querySelectorAll('[data-cz-id]')].map(n => n.dataset.czId).filter((v, i, a) => a.indexOf(v) !== i))");
        });
        Assert.Equal("[]", r);   // no id twice
    }
}
