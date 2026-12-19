using System.IO;
using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Stability of control, round 4 (2026-12-15): keys on other keyboard layouts, drags to another monitor, the browser
/// tool's guards, waits with a deadline, one session at a time on the real input. Nothing here sends real input.
[Collection("checks reader")]
public class ControlRound4Tests
{
    const int O = -30000;

    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    static T2 WithLayout<T2>(Dictionary<char, short> keys, Func<T2> body)
    {
        var old = Native.ScanChar;
        Native.ScanChar = c => keys.TryGetValue(c, out var r) ? r : (short)-1;
        try { return body(); }
        finally { Native.ScanChar = old; }
    }

    // a German-like layout: "@" is AltGr+Q (Ctrl+Alt, shift state 6), "?" is Shift+ß (0xDB), "-" is a plain key (0xBD)
    static readonly Dictionary<char, short> German = new() { ['@'] = 0x0651, ['?'] = 0x01DB, ['-'] = 0x00BD, ['+'] = 0x00BB };

    [Fact]
    public void A_character_that_needs_AltGr_is_unknown_never_the_wrong_key()
    {
        // pressing ctrl+Q for "ctrl+@" would quit the app
        Assert.Null(WithLayout(German, () => Native.ParseCombo("ctrl+@")));
    }

    [Fact]
    public void A_character_that_needs_Shift_brings_Shift()
    {
        Assert.Equal(new[] { 0x11, 0x10, 0xDB }, WithLayout(German, () => Native.ParseCombo("ctrl+?"))!);
        Assert.Equal(new[] { 0x11, 0x10, 0xDB }, WithLayout(German, () => Native.ParseCombo("ctrl+shift+?"))!);   // Shift once
        Assert.Equal(new[] { 0x11, 0xBD }, WithLayout(German, () => Native.ParseCombo("ctrl+-"))!);
        Assert.Equal(new[] { 0x11, 0xBB }, WithLayout(German, () => Native.ParseCombo("ctrl++"))!);
        // the zoom key on any layout: never Ctrl+Shift+= (superscript in Word), even where "+" takes Shift
        var us = new Dictionary<char, short> { ['+'] = 0x01BB, ['='] = 0x00BB };
        Assert.Equal(new[] { 0x11, 0xBB }, WithLayout(us, () => Native.ParseCombo("ctrl+plus"))!);
        Assert.Equal(new[] { 0x11, 0xBB }, WithLayout(us, () => Native.ParseCombo("ctrl++"))!);
    }

    [Fact]
    public void A_letter_outside_ascii_is_asked_of_the_layout_not_taken_as_a_key_code()
    {
        Assert.Null(WithLayout(German, () => Native.ParseCombo("ctrl+é")));                         // not on this layout
        Assert.Equal(new[] { 0x11, 0xBA }, WithLayout(new() { ['é'] = 0x00BA }, () => Native.ParseCombo("ctrl+é"))!);
    }

    [Fact]
    public void A_drag_may_end_on_another_monitor_but_starts_on_the_screenshot()
    {
        var map = new ScreenMap(new CapturedContext
        {
            Time = DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "",
        });
        var mons = new List<Rectangle> { map.Monitor, new(O + 1920, O, 1920, 1080) };
        Assert.Null(ActionRunner.AimProblem(T(("type", "drag"), ("x1", "100"), ("y1", "100"), ("x2", "2500"), ("y2", "300")), map, mons));
        Assert.Contains("outside the screenshot", ActionRunner.AimProblem(T(("type", "drag"), ("x1", "2500"), ("y1", "100"), ("x2", "100"), ("y2", "300")), map, mons));
        Assert.Contains("off every screen", ActionRunner.AimProblem(T(("type", "drag"), ("x1", "100"), ("y1", "100"), ("x2", "9000"), ("y2", "300")), map, mons));
    }

    // ---- the browser tool ----

    [Theory]
    [InlineData("button \"Send\"", true)]
    [InlineData("a \"Place order\"", true)]
    [InlineData("button \"Bold\"", false)]
    public void Outward_clicks_in_the_browser_are_the_same_words_as_on_screen(string what, bool outward) => Assert.Equal(outward, ActionSafety.IsOutward(what));

