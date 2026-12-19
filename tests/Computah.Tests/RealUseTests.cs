using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Xunit;

namespace Computah.Tests;

/// The new parts used for real: a dev server's messages held through an agent's turn in a real page; the Computah
/// browser window itself; a command's line in the chat as drawn; Claude Code connecting to Computah's MCP server
/// (CZ_REAL_CLAUDE=1: no message is sent, so no model call); a real Electron app wrapped (CZ_REAL_ELECTRON=1).
public class RealUseTests
{
    static JsonElement A(object o) => JsonSerializer.SerializeToElement(o);

    // a UI thread of its own (WebView2 and WPF windows live on one)
    static Dispatcher UiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        return ready.Task.Result;
    }

    static HttpListener Serve(int port, Func<HttpListenerContext, Task> on)
    {
        var l = new HttpListener();
        l.Prefixes.Add($"http://127.0.0.1:{port}/");
        l.Start();
        _ = Task.Run(async () => { while (l.IsListening) { HttpListenerContext c; try { c = await l.GetContextAsync(); } catch { return; } _ = Task.Run(() => on(c)); } });
        return l;
    }

    static async Task Html(HttpListenerContext c, string html)
    {
        var b = Encoding.UTF8.GetBytes(html); c.Response.ContentType = "text/html"; await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
    }

    [Fact]
    public async Task A_dev_servers_updates_wait_for_the_agents_turn_to_end_then_all_come_at_once()
    {
        var port = new Random().Next(42000, 48000);
        WebSocket? sock = null; var connected = new TaskCompletionSource();
        using var server = Serve(port, async c =>
        {
            if (c.Request.IsWebSocketRequest) { sock = (await c.AcceptWebSocketAsync(null)).WebSocket; connected.TrySetResult(); await Task.Delay(-1); return; }
            await Html(c, $$"""
                <!doctype html><title>dev</title><body><script>
                  window.got = []; const ws = new WebSocket('ws://127.0.0.1:{{port}}/ws');
                  ws.addEventListener('message', e => got.push('L:' + e.data)); ws.onmessage = e => got.push('O:' + e.data);
                </script></body>
                """);
        });
        async Task Say(string m) => await sock!.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, CancellationToken.None);

        var ui = UiThread();
        var data = Path.Combine(Path.GetTempPath(), "czhold-" + Guid.NewGuid().ToString("N")[..8]);
        Window? win = null; WebView2? web = null;
        await ui.InvokeAsync(async () =>
        {
            win = new Window { Width = 600, Height = 400, Left = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            web = new WebView2(); win.Content = web; win.Show();
            await web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, data));
            await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(CanvasWindow.HoldJs);
            web.CoreWebView2.Navigate($"http://127.0.0.1:{port}/");
        }).Task.Unwrap();
        async Task<string> Js(string s) => await ui.InvokeAsync(() => web!.CoreWebView2.ExecuteScriptAsync(s)).Task.Unwrap();
        try
        {
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(300);
            await Say("u0");
            await Task.Delay(300);
            Assert.Equal("[\"L:u0\",\"O:u0\"]", await Js("got"));
            // the agent works: its edits' updates wait
            await Js("__czAgentHold(true)");
            await Say("u1"); await Say("u2");
            await Task.Delay(400);
            Assert.Equal("[\"L:u0\",\"O:u0\"]", await Js("got"));
            Assert.Equal("4", await Js("__czAgentWaiting()"));
            // it's done: all of them at once, in order
            Assert.Equal("4", await Js("__czAgentHold(false)"));
            Assert.Equal("[\"L:u0\",\"O:u0\",\"L:u1\",\"O:u1\",\"L:u2\",\"O:u2\"]", await Js("got"));
            await Say("u3"); await Task.Delay(300);
            Assert.Equal("8", await Js("got.length"));
        }
        finally
        {
            await ui.InvokeAsync(() => { win?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); });
            server.Stop();
        }
    }

    /// Computah's keys in its browser, as in a canvas: Alt held shows the box of the part under the pointer, Alt let go
    /// opens the chat about it, Ctrl+Alt about the page; clicks while it's open point at parts (not reaching the page);
    /// the message goes with the tab, the part and what was pointed at. The keys are the window's (WebView2 hands them
    /// over wherever the keyboard is), so they work with the address bar focused and over an embedded frame too. A
    /// site's own postMessage opens nothing. The pointer is DevTools input and the keys are raised on the window, never
    /// the real ones; the session is a stand-in.
    [Fact]
    public async Task Alt_in_the_Computah_browser_asks_about_the_part_under_the_pointer()
    {
        var port = new Random().Next(42000, 48000);
        using var server = Serve(port, c => Html(c,
            "<!doctype html><meta charset='utf-8'><title>Shop</title><body style='margin:0'><h1 id='t' style='margin:40px'>Lamps</h1>" +
            "<p class='price' style='margin:40px;width:200px'>Price: 42 €</p><button id='buy' style='margin:40px' onclick='window.bought=1'>Buy</button>" +
            "<iframe id='fr' style='display:block;margin:40px;width:300px;height:80px' srcdoc='<p>inside</p>'></iframe></body>"));
        var ui = UiThread();
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        var sent = new List<(string context, string text)>();
        BrowserWindow.ChatSend = (context, text, images, reply) => { lock (sent) sent.Add((context, text)); reply("(the session's agent)"); };
        try
        {
            var p = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            async Task<string> Js(string expr) => (await p.Eval("return String(" + expr + ")"))?.ToString() ?? "";
            async Task Center(string sel)
            {
                var r = await p.Eval($"const r = document.querySelector('{sel}').getBoundingClientRect(); return [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)]");
                await p.Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = (int)r![0]!, y = (int)r![1]! });
            }
            Task Key(System.Windows.Input.Key key, bool down) => ui.InvokeAsync(() => BrowserWindow.Current!.KeyForTest(key, down)).Task;
            var Alt = System.Windows.Input.Key.LeftAlt; var Ctrl = System.Windows.Input.Key.LeftCtrl;
            async Task<string> BoxShown() { for (var i = 0; i < 20; i++) { var d = await Js("(document.getElementById('__cz_bbox') || {style:{}}).style.display"); if (d == "block") return d; await Task.Delay(50); } return "not shown"; }
            async Task<CanvasChat?> ChatOpen() { for (var i = 0; i < 40; i++) { if (await ui.InvokeAsync(() => BrowserWindow.Current!.Chat) is { } c) return c; await Task.Delay(100); } return null; }

            // Alt held over the price: its box, with its name
            await Center(".price");
            await Key(Alt, true);
            Assert.Equal("block", await BoxShown());
            Assert.Contains("Price: 42", await Js("document.getElementById('__cz_bbox').textContent"));
            // let go: the chat about it
            await Key(Alt, false);
            for (var i = 0; i < 20 && await Js("document.getElementById('__cz_bbox').style.display") != "none"; i++) await Task.Delay(50);
            Assert.Equal("none", await Js("document.getElementById('__cz_bbox').style.display"));
            var chat = await ChatOpen();
            Assert.NotNull(chat);
            // a click while it's open points at the button (the page's own click doesn't run)
            await Center("#buy");
            var b = await p.Eval("const r = document.querySelector('#buy').getBoundingClientRect(); return [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)]");
            foreach (var t in new[] { "mousePressed", "mouseReleased" })
                await p.Cdp("Input.dispatchMouseEvent", new { type = t, x = (int)b![0]!, y = (int)b![1]!, button = "left", clickCount = 1 });
            for (var i = 0; i < 20 && await ui.InvokeAsync(() => chat!.PointCount) == 0; i++) await Task.Delay(100);
            Assert.Equal(1, await ui.InvokeAsync(() => chat!.PointCount));
            Assert.Equal("undefined", await Js("window.bought"));
            // the message: the tab, the part meant, what was pointed at
            await ui.InvokeAsync(() => chat!.SendNow("Is this a good price?"));
            for (var i = 0; i < 20 && sent.Count == 0; i++) await Task.Delay(100);
            var (context, text) = Assert.Single(sent);
            Assert.Equal("Is this a good price?", text);
            Assert.Contains($"tab {p.Id} \"Shop\"", context);
            Assert.Contains("p \"Price: 42 €\"", context);
            Assert.Contains("selector `body > p`", context);
            Assert.Contains("points at (numbered): 1 · button \"Buy\" (selector `#buy`", context);
            Assert.Equal("(the session's agent)", await ui.InvokeAsync(() => chat!.ReplyText));
            // closed: clicks reach the page again
            await ui.InvokeAsync(() => chat!.Close());
            await Task.Delay(200);
            foreach (var t in new[] { "mousePressed", "mouseReleased" })
                await p.Cdp("Input.dispatchMouseEvent", new { type = t, x = (int)b![0]!, y = (int)b![1]!, button = "left", clickCount = 1 });
            await Task.Delay(200);
            Assert.Equal("1", await Js("window.bought"));

            // Ctrl+Alt: about the page as a whole
            await Key(Ctrl, true); await Key(Alt, true); await Key(Alt, false); await Key(Ctrl, false);
            chat = await ChatOpen();
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.SendNow("What is this site?"));
            for (var i = 0; i < 20 && sent.Count < 2; i++) await Task.Delay(100);
            Assert.Contains("the page as a whole", sent[1].context);
            // Esc closes it, from the window
            await Key(System.Windows.Input.Key.Escape, true);
            Assert.Null(await ui.InvokeAsync(() => BrowserWindow.Current!.Chat));

            // the address bar has the keyboard: Alt still asks about the part under the pointer
            await ui.InvokeAsync(() => BrowserWindow.Current!.FocusAddress());
            await Center(".price");
            await Key(Alt, true); await Key(Alt, false);
            chat = await ChatOpen();
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.SendNow("And this?"));
            for (var i = 0; i < 20 && sent.Count < 3; i++) await Task.Delay(100);
            Assert.Contains("p \"Price: 42 €\"", sent[2].context);
            await ui.InvokeAsync(() => chat!.Close());

            // over an embedded frame: the frame as a whole
            await Center("#fr");
            await Key(Alt, true);
            Assert.Equal("block", await BoxShown());
            Assert.StartsWith("iframe", await Js("document.getElementById('__cz_bbox').textContent"));
            await Key(Alt, false);
            chat = await ChatOpen();
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.Close());

            // Alt with another key is that key's: no chat
            await Key(Alt, true); await Key(System.Windows.Input.Key.Left, true); await Key(Alt, false);
            await Task.Delay(500);
            Assert.Null(await ui.InvokeAsync(() => BrowserWindow.Current!.Chat));

            // a bare Alt WebView2 keeps for the page (DevTools keys go to the page only): the page reports it, same steps
            Task PageKey(string type, string key, int vk, int mods) =>
                p.Cdp("Input.dispatchKeyEvent", new { type, key, code = key == "Alt" ? "AltLeft" : key, windowsVirtualKeyCode = vk, modifiers = mods });
            await Center(".price");
            await PageKey("rawKeyDown", "Alt", 18, 1);
            Assert.Equal("block", await BoxShown());
            await PageKey("keyUp", "Alt", 18, 0);
            chat = await ChatOpen();
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.SendNow("Via the page?"));
            for (var i = 0; i < 20 && sent.Count < 5; i++) await Task.Delay(100);
            Assert.Contains("p \"Price: 42 €\"", sent[^1].context);
            await PageKey("rawKeyDown", "Escape", 27, 0);
            for (var i = 0; i < 20 && await ui.InvokeAsync(() => BrowserWindow.Current!.Chat) != null; i++) await Task.Delay(100);
            Assert.Null(await ui.InvokeAsync(() => BrowserWindow.Current!.Chat));

            // a site's own message can't open a chat
            await p.Eval("chrome.webview.postMessage(JSON.stringify({ t: 'chat', page: true })); return 0");
            await Task.Delay(500);
            Assert.Null(await ui.InvokeAsync(() => BrowserWindow.Current!.Chat));
        }
        finally
        {
            BrowserWindow.ChatSend = null;
            await ui.InvokeAsync(() => { BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            server.Stop();
        }
    }

    /// Alt+X in the Computah browser: the box as with Alt, and on letting go the part becomes a mock-up of its own, the
    /// part's size, showing the part as the tab draws it (a change on the page shows on it); a click on it is a real
    /// click on the page at that spot (trusted, the page's own handler runs), keys typed on it are typed into the page
    /// (trusted), the wheel scrolls there; a part scrolled away comes back into view when it's used. Closing the tab
    /// closes its mock-ups.
    [Fact]
    public async Task Alt_X_makes_the_part_a_live_mock_up_that_acts_on_the_page()
    {
        var port = new Random().Next(42000, 48000);
        using var server = Serve(port, c => Html(c,
            "<!doctype html><meta charset='utf-8'><title>Form</title><body style='margin:0;height:3000px'>" +
            "<input id='name' style='display:block;margin:40px;width:200px;height:24px'>" +
            "<button id='go' style='display:block;margin:40px;width:120px;height:40px;background:rgb(0,0,255);border:0' " +
            "onclick='window.clicks=(window.clicks||0)+1; window.trusted=event.isTrusted'>Go</button>" +
            "<script>addEventListener('keydown', e => { if (e.target.id === 'name') (window.keys = window.keys || []).push(e.key + (e.isTrusted ? '' : '!')); }, true);" +
            "addEventListener('mouseup', () => window.ups = (window.ups || 0) + 1, true);</script></body>"));
        var ui = UiThread();
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        try
        {
            var p = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            async Task<string> Js(string expr) => (await p.Eval("return String(" + expr + ")"))?.ToString() ?? "";
            async Task Center(string sel)
            {
                var r = await p.Eval($"const r = document.querySelector('{sel}').getBoundingClientRect(); return [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)]");
                await p.Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = (int)r![0]!, y = (int)r![1]! });
            }
            Task Key(System.Windows.Input.Key key, bool down) => ui.InvokeAsync(() => BrowserWindow.Current!.KeyForTest(key, down)).Task;
            var Alt = System.Windows.Input.Key.LeftAlt; var X = System.Windows.Input.Key.X;
            async Task<PartMockup> MockupOf(string sel)
            {
                var before = await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.Count);
                await Center(sel);
                await Key(Alt, true);
                for (var i = 0; i < 20 && await Js("(document.getElementById('__cz_bbox') || {style:{}}).style.display") != "block"; i++) await Task.Delay(50);
                await Key(X, true); await Key(X, false);
                Assert.Equal("block", await Js("document.getElementById('__cz_bbox').style.display"));
                await Key(Alt, false);
                for (var i = 0; i < 50 && await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.Count) == before; i++) await Task.Delay(100);
                var m = await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.LastOrDefault());
                Assert.NotNull(m);
                for (var i = 0; i < 50 && await ui.InvokeAsync(() => m!.Frames) == 0; i++) await Task.Delay(100);
                Assert.True(await ui.InvokeAsync(() => m!.Frames) > 0, "the mock-up shows the part");
                return m!;
            }
            // the middle pixel of what the mock-up shows
            Task<(byte r, byte g, byte b)> Middle(PartMockup m) => ui.InvokeAsync(() =>
            {
                var s = m.Shown!; var px = new byte[4];
                s.CopyPixels(new System.Windows.Int32Rect(s.PixelWidth / 2, s.PixelHeight / 2, 1, 1), px, 4, 0);
                return (px[2], px[1], px[0]);
            }).Task;

            // the button: a mock-up of its size, showing it (blue); no chat
            var go = await MockupOf("#go");
            Assert.Null(await ui.InvokeAsync(() => BrowserWindow.Current!.Chat));
            var size = await ui.InvokeAsync(() => go.PartSize);
            Assert.Equal(120, size.Width, 1); Assert.Equal(40, size.Height, 1);
            var (r0, g0, b0) = await Middle(go);
            Assert.True(b0 > 180 && r0 < 80, $"blue on the mock-up: {r0},{g0},{b0}");
            // the page changes it: the mock-up shows the change
            await p.Eval("document.querySelector('#go').style.background = 'rgb(255,0,0)'; return 0");
            var red = false;
            for (var i = 0; i < 40 && !red; i++) { await Task.Delay(100); var (r1, _, b1) = await Middle(go); red = r1 > 120 && b1 < 60; }
            Assert.True(red, "the mock-up follows the page");
            // another tab in front: the mock-up's tab is behind it, and the mock-up still follows its page
            var other = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/?other", true);
            await p.Eval("document.querySelector('#go').style.background = 'rgb(0,200,0)'; return 0");
            var green = false;
            for (var i = 0; i < 40 && !green; i++) { await Task.Delay(100); var (r2, g2, b2) = await Middle(go); green = g2 > 120 && r2 < 80 && b2 < 80; }
            Assert.True(green, "the mock-up follows its page from a tab behind another");
            Assert.True(await ui.InvokeAsync(() => BrowserWindow.Current!.FrontOnTop()), "the tab in front covers the one kept drawing behind it");
            // a mirror the agent makes of the tab behind: that tab keeps drawing for it, the front one stays on top
            var (behind, _, _) = await BrowserTool.Run(System.Text.Json.JsonSerializer.SerializeToElement(new { action = "mirror", page = p.Id, selector = "#name" }));
            var bid = System.Text.RegularExpressions.Regex.Match(behind, @"Mirror (m\d+)").Groups[1].Value;
            var bm = await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.First(m => m.Id == bid));
            for (var i = 0; i < 50 && await ui.InvokeAsync(() => bm.Frames) == 0; i++) await Task.Delay(100);
            Assert.True(await ui.InvokeAsync(() => bm.Frames) > 0, "the agent's mirror of a tab behind shows it");
            Assert.True(await ui.InvokeAsync(() => BrowserWindow.Current!.FrontOnTop()));
            await ui.InvokeAsync(() => bm.Close());
            await BrowserWindow.CloseForAgent(other.Id);
            await p.Eval("document.querySelector('#go').style.background = 'rgb(255,0,0)'; return 0");
            // a click on it: the page's button clicked, for real
            await ui.InvokeAsync(() => { go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(60, 20), true); go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(60, 20), false); });
            await await ui.InvokeAsync(() => go.Sent);
            await Task.Delay(150);
            Assert.Equal("1", await Js("window.clicks"));
            Assert.Equal("true", await Js("window.trusted"));

            // resized by its grip: twice as big, the button's shape kept, and a click on the bigger picture lands on it
            await ui.InvokeAsync(() => go.ResizeTo(go.ScaleFor(240, 10)));
            var big = await ui.InvokeAsync(() => go.SurfaceSize);
            Assert.Equal(240, big.Width, 1); Assert.Equal(80, big.Height, 1);
            await ui.InvokeAsync(() => { go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(220, 70), true); go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(220, 70), false); });
            await await ui.InvokeAsync(() => go.Sent);
            await Task.Delay(150);
            Assert.Equal("2", await Js("window.clicks"));
            // never smaller than 40 px on its short side; double-click on the grip: its real size again
            await ui.InvokeAsync(() => go.ResizeTo(0.05));
            Assert.Equal(40, (await ui.InvokeAsync(() => go.SurfaceSize)).Height, 1);
            await ui.InvokeAsync(() => go.ResizeTo(1));
            Assert.Equal(new System.Windows.Size(120, 40), await ui.InvokeAsync(() => go.SurfaceSize));

            // a part that changes every frame (a video): the mock-up keeps up (frames acked at once, decoded off the UI thread)
            // (a video-like page: a large noisy picture repainted every frame makes each frame of the whole view heavy)
            await p.Eval("const cv = document.createElement('canvas'); cv.id = 'noise'; cv.width = 1600; cv.height = 900; cv.style.cssText = 'position:fixed;left:0;top:120px;width:1600px;height:900px;z-index:-1'; document.body.append(cv); " +
                         "const g = cv.getContext('2d'); const im = g.createImageData(1600, 900); " +
                         "window.anim = true; window.painted = 0; (function f(t) { if (!window.anim) return; window.painted++; document.querySelector('#go').style.background = 'hsl(' + (t / 4 % 360) + ',90%,50%)'; " +
                         "const d = im.data; for (let i = 0; i < d.length; i += 4) { const v = Math.random() * 255; d[i] = v; d[i + 1] = (v * 7) % 255; d[i + 2] = 255 - v; d[i + 3] = 255; } g.putImageData(im, 0, 0); requestAnimationFrame(f); })(0); return 0");
            var f0 = await ui.InvokeAsync(() => go.Frames);
            await Task.Delay(2000);
            var drawn = await ui.InvokeAsync(() => go.Frames) - f0;
            var painted = await Js("window.painted");
            await p.Eval("window.anim = false; document.getElementById('noise').remove(); document.querySelector('#go').style.background = 'rgb(255,0,0)'; return 0");
            Assert.True(drawn >= 20, $"the mock-up kept up with an animation: {drawn} frames in 2 s");
            // (measured: before, about 2 of every 3 frames the page painted; now nearly all of them)
            Assert.True(drawn >= int.Parse(painted) * 0.8, $"the mock-up shows nearly every frame the page paints: {drawn} of {painted}");

            // the field: clicked on its mock-up, then typed into
            var field = await MockupOf("#name");
            await ui.InvokeAsync(() => { field.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(20, 12), true); field.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(20, 12), false); });
            await ui.InvokeAsync(() => { field.KeyTo(System.Windows.Input.Key.H, true); field.Chars("h"); field.KeyTo(System.Windows.Input.Key.H, false); field.Chars("i"); });
            await await ui.InvokeAsync(() => field.Sent);
            await Task.Delay(150);
            Assert.Equal("name", await Js("document.activeElement.id"));
            Assert.Equal("hi", await Js("document.querySelector('#name').value"));
            Assert.StartsWith("h", await Js("window.keys.join(',')"));
            Assert.DoesNotContain("!", await Js("window.keys.join(',')"));

            // a button still down when the mirror lets go (Alt+Tab mid-drag): released on the page too
            var upsBefore = int.Parse(await Js("window.ups || 0"));
            await ui.InvokeAsync(() => { field.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(20, 12), true); field.LetGoAll(); });
            await await ui.InvokeAsync(() => field.Sent);
            await Task.Delay(150);
            Assert.Equal(upsBefore + 1, int.Parse(await Js("window.ups || 0")));
            // the page scrolled away from the button: a click on its mock-up brings it back and clicks it
            await p.Eval("scrollTo(0, 2000); return 0");
            await ui.InvokeAsync(() => { go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(60, 20), true); go.Press(System.Windows.Input.MouseButton.Left, 1, new System.Windows.Point(60, 20), false); });
            await await ui.InvokeAsync(() => go.Sent);
            await Task.Delay(150);
            Assert.Equal("3", await Js("window.clicks"));
            // the wheel on it scrolls the page
            var y0 = double.Parse(await Js("scrollY"));
            await ui.InvokeAsync(() => go.Wheel(new System.Windows.Point(60, 20), -240));
            await await ui.InvokeAsync(() => go.Sent);
            for (var i = 0; i < 20 && double.Parse(await Js("scrollY")) <= y0; i++) await Task.Delay(100);
            Assert.True(double.Parse(await Js("scrollY")) > y0, "the wheel scrolled the page");

            // the part is gone from the page: the mock-up asks what to show instead
            await p.Eval("document.querySelector('#go').remove(); const b = document.createElement('button'); b.id = 'send'; b.textContent = 'Send'; " +
                         "b.style.cssText = 'display:block;margin:40px;width:90px;height:30px'; document.body.prepend(b); return 0");
            for (var i = 0; i < 40 && !await ui.InvokeAsync(() => go.AsksWhatToFocus); i++) await Task.Delay(100);
            Assert.True(await ui.InvokeAsync(() => go.AsksWhatToFocus), "the mock-up asks what to focus on");
            // words that name a part: it shows that part
            await await ui.InvokeAsync(() => go.FocusFromBoxForTest("the send button"));
            Assert.Contains("Send", await ui.InvokeAsync(() => go.Label));
            Assert.False(await ui.InvokeAsync(() => go.AsksWhatToFocus));
            var sent = await ui.InvokeAsync(() => go.PartSize);
            Assert.Equal(90, sent.Width, 1); Assert.Equal(30, sent.Height, 1);
            // words that name nothing on the page: the agent is asked to find it, for this mock-up
            var keepSend = BrowserWindow.ChatSend;
            string? asked = null;
            BrowserWindow.ChatSend = (context, text, images, reply) => { asked = context + "\n" + text; reply("Looking for it."); };
            try
            {
                await p.Eval("document.querySelector('#send').remove(); return 0");
                for (var i = 0; i < 40 && !await ui.InvokeAsync(() => go.AsksWhatToFocus); i++) await Task.Delay(100);
                await await ui.InvokeAsync(() => go.FocusFromBoxForTest("the shopping cart"));
                Assert.NotNull(asked);
                Assert.Contains("mirror " + go.Id, asked);
                Assert.Contains("the shopping cart", asked);
                Assert.Contains("mirror_focus", asked);
            }
            finally { BrowserWindow.ChatSend = keepSend; }
            // the agent's mirror actions (its browser tool): a new mirror of a part, another part in it, the list, closing it
            System.Text.Json.JsonElement A(object o) => System.Text.Json.JsonSerializer.SerializeToElement(o);
            var (made, _, madeFailed) = await BrowserTool.Run(A(new { action = "mirror", page = p.Id, selector = "#name" }));
            Assert.False(madeFailed, made);
            var mid = System.Text.RegularExpressions.Regex.Match(made, @"Mirror (m\d+)").Groups[1].Value;
            Assert.NotEqual("", mid);
            var (listed, _, _) = await BrowserTool.Run(A(new { action = "mirrors" }));
            Assert.Contains(mid + "  of " + p.Id, listed);
            await p.Eval("const b = document.createElement('button'); b.id = 'buy'; b.textContent = 'Buy'; document.body.append(b); return 0");
            var (moved, _, _) = await BrowserTool.Run(A(new { action = "mirror_focus", mirror = mid, selector = "#buy" }));
            Assert.Contains("Buy", moved);
            var (closed, _, _) = await BrowserTool.Run(A(new { action = "mirror_close", mirror = mid }));
            Assert.Contains("Closed", closed);
            // its ✕, pressed and let go: closes it (the header's drag doesn't take the click)
            var (made2, _, _) = await BrowserTool.Run(A(new { action = "mirror", page = p.Id, selector = "#name" }));
            var m2 = System.Text.RegularExpressions.Regex.Match(made2, @"Mirror (m\d+)").Groups[1].Value;
            await ui.InvokeAsync(() =>
            {
                var w = BrowserWindow.Current!.Mockups.First(m => m.Id == m2);
                var x = w.CloseButton;
                x.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.UIElement.MouseLeftButtonDownEvent });
                x.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = System.Windows.UIElement.MouseLeftButtonUpEvent });
            });
            Assert.DoesNotContain(await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.Select(m => m.Id).ToList()), x => x == m2);
            Assert.DoesNotContain(await ui.InvokeAsync(() => BrowserWindow.Current!.Mockups.Select(m => m.Id).ToList()), x => x == mid);

            // the tab closed: its mock-ups too
            await BrowserWindow.CloseForAgent(p.Id);
            Assert.False(await ui.InvokeAsync(() => go.IsVisible || field.IsVisible));
        }
        finally
        {
            await ui.InvokeAsync(() => { BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            server.Stop();
        }
    }

    /// The canvas and the browser have Computah's face with their own eyes and badge (amber and a pencil, green and a
    /// globe), so their windows are told apart from Computah's and from each other.
    [Fact]
    public void The_canvas_and_the_browser_have_their_own_icons()
    {
        System.Windows.Media.Color Eye(string icon)
        {
            var f = Assert.IsAssignableFrom<BitmapSource>(DockWindow.LoadFace(icon));
            Assert.Equal(256, f.PixelWidth);
            // the middle of the left eye, a bit below its bright core
            var px = new byte[4];
            new FormatConvertedBitmap(f, PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect((int)(256 * 0.34), 150, 1, 1), px, 4, 0);
            return System.Windows.Media.Color.FromRgb(px[2], px[1], px[0]);
        }
        var face = Eye("computah.ico"); var canvas = Eye("canvas.ico"); var browser = Eye("browser.ico");
        Assert.True(face.B > 200 && face.R < 150, $"Computah's eyes are blue: {face}");
        Assert.True(canvas.R > 200 && canvas.B < 150, $"the canvas's are amber: {canvas}");
        Assert.True(browser.G > 200 && browser.R < 150 && browser.B < 200, $"the browser's are green: {browser}");
    }

    /// The reply seen live in the browser's chat, tags and all ("About the page": a drawn eye, a mockup card).
    const string OdysseyReply =
        "Chapter 2 is the Cyclops. The eye is drawn on screen, and the card has the \"Nobody\" trick.\n\n" +
        "<hint type=\"draw\" d=\"M10 50 C 30 20, 70 20, 90 50 C 70 80, 30 80, 10 50 Z\" x=\"900\" y=\"560\" w=\"300\" h=\"200\" color=\"#ff4d4d\" label=\"Polyphemus's eye\"/>\n\n" +
        "<mockup id=\"odyssey-ch2\" label=\"Chapter 2\" x=\"1240\" y=\"560\" w=\"460\" h=\"240\">\n<div style=\"width:100%;height:100%;box-sizing:border-box\">Nobody is killing me!</div>\n</mockup>\n\n" +
        "Next: the Sirens.";

    [Fact]
    public void A_branch_reply_shows_its_words_and_hands_out_its_tags()
    {
        var tags = new List<HintTag>();
        var words = HintFilter.Strip(OdysseyReply, tags);
        Assert.Equal("Chapter 2 is the Cyclops. The eye is drawn on screen, and the card has the \"Nobody\" trick.\n\nNext: the Sirens.", words);
        Assert.Equal(new[] { "hint", "mockup" }, tags.Select(t => t.Name).ToArray());
        Assert.Contains("Nobody is killing me!", tags[1].Get("html"));
    }

    /// Branches (the browser's chat, a canvas's) used to show in the session's chat only once merged: each message
    /// and reply now shows there as it happens, and the session's own agent hears of the user's message.
    [Fact]
    public async Task A_branchs_messages_show_in_the_sessions_chat_as_they_happen()
    {
        var ui = UiThread();
        var errors = new List<string>();
        BubbleWindow? w = null;
        try
        {
            await ui.InvokeAsync(() =>
            {
                Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { errors.Add(e.Exception.Message); e.Handled = true; };
                var st = Settings.Load();
                w = new BubbleWindow(st, Agents.ById("claude") ?? Agents.Resolve(st)!) { Left = -4000, Top = -4000, ShowActivated = false };
                w.Record = new SessionRecord { AgentId = "claude", Name = "Mirror test" };
                w.Show();
                var path = @"C:\session\branches\browser-1\transcript.md";
                w.MirrorBranch("the Computah browser", "tell me the odyssey, chapter by chapter", OdysseyReply, path, act: false);
                w.MirrorBranch("the Computah browser", null, "[done]", path, act: false);              // nothing to show
                w.MirrorBranch("the Computah browser", null, "<work-for minutes=\"10\"/>Chapter 3: the Sirens.", path, act: false);
                w.MirrorBranch("canvas \"Odyssey\"", "make the title bigger", "Done: the title is 48 px.", null, act: false);
            });
            var history = await ui.InvokeAsync(() => w!.History.ToList());
            Assert.Equal(5, history.Count);
            Assert.True(history[0].User);
            Assert.Equal("in the Computah browser", history[0].Attach);
            Assert.DoesNotContain("<", history[1].Text);
            Assert.StartsWith("Chapter 2 is the Cyclops.", history[1].Text);
            Assert.Equal("Chapter 3: the Sirens.", history[2].Text);
            Assert.Equal("in canvas \"Odyssey\"", history[3].Attach);
            var news = await ui.InvokeAsync(() => (string?)typeof(BubbleWindow).GetField("pendingReport", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(w));
            Assert.Contains("Meanwhile the user wrote in the Computah browser", news);
            Assert.Contains("tell me the odyssey", news);
            Assert.Contains(@"browser-1\transcript.md", news);
            Assert.Contains("make the title bigger", news);
            // acted on: the drawing goes on screen from the bubble (no capture needed)
            await ui.InvokeAsync(() => w!.MirrorBranch("the Computah browser", null, "The eye: <hint type=\"draw\" d=\"M10 50 C 30 20, 70 20, 90 50\" label=\"Eye\"/>", null, act: true));
            Assert.Empty(errors);
        }
        finally
        {
            await ui.InvokeAsync(() => w?.Close());
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
        }
    }

    /// Seen live: with a canvas open, every browser-tool call failed ("a different thread owns it"), Escape and Ctrl+A
    /// failed ("Value does not fall within the expected range"), and a window hint naming the canvas found nothing.
    [Fact]
    public async Task The_browser_tool_works_with_a_canvas_open_and_presses_keys_without_text()
    {
        var port = new Random().Next(42000, 48000);
        using var server = Serve(port, c => Html(c, "<!doctype html><title>Keys</title><input id='f' value='hello'>" +
            "<script>window.keys=[];addEventListener('keydown',e=>keys.push((e.ctrlKey?'C+':'')+e.key))</script>"));
        var file = Path.Combine(Path.GetTempPath(), "czcanvas-" + Path.GetRandomFileName().Replace(".", "") + ".html");
        File.WriteAllText(file, "<!doctype html><title>t</title><h1>Canvas</h1>");
        var ui = UiThread();
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        CanvasWindow? cw = null;
        try
        {
            var p = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            await ui.InvokeAsync(() =>
            {
                cw = new CanvasWindow(new CanvasRef { Id = "keys-test", Title = "Systems Online", Path = file })
                    { Left = 40, Top = 40, Width = 500, Height = 400, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                cw.Show();
            });
            for (var i = 0; i < 60 && !WebPages.All.Any(x => x.Kind == "canvas"); i++) await Task.Delay(250);
            var (tabs, _, err) = await BrowserTool.Run(A(new { action = "tabs" }));
            Assert.False(err, tabs);
            Assert.Contains("app canvas \"Systems Online", tabs);
            // keys with no text of their own
            await BrowserTool.Run(A(new { action = "click", page = p.Id, selector = "#f" }));
            var (esc, _, e1) = await BrowserTool.Run(A(new { action = "key", page = p.Id, key = "Escape" }));
            Assert.False(e1, esc);
            var (all, _, e2) = await BrowserTool.Run(A(new { action = "key", page = p.Id, key = "Control+a" }));
            Assert.False(e2, all);
            Assert.Equal("true", (await p.Eval("return keys.includes('Escape') && keys.includes('C+a') && f.selectionStart === 0 && f.selectionEnd === 5"))?.ToJsonString());
            // the canvas is in the window list (a window hint finds it by part of its title)
            var win = Monitors.Find("Systems Online", null);
            Assert.NotNull(win);
            Assert.Equal("Computah", win!.Process);
        }
        finally
        {
            await ui.InvokeAsync(() => { cw?.Close(); BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            server.Stop();
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public async Task The_Computah_browser_opens_pages_in_tabs_for_the_agent_and_follows_their_links()
    {
        var port = new Random().Next(42000, 48000);
        using var server = Serve(port, c => Html(c, c.Request.Url!.AbsolutePath == "/two"
            ? "<!doctype html><title>Second page</title><p>here</p>"
            : "<!doctype html><title>First page</title><a href='/two' target='_blank'>open two</a><a id='same' href='/two'>same tab</a>"));
        var ui = UiThread();
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        try
        {
            var p = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            Assert.Equal("browser", p.Kind);
            Assert.NotNull(await ui.InvokeAsync(() => BrowserWindow.Current!.Icon));
            Assert.Equal(1, await ui.InvokeAsync(() => BrowserWindow.Current!.TabCount));
            Assert.Equal($"http://127.0.0.1:{port}/", await ui.InvokeAsync(() => BrowserWindow.Current!.AddressText));
            var (read, _, _) = await BrowserTool.Run(A(new { action = "read", page = p.Id }));
            Assert.Contains("First page", read);
            var link = System.Text.RegularExpressions.Regex.Match(read, @"\[(\d+)\] link ""open two""").Groups[1].Value;
            // a link to a new window: a new tab
            await BrowserTool.Run(A(new { action = "click", page = p.Id, element = link }));
            for (var i = 0; i < 40 && await ui.InvokeAsync(() => BrowserWindow.Current!.TabCount) < 2; i++) await Task.Delay(250);
            Assert.Equal(2, await ui.InvokeAsync(() => BrowserWindow.Current!.TabCount));
            for (var i = 0; i < 40 && !(await ui.InvokeAsync(() => BrowserWindow.Current!.TabTitles)).Contains("Second page"); i++) await Task.Delay(250);
            Assert.Contains("Second page", await ui.InvokeAsync(() => BrowserWindow.Current!.TabTitles));
            var (tabs, _, _) = await BrowserTool.Run(A(new { action = "tabs" }));
            Assert.Contains("Second page", tabs);
            // the agent's own new tab, then closed
            var (opened, _, _) = await BrowserTool.Run(A(new { action = "open", url = $"http://127.0.0.1:{port}/two" }));
            var id = System.Text.RegularExpressions.Regex.Match(opened, @"Opened in (b\d+)").Groups[1].Value;
            Assert.Equal(3, await ui.InvokeAsync(() => BrowserWindow.Current!.TabCount));
            var (closed, _, _) = await BrowserTool.Run(A(new { action = "close", page = id }));
            Assert.StartsWith("Closed", closed);
            Assert.Equal(2, await ui.InvokeAsync(() => BrowserWindow.Current!.TabCount));
            // a navigation in its tab: the page and the address bar follow
            await BrowserTool.Run(A(new { action = "navigate", page = p.Id, url = $"http://127.0.0.1:{port}/two" }));
            Assert.Equal("Second page", p.Title);
            // what the address bar makes of words
            Assert.Equal("https://example.com", BrowserWindow.Address("example.com"));
            Assert.Equal("http://localhost:3000", BrowserWindow.Address("localhost:3000"));
            Assert.StartsWith("https://duckduckgo.com/?q=best%20lamp", BrowserWindow.Address("best lamp"));
        }
        finally
        {
            await ui.InvokeAsync(() => { BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            server.Stop();
        }
    }

    [Fact]
    public async Task A_command_is_one_line_in_the_chat()
    {
        var ui = UiThread();
        var png = await ui.InvokeAsync(() =>
        {
            var panel = new StackPanel { Width = 380, Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1B, 0x1C, 0x20)) };
            panel.Children.Add(BubbleWindow.CommandBlock("npm run build", out _));
            panel.Children.Add(BubbleWindow.CommandBlock("cd C:\\Users\\me\\projects\\shop\nGet-ChildItem -Recurse src | Select-String -Pattern 'TODO' | Sort-Object Path | Select-Object -First 50", out _));
            panel.Measure(new System.Windows.Size(380, 400)); panel.Arrange(new Rect(panel.DesiredSize));
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth * 2), (int)Math.Ceiling(panel.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            bmp.Render(panel);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream(); enc.Save(ms);
            // one line each, never two
            Assert.All(panel.Children.OfType<Border>(), b => Assert.InRange(b.ActualHeight, 16, 30));
            return ms.ToArray();
        });
        if (Environment.GetEnvironmentVariable("CZ_SHOT_DIR") is { Length: > 0 } dir) File.WriteAllBytes(Path.Combine(dir, "command-lines.png"), png);
        await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
    }

    /// Claude Code started as Computah starts it connects to Computah's MCP server and lists its tools; no message is
    /// sent (no model call), it's stopped once it has.
    [Fact]
    public async Task Claude_Code_connects_to_Computahs_MCP_server_and_sees_the_browser_tool()
    {
        if (Environment.GetEnvironmentVariable("CZ_REAL_CLAUDE") != "1") return;
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        Assert.True(File.Exists(exe), "no Claude Code at " + exe);
        var seen = new List<string>();
        void On(string m) { lock (seen) seen.Add(m); }
        McpServer.Seen += On;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        foreach (var a in new[] { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--mcp-config", McpServer.ConfigFile(), "--strict-mcp-config", "--allowedTools", "mcp__computah__browser" }) psi.ArgumentList.Add(a);
        psi.Environment.Remove("CLAUDECODE"); psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        var p = Process.Start(psi)!;
        var output = new StringBuilder();
        p.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        try
        {
            for (var i = 0; i < 120; i++) { lock (seen) if (seen.Contains("tools/list")) break; await Task.Delay(250); }
            string said; lock (output) said = output.ToString();
            lock (seen) Assert.True(seen.Contains("initialize") && seen.Contains("tools/list"), "Claude Code didn't connect (asked: " + string.Join(", ", seen) + "): " + said);
            if (Environment.GetEnvironmentVariable("CZ_SHOT_DIR") is { Length: > 0 } dir) lock (seen) File.WriteAllText(Path.Combine(dir, "claude-mcp.txt"), string.Join(", ", seen) + "\n" + said);
        }
        finally
        {
            McpServer.Seen -= On;
            try { p.StandardInput.Close(); p.Kill(true); } catch { }
        }
    }

    /// A real Electron app (VS Code, on a profile of its own so the user's own copy is untouched) started through
    /// Computah: its window is a page the agent reads and acts on.
    [Fact]
    public async Task VS_Code_started_through_Computah_is_a_page_the_agent_reads()
    {
        if (Environment.GetEnvironmentVariable("CZ_REAL_ELECTRON") != "1") return;
        var code = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe");
        Assert.True(File.Exists(code), "no VS Code at " + code);
        Assert.True(AppWrapper.IsChromiumApp(code));
        var profile = Path.Combine(Path.GetTempPath(), "czcode-" + Guid.NewGuid().ToString("N")[..8]);
        var folder = Path.Combine(profile, "work"); Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "hello.txt"), "hello from Computah");
        try
        {
            var said = await AppWrapper.Launch(code, $"--user-data-dir \"{Path.Combine(profile, "data")}\" --extensions-dir \"{Path.Combine(profile, "ext")}\" --disable-extensions --skip-welcome --skip-release-notes --disable-workspace-trust --new-window \"{folder}\"");
            Assert.Contains("a1", said.Contains("Started Code through Computah") ? said : said + " (no page)");
            var page = WebPages.All.Last(p => p.Kind == "app");
            JsonNode? title = null;
            for (var i = 0; i < 40; i++) { try { title = await page.Eval("return document.title"); if (((string?)title ?? "").Contains("work")) break; } catch { } await Task.Delay(500); }
            var (read, _, f) = await BrowserTool.Run(A(new { action = "read", page = page.Id }));
            Assert.False(f, read);
            Assert.Contains("hello.txt", read);   // its explorer shows the folder's file
            var (shot, png, _) = await BrowserTool.Run(A(new { action = "screenshot", page = page.Id }));
            Assert.True(png is { Length: > 1000 }, shot);
            if (Environment.GetEnvironmentVariable("CZ_SHOT_DIR") is { Length: > 0 } dir) { File.WriteAllBytes(Path.Combine(dir, "vscode.png"), png!); File.WriteAllText(Path.Combine(dir, "vscode-read.txt"), read); }
        }
        finally
        {
            AppWrapper.StopAll();
            await Task.Delay(1000);
            try { Directory.Delete(profile, true); } catch { }
        }
    }

    /// Discord (a launcher stub: its real exe in app-<version>) started through Computah: its window is a page the agent
    /// can read and act in. Nothing of what it shows is kept (it may be the user's own account).
    [Fact]
    public async Task Discord_started_through_Computah_is_a_page_the_agent_can_use()
    {
        if (Environment.GetEnvironmentVariable("CZ_REAL_ELECTRON") != "discord") return;
        var stub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord", "Discord.exe");
        Assert.True(AppWrapper.IsChromiumApp(stub));
        Assert.NotEqual(stub, AppWrapper.RealExe(stub));
        try
        {
            var said = await AppWrapper.Launch(stub, null);
            Assert.True(said.Contains("through Computah") && said.Contains("a1") || said.Contains(" a"), said.Length > 300 ? said[..300] : said);
            // (its splash window first, then its main one)
            WebPage page = WebPages.All.Last(p => p.Kind == "app");
            string read = ""; bool f = true;
            for (var i = 0; i < 60; i++)
            {
                foreach (var p in WebPages.All.Where(p => p.Kind == "app").Reverse())
                {
                    (read, _, f) = await BrowserTool.Run(A(new { action = "read", page = p.Id }));
                    if (!f && System.Text.RegularExpressions.Regex.IsMatch(read, @"^\[\d+\] ", System.Text.RegularExpressions.RegexOptions.Multiline)) { page = p; goto found; }
                }
                await Task.Delay(500);
            }
            found:
            Assert.False(f, "read failed: " + (read.Length > 200 ? read[..200] : read));
            Assert.Contains("Page " + page.Id, read);
            var parts = System.Text.RegularExpressions.Regex.Matches(read, @"^\[\d+\] ", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
            var (evald, _, ef) = await BrowserTool.Run(A(new { action = "eval", page = page.Id, js = "location.protocol" }));
            Assert.False(ef, evald);
            var (net, _, _) = await BrowserTool.Run(A(new { action = "network", page = page.Id }));
            var requests = System.Text.RegularExpressions.Regex.Matches(net, @"^#\d+ ", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
            if (Environment.GetEnvironmentVariable("CZ_SHOT_DIR") is { Length: > 0 } dir)
                File.WriteAllText(Path.Combine(dir, "discord-summary.txt"), $"page {page.Id}, {read.Length} characters read, {parts} numbered parts, protocol {evald.Trim()}, {requests} requests seen");
        }
        finally { AppWrapper.StopAll(); }
    }
}
