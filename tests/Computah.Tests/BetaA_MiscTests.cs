using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// SecondMouse outcome classification and ShellJob.UnderVisible edge cases.
public class BetaA_MiscTests
{
    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    [Fact]
    public async Task An_element_without_a_window_is_never_touched_in_the_background()
    {
        var r = await SecondMouse.TryAsync(new UiElement(1, "button", "Pay", null, new Rectangle(0, 0, 10, 10), true, Window: 0), "click", T(("type", "click")));
        Assert.Equal(SecondMouse.Outcome.NotRun, r.Outcome);
    }

    [Fact]
    public async Task A_slow_step_is_unknown_and_says_how_long_it_waited()
    {
        var r = await SecondMouse.TryAsync(() => { Thread.Sleep(2500); return new SecondMouse.Result(SecondMouse.Outcome.Done, null); }, 2000);
        Assert.Equal(SecondMouse.Outcome.Unknown, r.Outcome);
        Assert.Contains("2 s", r.Why);
    }

    [Fact]
    public async Task NotRun_and_its_reason_pass_through_unchanged()
    {
        var r = await SecondMouse.TryAsync(() => new SecondMouse.Result(SecondMouse.Outcome.NotRun, "rich fields need the real keyboard"), 1000);
        Assert.Equal((SecondMouse.Outcome.NotRun, "rich fields need the real keyboard"), (r.Outcome, r.Why));
    }

    [Fact]
    public void Usable_refuses_null_and_dead_handles()
    {
        Assert.False(SecondMouse.Usable(IntPtr.Zero));
        Assert.False(SecondMouse.Usable(new IntPtr(0x7FFFFFF0)));
        Assert.Null(SecondMouse.CaptureWindow(IntPtr.Zero));
    }

    [Fact]
    public void A_process_outside_the_job_is_never_spared_by_the_walk()
    {
        var parents = new Dictionary<int, int> { [5] = 4, [4] = 1 };
        Assert.False(ShellJob.UnderVisible(5, parents, new HashSet<int> { 5 }, new HashSet<int>()));
    }

    [Fact]
    public void A_visible_ancestor_deep_in_the_job_spares_its_descendants()
    {
        var parents = new Dictionary<int, int> { [50] = 40, [40] = 30, [30] = 20, [20] = 10, [10] = 1 };
        var job = new HashSet<int> { 50, 40, 30, 20, 10 };
        Assert.True(ShellJob.UnderVisible(50, parents, new HashSet<int> { 10 }, job));
        Assert.False(ShellJob.UnderVisible(50, parents, new HashSet<int> { 1 }, job));        // the visible one is outside
        Assert.False(ShellJob.UnderVisible(50, new Dictionary<int, int>(), new HashSet<int> { 10 }, job));   // unknown parents
    }

    [Fact]
    public void A_self_parented_process_ends_the_walk()
    {
        var job = new HashSet<int> { 7 };
        Assert.False(ShellJob.UnderVisible(7, new Dictionary<int, int> { [7] = 7 }, new HashSet<int>(), job));
        Assert.True(ShellJob.UnderVisible(7, new Dictionary<int, int> { [7] = 7 }, new HashSet<int> { 7 }, job));
    }
}
