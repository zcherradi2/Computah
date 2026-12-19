using System.Drawing;
using System.Windows.Automation;
using Assist;
using Xunit;

namespace Computah.Tests;

/// ActionRunner.RunAsync batch semantics. Every scenario here stops (holds back, fails a check, Esc) BEFORE any real
/// mouse or keyboard input: no step glides, clicks, types or presses keys. The map sits on a monitor far off every
/// real screen. Shares the "checks reader" collection: it swaps Checks.Reader and ActionRunner.HitTest.
[Collection("checks reader")]
public class BetaA_ActionsTests
{
    const int O = -30000;

    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    static readonly UiElement Save = new(5, "button", "Save", null, new Rectangle(O + 100, O + 100, 80, 30), true);

    static ScreenMap Map(DateTime? time = null, List<Rectangle>? regions = null)
    {
        var ctx = new CapturedContext
        {
            Time = time ?? DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "", Regions = regions,
        };
        return new ScreenMap(ctx) { Elements = new UiMap { Items = { Save } } };
    }

    static Checks.State S(string title) => new(title, "x", "", "", new List<(string, string)>(), _ => false, null);

    static async Task<T2> WithReader<T2>(Func<HintTag, Task<Checks.State>> reader, Func<Task<T2>> body)
    {
        var old = Checks.Reader;
        Checks.ResetInflight();
        Checks.Reader = reader;
        try { return await body(); }
        finally { Checks.Reader = old; Checks.ResetInflight(); }
    }

    [Fact]
    public async Task Esc_before_the_batch_runs_nothing()
    {
        using var esc = new EscWatch();
        esc.Stop();
        var res = await ActionRunner.RunAsync(new() { T(("type", "wait"), ("ms", "10")) }, Map(), IntPtr.Zero, null, stop: esc);
        Assert.Equal("you pressed Esc", res.Stopped);
        Assert.Empty(res.Done);
    }

    [Fact]
    public async Task Without_a_screenshot_aimed_steps_are_held_back_and_looks_are_not_listed()
    {
        var acts = new List<HintTag> { T(("type", "click"), ("x", "10"), ("y", "10")), T(("type", "look")), T(("type", "type"), ("text", "hi")) };
        var res = await ActionRunner.RunAsync(acts, null, IntPtr.Zero, null);
        Assert.Null(res.Stopped);
        Assert.True(res.Look);
        Assert.Equal(new[] { "Click at (10, 10)", "Type \"hi\"" }, res.HeldBack!);
        Assert.Contains("no current screenshot", res.HeldBackWhy);
    }

    [Fact]
    public async Task An_old_screenshot_holds_back_clicks_by_element_too()
    {
        var acts = new List<HintTag> { T(("type", "click"), ("element", "5")) };
        var res = await ActionRunner.RunAsync(acts, Map(DateTime.Now.AddMinutes(-2)), IntPtr.Zero, null);
        Assert.Single(res.HeldBack!);
        Assert.Contains("more than 90 seconds old", res.HeldBackWhy);
        Assert.Empty(res.Done);
    }

    [Fact]
    public async Task Waits_run_even_without_a_screenshot_then_the_aimed_step_is_held_back()
    {
        var acts = new List<HintTag> { T(("type", "wait"), ("ms", "20")), T(("type", "scroll"), ("x", "5"), ("y", "5")) };
        var res = await ActionRunner.RunAsync(acts, null, IntPtr.Zero, null);
        Assert.Equal(new[] { "Wait 20 ms" }, res.Done);
        Assert.Equal(new[] { "Scroll down at (5, 5)" }, res.HeldBack!);
    }

    [Fact]
    public async Task An_image_the_latest_screenshot_did_not_have_is_never_guessed()
    {
        var map = Map(regions: new() { new Rectangle(0, 0, 300, 200) });
        var acts = new List<HintTag> { T(("type", "wait"), ("ms", "1")), T(("type", "click"), ("x", "5"), ("y", "5"), ("image", "3")), T(("type", "key"), ("keys", "enter")) };
        var res = await ActionRunner.RunAsync(acts, map, IntPtr.Zero, null);
        Assert.Equal(2, res.HeldBack!.Count);
        Assert.Contains("image 3 wasn't in the latest screenshot", res.HeldBackWhy);
        Assert.Equal(new[] { "Wait 1 ms" }, res.Done);
    }

    [Fact]
    public async Task An_image_crop_that_was_not_sent_holds_back_the_click()
    {
        var res = await ActionRunner.RunAsync(new() { T(("type", "click"), ("x", "5"), ("y", "5"), ("image", "2")) }, Map(), IntPtr.Zero, null);
        Assert.Single(res.HeldBack!);
        Assert.Contains("image 2", res.HeldBackWhy);
    }

