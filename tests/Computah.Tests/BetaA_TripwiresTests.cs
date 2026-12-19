using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Tripwires.TickAsync with a fake grab: masks, the two-checks rule, failures, blank frames, expiry and Disarm races.
[Collection("tripwires")]
public class BetaA_TripwiresTests
{
    const int W = 80, H = 80;   // 8x8 grid: 10x10-px cells

    static Bitmap Frame(params int[] blackCells)
    {
        var b = new Bitmap(W, H);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.White);
        g.FillRectangle(Brushes.SteelBlue, 0, 0, W, 4);   // never one flat colour (not blank)
        foreach (var c in blackCells) g.FillRectangle(Brushes.Black, c % 8 * 10 + 2, c / 8 * 10 + 2, 6, 6);
        return b;
    }

    static Bitmap BlankFrame() { var b = new Bitmap(W, H); using var g = Graphics.FromImage(b); g.Clear(Color.Black); return b; }

    sealed class Run : IDisposable
    {
        readonly Func<IntPtr, Rectangle, (Bitmap?, string?)> old = Tripwires.GrabImpl;
        public readonly Queue<Func<(Bitmap?, string?)>> Grabs = new();
        public readonly List<string> Said = new();
        public Tripwires.Wire Wire;

        public Run(HashSet<int>? mask = null, DateTime? expires = null)
        {
            Tripwires.Reset();
            Tripwires.GrabImpl = (_, _) => Grabs.Count > 0 ? Grabs.Dequeue()() : (Frame(), null);
            Wire = Tripwires.AddForTest(new Tripwires.Wire
            {
                Id = 4242, Window = Native.GetShellWindow(), Title = "Build", Order = "tell me", Expires = expires ?? DateTime.Now.AddHours(1),
                Baseline = Frame(), Mask = mask ?? new(), Notify = (_, t) => { lock (Said) Said.Add(t); },
            });
        }

        public void Then(params int[] cells) => Grabs.Enqueue(() => (Frame(cells), null));
        public void Fail(string why = "x") => Grabs.Enqueue(() => (null, why));
        public void Blank() => Grabs.Enqueue(() => (null, "blank"));
        public bool Armed => Tripwires.Armed.Any(w => w.Id == Wire.Id);

        public void Dispose() { Tripwires.GrabImpl = old; Tripwires.Reset(); }
    }

    [Fact]
    public void The_shell_window_is_usable_for_these_tests() => Assert.True(SecondMouse.Usable(Native.GetShellWindow()));

    [Fact]
    public async Task A_change_that_holds_on_two_checks_fires_once_and_disarms()
    {
        using var r = new Run();
        r.Then(10); r.Then(10); r.Then(10);
        await Tripwires.TickAsync();
        Assert.Empty(r.Said);
        await Tripwires.TickAsync();
        Assert.Contains("fired", Assert.Single(r.Said));
        Assert.False(r.Armed);
        await Tripwires.TickAsync();
        Assert.Single(r.Said);
    }

    [Fact]
    public async Task A_change_in_a_masked_cell_never_fires()
    {
        using var r = new Run(mask: new() { 10, 11 });
        for (int i = 0; i < 4; i++) { r.Then(10, 11); await Tripwires.TickAsync(); }
        Assert.Empty(r.Said);
        Assert.True(r.Armed);
    }

    [Fact]
    public async Task A_flicker_moving_between_cells_does_not_fire_and_one_that_goes_away_resets()
    {
        using var r = new Run();
        r.Then(1); await Tripwires.TickAsync();
        r.Then(20); await Tripwires.TickAsync();
        r.Then(); await Tripwires.TickAsync();     // back to the baseline
        r.Then(20); await Tripwires.TickAsync();   // only one sighting since the reset
        Assert.Empty(r.Said);
        Assert.True(r.Armed);
    }

    [Fact]
    public async Task Five_failures_in_a_row_stop_it_and_a_good_frame_resets_the_count()
    {
        using var r = new Run();
        for (int i = 0; i < Tripwires.MaxFailures - 1; i++) r.Fail();
        r.Then();
        for (int i = 0; i < Tripwires.MaxFailures - 1; i++) r.Fail();
        for (int i = 0; i < 2 * Tripwires.MaxFailures - 1; i++) await Tripwires.TickAsync();
        Assert.True(r.Armed);
        r.Fail("the window got smaller than the watched area");
        await Tripwires.TickAsync();
        Assert.False(r.Armed);
        Assert.Contains("stopped", Assert.Single(r.Said));
        Assert.Contains("got smaller", r.Said[0]);
    }

    [Fact]
    public async Task Blank_frames_are_skipped_not_failures()
    {
        using var r = new Run();
        for (int i = 0; i < Tripwires.MaxFailures + 2; i++) { r.Blank(); await Tripwires.TickAsync(); }
        Assert.True(r.Armed);
        Assert.Equal(0, r.Wire.Failures);
    }

    [Fact]
    public async Task An_expired_wire_ends_without_grabbing()
    {
        using var r = new Run(expires: DateTime.Now.AddSeconds(-1));
        int grabs = 0;
        Tripwires.GrabImpl = (_, _) => { grabs++; return (Frame(), null); };
        await Tripwires.TickAsync();
        Assert.Equal(0, grabs);
        Assert.Contains("expired", Assert.Single(r.Said));
    }

    [Fact]
    public async Task A_closed_window_ends_the_wire()
    {
        using var r = new Run();
        r.Wire.Window = new IntPtr(0x7FFFFFF0);   // not a window
        await Tripwires.TickAsync();
        Assert.Contains("closed", Assert.Single(r.Said));
    }

    [Fact]
    public async Task Disarming_while_a_grab_is_running_neither_fires_nor_throws()
    {
        using var r = new Run();
        r.Then(10); await Tripwires.TickAsync();          // pending: cell 10
        var release = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        Tripwires.GrabImpl = (_, _) => { entered.Set(); release.Wait(); return (Frame(10), null); };
        var tick = Task.Run(Tripwires.TickAsync);
        Assert.True(entered.Wait(3000));
        Assert.NotNull(Tripwires.Disarm(r.Wire.Id));
        release.Set();
        await tick;
        Assert.Empty(r.Said);                              // a disarmed wire never fires
        Assert.Null(Tripwires.Disarm(r.Wire.Id));          // twice: nothing left
    }

    [Fact]
    public async Task A_grab_that_throws_counts_as_a_failure()
    {
        using var r = new Run();
        Tripwires.GrabImpl = (_, _) => throw new InvalidOperationException("boom");
        await Tripwires.TickAsync();
        Assert.Equal(1, r.Wire.Failures);
        Assert.True(r.Armed);
        Assert.False(r.Wire.GrabPending);
    }

    [Fact]
    public async Task A_detached_session_is_no_longer_told_but_the_app_still_is()
    {
        using var r = new Run();
        r.Wire.SessionId = "s1";
        string? fired = null;
        Action<Tripwires.Wire, string> h = (_, t) => fired = t;
        Tripwires.Fired += h;
        try
        {
            Tripwires.Detach("s1");
            Assert.Null(r.Wire.Notify);
            r.Then(3); r.Then(3);
            await Tripwires.TickAsync();
            await Tripwires.TickAsync();
            Assert.Empty(r.Said);
            Assert.Contains("fired", fired);
        }
        finally { Tripwires.Fired -= h; }
    }

    [Fact]
    public async Task Arming_refuses_when_five_are_armed_or_the_window_is_not_visible()
    {
        Tripwires.Reset();
        try
        {
            var (none, why) = await Tripwires.ArmAsync(IntPtr.Zero, new Rectangle(0, 0, 100, 100), "o", "s", (_, _) => { });
            Assert.Null(none);
            Assert.Contains("isn't visible", why);
            for (int i = 0; i < Tripwires.MaxArmed; i++)
                Tripwires.AddForTest(new Tripwires.Wire { Id = 9000 + i, Window = Native.GetShellWindow(), Baseline = Frame(), Expires = DateTime.Now.AddHours(1) });
            var (full, why2) = await Tripwires.ArmAsync(Native.GetShellWindow(), new Rectangle(0, 0, 100, 100), "o", "s", (_, _) => { });
            Assert.Null(full);
            Assert.Contains("already armed", why2);
        }
        finally { Tripwires.Reset(); }
    }

    [Fact]
    public async Task Arming_masks_what_already_moves_and_refuses_an_area_that_all_moves()
    {
        Tripwires.Reset();
        var old = Tripwires.GrabImpl;
        try
        {
            var shell = Native.GetShellWindow();
            Assert.True(Native.GetWindowRect(shell, out var rc));
            var area = new Rectangle(rc.Left + 10, rc.Top + 10, W, H);
            int n = 0;
            Tripwires.GrabImpl = (_, a) => { Assert.Equal(new Size(W, H), a.Size); return (Frame(n++ % 2 == 0 ? new[] { 5 } : Array.Empty<int>()), null); };
            var (w, why) = await Tripwires.ArmAsync(shell, area, "  done  ", "s", (_, _) => { });
            Assert.True(w != null, why);
            Assert.Equal(new[] { 5 }, w!.Mask.ToArray());
            Assert.Equal("done", w.Order);
            Tripwires.Reset();

            Tripwires.GrabImpl = (_, _) => (Frame(n++ % 2 == 0 ? Enumerable.Range(0, 64).ToArray() : Array.Empty<int>()), null);
            var (all, why2) = await Tripwires.ArmAsync(shell, area, "o", "s", (_, _) => { });
            Assert.Null(all);
            Assert.Contains("keeps changing", why2);

            Tripwires.GrabImpl = (_, _) => (null, "blank");
            var (blank, why3) = await Tripwires.ArmAsync(shell, area, "o", "s", (_, _) => { });
            Assert.Null(blank);
            Assert.Contains("doesn't draw in the background", why3);

            var (tiny, why4) = await Tripwires.ArmAsync(shell, new Rectangle(rc.Left, rc.Top, 5, 50), "o", "s", (_, _) => { });
            Assert.Null(tiny);
            Assert.Contains("too small", why4);
        }
        finally { Tripwires.GrabImpl = old; Tripwires.Reset(); }
    }

    [Fact]
    public async Task Arming_twice_at_once_never_goes_over_the_limit()
    {
        Tripwires.Reset();
        var old = Tripwires.GrabImpl;
        try
        {
            var shell = Native.GetShellWindow();
            Native.GetWindowRect(shell, out var rc);
            Tripwires.GrabImpl = (_, _) => (Frame(), null);
            for (int i = 0; i < Tripwires.MaxArmed - 1; i++)
                Tripwires.AddForTest(new Tripwires.Wire { Id = 9100 + i, Window = shell, Baseline = Frame(), Expires = DateTime.Now.AddHours(1) });
            var area = new Rectangle(rc.Left + 10, rc.Top + 10, W, H);
            await Task.WhenAll(Tripwires.ArmAsync(shell, area, "a", "s", (_, _) => { }), Tripwires.ArmAsync(shell, area, "b", "s", (_, _) => { }));
            Assert.True(Tripwires.Armed.Count <= Tripwires.MaxArmed, $"{Tripwires.Armed.Count} armed");
        }
        finally { Tripwires.GrabImpl = old; Tripwires.Reset(); }
    }

    [Fact]
    public void Confirm_needs_an_overlap_with_the_previous_sighting()
    {
        Assert.False(Tripwires.Confirm(new[] { 1 }, new int[0]));
        Assert.False(Tripwires.Confirm(new int[0], new[] { 1 }));
        Assert.True(Tripwires.Confirm(new[] { 1, 2, 3 }, new[] { 3, 9 }));
    }
}
