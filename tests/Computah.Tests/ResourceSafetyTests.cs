using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("tripwires")]
public class ResourceSafetyTests
{
    [Fact]
    public void Discarding_a_screenshot_frees_its_frame_and_a_late_frame_is_never_kept()
    {
        var c = new CapturedContext { Frame = new Bitmap(10, 10) };
        var f = c.Frame;
        c.DiscardScreenshot();
        Assert.Null(c.Frame);
        Assert.Throws<ArgumentException>(() => f.Width);          // disposed
        Assert.True(c.FrameDropped);                               // a frame still being encoded won't be stored
    }

    [Fact]
    public async Task A_window_that_never_answers_cannot_stop_a_tripwire_from_expiring()
    {
        Tripwires.Reset();
        var hang = new ManualResetEventSlim();
        var old = Tripwires.GrabImpl;
        Tripwires.GrabImpl = (_, _) => { hang.Wait(); return (null, "x"); };
        try
        {
            string? said = null;
            // a real, visible window: this process has none, so use the desktop's shell window
            var shell = Native.GetShellWindow();
            var w = Tripwires.AddForTest(new Tripwires.Wire { Id = 99, Window = shell, Order = "o", Expires = DateTime.Now.AddHours(1), Baseline = new Bitmap(8, 8), Notify = (_, t) => said = t });
            var first = Task.Run(Tripwires.TickAsync);                         // grabs, hangs, times out after 5 s
            Assert.True(await Task.WhenAny(first, Task.Delay(9000)) == first);   // the check itself never hangs
            w.Expires = DateTime.Now.AddSeconds(-1);
            await Tripwires.TickAsync();                                       // its grab is still stuck: expiry still works
            Assert.Contains("expired", said);
            Assert.Empty(Tripwires.Armed);
        }
        finally { hang.Set(); Tripwires.GrabImpl = old; Tripwires.Reset(); }
    }

    [Fact]
    public async Task Esc_completes_the_pressed_signal()
    {
        using var esc = new EscWatch();
        Assert.False(esc.PressedTask.IsCompleted);
        esc.Stop();
        await esc.PressedTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(esc.Pressed);
    }
}
