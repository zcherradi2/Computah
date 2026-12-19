using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Where a dropped overlay lands when baked: next to the nearest element at the drop point, inside the smallest
/// container big enough for it, and nothing else moves. Off-screen WebView2. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasPlacementLive
{
    const string Css = "<style>body{margin:0;font:14px sans-serif}.row{display:flex;gap:8px;padding:20px}.row>button{width:100px;height:30px}" +
                       ".grid{display:grid;grid-template-columns:repeat(3,150px);gap:10px;padding:20px}.grid>div{height:100px;background:#ddd}" +
                       "main{display:block;padding:20px}main p{height:40px;margin:0 0 10px}</style>";

    /// Builds the page, drops an overlay (x, y, w, h in page px), bakes it, returns "parent:child,child,…" of its parent.
    static string Drop(string body, int x, int y, int w, int h, string overlay = "<div style=\"width:100%;height:100%;background:#f00\"></div>")
    {
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-place-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("Place").Replace("<body></body>", "<body>" + Css + body + "</body>"));
        string? result = null, error = null;
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "place", Title = "Place", Path = path })
            { Left = -4000, Top = -4000, Width = 900, Height = 700, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Run()
            {
                try
                {
                    win.Show();
                    for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    win.Add("new", overlay, x, y, w, h, false);
                    await Task.Delay(300);
                    await win.Eval("__czApi.bake('new')");
                    await Task.Delay(200);
                    result = await win.Eval("(() => { const n = document.querySelector('[data-cz-id=new]'); const p = n.parentElement; " +
                                            "return (p.dataset.czId || p.tagName.toLowerCase()) + ':' + [...p.children].filter(c => c.dataset.czId).map(c => c.dataset.czId).join(','); })()");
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

    [Fact]
    public void Between_two_buttons_in_a_flex_row()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        // A 20..120, B 128..228, C 236..336: dropped at x 224..252 (centre 238, just over the start of C's left half)
        var r = Drop("<div class=\"row\" data-cz-id=\"row\"><button data-cz-id=\"a\">A</button><button data-cz-id=\"b\">B</button><button data-cz-id=\"c\">C</button></div>",
                     224, 22, 28, 26);
        Assert.Equal("row:a,b,new,c", r);
    }

    [Fact]
    public void Into_a_grid_before_the_card_it_was_dropped_on()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        // cards 150x100, 3 columns from x 20, rows from y 20 / 130; c5 = column 2 row 2 at x 180..330, y 130..230
        var cards = string.Concat(Enumerable.Range(1, 6).Select(i => $"<div data-cz-id=\"c{i}\">{i}</div>"));
        var r = Drop($"<div class=\"grid\" data-cz-id=\"grid\">{cards}</div>", 170, 135, 140, 90);
        Assert.Equal("grid:c1,c2,c3,c4,new,c5,c6", r);
    }

    [Fact]
    public void Between_paragraphs_inside_a_big_named_section_not_after_the_whole_section()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        // main from y 0 (padding 20): p1 20..60, p2 70..110, p3 120..160; dropped at y 100..124 (centre 112, just under p2)
        var r = Drop("<main data-cz-id=\"main\"><p data-cz-id=\"p1\">one</p><p data-cz-id=\"p2\">two</p><p data-cz-id=\"p3\">three</p></main>" +
                     "<footer data-cz-id=\"foot\">footer</footer>", 40, 100, 200, 24);
        Assert.Equal("main:p1,p2,new,p3", r);
    }

    [Fact]
    public void A_big_card_dropped_on_a_small_button_goes_beside_its_card_not_inside()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        // grid cards 150x100; a button inside c1; a 150x100 card dropped over c1's right half
        var cards = "<div data-cz-id=\"c1\"><button data-cz-id=\"btn\" style=\"margin:10px\">x</button></div><div data-cz-id=\"c2\">2</div><div data-cz-id=\"c3\">3</div>";
        var r = Drop($"<div class=\"grid\" data-cz-id=\"grid\">{cards}</div>", 110, 25, 150, 100);
        Assert.Equal("grid:c1,new,c2,c3", r);
    }
}
