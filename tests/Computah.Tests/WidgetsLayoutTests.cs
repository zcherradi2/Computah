using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Widgets, second step: the agent's layout (merged, split, dropped, named, sized, placed) over the script's split.
[Collection("browser widgets")]
public class WidgetsLayoutTests
{
    static readonly JsonArray Found = JsonNode.Parse("""
        [{"id":"w1","sel":"header","kind":"navigation","label":"Shop","x":0,"y":0,"w":800,"h":40},
         {"id":"w2","sel":"#grid","kind":"card","label":"Lamp","x":0,"y":60,"w":800,"h":200,
          "parts":[{"id":"w2.1","sel":"#grid > div:nth-of-type(1)","kind":"card","label":"Lamp","x":0,"y":60,"w":250,"h":200},
                   {"id":"w2.2","sel":"#grid > div:nth-of-type(2)","kind":"card","label":"Lamp","x":270,"y":60,"w":250,"h":200}]},
         {"id":"w3","sel":"footer","kind":"text","label":"© 2026","x":0,"y":300,"w":800,"h":30}]
        """)!.AsArray();

    [Fact]
    public void The_answer_becomes_placements_by_the_scripts_selectors()
    {
        var plan = BrowserWindow.ParseLayout("""
            Sure! Here it is:
            {"widgets":[
              {"use":["w1"],"name":"Menu","scroll":"pin","x":40,"y":20,"w":700},
              {"use":["w2.1","w2.2"],"name":"Picks","x":40,"y":100,"w":900},
              {"use":["w1"],"name":"again","x":0,"y":0,"w":100},
              {"use":["w9"],"name":"unknown","x":0,"y":0,"w":100},
              {"use":"w2.2","name":"taken already","x":0,"y":0,"w":100},
              {"use":["w3"],"name":"no place"}
            ]}
            """, Found);
        Assert.Equal(2, plan.Count);
        Assert.Equal(new[] { "header" }, plan[0].Sels);
        Assert.Equal("Menu", plan[0].Name);
        Assert.True(plan[0].Pin);
        Assert.False(plan[1].Pin);
        Assert.Equal(new System.Windows.Rect(0, 60, 520, 200), plan[1].Box);   // the two cards together
        Assert.Equal(new[] { "#grid > div:nth-of-type(1)", "#grid > div:nth-of-type(2)" }, plan[1].Sels);
        Assert.Equal(900, plan[1].W);
        Assert.Empty(BrowserWindow.ParseLayout("I can't do that.", Found));
        Assert.Empty(BrowserWindow.ParseLayout(null, Found));
    }

    [Fact]
    public void Settled_places_fit_the_canvas_and_never_overlap()
    {
        var at = BrowserWindow.Settle(new List<Rect> { new(40, 20, 700, 60), new(100, 40, 400, 300), new(1500, 900, 300, 200) }, 1600, 1000);
        Assert.Equal(new Rect(40, 20, 700, 60), at[0]);
        Assert.True(at[1].Top >= at[0].Bottom + 16, "pushed below the one it overlapped");
        Assert.True(at[2].Right <= 1600 && at[2].Bottom <= 1000, "inside the canvas");
        for (var i = 0; i < at.Count; i++) for (var j = 0; j < i; j++) Assert.False(at[i].IntersectsWith(at[j]) && Rect.Intersect(at[i], at[j]).Width * Rect.Intersect(at[i], at[j]).Height > 0);
    }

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
    public async Task The_agent_rearranges_the_widgets_merging_dropping_naming_and_placing_them()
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
        string? prompt = null; var shots = 0;
        // the three cards (w4..w6) merged into their grid, the menu and the form placed on the same line (they
        // overlap: settled), the heading, the line under it and the footer left out
        BrowserWindow.Composer = (p, imgs) =>
        {
            prompt = p; shots = imgs.Count;
            return Task.FromResult<string?>("""
                {"widgets":[
                  {"use":["w1"],"name":"Menu","x":40,"y":24,"w":700},
                  {"use":["w4","w5","w6"],"name":"Picks","x":40,"y":110,"w":900},
                  {"use":["w7"],"name":"Newsletter","x":300,"y":30,"w":400}
                ]}
                """);
        };
        try
        {
            await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();

            Assert.NotNull(prompt);
            Assert.Contains("w4 · card", prompt);
            Assert.Contains("could be split into", prompt);   // the grid-less cards have parts (image, text, button)
            Assert.Equal(1, shots);

            var names = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Select(m => m.HeaderText).ToArray());
            Assert.Equal(3, names.Length);
            Assert.Contains("⧉ Menu", names); Assert.Contains("⧉ Picks", names); Assert.Contains("⧉ Newsletter", names);
            var picks = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.First(m => m.HeaderText == "⧉ Picks").PartSize);
            Assert.True(picks.Width > 500, $"the grid of three cards, not one card ({picks.Width})");

            var placed = await ui.InvokeAsync(() => BrowserWindow.Current!.LastPlaced!);
            Assert.Equal(3, placed.Count);
            Assert.InRange(placed[1].Width, 880, 920);   // the width asked (plus its border)
            for (var i = 0; i < placed.Count; i++) for (var j = 0; j < i; j++)
                Assert.False(placed[i].IntersectsWith(placed[j]) && Rect.Intersect(placed[i], placed[j]).Width * Rect.Intersect(placed[i], placed[j]).Height > 0, $"{i} overlaps {j}");

            for (var i = 0; i < 60 && await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Any(m => m.Frames == 0)); i++) await Task.Delay(100);
            Assert.True(await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.All(m => m.Frames > 0)), "every widget shows its part");

            await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            Assert.Equal(0, await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Count));
        }
        finally
        {
            await ui.InvokeAsync(() => BrowserWindow.Current?.Close());
            BrowserWindow.Composer = null;
            l.Stop();
        }
    }
}
