using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using WF = System.Windows.Forms;

namespace Assist;

/// Resizing the bubble: the right edge sets its width, the bottom edge the conversation's height, the corner both.
/// The size is remembered for every bubble (settings.chatWidth / chatHeight); double-clicking the corner goes back to
/// the default (488 wide, a conversation that grows with its content up to 440).
public partial class BubbleWindow
{
    const double DefaultWidth = 488, DefaultChatMax = 440, MinWidth_ = 340, MinChat = 120;

    void InitResize()
    {
        var s = Settings.Load();
        if (s.ChatWidth is double w) Width = Math.Max(MinWidth_, w);
        if (s.ChatHeight is double h) { Scroller.MaxHeight = double.PositiveInfinity; Scroller.Height = Math.Max(MinChat, h); }

        GripRight.DragDelta += (_, e) => ResizeBy(e.HorizontalChange, 0);
        GripBottom.DragDelta += (_, e) => ResizeBy(0, e.VerticalChange);
        GripCorner.DragDelta += (_, e) => ResizeBy(e.HorizontalChange, e.VerticalChange);
        foreach (var t in new Thumb[] { GripRight, GripBottom, GripCorner }) t.DragCompleted += (_, _) => SaveSize();
        GripCorner.MouseDoubleClick += (_, e) =>
        {
            e.Handled = true;
            Width = DefaultWidth;
            Scroller.Height = double.NaN;
            Scroller.MaxHeight = DefaultChatMax;
            var st = Settings.Load(); st.ChatWidth = null; st.ChatHeight = null; st.Save();
        };
    }

    /// The work area of the bubble's screen, in DIPs.
    Size WorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var wa = hwnd != IntPtr.Zero ? WF.Screen.FromHandle(hwnd).WorkingArea : WF.Screen.PrimaryScreen!.WorkingArea;
        double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        return new Size(wa.Width / dpi, wa.Height / dpi);
    }

    void ResizeBy(double dx, double dy)
    {
        userMoved = true;   // the person placed it: no more following the pointer
        var wa = WorkArea();
        if (dx != 0) Width = Math.Clamp(Width + dx, MinWidth_, Math.Max(MinWidth_, wa.Width - 20));
        if (dy != 0 && Scroller.Visibility == Visibility.Visible)   // no conversation yet: only the composer, nothing to make taller
        {
            // from now on the conversation has this height (not "grow up to"), so dragging always shows a change
            double now = double.IsNaN(Scroller.Height) ? Scroller.ActualHeight : Scroller.Height;
            double max = Math.Max(MinChat, wa.Height - (ActualHeight - Scroller.ActualHeight) - 20);
            Scroller.MaxHeight = double.PositiveInfinity;
            Scroller.Height = Math.Clamp(now + dy, MinChat, max);
        }
    }

    void SaveSize()
    {
        var s = Settings.Load();
        s.ChatWidth = Math.Abs(Width - DefaultWidth) < 1 ? null : Math.Round(Width);
        s.ChatHeight = double.IsNaN(Scroller.Height) ? null : Math.Round(Scroller.Height);
        s.Save();
    }
}
