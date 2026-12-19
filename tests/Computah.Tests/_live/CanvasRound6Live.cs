using System.IO;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Canvas round 6: snapping guides, copy/paste, the style panel on added elements (and kept through a bake), typing
/// saves, unbake/bake doesn't grow, the panel doesn't change where things land. Off-screen WebView2. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRound6Live
{
    const string Css = "<style>body{margin:0;font:15px sans-serif}main{padding:20px}main>p{margin:0 0 10px;height:30px}" +
                       "#block{position:relative;margin-left:200px;width:200px;height:100px;background:#ddd}.pad{padding:20px;width:200px}</style>";

    static string Page(string body, Func<CanvasWindow, string, Task<string?>> act)
    {
        var path = Path.Combine(Path.GetTempPath(), "computah-canvas-r6-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, CanvasBoard.EmptyPage("R6").Replace("<body></body>", "<body>" + Css + body + "</body>"));
        string? result = null, error = null;
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "r6", Title = "R6", Path = path })
            { Left = -4000, Top = -4000, Width = 900, Height = 600, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Run()
            {
                try
                {
                    win.Show();
                    for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    result = await act(win, path);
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

    // a drag of the overlay "o" by (dx, dy) with the mouse, optionally holding Alt
    static string Drag(int dx, int dy, bool alt = false) =>
        "(() => { const o = document.querySelector('[data-cz-id=o]'); const r = o.getBoundingClientRect(); const x = r.left + 5, y = r.top + 5; " +
        "o.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0, clientX: x, clientY: y })); " +
        $"dispatchEvent(new MouseEvent('mousemove', {{ bubbles: true, clientX: x + {dx}, clientY: y + {dy}, altKey: {(alt ? "true" : "false")} }})); " +
        "const guides = !!document.getElementById('__cz_guides'); " +
        $"dispatchEvent(new MouseEvent('mouseup', {{ bubbles: true, clientX: x + {dx}, clientY: y + {dy} }})); " +
        "return o.style.left + '|' + guides; })()";

    [Fact]
    public void A_dragged_overlay_snaps_to_a_nearby_edge_and_alt_drags_freely()
    {
        if (!Live) return;
        // #block's left edge is at x 200 (page); the overlay starts at left 100 and is dragged by +97 → 197 → snaps to 200
        var r = Page("<div id=\"block\" data-cz-id=\"block\"></div>", async (w, _) =>
        {
            w.Add("o", "<div style=\"height:100%;background:#09f\"></div>", 100, 300, 60, 40, false);
            await Task.Delay(200);
            var snapped = await w.Eval(Drag(97, 0));
            await w.Eval("document.querySelector('[data-cz-id=o]').style.left = '100px'");
            var free = await w.Eval(Drag(97, 0, alt: true));
            return System.Text.Json.JsonSerializer.Serialize(snapped + " " + free);
        });
        Assert.Equal("\"200px|true\" \"197px|false\"", r);
    }

    [Fact]
    public void Copy_and_paste_makes_a_new_overlay_with_new_ids()
    {
        if (!Live) return;
        var r = Page("<main><p data-cz-id=\"p1\"><b data-cz-id=\"in\">a</b></p></main>", async (w, _) =>
        {
            await w.Eval("(() => { const p = document.querySelector('[data-cz-id=p1]'); const r = p.getBoundingClientRect(); " +
                         "p.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, button: 0, clientX: r.left + 3, clientY: r.top + 3 })); " +
                         "dispatchEvent(new MouseEvent('mouseup', { bubbles: true })); " +
                         "dispatchEvent(new KeyboardEvent('keydown', { key: 'c', ctrlKey: true, bubbles: true })); " +
                         "dispatchEvent(new MouseEvent('mousemove', { bubbles: true, clientX: 400, clientY: 300 })); " +
                         "dispatchEvent(new KeyboardEvent('keydown', { key: 'v', ctrlKey: true, bubbles: true })); })()");
            await Task.Delay(200);
            return await w.Eval("(() => { const ov = [...document.getElementById('__cz_layer').children]; const ids = [...document.querySelectorAll('[data-cz-id]')].map(n => n.dataset.czId); " +
                                "return ov.length + '|' + (ov[0] && ov[0].textContent) + '|' + (new Set(ids).size === ids.length); })()");
        });
        Assert.Equal("1|a|true", r);
    }

    [Fact]
    public void The_panel_styles_an_added_button_not_its_wrapper_and_the_style_survives_the_bake()
    {
        if (!Live) return;
        var r = Page("<main data-cz-id=\"main\"><p data-cz-id=\"p1\">a</p><p data-cz-id=\"p2\">b</p></main>", async (w, _) =>
        {
            w.Add("btn", "<button>Go</button>", 40, 45, null, null, false);
            await Task.Delay(200);
            await w.Eval("__czApi.inspect('btn')");
            await w.Eval("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('input[data-prop=\"border-radius\"]'); i.value = '9px'; i.dispatchEvent(new Event('input')); })()");
            var before = await w.Eval("document.querySelector('[data-cz-id=btn] button').style.borderRadius");
            await w.Eval("__czApi.bake('btn')");
            var after = await w.Eval("(() => { const n = document.querySelector('[data-cz-id=btn]'); return n.tagName + ':' + n.style.borderRadius; })()");
            return System.Text.Json.JsonSerializer.Serialize(before + " " + after);
        });
        Assert.Equal("\"9px\" \"BUTTON:9px\"", r);
    }

    [Fact]
    public void The_style_panel_doesnt_change_where_a_bake_lands()
    {
        if (!Live) return;
        var r = Page("<main data-cz-id=\"main\" style=\"display:flex;justify-content:flex-end;gap:8px;padding:12px\"><button data-cz-id=\"a\">A</button><button data-cz-id=\"b\">B</button></main>", async (w, _) =>
        {
            await w.Eval("__czApi.inspect('a')");   // the panel opens; the buttons sit top-right
            var bx = await w.Eval("(() => { const r = document.querySelector('[data-cz-id=b]').getBoundingClientRect(); return Math.round(r.left + r.width / 2 + scrollX); })()");
            w.Add("n", "<span>N</span>", int.Parse(bx!) + 2, 14, null, null, true);
            await Task.Delay(200);
            return await w.Eval("document.querySelector('[data-cz-id=n]').parentElement.dataset.czId || document.querySelector('[data-cz-id=n]').parentElement.tagName");
        });
        Assert.Equal("main", r);
    }
}
