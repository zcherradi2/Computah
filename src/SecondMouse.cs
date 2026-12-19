using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Condition = System.Windows.Automation.Condition;

namespace Assist;

/// "Second mouse" (beta, settings.secondMouse): the agent works beside the user instead of taking their mouse.
/// - Clicks, typing and scrolling aimed at an element (element="N") go through Windows UI Automation: the control is
///   invoked / toggled / selected / given its text / scrolled directly, without moving the real pointer or changing
///   which window is in front. A ghost pointer shows where the agent is acting.
/// - Anything else (x/y clicks, drags, key presses, or an element that doesn't support it) briefly BORROWS the real
///   mouse and keyboard: it waits until the user pauses, brings the agent's window to the front, acts, then puts the
///   pointer and the user's window back.
/// - The agent's window is shown to it even when it's behind the user's (Capture: PrintWindow over the screenshot).
static class SecondMouse
{
    // ---------- acting through UI Automation ----------

    /// Whether a background step happened: Done; NotRun (refused before touching the app: falling back to the real
    /// mouse is safe); Unknown (the app was told to act but didn't confirm: slow, or an error afterwards). Unknown must
    /// never be retried with the real mouse: that could click Pay or Send twice.
    public enum Outcome { Done, NotRun, Unknown }
    public sealed record Result(Outcome Outcome, string? Why);

    public const int TimeoutMs = 4000;

    /// Does the step in the background (see Outcome).
    public static Task<Result> TryAsync(UiElement el, string type, HintTag a)
    {
        if (el.Window == 0) return Task.FromResult(new Result(Outcome.NotRun, "no window for that element"));
        // A click whose handler opens a modal dialog (WinForms ShowDialog, MessageBox) doesn't return until that dialog
        // closes: the UI Automation call blocks. Windows disables the owner window while a modal dialog is up, so that
        // is the sign the click went through.
        var top = new IntPtr(el.Window);
        bool enabledBefore = IsWindowEnabled(top);
        return TryAsync(() => Act(el, type, a), TimeoutMs, () => enabledBefore && IsWindow(top) && !IsWindowEnabled(top));
    }

