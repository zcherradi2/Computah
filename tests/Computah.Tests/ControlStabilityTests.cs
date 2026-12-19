using System.Drawing;
using System.Reflection;
using System.Windows.Automation;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Stability of control before the beta (round 1 of the stability loop, 2026-12-15): a stopped control block that
/// left the session busy for good, risky clicks without their card when the element list wasn't ready, keys sent to
/// a closed or long-gone window, a locked screen, the second mouse borrowing input from someone still typing, and
/// the taskbar undo after "Show desktop". Like BetaA_ActionsTests, every batch here stops before any real input
/// (it swaps ActionRunner.HitTest, so it shares the "checks reader" collection).
[Collection("checks reader")]
public class ControlStabilityTests
{
    const int O = -30000;

    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr FindWindow(string cls, string? title);
    /// A real window that always exists and isn't Computah's.
    static IntPtr Taskbar() { var h = FindWindow("Shell_TrayWnd", null); Assert.NotEqual(IntPtr.Zero, h); return h; }

    static ScreenMap Map(DateTime? time = null, UiMap? elements = null)
    {
        var ctx = new CapturedContext
        {
            Time = time ?? DateTime.Now, Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "",
        };
        return new ScreenMap(ctx) { Elements = elements };
    }

    static T2 WithHitTest<T2>(Func<System.Windows.Point, List<(string, ControlType, Rectangle)>> hit, Func<T2> body)
    {
        var old = ActionRunner.HitTest;
        ActionRunner.HitTest = hit;
        try { return body(); }
        finally { ActionRunner.HitTest = old; }
    }

    // ---- risky clicks keep their card when the element list doesn't name the target ----

    [Fact]
    public void A_click_by_xy_with_no_element_list_asks_windows_what_it_clicks()
    {
        var why = WithHitTest(_ => new() { ("Send", ControlType.Text, Rectangle.Empty), ("Send message", ControlType.Button, Rectangle.Empty) },
            () => ActionSafety.Reasons(new() { T(("type", "click"), ("x", "500"), ("y", "400")) }, Map(), IntPtr.Zero));
        Assert.Contains(why, w => w.Contains("Send message"));
    }

    [Fact]
    public void A_click_outside_the_listed_elements_asks_windows_too()
    {
        var listed = new UiMap { Items = { new UiElement(5, "button", "Cancel", null, new Rectangle(O + 10, O + 10, 50, 20), true) } };
        var why = WithHitTest(_ => new() { ("Delete account", ControlType.Button, Rectangle.Empty) },
            () => ActionSafety.Reasons(new() { T(("type", "click"), ("x", "900"), ("y", "700")) }, Map(elements: listed), IntPtr.Zero));
        Assert.Contains(why, w => w.Contains("Delete account"));
    }

    [Fact]
    public void A_harmless_click_still_needs_no_card()
    {
        var why = WithHitTest(_ => new() { ("Bold", ControlType.Button, Rectangle.Empty) },
            () => ActionSafety.Reasons(new() { T(("type", "click"), ("x", "500"), ("y", "400")) }, Map(), IntPtr.Zero));
        Assert.Empty(why);
    }