    [Fact]
    public async Task A_listed_element_that_is_gone_from_the_screen_is_not_clicked()
    {
        var old = ActionRunner.HitTest;
        ActionRunner.HitTest = _ => new() { ("Delete everything", ControlType.Button, new Rectangle(O + 500, O + 500, 120, 30)) };
        try
        {
            var acts = new List<HintTag> { T(("type", "click"), ("element", "5")), T(("type", "type"), ("text", "x")) };
            var res = await ActionRunner.RunAsync(acts, Map(), IntPtr.Zero, null);
            Assert.Equal(2, res.HeldBack!.Count);
            Assert.Contains("isn't there any more", res.HeldBackWhy);
            Assert.True(res.ForceLook);
            Assert.Empty(res.Done);
        }
        finally { ActionRunner.HitTest = old; }
    }

    [Fact]
    public async Task Typing_into_a_gone_element_is_held_back_before_its_click()
    {
        var old = ActionRunner.HitTest;
        ActionRunner.HitTest = _ => new() { ("Other", ControlType.Edit, new Rectangle(O + 900, O + 900, 10, 10)) };
        try
        {
            var res = await ActionRunner.RunAsync(new() { T(("type", "type"), ("element", "5"), ("text", "secret")) }, Map(), IntPtr.Zero, null);
            Assert.Single(res.HeldBack!);
            Assert.True(res.ForceLook);
        }
        finally { ActionRunner.HitTest = old; }
    }

    [Fact]
    public async Task Checks_do_not_need_a_screenshot_and_report_what_held()
    {
        var res = await WithReader(_ => Task.FromResult(S("Save As")), () =>
            ActionRunner.RunAsync(new() { T(("type", "check"), ("window", "Save As")), T(("type", "check"), ("element", "Save As")) }, null, IntPtr.Zero, null));
        Assert.Null(res.HeldBack);
        Assert.Null(res.CheckFailed);
        Assert.Equal(2, res.ChecksPassed!.Count);
    }

    [Fact]
    public async Task A_failed_check_stops_the_batch_and_keeps_the_checks_that_held()
    {
        var res = await WithReader(_ => Task.FromResult(S("Notepad")), () =>
            ActionRunner.RunAsync(new()
            {
                T(("type", "check"), ("window", "Notepad")), T(("type", "check"), ("window", "Save As"), ("timeout", "200")),
                T(("type", "wait"), ("ms", "1")),
            }, Map(), IntPtr.Zero, null));
        Assert.True(res.Look);
        Assert.Contains("Save As", res.CheckFailed);
        Assert.Equal(new[] { "window \"Notepad\"" }, res.ChecksPassed!);
        Assert.Empty(res.Done);     // the wait after the failed check never ran
    }

    [Fact]
    public async Task After_a_window_check_a_plain_drag_waits_for_a_fresh_look_but_a_wait_does_not()
    {
        var res = await WithReader(_ => Task.FromResult(S("Save As")), () =>
            ActionRunner.RunAsync(new()
            {
                T(("type", "check"), ("window", "Save As")), T(("type", "wait"), ("ms", "1")),
                T(("type", "drag"), ("x1", "1"), ("y1", "1"), ("x2", "50"), ("y2", "50")),
            }, Map(), IntPtr.Zero, null));
        Assert.True(res.HeldBack != null, $"stopped: {res.Stopped}; done: {string.Join(", ", res.Done)}");
        Assert.Equal(new[] { "Wait 1 ms" }, res.Done);
        Assert.Single(res.HeldBack!);
        Assert.True(res.ForceLook);
    }

    [Fact]
    public async Task Bringing_a_playground_forward_makes_the_old_screenshot_stale()
    {
        int focused = 0;
        var acts = new List<HintTag> { T(("type", "focus"), ("playground", "1")), T(("type", "click"), ("element", "5")) };
        var res = await ActionRunner.RunAsync(acts, Map(), IntPtr.Zero, null, _ => { focused++; return Task.FromResult<string?>(null); });
        Assert.Equal(1, focused);
        Assert.True(res.HeldBack != null, $"stopped: {res.Stopped}; done: {string.Join(", ", res.Done)}");
        Assert.Equal(new[] { "Bring playground 1 to the front" }, res.Done);
        Assert.Single(res.HeldBack!);
        Assert.Contains("different window came to the front", res.HeldBackWhy);
    }

    [Fact]
    public async Task A_playground_that_cannot_come_forward_is_reported_and_the_rest_runs()
    {
        var acts = new List<HintTag> { T(("type", "focus"), ("playground", "2")), T(("type", "wait"), ("ms", "1")) };
        var res = await ActionRunner.RunAsync(acts, Map(), IntPtr.Zero, null, _ => Task.FromResult<string?>("closed"));
        Assert.Equal(2, res.Done.Count);
        Assert.Contains("couldn't bring playground 2", res.Done[0]);
        Assert.Null(res.HeldBack);
        // and without any playground support at all
        var none = await ActionRunner.RunAsync(new() { T(("type", "focus"), ("playground", "1")) }, Map(), IntPtr.Zero, null);
        Assert.Contains("no playgrounds", Assert.Single(none.Done));
    }

