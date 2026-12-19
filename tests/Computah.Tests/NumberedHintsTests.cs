using System.Windows;
using Point = System.Windows.Point;
using System.Windows.Threading;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Numbered hints (① in the reply = ① on screen) and the arrow hint.
public class NumberedHintsTests
{
    static (string Text, List<HintTag> Tags) Run(HintFilter f, params string[] chunks)
    {
        var tags = new List<HintTag>();
        var text = string.Concat(chunks.Select(c => f.Feed(c, tags))) + f.Flush();
        return (text, tags);
    }

    [Fact]
    public void Each_screen_hint_leaves_its_number_where_it_was_even_split_across_chunks()
    {
        var f = new HintFilter { NumberHints = true };
        var (text, tags) = Run(f, "Click Save <hint type=\"po", "int\" x=\"1\" y=\"2\"/> then the menu <hint type=\"box\" x=\"1\" y=\"1\" w=\"5\" h=\"5\"/>.");
        Assert.Equal("Click Save ① then the menu ②.", text);
        Assert.Equal(new[] { "1", "2" }, tags.Select(t => t.Get("n")));
    }

    [Fact]
    public void Files_actions_and_other_filters_are_not_numbered_and_reset_starts_again()
    {
        var f = new HintFilter { NumberHints = true };
        var (text, tags) = Run(f, "See <hint type=\"file\" path=\"a.cs\"/> and <action type=\"click\" x=\"1\" y=\"1\"/> and <hint type=\"arrow\" from=\"1\" to=\"2\"/>");
        Assert.Equal("See  and  and ①", text);
        Assert.Null(tags[0].Get("n"));
        f.Reset();
        Assert.Equal("x ①", Run(f, "x <hint type=\"point\" x=\"1\" y=\"1\"/>").Text);
        Assert.Equal("x ", Run(new HintFilter(), "x <hint type=\"point\" x=\"1\" y=\"1\"/>").Text);
    }

    [Fact]
    public void Numerals_are_found_and_left_out_for_the_phone()
    {
        Assert.Equal(2, HintFilter.NumeralAt("a ② b", 2));
        Assert.Null(HintFilter.NumeralAt("a ② b", 0));
        Assert.Null(HintFilter.NumeralAt("a", 5));
        Assert.Equal("Click Save then the menu.", HintFilter.WithoutNumerals("Click Save ① then the menu ②."));
    }

    [Fact]
    public void The_arrow_bows_up_and_its_head_points_along_its_end()
    {
        var g = HintOverlay.ArrowGeometry(new Point(0, 100), new Point(200, 100))!.Value;
        Assert.Equal(100, g.Control.X, 3);
        Assert.Equal(60, g.Control.Y, 3);                    // a fifth of 200, upwards
        Assert.True(g.WingA.X < 200 && g.WingB.X < 200);      // the head's wings trail behind the tip
        Assert.Null(HintOverlay.ArrowGeometry(new Point(5, 5), new Point(6, 6)));
    }

    [Fact]
    public void An_arrow_is_drawn_between_two_points_and_not_without_an_end()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var monitor = new System.Drawing.Rectangle(-30000, -30000, 800, 600);   // off every real screen
                var o = new HintOverlay(monitor);
                o.Show();
                var map = ScreenMap.Identity(monitor);
                var ok = new HintTag(); ok.Attr["type"] = "arrow"; ok.Attr["x1"] = "100"; ok.Attr["y1"] = "100"; ok.Attr["x2"] = "400"; ok.Attr["y2"] = "300"; ok.Attr["n"] = "2";
                var missing = new HintTag(); missing.Attr["type"] = "arrow"; missing.Attr["from"] = "77"; missing.Attr["x2"] = "1"; missing.Attr["y2"] = "1";
                o.Add(ok, map);
                o.Add(missing, map);
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
                Assert.Equal(1, o.Count);
                if (Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") is { } dir)
                {
                    var lbl = new HintTag(); lbl.Attr["type"] = "box"; lbl.Attr["x"] = "450"; lbl.Attr["y"] = "120"; lbl.Attr["w"] = "160"; lbl.Attr["h"] = "50"; lbl.Attr["n"] = "1"; lbl.Attr["label"] = "Settings";
                    o.Add(lbl, map);
                    var f2 = new DispatcherFrame(); var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                    t2.Tick += (_, _) => { t2.Stop(); f2.Continue = false; }; t2.Start(); Dispatcher.PushFrame(f2);
                    var root = (System.Windows.Controls.Canvas)o.Content;
                    var bg = new System.Windows.Controls.Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 32, 40)), Width = 800, Height = 600 };
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(800, 600, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    bg.Measure(new System.Windows.Size(800, 600)); bg.Arrange(new Rect(0, 0, 800, 600)); rtb.Render(bg); rtb.Render(root);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var fs = File.Create(Path.Combine(dir, "arrow.png")); enc.Save(fs);
                }
                Assert.Equal("② Drag", HintOverlay.Shown(new HintTag { Attr = { ["n"] = "2", ["label"] = "Drag" } }));
                Assert.Equal("②", HintOverlay.Shown(new HintTag { Attr = { ["n"] = "2" } }));
                o.Close();
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception(error.Message, error);
    }
}
