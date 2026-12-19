using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Canvas round 3: grid gaps with real cards, lists, tables, points out of view, unwrapping, whole-element overlay
/// edits, undo of page replacements, misses reported. Off-screen WebView2. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRound3Live
{
    const string Css = "<style>body{margin:0;font:14px sans-serif}.grid{display:grid;grid-template-columns:repeat(3,150px);gap:10px;padding:20px}" +
                       ".grid>div{height:100px;background:#ddd}.grid>div>h3{margin:0;height:30px}.grid>div>p{margin:0;height:30px}" +
                       "ul{margin:0;padding:20px;list-style:none;display:flex;gap:10px}li{height:30px;width:80px}" +
                       "table{margin:20px;border-collapse:collapse}td{width:120px;height:40px;border:1px solid #999}</style>";

    static string Page(string body, Func<CanvasWindow, Task<string?>> act, string? path = null)
    {
        path ??= Path.Combine(Path.GetTempPath(), "computah-canvas-r3-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("R3").Replace("<body></body>", "<body>" + Css + body + "</body>"));
        string? result = null, error = null;
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r3", Title = "R3", Path = path })
            { Left = -4000, Top = -4000, Width = 900, Height = 600, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Run()
            {
                try
                {
                    win.Show();
                    await Ready(win);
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

    static async Task Ready(CanvasWindow w)
    {
        await Task.Delay(100);
        for (int i = 0; i < 80 && await w.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
    }

    const string Where = "(() => { const n = document.querySelector('[data-cz-id=new]'); const p = n.parentElement; " +
                         "return (p.dataset.czId || p.tagName.toLowerCase()) + ':' + [...p.children].map(c => c.dataset.czId || c.tagName.toLowerCase()).join(','); })()";
    static bool Live => Environment.GetEnvironmentVariable("COMPUTAH_LIVE") == "1";

    static async Task<string?> DropAndBake(CanvasWindow w, string html, int x, int y, int ww, int hh)
    {
        w.Add("new", html, x, y, ww, hh, false);
        await Task.Delay(250);
        await w.Eval("__czApi.bake('new')");
        await Task.Delay(150);
        return await w.Eval(Where);
    }

    [Fact]
    public void A_card_dropped_in_the_gap_between_grid_rows_stays_a_grid_item()
    {
        if (!Live) return;
        // cards with children; rows y 20..120 and 130..230; gap 120..130. Dropped centred at x 95 (column 1), y 125
        var cards = string.Concat(Enumerable.Range(1, 6).Select(i => $"<div data-cz-id=\"c{i}\"><h3>T{i}</h3><p>text</p></div>"));
        var r = Page($"<div class=\"grid\" data-cz-id=\"grid\">{cards}</div>", w => DropAndBake(w, "<div style=\"height:100%\">N</div>", 25, 75, 140, 100));
        Assert.StartsWith("grid:", r);
        Assert.Contains("new", r);
    }

    [Fact]
    public void A_button_dropped_into_a_list_becomes_a_list_item_beside_the_others()
    {
        if (!Live) return;
        // ul flex row: li 20..100, 110..190, 200..280 at y 20..50; li holds a link (inline): the button goes beside, as an li
        var r = Page("<ul data-cz-id=\"nav\"><li data-cz-id=\"l1\"><a href=\"#\">one</a></li><li data-cz-id=\"l2\"><a href=\"#\">two</a></li><li data-cz-id=\"l3\"><a href=\"#\">three</a></li></ul>",
                     w => DropAndBake(w, "<button>N</button>", 172, 22, 40, 26));
        Assert.Equal("li:new", r);   // in its own list item…
        var r2 = Page("<ul data-cz-id=\"nav\"><li data-cz-id=\"l1\"><a href=\"#\">one</a></li><li data-cz-id=\"l2\"><a href=\"#\">two</a></li><li data-cz-id=\"l3\"><a href=\"#\">three</a></li></ul>",
                      async w => { await DropAndBake(w, "<button>N</button>", 172, 22, 40, 26);
                                   return await w.Eval("[...document.querySelector('[data-cz-id=nav]').children].map(c => c.dataset.czId || (c.querySelector('[data-cz-id=new]') ? 'NEW' : '?')).join(',')"); });
        Assert.Equal("l1,l2,NEW,l3", r2);   // …between two and three
    }

    [Fact]
    public void Dropped_on_a_table_goes_into_the_cell()
    {
        if (!Live) return;
        var r = Page("<table data-cz-id=\"tbl\"><tr><td data-cz-id=\"a\">a</td><td data-cz-id=\"b\"></td></tr></table>",
                     w => DropAndBake(w, "<span>N</span>", 170, 30, 30, 20));
        Assert.Equal("b:new", r);
    }

    [Fact]
    public void A_point_scrolled_out_of_view_still_lands_in_its_slot()
    {
        if (!Live) return;
        var paras = string.Concat(Enumerable.Range(1, 40).Select(i => $"<p data-cz-id=\"p{i}\" style=\"height:40px;margin:0\">{i}</p>"));
        var r = Page($"<main data-cz-id=\"main\">{paras}</main>", async w =>
        {
            w.Add("new", "<span>N</span>", 50, 1405, null, null, true);   // p36 is 1400..1440: the point sits on its top half
            await Task.Delay(200);
            return await w.Eval("[...document.querySelector('[data-cz-id=main]').children].map(c => c.dataset.czId).slice(33, 38).join(',')");
        });
        Assert.Equal("p34,p35,new,p36,p37", r);
    }

    [Fact]
    public void A_baked_list_item_is_unwrapped()
    {
        if (!Live) return;
        var r = Page("<ul data-cz-id=\"nav\"><li data-cz-id=\"l1\">one</li><li data-cz-id=\"l2\">two</li></ul>", async w =>
        {
            await DropAndBake(w, "<li>N</li>", 105, 22, 80, 30);
            return await w.Eval("(() => { const n = document.querySelector('[data-cz-id=new]'); return n.tagName + ':' + n.parentElement.dataset.czId; })()");
        });
        Assert.Equal("LI:nav", r);
    }

    [Fact]
    public void A_page_replaced_from_the_file_can_be_undone()
    {
        if (!Live) return;
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-r3-undo.html");
        var r = Page("<p data-cz-id=\"old\">old page</p>", async w =>
        {
            await Task.Delay(500);
            File.WriteAllText(path, CanvasBoard.EmptyPage("R3").Replace("<body></body>", "<body><p data-cz-id=\"new\">new page</p></body>"));
            w.Reload();
            await Ready(w);
            var after = await w.Eval("document.querySelector('[data-cz-id]').dataset.czId");
            w.Undo();
            await Ready(w);
            await Task.Delay(200);
            var undone = await w.Eval("document.querySelector('[data-cz-id]').dataset.czId");
            return System.Text.Json.JsonSerializer.Serialize(after + "|" + undone);
        }, path);
        Assert.Equal("\"new\"|\"old\"", r);
    }
}