    [Fact]
    public void Without_a_card_only_a_chromium_app_with_its_profile_may_be_launched()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cz-electron-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "resources"));
        File.WriteAllText(Path.Combine(dir, "resources", "app.asar"), "");
        var exe = Path.Combine(dir, "App.exe");
        try
        {
            Assert.Null(BrowserTool.LaunchRefused(exe, null));
            Assert.Null(BrowserTool.LaunchRefused(exe, "--user-data-dir=C:\\profiles\\second"));
            Assert.Null(BrowserTool.LaunchRefused(exe, "--user-data-dir=\"C:\\my profiles\\second\""));
            Assert.NotNull(BrowserTool.LaunchRefused(exe, "--renderer-cmd-prefix=\"cmd /c calc\""));
            Assert.NotNull(BrowserTool.LaunchRefused(exe, "--user-data-dir=C:\\x --inspect=9229"));
            Assert.NotNull(BrowserTool.LaunchRefused(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "-c calc"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Launch_through_the_built_in_agent_asks_like_a_command()
    {
        string? asked = null;
        var input = System.Text.Json.JsonSerializer.SerializeToElement(new { action = "launch", path = @"C:\Windows\System32\notepad.exe", args = "x.txt" });
        var (text, _, failed) = await BrowserTool.Run(input, (title, detail, isLaunch) =>
        {
            asked = title + " " + detail + (isLaunch ? " (launch)" : "");
            return Task.FromResult<string?>("The user did not allow it.");
        });
        Assert.True(failed);
        Assert.Contains("did not allow", text);
        Assert.Contains("notepad.exe\" x.txt (launch)", asked);   // the path quoted: one with spaces stays whole
    }

    // ---- waits and the input gate ----

    [Fact]
    public async Task A_step_that_never_answers_ends_at_its_deadline()
    {
        using var esc = new EscWatch();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var why = await ActionRunner.WithDeadline(new TaskCompletionSource<string?>().Task, esc, 300);
        Assert.Contains("didn't answer", why);
        Assert.InRange(sw.ElapsedMilliseconds, 250, 3000);
        esc.Stop();
        Assert.Equal("you pressed Esc", await ActionRunner.WithDeadline(new TaskCompletionSource<string?>().Task, esc, 5000));
    }

    [Fact]
    public void The_real_input_is_for_one_session_at_a_time() => Assert.Equal(1, ActionRunner.InputGate.CurrentCount);

    [Fact]
    public async Task A_screenshot_from_before_another_sessions_steps_is_stale()
    {
        var map = new ScreenMap(new CapturedContext
        {
            Time = DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "",
        });
        ActionRunner.InputDone();   // another session's steps ended after this screenshot
        var res = await ActionRunner.RunAsync(new() { T(("type", "click"), ("x", "100"), ("y", "100")) }, map, IntPtr.Zero, null);
        Assert.Empty(res.Done);
        Assert.Contains("another session's", res.HeldBackWhy);
    }

    [Fact]
    public void A_screenshots_epoch_is_its_captures_not_when_it_was_sent()
    {
        // a hotkey capture, another session acting while the person types, then Send: the map is made late
        var ctx = new CapturedContext
        {
            Time = DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "",
        };
        ActionRunner.InputDone();
        Assert.NotEqual(ActionRunner.InputEpoch, new ScreenMap(ctx).InputEpoch);
        Assert.Equal(ctx.InputEpoch, new ScreenMap(ctx).InputEpoch);
    }

    [Theory]
    [InlineData("click", true)]
    [InlineData("type", true)]
    [InlineData("key", true)]
    [InlineData("look", false)]
    [InlineData("wait", false)]
    [InlineData("check", false)]
    [InlineData("tripwire", false)]
    public void Only_real_clicks_and_keys_make_screenshots_stale(string type, bool sends) => Assert.Equal(sends, ActionRunner.SendsInput(T(("type", type))));

    [Fact]
    public void A_lone_plus_is_the_character_and_with_a_modifier_the_key()
    {
        var us = new Dictionary<char, short> { ['+'] = 0x01BB, ['-'] = 0x00BD };
        Assert.Equal(new[] { 0x10, 0xBB }, WithLayout(us, () => Native.ParseCombo("+"))!);     // "+", not "=" (Calculator's equals)
        Assert.Equal(new[] { 0x10, 0xBB }, WithLayout(us, () => Native.ParseCombo("plus"))!);
        Assert.Equal(new[] { 0xBD }, WithLayout(us, () => Native.ParseCombo("-"))!);
        Assert.Equal(new[] { 0x11, 0xBB }, WithLayout(us, () => Native.ParseCombo("ctrl+plus"))!);
    }

    [Fact]
    public void Keys_never_aim_at_no_window()
    {
        Assert.False(ActionRunner.TakesKeys(IntPtr.Zero));
    }
}
