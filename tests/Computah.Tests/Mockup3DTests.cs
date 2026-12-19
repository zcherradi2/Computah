using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// 3D imaginations: a <mockup kind="3d"> holds a Sculta script; it shows as a sphere first, and each version is drawn
/// by Sculta (background cut away) and grows out of the last one.
public class Mockup3DTests
{
    [Fact]
    public void A_3d_mockup_tag_keeps_its_script_and_kind()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var shown = f.Feed("Starting <mockup kind=\"3d\" id=\"lamp\" label=\"Lamp\" w=\"360\" h=\"360\"/>now. <mockup kind=\"3d\" id=\"lamp\">\n" +
                           "base = cyl(0.5, 0.08, z0=0) | mat(\"metal\", color=(0.2,0.2,0.22))\n| bevel(top_rim, 0.03)\n</mockup>ok", found);
        Assert.Equal("Starting now. ok", shown);
        Assert.Equal(2, found.Count);
        Assert.Equal("3d", found[0].Get("kind"));
        Assert.Null(found[0].Get("html"));
        Assert.Contains("mat(\"metal\", color=(0.2,0.2,0.22))\n| bevel(top_rim, 0.03)", found[1].Get("html"));
    }

    [Fact]
    public void A_picture_is_drawn_from_the_view_it_was_left_at()
    {
        string? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var (model, why) = Sculta.Load("body = box(1, 0.4, 1, z0=0) | color(0.9,0.2,0.2)\nnose = box(0.2, 0.6, 0.2, z0=0.4) | color(0.2,0.2,0.9)").Result;
                Assert.Null(why);
                var front = Scene3D.Picture(model!, 120, 120, new View3D(Yaw: 0, Pitch: 0));
                var side = Scene3D.Picture(model!, 120, 120, new View3D(Yaw: 90, Pitch: 0));
                var near = Scene3D.Picture(model!, 120, 120, new View3D(Yaw: 0, Pitch: 0, Zoom: 3));
                static int Opaque(System.Windows.Media.Imaging.BitmapSource b)
                {
                    var px = new byte[b.PixelWidth * b.PixelHeight * 4];
                    new System.Windows.Media.Imaging.FormatConvertedBitmap(b, System.Windows.Media.PixelFormats.Bgra32, null, 0).CopyPixels(px, b.PixelWidth * 4, 0);
                    int n = 0;
                    for (int k = 3; k < px.Length; k += 4) if (px[k] > 128) n++;
                    return n;
                }
                Assert.Equal(120, front.PixelWidth);
                // the wide box seen from the front fills more than from the side; zoomed in, it fills more still
                Assert.True(Opaque(front) > Opaque(side) * 1.3, $"front {Opaque(front)} side {Opaque(side)}");
                Assert.True(Opaque(near) > Opaque(front) * 1.5, $"near {Opaque(near)} front {Opaque(front)}");
                Assert.True(Opaque(front) < 120 * 120 * 0.9);   // transparent around it
            }
            catch (Exception ex) { error = ex.ToString(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(60_000);
        Assert.Null(error);
    }

    [Fact]
    public void Its_errors_are_what_Sculta_said()
    {
        Assert.Null(Sculta.Problem(0, "OK [20ms] parts=3\n- a: V=8"));
        Assert.Equal("ERR: line 2: | inst(): unknown pipeline op 'inst'", Sculta.Problem(1, "ERR: line 2: | inst(): unknown pipeline op 'inst'\nERR: line 2: | inst(): unknown pipeline op 'inst'\n"));
        Assert.Contains("too long", Sculta.Problem(-1, ""));
        Assert.Contains("code 3", Sculta.Problem(3, "not watertight"));
    }

    [Fact]
    public void The_agent_is_told_it_is_3D_and_why_a_version_didnt_draw()
    {
        var rec = new SessionRecord { AgentId = "codex" };
        rec.Mockups.Add(new MockupState { Id = "lamp", Label = "Lamp", Kind = "3d", Html = "a = box(1,1,1)", Error = "ERR: line 1: bad", X = 10, Y = 10, W = 320, H = 320 });
        var b = MockupBoard.For(rec);
        try
        {
            b.NeedHtml();
            var r = b.Report()!;
            Assert.Contains("lamp \"Lamp\" (3D): x=10", r);
            Assert.Contains("didn't draw (the last one that did still shows): ERR: line 1: bad", r);
        }
        finally { MockupBoard.Drop(rec.Id); }
    }

    [Fact]
    public void The_prompt_teaches_3D_mockups_with_the_real_command()
    {
        var p = Prompts.Build(new Settings(), "");
        Assert.Contains("3D MOCKUPS:", p);
        Assert.Contains("<mockup kind=\"3d\" id=\"lamp\"", p);
        Assert.Contains("the program " + Sculta.Command, p);
        Assert.EndsWith("sculta.exe\"", Sculta.Command);
        Assert.Contains("Shapes: box(sx,sy,sz)", p);
        Assert.DoesNotContain("{SCULTA", p);
        Assert.DoesNotContain("{SCULTA", Prompts.Block(new Settings()));
    }

    [Fact]
    public void Live_mode_reads_the_model_Sculta_exports()
    {
        var (glb, error) = Sculta.Model("a = box(1, 2, 3, z0=0) | color(0.8,0.2,0.2)\nb = sphere(0.5) | move(3,0,0) | mat(\"m\", color=(0.2,0.2,0.8), metallic=1, roughness=0.2)").Result;
        Assert.Null(error);
        var model = Glb.Read(glb!);
        var bx = model.Bounds;
        // Z up in the script, Y up in the model: the box 0..3 high and the sphere (centred on the ground) down to -0.5;
        // the sphere 3 to the side
        Assert.Equal(3.5, bx.SizeY, 2);
        Assert.Equal(4, bx.SizeX, 1);
        Assert.Equal(2, bx.SizeZ, 1);
        Assert.Equal(2, model.Children.Count);
    }

    /// The real thing, off-screen: a sphere until the first version, then Sculta's drawing with its background cut
    /// away; a script that fails keeps the last picture and says why. Sculta ships with Computah, so this always runs.
    [Fact]
    public void A_3d_imagination_grows_from_a_sphere_into_its_drawing()
    {
        Assert.True(Sculta.Installed, @"tools\sculta\sculta.exe ships with Computah: " + Sculta.Cli);
        var log = new List<string>();
        string? error = null;
        var t = new Thread(() =>
        {
            async void Run()
            {
                MockupWindow? w = null;
                try
                {
                    w = new MockupWindow("lamp", "", "Lamp", new System.Drawing.Rectangle(-3000, -3000, 240, 240), "3d");
                    var drawn = new List<string?>();
                    w.Drawn += (_, e) => drawn.Add(e);
                    w.Show();
                    await Task.Delay(400);
                    log.Add("sphere " + (w.Picture == null));
                    w.Update("base = cyl(0.5, 0.08, segs=48, z0=0) | color(0.2,0.2,0.22)\npole = cyl(0.04, 1.4, z0=0.08)\n" +
                             "shade = cone(0.45, 0.2, 0.5) | shell(0.02, open_top=true) | align(z, min, 1.2) | color(0.95,0.9,0.75)", null, null);
                    for (int k = 0; k < 200 && drawn.Count == 0; k++) await Task.Delay(100);
                    var p = w.Picture;
                    log.Add("drawn " + (drawn.Count > 0 ? drawn[0] ?? "ok" : "never"));
                    if (p != null)
                    {
                        var f = new FormatConvertedBitmap(p, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                        var px = new byte[f.PixelWidth * f.PixelHeight * 4];
                        f.CopyPixels(px, f.PixelWidth * 4, 0);
                        int opaque = 0;
                        for (int i = 3; i < px.Length; i += 4) if (px[i] > 200) opaque++;   // solid (3D drawing leaves it a hair under 255)
                        log.Add($"size {f.PixelWidth} corner a{px[3]} opaque {(opaque > px.Length / 4 / 20 ? "some" : "none")} clear {(opaque < px.Length / 4 * 0.8 ? "some" : "none")}");
                    }
                    // the agent's live="true": the model itself, turning, and it stays on; the person stopping it is told
                    int ended = 0; w.LiveEnded += _ => ended++;
                    w.SetLive(true);
                    for (int k = 0; k < 100 && !w.IsLive; k++) await Task.Delay(50);
                    await Task.Delay(800);
                    log.Add("live " + w.IsLive + " picture hidden " + !w.IsVisible);
                    w.SetLive(false);
                    await Task.Delay(300);
                    log.Add("stopped " + !w.IsLive + " shown " + w.IsVisible + " told " + ended);
                    // it turned while live: the picture keeps the view it was left at
                    log.Add("view kept " + (Math.Abs(w.View.Yaw - 45) > 1));
                    await Task.Delay(300);
                    var shownBefore = w.Picture;   // the picture from the view it was left at
                    w.Update("oops = box(1,1,1) | wobble(3)", null, null);
                    for (int k = 0; k < 200 && drawn.Count < 2; k++) await Task.Delay(100);
                    log.Add("bad " + (drawn.Count > 1 && drawn[1] != null && drawn[1]!.Contains("wobble") ? "says why" : "silent"));
                    log.Add("kept " + (w.Picture == shownBefore && shownBefore != p));   // the bad one changes nothing; the turn did
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { w?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(90_000);
        Assert.Null(error);
        Assert.Equal(new[] { "sphere True", "drawn ok", "size 240 corner a0 opaque some clear some", "live True picture hidden True", "stopped True shown True told 1", "view kept True", "bad says why", "kept True" }, log);
    }
}
