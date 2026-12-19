using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A floating page: one entity of widgets (moved together, no header until hovered), the browser out of sight; a
/// change to the page asks the agent again, a scroll only fades widgets out and in; its button shows and hides it.
[Collection("browser widgets")]
public class FloatingPageTests
{
    const string Card = "<div class='card' style='border:1px solid #ddd;border-radius:8px;padding:10px'><b>Lamp</b><p>A lamp.</p><button>Buy</button></div>";
    static string Article(int i) =>
        $"<article style='border:1px solid #ccc;margin:20px;padding:10px;height:380px'><h2>Story {i}</h2><p>Words of story {i}, long enough to read.</p><a href='#'>Read story {i}</a></article>";
    static readonly string Page =
        "<!doctype html><meta charset='utf-8'><title>Shop</title><body style='margin:0;font:14px sans-serif;background:#fff'>" +
        "<header style='background:#222;color:#fff;padding:10px'><b>Shop</b> <a href='#'>Home</a> <a href='#'>Deals</a> <a href='#'>Cart</a></header>" +
        "<main style='padding:20px'><h1>Today's picks</h1>" +
        "<div id='grid' style='display:grid;grid-template-columns:repeat(3,1fr);gap:16px'>" + Card + Card + Card + "</div>" +
        "<button id='more' onclick=\"document.getElementById('grid').insertAdjacentHTML('beforeend', document.querySelector('.card').outerHTML.replace('Lamp','Chair'))\">More</button>" +
        string.Concat(Enumerable.Range(1, 6).Select(Article)) + "</main></body>";

    // the agent: the first widget (the header) pinned on top, every other one flowing in a column (each id once)
    static string Column(string prompt)
    {
        var ids = Regex.Matches(prompt, @"^(w\d+) ·", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        return "{\"widgets\":[" + string.Join(",", ids.Select((id, i) => i == 0
            ? $"{{\"use\":[\"{id}\"],\"name\":\"N{id}\",\"scroll\":\"pin\",\"x\":40,\"y\":10,\"w\":600}}"
            : $"{{\"use\":[\"{id}\"],\"name\":\"N{id}\",\"scroll\":\"flow\",\"x\":680,\"y\":{40 + i * 90},\"w\":500}}")) + "]}";
    }

    [Fact]
    public async Task One_entity_that_follows_its_page()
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
                var b = Encoding.UTF8.GetBytes(Page); c.Response.ContentType = "text/html"; await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
            }
        });
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        var calls = 0;
        BrowserWindow.Composer = (p, _) => { Interlocked.Increment(ref calls); return Task.FromResult<string?>(Column(p)); };
        async Task<T> On<T>(Func<BrowserWindow, T> f) => await ui.InvokeAsync(() => f(BrowserWindow.Current!));
        async Task Until(Func<BrowserWindow, bool> f, string what)
        {
            for (var i = 0; i < 100; i++) { if (await On(f)) return; await Task.Delay(100); }
            Assert.Fail("never: " + what);
        }
        try
        {
            await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            await Task.Delay(1000);
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            Assert.Equal(1, calls);
            Assert.True(await On(w => w.BrowserAway));
            var count = await On(w => w.Widgets.Count);
            Assert.True(count >= 4, $"widgets: {count}");
            Assert.True(await On(w => w.Widgets.All(m => m.HeaderText.StartsWith("⧉ N"))), "named by the agent");

            // no header or frame until the pointer is over it
            Assert.True(await On(w => w.Widgets.All(m => !m.ChromeShown)));

            Assert.Equal("agent", await On(w => w.Floating!.Source));

            // each widget moves on its own, and stays where it was put
            var (a0, b0) = await On(w => (w.Widgets[0].Left, w.Widgets[1].Left));
            await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets[0].Left += 40);
            Assert.Equal(b0, await On(w => w.Widgets[1].Left), 1);
            Assert.Equal(a0 + 40, await On(w => w.Widgets[0].Left), 1);
            Assert.Equal(1, await On(w => w.Floating!.Customized));

            // a scroll: no agent; followed from the frames; the pinned header stays, flow widgets whose parts left
            // the view fade out (and stop drawing), the ones that came in fade in
            var header = await On(w => w.Widgets.First(m => m.HeaderText == "⧉ Nw1"));
            var title = await On(w => w.Widgets.First(m => m.HeaderText == "⧉ Nw2"));
            await On(w => w.EvalForTest("scrollTo(0, document.body.scrollHeight)"));
            await Until(w => w.Floating!.Scroll > 500, "the scroll followed");
            await Until(_ => title.Paused, "the heading out of view, paused");
            await Until(w => w.Widgets.Count > count, "the stories at the bottom came in");
            Assert.False(await ui.InvokeAsync(() => header.Paused), "the pinned header stays");
            Assert.Equal(1, calls);
            Assert.Equal(0, await On(w => w.Floating!.Rebuilds));
            // the rail scrolls the page (eased in the page), the widgets follow
            await ui.InvokeAsync(() => BrowserWindow.Current!.Floating!.ScrollToY(0));
            await Until(_ => !title.Paused, "the heading back");
            for (var i = 0; i < 50 && await On(w => w.EvalForTest("scrollY")).Unwrap() != "0"; i++) await Task.Delay(100);
            Assert.Equal("0", await On(w => w.EvalForTest("scrollY")).Unwrap());
            Assert.Equal(1, calls);

            // a change to the page: split again, the agent again
            await On(w => w.EvalForTest("document.getElementById('more').click()"));
            await Until(w => w.Floating!.Rebuilds == 1 && calls == 2, "arranged again after the change");

            // its button: hidden (the browser back), shown again
            await ui.InvokeAsync(() => BrowserWindow.Current!.Floating!.Toggle());
            Assert.False(await On(w => w.BrowserAway));
            Assert.True(await On(w => w.Widgets.All(m => m.Paused)));
            await ui.InvokeAsync(() => BrowserWindow.Current!.Floating!.Toggle());
            Assert.True(await On(w => w.BrowserAway));
            Assert.Contains(await On(w => w.Widgets.ToList()), m => !m.Paused);

            // ▦ again: the floating page gone, the browser back
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            Assert.Equal(0, await On(w => w.Widgets.Count));
            Assert.False(await On(w => w.BrowserAway));

            // the same kind of page again: its saved layout (no agent), the person's place kept
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            Assert.Equal(2, calls);
            Assert.Equal("saved", await On(w => w.Floating!.Source));
            Assert.Equal(1, await On(w => w.Floating!.Customized));
            Assert.True(await On(w => w.Widgets.Count) >= 4);
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
        }
        finally
        {
            await ui.InvokeAsync(() => BrowserWindow.Current?.Close());
            BrowserWindow.Composer = null;
            l.Stop();
        }
    }
}
