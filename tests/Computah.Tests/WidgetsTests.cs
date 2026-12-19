using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The browser's Widgets demo: a page split into its widgets by the deterministic script, each a live mirror.
[Collection("browser widgets")]
public class WidgetsTests
{
    static Dispatcher UiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        return ready.Task.Result;
    }

    const string Card = "<div class='card' style='border:1px solid #ddd;border-radius:8px;padding:10px'>" +
                        "<img width='100' height='60' alt='thing' src='data:image/svg+xml,%3Csvg xmlns=%22http://www.w3.org/2000/svg%22 width=%22100%22 height=%2260%22%3E%3Crect width=%22100%22 height=%2260%22 fill=%22orange%22/%3E%3C/svg%3E'>" +
                        "<p>Lamp</p><button>Buy</button></div>";

    const string Shop =
        "<!doctype html><meta charset='utf-8'><title>Shop</title><body style='margin:0;font:14px sans-serif;background:#fff'>" +
        "<header style='background:#222;color:#fff;padding:10px'><b>Shop</b> <a href='#'>Home</a> <a href='#'>Deals</a> <a href='#'>Cart</a></header>" +
        "<main style='padding:20px'><h1>Today's picks</h1><p>Hand-picked things for you, updated every morning.</p>" +
        "<div id='grid' style='display:grid;grid-template-columns:repeat(3,1fr);gap:16px'>" + Card + Card + Card + "</div>" +
        "<form id='news' style='border:1px solid #ccc;margin-top:20px;padding:10px'><input placeholder='email'> <button>Join</button></form></main>" +
        "<footer style='background:#eee;padding:10px'>© 2026 Shop</footer></body>";

    [Fact]
    public async Task A_page_comes_apart_into_its_widgets_each_a_live_mirror()
    {
        var port = new Random().Next(42000, 48000);
        var l = new HttpListener();
        l.Prefixes.Add($"http://127.0.0.1:{port}/");
        l.Start();
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext c; try { c = await l.GetContextAsync(); } catch { return; }
                var b = Encoding.UTF8.GetBytes(Shop); c.Response.ContentType = "text/html"; await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
            }
        });
        var ui = UiThread();
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        BrowserWindow.Composer = (_, _) => Task.FromResult<string?>(null);   // no agent: the script's split stays
        try
        {
            await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            var found = await ui.InvokeAsync(() => BrowserWindow.Current!.LastWidgets!.ToJsonString());
            var w = JsonNode.Parse(found)!.AsArray();
            string Of(int i) => $"{(string?)w[i]!["tag"]}:{(string?)w[i]!["kind"]}";
            // the header, the heading and the line under it (no frame: grouped by their block), each card (not the
            // grid holding them), the form, the footer: in page order
            Assert.Equal(new[] { "header:navigation", "h1:text", "p:text", "div:card", "div:card", "div:card", "form:form", "footer:text" },
                         w.Select((_, i) => Of(i)).ToArray());
            Assert.Contains("nth-of-type(2)", (string?)w[4]!["sel"]);

            // each a mirror, showing its part; the page faded behind them
            var count = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Count);
            Assert.Equal(8, count);
            Assert.True(await ui.InvokeAsync(() => BrowserWindow.Current!.BrowserAway));
            for (var i = 0; i < 60 && await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Any(m => m.Frames == 0)); i++) await Task.Delay(100);
            Assert.True(await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.All(m => m.Frames > 0)), "every widget shows its part");
            var card = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets[3].PartSize);
            Assert.InRange(card.Height, 100, 200);

            // again: the page as it was
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            Assert.Equal(0, await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Count));
            Assert.False(await ui.InvokeAsync(() => BrowserWindow.Current!.BrowserAway));
        }
        finally
        {
            await ui.InvokeAsync(() => BrowserWindow.Current?.Close());
            BrowserWindow.Composer = null;
            l.Stop();
        }
    }
}
