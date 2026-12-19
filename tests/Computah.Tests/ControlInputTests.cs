using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Stability of control, round 3 (2026-12-15): what's typed and pressed, where it aims, and what the model writes.
/// Every batch here stops before any real input (unknown keys, a stubbed elevated app, aims off the screenshot); it
/// swaps ActionRunner's statics, so it shares the "checks reader" collection.
[Collection("checks reader")]
public class ControlInputTests
{
    const int O = -30000;

    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    static ScreenMap Map() => new(new CapturedContext
    {
        Time = DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
        ProcessName = "x", WindowTitle = "x", ProcessPath = "",
    });

    static async Task<ActionRunner.Result> Run(List<HintTag> acts, Func<IntPtr, bool>? elevated = null)
    {
        var oldE = ActionRunner.ElevationBlocks;
        var oldR = ActionRunner.InputReachable;
        ActionRunner.ElevationBlocks = elevated ?? (_ => false);
        ActionRunner.InputReachable = () => true;
        try { return await ActionRunner.RunAsync(acts, Map(), IntPtr.Zero, null); }
        finally { ActionRunner.ElevationBlocks = oldE; ActionRunner.InputReachable = oldR; }
    }

    // ---- typing ----

    [Fact]
    public void A_line_break_split_across_chunks_is_one_enter()
    {
        var chunks = ActionRunner.TypeChunks(new string('x', 11) + "\r\n" + "yes\rno");
        var all = string.Concat(chunks);
        Assert.DoesNotContain('\r', all);
        Assert.Equal(2, all.Count(c => c == '\n'));
        Assert.Equal(new string('x', 11) + "\nyes\nno", all);
    }

    [Fact]
    public void An_emoji_is_never_cut_in_half()
    {
        var chunks = ActionRunner.TypeChunks(new string('x', 11) + "😀" + "z" + new string('y', 30) + "👍🏽");
        Assert.All(chunks, c => Assert.False(char.IsHighSurrogate(c[^1]), "a chunk ends half-way through a character"));
        Assert.Equal(new string('x', 11) + "😀" + "z" + new string('y', 30) + "👍🏽", string.Concat(chunks));
    }

    // ---- keys ----

    [Fact]
    public void Key_combos_are_read_whole_or_not_at_all()
    {
        Assert.Equal(new[] { 0x11, 0x10, 'S' }, Native.ParseCombo("ctrl+shift+s")!);
        Assert.True(Native.ParseCombo("ctrl++")!.Count >= 2);                  // Ctrl and the plus key (with Shift where it needs it), not Ctrl alone
        Assert.Equal(Native.ParseCombo("ctrl+plus"), Native.ParseCombo("ctrl++"));
        Assert.Null(Native.ParseCombo("ctrl+shift+"));                          // unfinished: never Ctrl+Shift alone
        Assert.Null(Native.ParseCombo("ctrl+frobnicate"));
        Assert.Null(Native.ParseCombo(""));
        Assert.NotNull(Native.ParseCombo("ctrl+/"));
        Assert.NotNull(Native.ParseCombo("+"));
        Assert.Equal(new[] { 0x63 }, Native.ParseCombo("numpad3")!);
        Assert.Equal(new[] { 0x14 }, Native.ParseCombo("CapsLock")!);
        Assert.Equal(new[] { 0x74 }, Native.ParseCombo("F5")!);
    }

    [Fact]
    public async Task An_unknown_key_stops_the_batch_before_anything_after_it()
    {
        var res = await Run(new() { T(("type", "key"), ("keys", "ctrl+frobnicate")), T(("type", "key"), ("keys", "f24")) });
        Assert.Empty(res.Done);
        Assert.Contains("isn't a key combination", res.HeldBackWhy);
        Assert.Equal(2, res.HeldBack!.Count);
    }

    [Fact]
    public async Task An_app_running_as_administrator_is_said_not_pretended()
    {
        var res = await Run(new() { T(("type", "key"), ("keys", "f24")) }, elevated: _ => true);
        Assert.Empty(res.Done);
        Assert.Contains("administrator", res.Stopped);
    }

    [Fact]
    public void Computahs_own_windows_and_no_window_are_never_elevated_targets()
    {
        Assert.False(Native.InputBlockedByElevation(IntPtr.Zero));
        Assert.False(Native.InputBlockedByElevation((IntPtr)0x7ffffff0));
    }

    // ---- where it aims ----

    [Fact]
    public void An_aim_needs_usable_coordinates_inside_the_screenshot()
    {
        var map = Map();
        var mons = new List<Rectangle> { map.Monitor };
        Assert.Contains("no usable x/y", ActionRunner.AimProblem(T(("type", "click"), ("x", "abc"), ("y", "4")), map, mons));
        Assert.Contains("no usable x/y", ActionRunner.AimProblem(T(("type", "click")), map, mons));
        Assert.Contains("x2/y2", ActionRunner.AimProblem(T(("type", "drag"), ("x1", "1"), ("y1", "1")), map, mons));
        Assert.Contains("outside the screenshot", ActionRunner.AimProblem(T(("type", "click"), ("x", "-40"), ("y", "4")), map, mons));
        Assert.Contains("outside the screenshot", ActionRunner.AimProblem(T(("type", "click"), ("x", "2500"), ("y", "4")), map, mons));
        Assert.Null(ActionRunner.AimProblem(T(("type", "click"), ("x", "100"), ("y", "100")), map, mons));
        // the very edge (a scrollbar, a corner): a pixel or two past it is the edge, not a fresh look ten times over
        Assert.Null(ActionRunner.AimProblem(T(("type", "click"), ("x", "1920"), ("y", "1081")), map, mons));
        Assert.Contains("monitors changed", ActionRunner.AimProblem(T(("type", "click"), ("x", "100"), ("y", "100")), map, new() { new Rectangle(0, 0, 1920, 1080) }));
    }

    [Fact]
    public async Task A_click_with_no_usable_coordinates_is_held_back_not_skipped()
    {
        var res = await Run(new() { T(("type", "click"), ("x", "'10'")), T(("type", "type"), ("text", "hello")) });
        Assert.Empty(res.Done);
        Assert.Contains("no usable", res.HeldBackWhy);
    }

    [Theory]
    [InlineData("-2.5", -3)]
    [InlineData(" -2 ", -2)]
    [InlineData("4", 4)]
    [InlineData("100", 30)]
    [InlineData(null, 3)]
    [InlineData("lots", 3)]
    public void Scroll_amounts_keep_their_direction(string? raw, int notches) => Assert.Equal(notches, ActionRunner.ScrollAmount(raw));

    // ---- what the model writes ----

    [Fact]
    public void An_unclosed_code_block_that_hid_actions_is_noticed()
    {
        Assert.True(HintFilter.UnclosedFenceHidesActions("Clicking it:\n```\n<action type=\"click\" element=\"5\"/>"));
        Assert.False(HintFilter.UnclosedFenceHidesActions("Example:\n```\n<action type=\"click\" element=\"5\"/>\n```\nDone."));
        Assert.False(HintFilter.UnclosedFenceHidesActions("```python\nprint(1)"));
        Assert.False(HintFilter.UnclosedFenceHidesActions("<action type=\"click\" element=\"5\"/>"));
    }
}