    /// modalOpened: true once the step's window is blocked by a dialog the step opened (the step is then done, though
    /// the call hasn't returned).
    internal static async Task<Result> TryAsync(Func<Result> act, int timeoutMs, Func<bool>? modalOpened = null)
    {
        // its own thread, not the pool: a call blocked behind a dialog can stay blocked for as long as the dialog is open
        var tcs = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.TrySetResult(act()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }) { IsBackground = true, Name = "second mouse step" };
        t.Start();
        var work = tcs.Task;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!work.IsCompleted && sw.ElapsedMilliseconds < timeoutMs)
        {
            await Task.WhenAny(work, Task.Delay(100));
            if (!work.IsCompleted && modalOpened != null && sw.ElapsedMilliseconds >= 200)
            {
                bool opened;
                try { opened = modalOpened(); } catch { opened = false; }
                if (opened) return new Result(Outcome.Done, "it opened a dialog");
            }
        }
        if (!work.IsCompleted)
            return new Result(Outcome.Unknown, $"the app didn't answer within {timeoutMs / 1000} s");
        try { return await work; }
        catch (Exception ex) { return new Result(Outcome.Unknown, ex.Message); }
    }

    static Result Act(UiElement el, string type, HintTag a)
    {
        static Result No(string why) => new(Outcome.NotRun, why);
        AutomationElement? target;
        try { target = Find(el); } catch (Exception ex) { return No(ex.Message); }   // nothing was touched yet
        if (target == null) return No("couldn't find that element in the background");
        bool started = false;
        try
        {
            switch (type)
            {
                case "click":
                    if ((a.Get("button") ?? "left").ToLowerInvariant() != "left" || (int.TryParse(a.Get("count"), out var n) && n > 1))
                        return No("right and double clicks need the real mouse");
                    // Items in lists and trees: their "invoke" is the double-click action (Explorer opens the file, Office
                    // opens the document) and "select" only highlights where a click would open. A real click does what
                    // the person would see.
                    var itemType = target.Current.ControlType;
                    if (itemType == ControlType.ListItem || itemType == ControlType.DataItem || itemType == ControlType.TreeItem)
                        return No("list and file items need a real click (in the background a click would open them, not select them)");
                    if (Pattern<InvokePattern>(target, InvokePattern.Pattern) is { } inv) { started = true; inv.Invoke(); return new(Outcome.Done, null); }
                    if (Pattern<TogglePattern>(target, TogglePattern.Pattern) is { } tog) { started = true; tog.Toggle(); return new(Outcome.Done, null); }
                    if (Pattern<SelectionItemPattern>(target, SelectionItemPattern.Pattern) is { } sel) { started = true; sel.Select(); return new(Outcome.Done, null); }
                    if (Pattern<ExpandCollapsePattern>(target, ExpandCollapsePattern.Pattern) is { } ec)
                    {
                        bool open = ec.Current.ExpandCollapseState == ExpandCollapseState.Expanded;
                        started = true;
                        if (open) ec.Collapse(); else ec.Expand();
                        return new(Outcome.Done, null);
                    }
                    return No("that element can't be clicked in the background");
                case "type":
                {
                    var text = a.Get("text") ?? "";
                    if (text.Contains('\n') || text.Contains('\r')) return No("line breaks need the real keyboard");
                    // only plain, empty edit fields: SetValue replaces the whole value (rich fields would lose formatting,
                    // and adding to existing text may not be what was meant)
                    if (target.Current.ControlType != ControlType.Edit) return No("rich fields need the real keyboard");
                    // Classic Windows edit boxes (a file dialog's "File name", old apps) take the text silently: the app
                    // isn't told it changed, so "Save as" could save under the old name. Type those with the keyboard.
                    if (IsClassicEdit(target.Current.FrameworkId, target.Current.ClassName))
                        return No("classic Windows text fields need the real keyboard");
                    if (Pattern<ValuePattern>(target, ValuePattern.Pattern) is not { } val || val.Current.IsReadOnly) return No("that field can't be typed into in the background");
                    if ((val.Current.Value ?? "").Length > 0) return No("the field already has text: the real keyboard types at the caret");
                    started = true;
                    val.SetValue(text);
                    return new(Outcome.Done, null);
                }
                case "scroll":
                {
                    int amount = int.TryParse(a.Get("amount"), out var am) ? Math.Clamp(am, -30, 30) : 3;
                    for (var e = target; e != null; e = TreeWalker.ControlViewWalker.GetParent(e))
                    {
                        if (Pattern<ScrollPattern>(e, ScrollPattern.Pattern) is not { } sp || !sp.Current.VerticallyScrollable) continue;
                        started = true;
                        for (int i = 0; i < Math.Abs(amount); i++)
                            sp.ScrollVertical(amount > 0 ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement);
                        return new(Outcome.Done, null);
                    }
                    return No("nothing scrollable there");
                }
            }
            return No("needs the real mouse");
        }
        catch (Exception ex) { return new(started ? Outcome.Unknown : Outcome.NotRun, ex.Message); }
    }

    /// A Win32 EDIT / RichEdit control (not WinForms, WPF or a browser): setting its value sends no change notification.
    internal static bool IsClassicEdit(string? framework, string? className) =>
        string.Equals(framework, "Win32", StringComparison.OrdinalIgnoreCase) && className is { } c &&
        (c.Equals("Edit", StringComparison.OrdinalIgnoreCase) || c.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase));

    static T? Pattern<T>(AutomationElement e, AutomationPattern p) where T : class =>
        e.TryGetCurrentPattern(p, out var o) ? o as T : null;

    /// The live element behind a numbered one: in its window, same kind and name, nearest to where it was.
    static AutomationElement? Find(UiElement el)
    {
        var root = AutomationElement.FromHandle(new IntPtr(el.Window));
        var types = UiElements.TypesOf(el.Type);
        Condition cond = types.Count switch
        {
            0 => Condition.TrueCondition,
            1 => new PropertyCondition(AutomationElement.ControlTypeProperty, types[0]),
            _ => new OrCondition(types.Select(t => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, t)).ToArray()),
        };
        if (el.Name.Length > 0) cond = new AndCondition(cond, new PropertyCondition(AutomationElement.NameProperty, el.Name));
        double cx = el.Rect.X + el.Rect.Width / 2.0, cy = el.Rect.Y + el.Rect.Height / 2.0;
        AutomationElement? best = null;
        double bestD = 40;    // physical pixels
        foreach (AutomationElement c in root.FindAll(TreeScope.Descendants, cond))
        {
            var r = c.Current.BoundingRectangle;
            if (r.IsEmpty) continue;
            double d = Math.Abs(r.X + r.Width / 2 - cx) + Math.Abs(r.Y + r.Height / 2 - cy);
            if (d < bestD) { best = c; bestD = d; }
        }
        return best;
    }

    // ---------- borrowing the real mouse and keyboard ----------

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);

    /// How long since the user last touched the mouse or keyboard (Computah's own input counts too: fine, it waits less).
    public static int IdleMs()
    {
        var i = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref i) ? (int)unchecked((uint)Environment.TickCount - i.dwTime) : int.MaxValue;
    }

    /// Waits until the user has paused for a moment (at most `maxMs`), so a borrowed step doesn't fight them.
    public static async Task WaitForPause(EscWatch esc, int pauseMs = 900, int maxMs = 15000)
    {
        var start = Environment.TickCount64;
        while (IdleMs() < pauseMs && Environment.TickCount64 - start < maxMs && !esc.Pressed) await Task.Delay(100);
    }

    /// A window the agent can work in without it being in front.
    public static bool Usable(IntPtr h) => h != IntPtr.Zero && IsWindow(h) && IsWindowVisible(h) && !IsIconic(h);

    /// Paints `window` over a screenshot of `monitor` where it really is, so the agent sees its window even when the
    /// user's is on top. False when it can't (minimized, another monitor, the app doesn't render for PrintWindow).
    public static bool PaintOver(Bitmap screen, Rectangle monitor, IntPtr window)
    {
        if (!Usable(window) || !Native.GetWindowRect(window, out var r)) return false;
        var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        if (!rect.IntersectsWith(monitor)) return false;
        using var img = CaptureWindow(window);
        if (img == null) return false;
        using (var g = Graphics.FromImage(screen)) g.DrawImage(img, rect.X - monitor.X, rect.Y - monitor.Y);
        return true;
    }

    /// The whole window as it draws itself, even when covered (null: minimized, tiny, or it refused).
    public static Bitmap? CaptureWindow(IntPtr window)
    {
        if (!Usable(window) || !Native.GetWindowRect(window, out var r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w < 20 || h < 20) return null;
        var img = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        bool ok;
        using (var g = Graphics.FromImage(img))
        {
            var hdc = g.GetHdc();
            try { ok = PrintWindow(window, hdc, 2 /* PW_RENDERFULLCONTENT */); }
            finally { g.ReleaseHdc(hdc); }
        }
        if (ok) return img;
        img.Dispose();
        return null;
    }

    // ---------- the ghost pointer ----------

    static Window? ghost;
    static IntPtr ghostHwnd;
    static Point ghostAt;
    static readonly System.Windows.Threading.DispatcherTimer hideTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    static System.Windows.Shapes.Path? arrow;

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    /// Glides the ghost pointer to a spot (physical screen pixels) and, for a click, pulses it.
    public static async Task ShowAsync(Point to, bool click)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null) return;
        await d.InvokeAsync(async () =>
        {
            Ensure();
            var from = ghost!.IsVisible ? ghostAt : new Point(to.X - 60, to.Y - 40);
            ghost.Show();
            for (int i = 1; i <= 14; i++)
            {
                double t = i / 14.0, e = 1 - Math.Pow(1 - t, 3);
                Place(new Point(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e));
                await Task.Delay(14);
            }
            if (click && arrow != null)
            {
                arrow.Fill = Brushes.White;
                await Task.Delay(120);
                arrow.Fill = new SolidColorBrush(Color.FromRgb(0x5C, 0xE1, 0xFF));
            }
            hideTimer.Stop();
            hideTimer.Start();
        }).Task.Unwrap();
    }

    static void Place(Point p)
    {
        ghostAt = p;
        SetWindowPos(ghostHwnd, new IntPtr(-1) /* topmost */, (int)p.X - 2, (int)p.Y - 2, 0, 0, 0x0001 /* NOSIZE */ | 0x0010 /* NOACTIVATE */);
    }

    static void Ensure()
    {
        if (ghost != null) return;
        arrow = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L0,21 L5.5,16 L9.5,25 L13,23.5 L9,14.6 L16,14.6 Z"),
            Fill = new SolidColorBrush(Color.FromRgb(0x5C, 0xE1, 0xFF)), Stroke = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x20)), StrokeThickness = 1.3,
            Effect = new DropShadowEffect { Color = Color.FromRgb(0x5C, 0xE1, 0xFF), BlurRadius = 10, ShadowDepth = 0, Opacity = 0.9 },
        };
        var label = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x10, 0x14, 0x20)), CornerRadius = new CornerRadius(5), Padding = new Thickness(5, 1, 5, 2),
            Margin = new Thickness(14, 22, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = "Computah", Foreground = Brushes.White, FontSize = 10 },
        };
        var grid = new Grid { Margin = new Thickness(2) };
        grid.Children.Add(arrow);
        grid.Children.Add(label);
        ghost = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Width = 90, Height = 46, Content = grid, Left = -10000, Top = -10000,
        };
        ghost.SourceInitialized += (_, _) => { ghostHwnd = new WindowInteropHelper(ghost).Handle; Native.MakeClickThrough(ghostHwnd); };
        ghost.Show();
        hideTimer.Tick += (_, _) => { hideTimer.Stop(); ghost?.Hide(); };
    }
}