    [Fact]
    public async Task Look_at_an_element_centres_the_next_view_on_it()
    {
        var res = await ActionRunner.RunAsync(new() { T(("type", "look"), ("element", "5")) }, Map(), IntPtr.Zero, null);
        Assert.True(res.Look);
        Assert.Equal(new System.Drawing.Point(O + 140, O + 115), res.LookAt);
        Assert.Empty(res.Done);
        Assert.False(res.ForceLook);
    }

    [Fact]
    public async Task Look_on_a_stale_screenshot_or_at_a_missing_element_has_no_centre()
    {
        var old = await ActionRunner.RunAsync(new() { T(("type", "look"), ("element", "5")) }, Map(DateTime.Now.AddMinutes(-5)), IntPtr.Zero, null);
        Assert.True(old.Look);
        Assert.Null(old.LookAt);
        var missing = await ActionRunner.RunAsync(new() { T(("type", "look"), ("element", "77")) }, Map(), IntPtr.Zero, null);
        Assert.True(missing.Look);
        Assert.Null(missing.LookAt);
        Assert.Null(missing.HeldBack);
    }

    [Fact]
    public async Task Look_force_and_monitor_are_passed_on()
    {
        var res = await ActionRunner.RunAsync(new() { T(("type", "look"), ("force", "true")), T(("type", "look"), ("monitor", "1")) }, Map(), IntPtr.Zero, null);
        Assert.True(res.ForceLook);
        Assert.Equal(1, res.LookMonitor);
        var bad = await ActionRunner.RunAsync(new() { T(("type", "look"), ("monitor", "99")) }, Map(), IntPtr.Zero, null);
        Assert.Null(bad.LookMonitor);
    }

    [Fact]
    public async Task Unknown_actions_are_skipped_and_reported()
    {
        var res = await ActionRunner.RunAsync(new() { T(("type", "teleport")), T(("type", "wait"), ("ms", "1")) }, Map(), IntPtr.Zero, null);
        Assert.Equal(new[] { "(skipped unknown action \"teleport\")", "Wait 1 ms" }, res.Done);
    }

    [Fact]
    public async Task Esc_during_a_wait_stops_with_what_was_done_before()
    {
        using var esc = new EscWatch();
        var run = ActionRunner.RunAsync(new() { T(("type", "wait"), ("ms", "10")), T(("type", "wait"), ("ms", "4000")), T(("type", "wait"), ("ms", "10")) },
                                        Map(), IntPtr.Zero, null, stop: esc);
        await Task.Delay(300);
        esc.Stop();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await run;
        Assert.True(sw.ElapsedMilliseconds < 1500);
        Assert.Equal("you pressed Esc", res.Stopped);
        Assert.Equal(new[] { "Wait 10 ms" }, res.Done);
    }

    [Fact]
    public async Task Waits_are_capped_at_five_seconds_and_negative_ones_are_instant()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = await ActionRunner.RunAsync(new() { T(("type", "wait"), ("ms", "-500")), T(("type", "wait"), ("ms", "abc")) }, Map(), IntPtr.Zero, null);
        Assert.Equal(2, res.Done.Count);
        Assert.InRange(sw.ElapsedMilliseconds, 400, 4900);   // "abc" is the 500 ms default, -500 is 0 (not the 5 s cap; a loaded test run is slow)
    }

    [Fact]
    public async Task Esc_during_a_check_stops_it_at_once()
    {
        using var esc = new EscWatch();
        var never = new TaskCompletionSource<Checks.State>();
        var res = await WithReader(_ => never.Task, async () =>
        {
            var run = ActionRunner.RunAsync(new() { T(("type", "check"), ("window", "x"), ("timeout", "10000")) }, Map(), IntPtr.Zero, null, stop: esc);
            await Task.Delay(200);
            esc.Stop();
            return await run.WaitAsync(TimeSpan.FromSeconds(2));
        });
        Assert.Equal("you pressed Esc", res.Stopped);
    }

    [Fact]
    public void Describe_reads_naturally()
    {
        Assert.Equal("Double-click element 4", ActionRunner.Describe(T(("type", "click"), ("element", "4"), ("count", "2"))));
        Assert.Equal("Right-click at (1, 2)", ActionRunner.Describe(T(("type", "click"), ("x", "1"), ("y", "2"), ("button", "right"))));
        Assert.Equal("Scroll up at (1, 2)", ActionRunner.Describe(T(("type", "scroll"), ("x", "1"), ("y", "2"), ("amount", "-3"))));
        Assert.Equal("Type \"a⏎b\"", ActionRunner.Describe(T(("type", "type"), ("text", "a\nb")), full: true));
        Assert.EndsWith("…\"", ActionRunner.Describe(T(("type", "type"), ("text", new string('x', 60)))));
        Assert.Equal("Look at monitor 2", ActionRunner.Describe(T(("type", "LOOK"), ("monitor", "2"))));
    }
}
