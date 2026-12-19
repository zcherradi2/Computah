using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Assist;
using Xunit;
using WF = System.Windows.Forms;

namespace Computah.Tests;

/// "Imagine …" placeholders, the soft see-through holes over hints, and the taskbar check that keeps Computah from
/// minimizing the app it works in.
public class ImagineAndFocusTests
{
    static Dispatcher UiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        return ready.Task.Result;
    }

    [Theory]
    [InlineData("imagine a button here", true)]
    [InlineData("Imagine this page in dark mode", true)]
    [InlineData("  imagine: a login form", true)]
    [InlineData("\"imagine a toolbar\"", true)]
    [InlineData("can you imagine a button here", false)]   // a question about it, not the word that starts it
    [InlineData("imagined it already?", false)]
    [InlineData("draw an arrow here", false)]
    public void Imagine_is_the_messages_first_word(string text, bool asks) =>
        Assert.Equal(asks, BubbleWindow.AsksToImagine(text));

    [Fact]
    public void Hole_distance_is_negative_inside_and_grows_outside()
    {
        var r = new Rect(100, 100, 80, 40);
        Assert.True(BubbleWindow.RoundRectDistance(140, 120, r, 12) < -15);   // the middle
        Assert.InRange(BubbleWindow.RoundRectDistance(200, 120, r, 12), 19.9, 20.1);   // 20 to the right of the edge
        Assert.True(BubbleWindow.RoundRectDistance(100, 100, r, 12) > 0);    // a rounded corner's tip is outside
    }

    [Fact]
    public async Task The_placeholder_is_centred_on_where_they_pointed_and_never_takes_the_keyboard()
    {
        var ui = UiThread();
        var area = WF.Screen.PrimaryScreen!.WorkingArea;
        int x = area.X + area.Width / 2, y = area.Y + area.Height / 2;
        bool clickThrough = false;
        var (cx, cy, activated) = await ui.InvokeAsync(() =>
        {
            var w = new ImaginingWindow("imagine a button here", x, y);
            bool act = false;
            w.Activated += (_, _) => act = true;
            w.Show();
            var h = new WindowInteropHelper(w).Handle;
            Native.GetWindowRect(h, out var r);
            clickThrough = (GetWindowLongPtr(h, -20).ToInt64() & 0x20 /* WS_EX_TRANSPARENT */) != 0;
            w.Close();
            return ((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2, act);
        });
        Assert.True(clickThrough);   // unseen by the agent's screenshots, so the agent's clicks pass through it
        Assert.InRange(cx, x - 2, x + 2);
        Assert.InRange(cy, y - 2, y + 2);
        Assert.False(activated);
        ui.InvokeShutdown();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);

    [Fact]
    public void The_taskbar_is_known_by_its_window_not_the_element_list()
    {
        var s = WF.Screen.PrimaryScreen!;
        Assert.False(Native.IsTaskbarAt(s.WorkingArea.X + s.WorkingArea.Width / 2, s.WorkingArea.Y + s.WorkingArea.Height / 2) &&
                     Native.IsTaskbarAt(s.WorkingArea.X + 5, s.WorkingArea.Y + 5));   // not everywhere at once
        if (s.Bounds.Bottom > s.WorkingArea.Bottom)   // a taskbar at the bottom that doesn't auto-hide
            Assert.True(Native.IsTaskbarAt(s.Bounds.X + s.Bounds.Width / 2, s.Bounds.Bottom - 3));
    }
}