    [Fact]
    public void A_hung_app_costs_the_name_lookup_300_ms_not_the_ui()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var name = WithHitTest(_ => { Thread.Sleep(3000); return new(); }, () => ActionSafety.NameAt(new System.Windows.Point(O, O), 300, out _));
        Assert.Null(name);
        Assert.InRange(sw.ElapsedMilliseconds, 250, 1500);
    }

    // ---- keys go only where they were meant ----

    [Fact]
    public async Task Keys_for_a_window_that_closed_wait_for_a_fresh_look()
    {
        var gone = (IntPtr)0x7ffffff0;   // no such window
        Assert.False(Native.IsWindow(gone));
        var res = await ActionRunner.RunAsync(new() { T(("type", "key"), ("keys", "f24")) }, Map(), gone, null);
        Assert.True(res.Look);
        Assert.Empty(res.Done);
        Assert.Contains("closed", res.HeldBackWhy);
    }

    [Fact]
    public async Task Keys_for_a_window_seen_long_ago_wait_for_a_fresh_look()
    {
        var res = await ActionRunner.RunAsync(new() { T(("type", "key"), ("keys", "f24")) }, Map(DateTime.Now.AddMinutes(-10)), Taskbar(), null);
        Assert.True(res.Look, $"stopped: {res.Stopped}; done: {string.Join(",", res.Done)}; why: {res.HeldBackWhy}");
        Assert.Empty(res.Done);
        Assert.Contains("5 minutes", res.HeldBackWhy);
    }

    [Fact]
    public void When_keys_wait_for_a_fresh_look()
    {
        Assert.Null(ActionRunner.KeyboardHoldBack(exists: true, own: false, TimeSpan.FromSeconds(100)));   // a slow model's step: goes ahead
        Assert.Contains("closed", ActionRunner.KeyboardHoldBack(false, false, TimeSpan.Zero));
        Assert.Contains("Computah's own", ActionRunner.KeyboardHoldBack(true, true, TimeSpan.Zero));
        Assert.Contains("5 minutes", ActionRunner.KeyboardHoldBack(true, false, TimeSpan.FromMinutes(6)));
    }

    [Fact]
    public async Task A_window_seen_just_now_counts_even_when_the_screenshot_is_old()
    {
        // the person left the screenshot out of their message: the window was seen now, the last screenshot is old;
        // a "look" first step never waits (only keys do), so nothing is sent here
        var res = await ActionRunner.RunAsync(new() { T(("type", "look")) }, Map(DateTime.Now.AddMinutes(-10)), (IntPtr)0x7ffffff0, null, targetSeen: DateTime.Now);
        Assert.Null(res.Stopped);
        Assert.Null(res.HeldBackWhy);
    }

    [Fact]
    public async Task A_look_or_check_first_leaves_the_window_in_front_where_it_is()
    {
        // the app the last steps opened (its taskbar button) stays in front: the window of an older screenshot isn't
        // brought back over it before the look, which then showed the app as gone
        var before = Native.GetForegroundWindow();
        var res = await ActionRunner.RunAsync(new() { T(("type", "look")) }, Map(), Taskbar(), null, targetSeen: DateTime.Now);
        Assert.Null(res.Stopped);
        Assert.Equal(before, Native.GetForegroundWindow());
    }

    [Fact]
    public async Task A_click_off_every_screen_waits_for_a_fresh_look()
    {
        // the map's monitor is far off every real one: the point is clamped nowhere, nothing moves
        var res = await ActionRunner.RunAsync(new() { T(("type", "click"), ("x", "500"), ("y", "400")) }, Map(), IntPtr.Zero, null);
        Assert.True(res.Look);
        Assert.Empty(res.Done);
        Assert.Contains("off every screen", res.HeldBackWhy);
        Assert.True(ActionRunner.OnAnyScreen(new System.Windows.Point(10, 10), new() { new Rectangle(0, 0, 100, 100) }));
        Assert.False(ActionRunner.OnAnyScreen(new System.Windows.Point(100, 10), new() { new Rectangle(0, 0, 100, 100) }));
        Assert.True(ActionRunner.OnAnyScreen(new System.Windows.Point(-50, 10), new() { new Rectangle(-1920, 0, 1920, 1080), new Rectangle(0, 0, 100, 100) }));
    }

    [Fact]
    public void A_click_that_cant_be_identified_in_time_gets_its_card()
    {
        var why = WithHitTest(_ => { Thread.Sleep(2000); return new(); },
            () => ActionSafety.Reasons(new() { T(("type", "click"), ("x", "500"), ("y", "400")) }, Map(), IntPtr.Zero));
        Assert.Contains(why, w => w.Contains("didn't say in time"));
    }

    [Fact]
    public void Twenty_unidentified_clicks_cost_the_ui_one_budget_not_twenty()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var clicks = Enumerable.Range(0, 20).Select(i => T(("type", "click"), ("x", (100 + i).ToString()), ("y", "400"))).ToList();
        WithHitTest(_ => { Thread.Sleep(2000); return new(); }, () => ActionSafety.Reasons(clicks, Map(), IntPtr.Zero));
        Assert.InRange(sw.ElapsedMilliseconds, 0, ActionSafety.NameLookupBudgetMs + 600);
    }

    [Fact]
    public void A_page_title_further_up_isnt_what_a_click_hits()
    {
        var why = WithHitTest(_ => new() { ("", ControlType.Pane, Rectangle.Empty), ("", ControlType.Group, Rectangle.Empty), ("", ControlType.Custom, Rectangle.Empty),
                                           ("Delete account - Settings", ControlType.Document, Rectangle.Empty) },
            () => ActionSafety.Reasons(new() { T(("type", "click"), ("x", "500"), ("y", "400")) }, Map(), IntPtr.Zero));
        Assert.Empty(why);
    }

    [Fact]
    public async Task On_a_locked_screen_nothing_runs_and_it_says_why()
    {
        var old = ActionRunner.InputReachable;
        ActionRunner.InputReachable = () => false;
        try
        {
            var res = await ActionRunner.RunAsync(new() { T(("type", "key"), ("keys", "f24")) }, Map(), IntPtr.Zero, null);
            Assert.Empty(res.Done);
            Assert.Contains("locked", res.Stopped);
            // waits and looks need no input: they still run
            var look = await ActionRunner.RunAsync(new() { T(("type", "wait"), ("ms", "0")) }, Map(), IntPtr.Zero, null);
            Assert.Null(look.Stopped);
        }
        finally { ActionRunner.InputReachable = old; }
    }

    [Fact]
    public void The_input_desktop_is_reachable_while_the_tests_run() => Assert.True(Native.InputDesktopReachable());

    [Fact]
    public void A_hung_or_missing_window_is_not_brought_forward() => Assert.False(Native.BringToFront(IntPtr.Zero));

    // ---- the taskbar undo ----

    [Fact]
    public void Show_desktop_minimizing_everything_is_not_undone()
    {
        IntPtr a = 1, b = 2;
        Assert.True(ActionRunner.AllWentDown(new() { a, b }, _ => true));            // everything went down: Show desktop
        Assert.False(ActionRunner.AllWentDown(new() { a, b }, h => h == a));        // only some: one app's toggle
        Assert.False(ActionRunner.AllWentDown(new(), _ => true));                    // nothing else open: the toggle
    }

    /// Seen on another PC: the chat stepped aside for the steps, Windows gave the focus to Notepad (behind Chrome in the
    /// screenshot), and the agent's one click on Notepad's taskbar button, meant to bring it forward, minimized it.
    [Fact]
    public void A_taskbar_click_on_an_app_that_only_came_forward_when_the_chat_stepped_aside_is_not_a_minimize()
    {
        var C = ActionRunner.TaskbarClick.Click; var S = ActionRunner.TaskbarClick.Skip; var M = ActionRunner.TaskbarClick.Minimize;
        // not the button of the app in front: clicked as it is
        Assert.Equal(C, ActionRunner.OwnTaskbarClick(ownButton: false, laterInput: false, seenInFront: false));
        // brought forward by the chat stepping aside, one click and nothing after: it's in front already, no click
        Assert.Equal(S, ActionRunner.OwnTaskbarClick(ownButton: true, laterInput: false, seenInFront: false));
        // brought forward to be used: no click either way
        Assert.Equal(S, ActionRunner.OwnTaskbarClick(ownButton: true, laterInput: true, seenInFront: true));
        Assert.Equal(S, ActionRunner.OwnTaskbarClick(ownButton: true, laterInput: true, seenInFront: false));
        // the agent saw it in front and clicked its button with nothing after: "minimize it" goes ahead
        Assert.Equal(M, ActionRunner.OwnTaskbarClick(ownButton: true, laterInput: false, seenInFront: true));
    }

    /// The same report after that fix: with Second mouse on, giving the mouse back also put "the person's window" back
    /// in front, but that was only what Windows picked when the chat hid (they were typing in the chat): it covered the
    /// Notepad the steps had just brought forward.
    [Fact]
    public void Second_mouse_gives_the_front_back_only_to_a_window_the_person_was_in()
    {
        Assert.False(ActionRunner.GivesFrontBack(askedFromChat: true, usable: true, anotherInFront: true));    // asked in the chat: the app stays
        Assert.True(ActionRunner.GivesFrontBack(askedFromChat: false, usable: true, anotherInFront: true));    // working in their app: given back
        Assert.False(ActionRunner.GivesFrontBack(askedFromChat: false, usable: false, anotherInFront: true));
        Assert.False(ActionRunner.GivesFrontBack(askedFromChat: false, usable: true, anotherInFront: false));
    }

    /// And with the person in another app (logs from that PC: Chrome, Visual Studio, Paint "given back the front" over the
    /// Notepad just opened): steps that switch apps leave the app they switched to in front.
    [Theory]
    [InlineData("alt+tab", true)]
    [InlineData("win", true)]
    [InlineData("win+3", true)]
    [InlineData("win+tab", true)]
    [InlineData("ctrl+c", false)]
    [InlineData("win+d", false)]
    [InlineData("tab", false)]
    [InlineData("alt+f4", false)]
    public void Keys_that_switch_apps_are_known(string keys, bool switches) => Assert.Equal(switches, ActionRunner.SwitchesApp(keys));

    /// The next report: the window brought back for borrowed steps was the last screenshot's (Chrome, the person's),
    /// not Notepad where the agent's steps had ended (checks passed, no screenshot): its keys went to Chrome.
    [Fact]
    public void Borrowed_steps_go_back_to_where_the_last_steps_ended_when_that_is_newer_than_the_screenshot()
    {
        IntPtr chrome = 11, notepad = 22;
        var shot = new DateTime(2026, 12, 16, 10, 31, 0);
        Assert.Equal(notepad, ActionRunner.WorkWindow(chrome, shot, notepad, shot.AddSeconds(5)));   // steps ended in Notepad after it
        Assert.Equal(chrome, ActionRunner.WorkWindow(chrome, shot, notepad, shot.AddSeconds(-5)));   // a newer screenshot wins
        Assert.Equal(notepad, ActionRunner.WorkWindow(IntPtr.Zero, null, notepad, shot));            // no screenshot yet
        Assert.Equal(chrome, ActionRunner.WorkWindow(chrome, shot, IntPtr.Zero, null));               // nothing newer known
    }

    // ---- checks, the phone, long sessions ----

    [Fact]
    public void A_check_never_borrows_a_read_of_another_kind()
    {
        var gone = T(("type", "check"), ("gone", "Saving"));
        var focused = T(("type", "check"), ("focused", "Name"));
        Assert.NotEqual(Checks.ReadKind(gone), Checks.ReadKind(focused));
        Assert.Equal(Checks.ReadKind(gone), Checks.ReadKind(T(("type", "check"), ("element", "OK"))));
    }

    [Theory]
    [InlineData("run", true)]
    [InlineData(" Run! ", true)]
    [InlineData("/run", true)]
    [InlineData("run it but change the name first", false)]
    [InlineData("don't run", false)]
    public void Only_run_approves_a_card_from_the_phone(string text, bool runs) => Assert.Equal(runs, BubbleWindow.IsRemoteRun(text));

    [Fact]
    public void One_api_client_per_provider_and_key()
    {
        var p = BuiltinProviders.All.First(x => x.BaseUrl != null);
        Assert.Same(BuiltinProviders.Client(p, "k1"), BuiltinProviders.Client(p, "k1"));
        Assert.NotSame(BuiltinProviders.Client(p, "k1"), BuiltinProviders.Client(p, "k2"));
    }

    // ---- Stop always frees the session ----

    [Fact]
    public async Task Stop_while_a_control_blocks_worker_thinks_leaves_the_session_free()
    {
        var done = new TaskCompletionSource<(bool before, bool after)>();
        var t = new Thread(() =>
        {
            BubbleWindow? w = null;
            try
            {
                var st = Settings.Load();
                w = new BubbleWindow(st, Agents.ById("claude") ?? Agents.Resolve(st)!) { Left = -4000, Top = -4000, ShowActivated = false };
                w.Record = new SessionRecord { AgentId = "claude", Name = "Block stop test" };
                w.Show();
                var bt = typeof(BubbleWindow);
                var blockType = bt.GetNestedType("ControlBlock", BindingFlags.NonPublic)!;
                var b = Activator.CreateInstance(blockType, nonPublic: true)!;
                blockType.GetField("Id")!.SetValue(b, "B1");
                blockType.GetField("Task")!.SetValue(b, "test");
                blockType.GetField("Context")!.SetValue(b, "");
                void Set(string f, object v) => bt.GetField(f, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(w, v);
                Set("block", b);
                Set("blockThinking", true);
                Set("acting", true);
                bool before = w.IsWorking;
                w.StopWork();
                done.SetResult((before, w.IsWorking));
            }
            catch (Exception ex) { done.TrySetException(ex); }
            finally { w?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        var (busy, after) = await done.Task;
        Assert.True(busy);
        Assert.False(after);
    }
}
