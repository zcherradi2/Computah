using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Point while you talk: rests of the pointer during hold-to-talk become places named in the message.
public class PointingTests
{
    static List<Pointing.Sample> Trace(params (int ms, int x, int y)[] pts) => pts.Select(p => new Pointing.Sample(p.ms, p.x, p.y)).ToList();

    /// The pointer resting at (x, y) from `from` to `to` ms, sampled every 15 ms with a little jitter.
    static IEnumerable<(int, int, int)> Rest(int from, int to, int x, int y)
    {
        for (int t = from, i = 0; t <= to; t += 15, i++) yield return (t, x + (i % 3) - 1, y + (i % 2) * 2);
    }

    static IEnumerable<(int, int, int)> Sweep(int from, int to, int x0, int y0, int x1, int y1)
    {
        int n = Math.Max(1, (to - from) / 15);
        for (int i = 1; i < n; i++) yield return (from + i * 15, x0 + (x1 - x0) * i / n, y0 + (y1 - y0) * i / n);
    }

    [Fact]
    public void Two_rests_with_a_move_between_are_two_places_in_order()
    {
        var t = Trace(Rest(0, 400, 100, 100).Concat(Sweep(400, 600, 100, 100, 600, 300)).Concat(Rest(600, 1200, 600, 300))
                      .Concat(Sweep(1200, 1400, 600, 300, 900, 700)).Concat(Rest(1400, 2000, 900, 700)).ToArray());
        var d = Pointing.Dwells(t, new Point(100, 100));   // the first rest is where the hotkey was pressed: left out
        Assert.Equal(2, d.Count);
        Assert.InRange(d[0].X, 595, 605); Assert.InRange(d[0].Y, 295, 305);
        Assert.InRange(d[1].X, 895, 905);
        Assert.InRange(d[0].Ms, 590, 700);
    }

    [Fact]
    public void A_fast_sweep_is_no_place_and_a_short_pause_neither()
    {
        var t = Trace(Sweep(0, 1500, 0, 0, 1500, 800).Concat(Rest(1500, 1700, 1500, 800)).Concat(Sweep(1700, 2500, 1500, 800, 0, 0)).ToArray());
        Assert.Empty(Pointing.Dwells(t, new Point(0, 0)));
    }

    [Fact]
    public void A_pointer_that_never_moved_from_the_press_says_nothing()
    {
        var t = Trace(Rest(0, 3000, 50, 50).ToArray());
        Assert.Empty(Pointing.Dwells(t, new Point(50, 50)));
        Assert.Single(Pointing.Dwells(t, null));
    }

    [Fact]
    public void Rests_close_together_are_one_place_and_there_are_at_most_six()
    {
        var parts = Enumerable.Empty<(int, int, int)>();
        int ms = 0;
        for (int i = 0; i < 10; i++) { parts = parts.Concat(Rest(ms, ms + 400, 100 + i * 100, 100)); ms += 415; }
        Assert.Equal(Pointing.Max, Pointing.Dwells(Trace(parts.ToArray()), null).Count);

        var close = Trace(Rest(0, 400, 100, 100).Concat(Rest(415, 900, 115, 112)).ToArray());   // moved 15 px: same place
        Assert.Single(Pointing.Dwells(close, null));
    }

    [Fact]
    public void Places_are_named_by_the_smallest_element_there_or_by_the_image_spot()
    {
        var map = new UiMap();
        map.Items.Add(new UiElement(3, "pane", "Sheet", null, new Rectangle(0, 0, 1000, 800), true));
        map.Items.Add(new UiElement(24, "text", "Total", null, new Rectangle(580, 290, 60, 20), true));
        var ctx = new CapturedContext { Monitor = new Rectangle(0, 0, 2000, 1000), FullW = 1000, FullH = 500, ElementsTask = Task.FromResult<UiMap?>(map) };
        var line = Pointing.Describe(new() { new(800, 600, 300), new(2300, 1500, 900), new(3000, 2500, 100) }, ctx, 4100)!;
        Assert.StartsWith("[Computah] While speaking (4.1 s)", line);
        Assert.Contains("1. at 0.8 s, element 24 \"Total\" (text)", line);
        Assert.Contains("2. at 2.3 s, (750, 450) on Image 1", line);
        Assert.Contains("3. at 3.0 s, a place on another monitor", line);
        Assert.Null(Pointing.Describe(new(), ctx, 1000));
    }

    [Fact]
    public void Sampling_like_the_hold_loop_keeps_rests_in_the_middle()
    {
        // 15 ms ticks: rest at A, move, rest 1 s at B, move, rest 1 s at C, move away, release
        var trace = new List<Pointing.Sample>();
        int ms = 0;
        void Tick(int x, int y) { if (Pointing.ShouldSample(trace, ms, x, y)) trace.Add(new(ms, x, y)); ms += 15; }
        for (int i = 0; i < 20; i++) Tick(10, 10);
        for (int i = 0; i < 10; i++) Tick(10 + i * 40, 10 + i * 20);
        for (int i = 0; i < 67; i++) Tick(400, 200);
        for (int i = 0; i < 10; i++) Tick(400 + i * 30, 200 + i * 30);
        for (int i = 0; i < 67; i++) Tick(700, 500);
        for (int i = 0; i < 10; i++) Tick(700 + i * 30, 500 - i * 30);
        var d = Pointing.Dwells(trace, new System.Drawing.Point(10, 10));
        Assert.Equal(2, d.Count);
        Assert.Equal(400, d[0].X);
        Assert.Equal(700, d[1].X);
    }
}
