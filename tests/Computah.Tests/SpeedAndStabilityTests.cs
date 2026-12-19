using System.Diagnostics;
using System.Drawing;
using System.Windows.Automation;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("checks reader")]
public class SpeedAndStabilityTests
{
    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }
    static Checks.State S(string title) => new(title, "proc", "", "", new List<(string, string)>(), _ => false, null);

    [Fact]
    public async Task A_check_on_an_app_that_never_answers_fails_on_time()
    {
        var old = Checks.Reader;
        Checks.Reader = _ => new TaskCompletionSource<Checks.State>().Task;   // never answers
        try
        {
            using var esc = new EscWatch();
            var sw = Stopwatch.StartNew();
            var (ok, why) = await Checks.RunAsync(T(("type", "check"), ("window", "x"), ("timeout", "600")), esc);
            Assert.False(ok);
            Assert.Contains("isn't responding", why);
            Assert.InRange(sw.ElapsedMilliseconds, 500, 1500);
        }
        finally { Checks.Reader = old; Checks.ResetInflight(); }
    }

    [Fact]
    public async Task Esc_stops_a_stuck_check_at_once()
    {
        var old = Checks.Reader;
        Checks.Reader = _ => new TaskCompletionSource<Checks.State>().Task;
        try
        {
            using var esc = new EscWatch();
            _ = Task.Delay(100).ContinueWith(_ => esc.Stop());
            var sw = Stopwatch.StartNew();
            var (ok, _) = await Checks.RunAsync(T(("type", "check"), ("window", "x"), ("timeout", "10000")), esc);
            Assert.False(ok);
            Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
        }
        finally { Checks.Reader = old; Checks.ResetInflight(); }
    }

    static UiElement Save => new(7, "button", "Save", null, new Rectangle(100, 100, 80, 30), true);

    [Fact]
    public async Task An_element_is_still_there_by_name_parent_or_box_and_not_when_something_else_is()
    {
        var old = ActionRunner.HitTest;
        try
        {
            ActionRunner.HitTest = _ => new() { ("Save", ControlType.Text, new Rectangle(110, 105, 40, 20)), ("Save", ControlType.Button, new Rectangle(100, 100, 80, 30)) };
            Assert.True(await ActionRunner.StillThere(Save));                    // the text inside it, then the button itself
            ActionRunner.HitTest = _ => new() { ("", ControlType.Pane, new Rectangle(101, 99, 80, 31)) };
            Assert.True(await ActionRunner.StillThere(Save));                    // same box
            ActionRunner.HitTest = _ => new() { ("Delete everything", ControlType.Button, new Rectangle(300, 300, 120, 30)) };
            Assert.False(await ActionRunner.StillThere(Save));                   // the page moved on
            ActionRunner.HitTest = _ => { Thread.Sleep(1000); return new(); };
            Assert.Null(await ActionRunner.StillThere(Save));                    // Windows too slow: go ahead as before
        }
        finally { ActionRunner.HitTest = old; }
    }

    [Fact]
    public async Task After_a_window_came_up_a_plain_xy_click_waits_for_a_fresh_look()
    {
        var oldReader = Checks.Reader;
        Checks.ResetInflight();
        Checks.Reader = _ => Task.FromResult(S("Save As"));
        try
        {
            var ctx = new CapturedContext { Time = DateTime.Now, Monitor = new Rectangle(-30000, -30000, 1920, 1080), FullW = 1920, FullH = 1080, ProcessName = "x", WindowTitle = "x", ProcessPath = "" };
            var map = new ScreenMap(ctx) { Elements = new UiMap() };
            var acts = new List<HintTag> { T(("type", "check"), ("window", "Save As")), T(("type", "click"), ("x", "100"), ("y", "100")) };
            var res = await ActionRunner.RunAsync(acts, map, IntPtr.Zero, null);
            Assert.True(res.HeldBack != null, $"done: {string.Join("; ", res.Done)} | failed: {res.CheckFailed} | stopped: {res.Stopped}");
            Assert.Single(res.HeldBack!);
            Assert.Contains("fresh screenshot", res.HeldBackWhy);
            Assert.True(res.ForceLook);
        }
        finally { Checks.Reader = oldReader; Checks.ResetInflight(); }
    }

    [Fact]
    public async Task A_button_deep_inside_a_web_page_is_still_found_through_its_parents()
    {
        var old = ActionRunner.HitTest;
        try
        {
            // text > span > div > div > div > link: the listed link is 6 levels up
            ActionRunner.HitTest = _ => new()
            {
                ("Save", ControlType.Text, new Rectangle(120, 108, 30, 14)), ("", ControlType.Group, new Rectangle(115, 105, 50, 20)),
                ("", ControlType.Group, new Rectangle(112, 103, 60, 24)), ("", ControlType.Group, new Rectangle(110, 102, 64, 26)),
                ("", ControlType.Group, new Rectangle(108, 101, 70, 28)), ("Save", ControlType.Hyperlink, new Rectangle(100, 100, 80, 30)),
            };
            Assert.True(await ActionRunner.StillThere(new UiElement(7, "link", "Save", null, new Rectangle(100, 100, 80, 30), true)));
        }
        finally { ActionRunner.HitTest = old; }
    }

    [Fact]
    public async Task Settling_stays_within_its_bounds()
    {
        var sw = Stopwatch.StartNew();
        var waited = await ContextCapture.SettleAsync(System.Windows.Forms.Screen.PrimaryScreen!.Bounds);
        Assert.InRange(waited, 150, 520);
        Assert.True(sw.ElapsedMilliseconds < 700);
    }
}
