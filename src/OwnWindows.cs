using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace Assist;

/// Computah's own windows (bubbles, cards, the button, hints, popups) and screen capture.
/// Normally they never appear in screenshots or screen recordings: they'd send other sessions' chats to the model and
/// be mistaken for targets. With "visible in screen recordings" on (for demos, OBS, Teams sharing) they show in
/// recordings, and are left out only for the instant Computah grabs its own screenshot (a brief blink in the video).
static class OwnWindows
{
    /// Mirrors Settings.VisibleInRecordings (set at start and whenever it changes).
    public static volatile bool VisibleInRecordings;

    /// Applies the current mode to a window as it loads.
    public static void OnLoaded(Window w)
    {
        if (w is MockupWindow or LiveMockupWindow or CanvasWindow) return;   // mockups and canvases are meant to be seen, by the agent too
        var h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero) Native.SetCaptureExcluded(h, !VisibleInRecordings);
    }

    /// Turns the mode on or off for every open window too.
    public static void SetVisible(bool visible)
    {
        VisibleInRecordings = visible;
        OnUi(() => SetAll(!visible));
    }

    /// Takes a screenshot with Computah's windows left out, whatever the mode.
    public static T Grab<T>(Func<T> grab)
    {
        if (!VisibleInRecordings) return grab();
        OnUi(() => SetAll(true));
        try { Thread.Sleep(Settle); return grab(); }
        finally { if (VisibleInRecordings) OnUi(() => SetAll(false)); }
    }

    public static async Task<T> GrabAsync<T>(Func<T> grab)
    {
        if (!VisibleInRecordings) return grab();
        OnUi(() => SetAll(true));
        try { await Task.Delay(Settle); return grab(); }
        finally { if (VisibleInRecordings) OnUi(() => SetAll(false)); }
    }

    const int Settle = 70; // the compositor applies the change on its next frame(s)

    static void SetAll(bool excluded)
    {
        foreach (var w in Application.Current?.Windows.OfType<Window>() ?? Enumerable.Empty<Window>())
        {
            if (w is MockupWindow or LiveMockupWindow or CanvasWindow) continue;
            var h = new WindowInteropHelper(w).Handle;
            if (h != IntPtr.Zero) Native.SetCaptureExcluded(h, excluded);
        }
    }

    static void OnUi(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a();
        else d.Invoke(a);
    }
}
