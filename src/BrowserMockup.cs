using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// Alt+X in the Computah browser: the part under the pointer as a window of its own, a live mock-up that IS that part.
/// What it shows is the part as the tab draws it (the tab's own frames, cropped to the part, as it changes); what's
/// done on it is done on the page, at the same spot of the part in the same tab, as real input: a click is a click
/// (mouse down and up, trusted, at that point: whatever is on top of the part there gets it, as it would), a key is a
/// key (down, its character, up, to what has the page's focus), the wheel scrolls there. Nothing is simulated in the
/// page's script. A part scrolled out of view is brought back into view when it's used. ✕ (or Alt+F4) closes it; Esc
/// is the page's.
public sealed class PartMockup : Window
{
    static readonly Brush Bg = Frozen(Color.FromRgb(0x1B, 0x1C, 0x20)), Bar = Frozen(Color.FromRgb(0x24, 0x25, 0x2A)),
                          Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE)), Muted = Frozen(Color.FromRgb(0x8C, 0x8C, 0x96)),
                          Edge = Frozen(Color.FromRgb(0x4C, 0x8D, 0xFF)), Veil = Frozen(Color.FromArgb(0xC8, 0x1B, 0x1C, 0x20));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    const double HeadHeight = 22;

    internal WebView2 Web { get; }
    internal string TabId { get; }
    internal string Label { get; private set; }
    /// m1, m2…: how the agent names it (the browser tool's mirror actions).
    internal string Id { get; } = "m" + Interlocked.Increment(ref count);
    static int count;
    /// Its part's selector on the page (found again by it when the page draws the part anew).
    internal string Selector => sel;
    readonly string pin;
    string sel;
    /// The words in its "what to focus on" box, when they didn't match a part here: (mock-up, words, where the answer goes).
    internal event Action<PartMockup, string, Action<string>>? FocusAsked;
    /// Its Computah icon: a chat with the agent about this mock-up and its page.
    internal event Action<PartMockup>? ChatAsked;
    /// Its ✕ (for tests: pressed and let go as the mouse does).
    internal UIElement CloseButton { get; private set; } = null!;
    readonly Grid surface = new() { Background = Brushes.Transparent, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Focusable = true, FocusVisualStyle = null };
    readonly Image whole = new() { Stretch = Stretch.Fill }, part = new() { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    readonly TextBlock name;
    readonly Border veil = new() { Background = Veil, Visibility = Visibility.Collapsed };
    readonly TextBlock note = new() { Foreground = Fg, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 4, 6, 4), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
    // the part is gone from the page: what to show instead, in words (found on the page, or by the agent)
    readonly TextBox focusBox = new() { FontSize = 12, MinWidth = 120, MaxWidth = 360, Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(6, 2, 6, 2),
                                        Background = Frozen(Color.FromRgb(0x2A, 0x2B, 0x31)), Foreground = Fg, CaretBrush = Fg, BorderBrush = Edge,
                                        ToolTip = "What this mock-up should show now, in words (\"the search box\", \"the main image\"). Enter" };
    readonly TextBlock focusHint = new() { Text = "What to focus on…", Foreground = Muted, FontSize = 12, IsHitTestVisible = false, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Grid focusRow = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center };

    // the part on the page now (viewport CSS px) and the viewport; DIPs per CSS px in the mock-up
    Rect at; double vw, vh, k = 1; bool gone;
    // the page's scroll when `at` was measured (a streamed frame says its own: the part's place in it follows), and
    // whether `at` came from rect() (it has that scroll) rather than pin's first answer
    double atSx, atSy; bool located;
    Task? locating; DateTime locatedAt;
    /// The person's size for it (the grip): 1 = the part's size on the screen. The ratio is always the part's.
    double userScale = 1;
    /// The tab went to a new page: its part is found again only by the same name (a structural selector alone could
    /// match an unrelated part there, and the mirror's clicks would land on it).
    internal bool navigated;
    /// Its part's steady name (aria-label, id, name, placeholder, alt, title: not its text or typed value).
    internal string Key { get; private set; } = "";
    internal int Frames { get; private set; }
    internal BitmapSource? Shown => whole.Source as BitmapSource;
    internal Size PartSize => at.Size;
    internal static int StreamedForTest => Hub.Streamed;

    PartMockup(WebView2 web, string tabId, string pin, string sel, string label)
    {
        Web = web; TabId = tabId; this.pin = pin; this.sel = sel; Label = label;
        Title = "Mock-up: " + label;
        Monitors.Work(this);
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; SizeToContent = SizeToContent.WidthAndHeight;
        Topmost = true; ShowInTaskbar = false; Background = Bg; MinWidth = 60;
        // no focus moves inside: Tab and the arrows are the page's
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetControlTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);

        name = new TextBlock { Text = "⧉ " + label + "  ·  " + tabId, Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 4, 0) };
        // Computah's face: tell the agent what to do here ("click the button", "a mirror of what this input changes")
        var ask = new Image { Width = 14, Height = 14, Margin = new Thickness(4, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand,
                              ToolTip = "Ask Computah to do something on the page or in this mock-up" };
        try { ask.Source = DockWindow.LoadFace("computah.ico"); } catch { }
        ask.MouseLeftButtonDown += (_, e) => e.Handled = true;   // not a drag of the window
        ask.MouseLeftButtonUp += (_, e) => { ChatAsked?.Invoke(this); e.Handled = true; };
        var close = new TextBlock { Text = "✕", Foreground = Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 7, 0), Cursor = Cursors.Hand, ToolTip = "Close the mock-up (the page stays as it is)" };
        CloseButton = close;
        // pressed: not the header's drag (DragMove keeps the mouse until it's let go, so ✕ never saw its release)
        close.MouseLeftButtonDown += (_, e) => e.Handled = true;
        close.MouseLeftButtonUp += (_, e) => { Close(); e.Handled = true; };
        var head = headBar = new DockPanel { Background = Bar, Height = HeadHeight, Cursor = Cursors.SizeAll, ToolTip = "Drag to move · what you do below happens on the page, in tab " + tabId };
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(ask, Dock.Right);
        head.Children.Add(close); head.Children.Add(ask); head.Children.Add(name);
        head.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            // a floating page's widget: its header is a window of its own (above it), so the widget is moved by hand
            if (floating) { dragAt = e.GetPosition(this); head.CaptureMouse(); e.Handled = true; return; }
            try { DragMove(); } catch { }
        };
        head.MouseMove += (_, e) =>
        {
            if (!floating || !head.IsMouseCaptured) return;
            var p = e.GetPosition(this);
            Left += p.X - dragAt.X; Top += p.Y - dragAt.Y;
        };
        head.MouseLeftButtonUp += (_, e) => { if (head.IsMouseCaptured) { head.ReleaseMouseCapture(); e.Handled = true; ChromeLater(); } };
        focusRow.Children.Add(focusBox); focusRow.Children.Add(focusHint);
        focusBox.TextChanged += (_, _) => focusHint.Visibility = focusBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        focusBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { _ = FocusFromBox(); e.Handled = true; } };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(note); stack.Children.Add(focusRow);
        veil.Child = stack;
        surface.Children.Add(whole); surface.Children.Add(part); surface.Children.Add(veil);
        var root = rootPanel;
        DockPanel.SetDock(head, Dock.Top);
        // the grip (bottom right): drag to make it bigger or smaller, the part's ratio kept; double-click: its real size
        var grip = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 12,0 L 12,12 L 0,12 Z M 12,4 L 4,12 M 12,8 L 8,12"), Fill = Frozen(Color.FromArgb(0x70, 0x4C, 0x8D, 0xFF)),
            Stroke = Fg, StrokeThickness = 1, Width = 12, Height = 12, Stretch = Stretch.None, Cursor = Cursors.SizeNWSE,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0,
            ToolTip = "Drag to resize (keeps its shape) · double-click: its real size",
        };
        Grip = grip;
        MouseEnter += (_, _) => grip.Opacity = 0.9;
        MouseLeave += (_, _) => { if (!grip.IsMouseCaptured) grip.Opacity = 0; };
        grip.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2) { ResizeTo(1); return; }
            grip.CaptureMouse();
        };
        grip.MouseMove += (_, e) =>
        {
            if (!grip.IsMouseCaptured) return;
            var p = e.GetPosition(surface);
            ResizeTo(ScaleFor(p.X, p.Y));
        };
        grip.MouseLeftButtonUp += (_, e) =>
        {
            var was = grip.IsMouseCaptured;
            grip.ReleaseMouseCapture(); e.Handled = true; if (!IsMouseOver) grip.Opacity = 0;
            if (was) UserResized?.Invoke(this);
        };
        var body = bodyGrid;
        body.Children.Add(surface); body.Children.Add(grip);
        root.Children.Add(head); root.Children.Add(body);
        frame = new Border { BorderBrush = Edge, BorderThickness = new Thickness(1), Child = root };
        Content = frame;

        surface.MouseMove += (_, e) => MoveTo(e.GetPosition(surface));
        surface.MouseDown += (_, e) => { if (veil.IsMouseOver && focusRow.Visibility == Visibility.Visible) return; surface.Focus(); surface.CaptureMouse(); Press(e.ChangedButton, e.ClickCount, e.GetPosition(surface), true); e.Handled = true; };
        surface.MouseUp += (_, e) => { Press(e.ChangedButton, 1, e.GetPosition(surface), false); if (buttons == 0) surface.ReleaseMouseCapture(); e.Handled = true; };
        surface.MouseWheel += (_, e) => { if (PageWheel) Wheel(e.GetPosition(surface), e.Delta); e.Handled = true; };
        PreviewKeyDown += (_, e) => { if (!focusBox.IsKeyboardFocused) OnKey(e, true); };
        PreviewKeyUp += (_, e) => { if (!focusBox.IsKeyboardFocused) OnKey(e, false); };
        PreviewTextInput += (_, e) => { if (!focusBox.IsKeyboardFocused) Chars(e.Text); };
        Activated += (_, _) => { if (focusRow.Visibility == Visibility.Visible) focusBox.Focus(); else surface.Focus(); };
        // keys and buttons still down when it lost the keyboard (Alt+Tab mid-drag): let go on the page too
        Deactivated += (_, _) => LetGoAll();
        surface.LostMouseCapture += (_, _) => { if (buttons != 0) LetGoAll(); };
        Closed += (_, _) =>
        {
            headWin?.Close();
            Hub.Remove(this);
            try { _ = Web.CoreWebView2?.ExecuteScriptAsync($"window.__czBrowser && __czBrowser.unpin({J(pin)})"); } catch { }
        };
    }

    DockPanel headBar = null!;
    readonly DockPanel rootPanel = new();
    readonly Grid bodyGrid = new();
    Border frame = null!;
    bool floating, paused;

    /// A floating page's widget: no header or frame until the pointer is over it. Its header is then a window of its
    /// own right above it (outside it: the top of the widget stays the page's to click), gone again when the pointer
    /// has left both.
    internal void MakeFloating()
    {
        if (floating) return;
        floating = true;
        rootPanel.Children.Remove(headBar);
        headWin = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
            Background = Bar, Height = HeadHeight, Width = 200, Content = headBar, Title = Title, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -32000, Top = -32000,
        };
        headWin.SourceInitialized += (_, _) => Native.MakeNoActivate(new System.Windows.Interop.WindowInteropHelper(headWin).Handle);
        headWin.MouseEnter += (_, _) => chromeOff?.Stop();
        headWin.MouseLeave += (_, _) => ChromeLater();
        chromeOff = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        chromeOff.Tick += (_, _) =>
        {
            chromeOff.Stop();
            if (!IsMouseOver && headWin?.IsMouseOver != true && !headBar.IsMouseCaptured) Chrome(false);
        };
        Chrome(false);
        MouseEnter += (_, _) => { chromeOff.Stop(); if (!paused) Chrome(true); };
        MouseLeave += (_, _) => ChromeLater();
        LocationChanged += (_, _) => PlaceHead();
        SizeChanged += (_, _) => PlaceHead();
    }
    Window? headWin;
    System.Windows.Threading.DispatcherTimer? chromeOff;
    Point dragAt;
    /// The wheel over it scrolls the page (a floating page's widget: only when something in it scrolls on its own).
    internal bool PageWheel { get; set; } = true;
    /// The person resized it with its grip.
    internal event Action<PartMockup>? UserResized;

    void ChromeLater() { if (chromeOff != null && !headBar.IsMouseCaptured) { chromeOff.Stop(); chromeOff.Start(); } }

    void Chrome(bool on)
    {
        frame.BorderBrush = on ? Edge : Brushes.Transparent;
        if (headWin == null) { headBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed; return; }
        if (on) { PlaceHead(); if (!headWin.IsVisible) headWin.Show(); }
        else if (headWin.IsVisible) headWin.Hide();
    }

    // right above it, as wide as it (below it when there's no room above)
    void PlaceHead()
    {
        if (headWin is not { IsVisible: true } h) return;
        h.Width = Math.Max(60, ActualWidth);
        h.Left = Left;
        h.Top = Top - HeadHeight >= SystemParameters.VirtualScreenTop ? Top - HeadHeight : Top + ActualHeight;
    }
    internal bool ChromeShown => headWin != null ? headWin.IsVisible : headBar.Visibility == Visibility.Visible;

    /// Out of sight (its part scrolled away): hidden, and no frames drawn for it until it's back (the tab's stream
    /// goes on for the others, and for the scroll it carries).
    internal void Pause()
    {
        if (paused) return;
        paused = true;
        if (floating) Chrome(false);
        Hide();
    }
    internal void Resume()
    {
        if (!paused) return;
        paused = false;
        Show();
    }

    /// The scroll of a tab's page, as each streamed frame tells it (the page's CSS px): floating pages follow it.
    internal static event Action<CoreWebView2, double>? PageScrolled;
    internal bool Paused => paused;

    /// How see-through it is (0 gone, 1 solid): for fading in and out.
    internal void Alpha(double a)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        var ex = GetWindowLongW(h, -20);
        if (a >= 0.999) { if ((ex & 0x80000) != 0) SetWindowLongW(h, -20, ex & ~0x80000); return; }
        if ((ex & 0x80000) == 0) SetWindowLongW(h, -20, ex | 0x80000);
        SetLayeredWindowAttributes(h, 0, (byte)Math.Clamp(a * 255, 0, 255), 2);
    }
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLongW(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);

    static string J(object? v) => JsonSerializer.Serialize(v);

    /// The part under the pointer in this tab, as a mock-up placed right over it; null if there's no part there.
    /// selector: that part instead (the agent's mirror action), placed over it if it's in view.
    internal static async Task<PartMockup?> Open(WebView2 web, string tabId, bool offScreen, string? selector = null, bool startHidden = false)
    {
        if (web.CoreWebView2 is not { } c) return null;
        var pin = Guid.NewGuid().ToString("N");
        JsonNode? m;
        var js = selector == null ? $"__czBrowser.pin({J(pin)})" : $"__czBrowser.pinSel({J(pin)}, {J(selector)})";
        try { m = JsonNode.Parse(await c.ExecuteScriptAsync($"window.__czBrowser ? {js} : null").WaitAsync(ScriptWait)); } catch { return null; }
        if (m is not JsonObject || (string?)m["sel"] is not { } sel) return null;
        if (web.CoreWebView2 != c) return null;   // the tab closed (or its view was replaced) meanwhile
        // the person's Alt+X: in front, with the keyboard; one the agent made never takes the keyboard from them
        var w = new PartMockup(web, tabId, pin, sel, (string?)m["label"] ?? "part") { ShowActivated = !offScreen && selector == null, Key = (string?)m["key"] ?? "" };
        double x = (double?)m["rx"] ?? 0, y = (double?)m["ry"] ?? 0, pw = (double?)m["rw"] ?? 1, ph = (double?)m["rh"] ?? 1;
        w.at = new Rect(x, y, pw, ph); w.vw = (double?)m["vw"] ?? 1; w.vh = (double?)m["vh"] ?? 1;
        w.Fit();
        // where the part is on the screen: the mock-up's picture right over it (its header above)
        if (offScreen) { w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -20000; w.Top = 0; }
        else
        {
            try
            {
                var zoom = web.ZoomFactor;
                var dev = web.PointToScreen(new Point(x * zoom, y * zoom));
                var p = PresentationSource.FromVisual(web)?.CompositionTarget?.TransformFromDevice.Transform(dev) ?? dev;
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Left = p.X - 1; w.Top = Math.Max(SystemParameters.VirtualScreenTop, p.Y - HeadHeight - 1);
            }
            catch { w.WindowStartupLocation = WindowStartupLocation.CenterScreen; }
            // a part out of view (one the agent named): on the screen all the same
            w.Left = Math.Clamp(w.Left, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120);
            w.Top = Math.Clamp(w.Top, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80);
        }
        if (startHidden) w.SourceInitialized += (_, _) => w.Alpha(0);   // (a floating page fades it in where it goes)
        try { w.Show(); Hub.Add(w, c); }
        catch (Exception ex) { Paths.Log("mock-up: " + ex.Message); try { w.Close(); } catch { } return null; }
        return w;
    }

    /// How long a page script call may take (a page in alert() or a busy loop never answers).
    static readonly TimeSpan ScriptWait = TimeSpan.FromSeconds(5);

    /// The resize grip (tests).
    internal UIElement Grip { get; private set; } = null!;
    internal double UserScale => userScale;
    internal Size SurfaceSize => new(surface.Width, surface.Height);

    /// The person's size for it, from where the grip is (relative to the picture's top left): the larger of the two
    /// directions wins, so the corner follows the pointer and the shape stays the part's.
    internal double ScaleFor(double x, double y)
    {
        var zoom = Web.ZoomFactor <= 0 ? 1 : Web.ZoomFactor;
        double w = Math.Max(at.Width, 1) * zoom, h = Math.Max(at.Height, 1) * zoom;
        return Math.Max(x / w, y / h);
    }

    /// Resized by the person (1: the part's real size on the screen). Never under 40 px on its short side, never past
    /// the screen; the ratio is the part's either way.
    internal void ResizeTo(double scale)
    {
        var zoom = Web.ZoomFactor <= 0 ? 1 : Web.ZoomFactor;
        double w = Math.Max(at.Width, 1) * zoom, h = Math.Max(at.Height, 1) * zoom;
        var min = 40 / Math.Min(w, h);
        userScale = Math.Max(scale, Math.Min(min, 1));
        Fit();
    }

    /// Its picture this wide (DIPs), the part's ratio kept (the widgets' layout).
    internal void SizeToWidth(double width)
    {
        var zoom = Web.ZoomFactor <= 0 ? 1 : Web.ZoomFactor;
        ResizeTo(width / (Math.Max(at.Width, 1) * zoom));
    }

    /// A name for it in its header (the widgets' layout: "Top stories"); its part stays the same.
    internal void Caption(string text)
    {
        name.Text = "⧉ " + text;
        Title = "Mock-up: " + text;
    }
    internal string HeaderText => name.Text;

    // its size: the part's on the screen (the page's zoom) times the person's size for it, smaller only if it
    // wouldn't fit the screen
    void Fit()
    {
        var zoom = Web.ZoomFactor <= 0 ? 1 : Web.ZoomFactor;
        var area = SystemParameters.WorkArea;
        double w = Math.Max(at.Width, 1) * zoom, h = Math.Max(at.Height, 1) * zoom;
        k = zoom * Math.Min(userScale, Math.Min(area.Width * 0.9 / w, (area.Height * 0.9 - HeadHeight) / h));
        surface.Width = Math.Max(at.Width * k, 4); surface.Height = Math.Max(at.Height * k, 4);
        // the header never makes the window wider than the part
        name.MaxWidth = Math.Max(20, surface.Width - 30);
    }

    // ---------- what it shows: the tab's frames, cropped to the part ----------

    async Task<JsonNode?> Where(bool reveal)
    {
        if (Web.CoreWebView2 is not { } c) return null;
        try
        {
            var tag = Label.Split(' ')[0];
            var r = JsonNode.Parse(await c.ExecuteScriptAsync($"window.__czBrowser ? __czBrowser.{(reveal ? "reveal" : "rect")}({J(pin)}, {J(sel)}, {J(tag)}, {J(navigated ? Key : null)}) : null").WaitAsync(ScriptWait));
            if (r is JsonObject) navigated = false;
            return r as JsonObject;
        }
        catch { return null; }
    }

    async Task Locate()
    {
        try { Take(await Where(false)); }
        finally { locatedAt = DateTime.UtcNow; locating = null; }
    }

    // the part's place now: false if it isn't on the page
    bool Take(JsonNode? r)
    {
        if (r == null) { Gone(true); return false; }
        at = new Rect((double?)r["x"] ?? 0, (double?)r["y"] ?? 0, Math.Max((double?)r["w"] ?? 0, 0), Math.Max((double?)r["h"] ?? 0, 0));
        vw = (double?)r["vw"] ?? 1; vh = (double?)r["vh"] ?? 1;
        atSx = (double?)r["sx"] ?? 0; atSy = (double?)r["sy"] ?? 0; located = true; locatedAt = DateTime.UtcNow;
        Gone(false);
        if (Math.Abs(surface.Width - Math.Max(at.Width * k, 4)) > 0.5 || Math.Abs(surface.Height - Math.Max(at.Height * k, 4)) > 0.5) Fit();
        return true;
    }

    void Gone(bool g)
    {
        var was = gone;
        gone = g;
        if (g)
        {
            if (!was || focusRow.Visibility != Visibility.Visible) { note.Text = "This part isn't on the page any more."; focusRow.Visibility = Visibility.Visible; }
            veil.Visibility = Visibility.Visible;
            if (!was && IsActive) focusBox.Focus();
        }
        else if (was) { veil.Visibility = Visibility.Collapsed; focusRow.Visibility = Visibility.Collapsed; }
    }

    // ---------- what it shows: another part, by its selector or in words ----------

    /// Shows another part of the same tab from now on (the agent's mirror_focus, or the words in the box).
    internal async Task<bool> FocusSelector(string selector) => Retarget(await Call($"pinSel({J(pin)}, {J(selector)})"));

    /// The one part whose name, text or kind has every word: false when there's none (or more than one).
    internal async Task<bool> FocusWords(string words) => Retarget(await Call($"find({J(pin)}, {J(words)})"));

    async Task<JsonNode?> Call(string js)
    {
        if (Web.CoreWebView2 is not { } c) return null;
        try { return JsonNode.Parse(await c.ExecuteScriptAsync("window.__czBrowser ? __czBrowser." + js + " : null").WaitAsync(ScriptWait)) as JsonObject; } catch { return null; }
    }

    bool Retarget(JsonNode? m)
    {
        if (m is not JsonObject || (string?)m["sel"] is not { } s2) return false;
        sel = s2;
        Label = (string?)m["label"] ?? "part";
        Key = (string?)m["key"] ?? "";
        navigated = false;
        Title = "Mock-up: " + Label;
        name.Text = "⧉ " + Label + "  ·  " + TabId;
        at = new Rect((double?)m["rx"] ?? 0, (double?)m["ry"] ?? 0, (double?)m["rw"] ?? 1, (double?)m["rh"] ?? 1);
        vw = (double?)m["vw"] ?? 1; vh = (double?)m["vh"] ?? 1;
        located = false; userScale = 1;   // another part: placed anew, at its own size
        whole.Source = null; part.Source = null;
        focusBox.Text = "";
        Gone(false);
        Fit();
        if (Web.CoreWebView2 is { } c) _ = Hub.Fresh(c);   // its picture now, not at the next change
        return true;
    }

    /// For tests: the "what to focus on" box is up (its part is gone), and words typed into it.
    internal bool AsksWhatToFocus => focusRow.Visibility == Visibility.Visible && veil.Visibility == Visibility.Visible;
    internal Task FocusFromBoxForTest(string words) { focusBox.Text = words; return FocusFromBox(); }

    async Task FocusFromBox()
    {
        var words = focusBox.Text.Trim();
        if (words.Length == 0) return;
        if (await FocusWords(words)) return;
        if (FocusAsked == null) { note.Text = "Nothing on the page matches that. Try other words."; return; }
        note.Text = "Asking Computah to find it…";
        FocusAsked(this, words, reply => Dispatcher.BeginInvoke(() => { if (gone) note.Text = reply.Length > 300 ? reply[..300] + "…" : reply; }));
    }

    /// A frame of the tab (its viewport; scrolled by sx, sy when the frame was drawn, if known): the part's piece of it.
    internal async Task Frame(BitmapSource img, double? sx, double? sy)
    {
        if (paused) return;
        // where the part is: a streamed frame (it carries its scroll) uses the last place asked, refreshed in the
        // background at most every 150 ms; a picture without its scroll, or a part not placed yet, asks the page first
        if (sx == null || sy == null || !located || gone)
        {
            if (!Take(await Where(false))) return;
        }
        else if (locating == null && DateTime.UtcNow - locatedAt > TimeSpan.FromMilliseconds(150))
            locating = Locate();
        if (gone) return;
        // where the part was in that frame (the page may have scrolled since its place was measured)
        double fx = at.X, fy = at.Y;
        if (sx is { } fsx && sy is { } fsy) { fx += atSx - fsx; fy += atSy - fsy; }
        var s = img.PixelWidth / Math.Max(vw, 1);
        double x0 = Math.Max(fx, 0), y0 = Math.Max(fy, 0), x1 = Math.Min(fx + at.Width, vw), y1 = Math.Min(fy + at.Height, vh);
        if (x1 - x0 < 1 || y1 - y0 < 1)
        {
            if (floating) return;   // a floating page's widget keeps its last picture
            note.Text = "Scrolled out of view · using it here brings it back";
            veil.Visibility = Visibility.Visible;
            return;
        }
        if (note.Text.StartsWith("Scrolled")) veil.Visibility = Visibility.Collapsed;
        var px = new Int32Rect((int)Math.Round(x0 * s), (int)Math.Round(y0 * s), 0, 0);
        px.X = Math.Clamp(px.X, 0, img.PixelWidth - 1); px.Y = Math.Clamp(px.Y, 0, img.PixelHeight - 1);
        px.Width = Math.Min((int)Math.Round((x1 - x0) * s), img.PixelWidth - px.X);
        px.Height = Math.Min((int)Math.Round((y1 - y0) * s), img.PixelHeight - px.Y);
        if (px.Width < 1 || px.Height < 1) return;
        var crop = new CroppedBitmap(img, px); crop.Freeze();
        var full = x0 <= fx + 0.5 && y0 <= fy + 0.5 && x1 >= fx + at.Width - 0.5 && y1 >= fy + at.Height - 0.5;
        if (full) { whole.Source = crop; part.Source = null; }
        else
        {
            // partly in view: that piece, where it is in the part (the rest as last seen)
            part.Source = crop;
            part.Margin = new Thickness((x0 - fx) * k, (y0 - fy) * k, 0, 0);
            part.Width = (x1 - x0) * k; part.Height = (y1 - y0) * k;
        }
        Frames++;
    }

    // ---------- what's done on it: real input to the tab, at the same spot of the part ----------

    Task chain = Task.CompletedTask;
    // in order, one at a time (a press never overtakes the move before it)
    void Queue(Func<Task> f) =>
        chain = chain.ContinueWith(async _ => { try { await f(); } catch (Exception ex) { Paths.Log("mock-up input: " + ex.Message); } },
                                   CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext()).Unwrap();

    Task Cdp(string method, object args) =>
        Web.CoreWebView2 is { } c ? c.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args, WebPage.CdpJson)) : Task.CompletedTask;

    /// For tests and the queue: everything sent so far has reached the page.
    internal Task Sent => chain;

    // the page's point for a point on the mock-up; the part brought into view first if that point isn't (reveal)
    async Task<Point?> PageAt(Point p, bool reveal)
    {
        // (a press or the wheel: where the part is right now, the page may have scrolled since the last frame)
        if ((gone || reveal) && !Take(await Where(false))) return null;
        var q = new Point(at.X + p.X / k, at.Y + p.Y / k);
        var inView = q.X >= 0 && q.Y >= 0 && q.X < vw && q.Y < vh;
        if (!inView && reveal && Take(await Where(true))) q = new Point(at.X + p.X / k, at.Y + p.Y / k);
        return q;
    }

    static int Mods()
    {
        var m = Keyboard.Modifiers;
        return (m.HasFlag(ModifierKeys.Alt) ? 1 : 0) | (m.HasFlag(ModifierKeys.Control) ? 2 : 0) | (m.HasFlag(ModifierKeys.Windows) ? 4 : 0) | (m.HasFlag(ModifierKeys.Shift) ? 8 : 0);
    }

    int buttons, clicks = 1;
    string held = "none";
    Point? moveTo;

    // moves: the latest one (moves that pile up while the page is busy are one move)
    internal void MoveTo(Point p)
    {
        lastAt = p;
        var queued = moveTo != null;
        moveTo = p;
        if (queued) return;
        Queue(async () =>
        {
            if (moveTo is not { } at2) return;
            moveTo = null;
            var b = buttons; var h = held; var mods = Mods();
            // without a button down, only over the part in view (no scrolling the page for a hover)
            if (await PageAt(at2, false) is not { } q || (b == 0 && (q.X < 0 || q.Y < 0 || q.X >= vw || q.Y >= vh))) return;
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = q.X, y = q.Y, button = h, buttons = b, modifiers = mods });
        });
    }

    internal void Press(MouseButton button, int count, Point p, bool down)
    {
        lastAt = p;
        var (name, bit) = button switch
        {
            MouseButton.Left => ("left", 1), MouseButton.Right => ("right", 2), MouseButton.Middle => ("middle", 4),
            MouseButton.XButton1 => ("back", 8), MouseButton.XButton2 => ("forward", 16), _ => ("none", 0),
        };
        if (down) { buttons |= bit; held = name; clicks = Math.Max(1, count); }
        else { buttons &= ~bit; if (held == name) held = "none"; }
        var b = buttons; var n = clicks; var mods = Mods();
        moveTo = null;
        Queue(async () =>
        {
            if (await PageAt(p, down) is not { } q) return;
            if (down) await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = q.X, y = q.Y, button = "none", buttons = b & ~bit, modifiers = mods });
            await Cdp("Input.dispatchMouseEvent", new { type = down ? "mousePressed" : "mouseReleased", x = q.X, y = q.Y, button = name, buttons = b, clickCount = n, modifiers = mods });
        });
    }

    internal void Wheel(Point p, int delta)
    {
        var mods = Mods(); var shift = (mods & 8) != 0;
        Queue(async () =>
        {
            if (await PageAt(p, true) is not { } q) return;
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseWheel", x = q.X, y = q.Y, deltaX = shift ? -delta : 0, deltaY = shift ? 0 : -delta, modifiers = mods });
        });
    }

    readonly HashSet<Key> keysDown = new();
    Point lastAt;

    /// Everything still held goes up on the page (a button mid-drag, a key).
    internal void LetGoAll()
    {
        foreach (var k2 in keysDown.ToList()) KeyTo(k2, false);
        keysDown.Clear();
        foreach (var b in new[] { MouseButton.Left, MouseButton.Right, MouseButton.Middle })
        {
            var bit = b switch { MouseButton.Left => 1, MouseButton.Right => 2, _ => 4 };
            if ((buttons & bit) != 0) Press(b, 1, lastAt, false);
        }
        if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
    }

    void OnKey(KeyEventArgs e, bool down)
    {
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        // Alt alone is Computah's in the browser (its box, its chat): not sent to the page from a mirror. It still
        // goes with other keys as their modifier.
        if (key is System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt) { e.Handled = true; return; }
        // Alt+F4 closes the mock-up; a key an input method or a dead key is composing comes as its text
        if (key == System.Windows.Input.Key.F4 && Keyboard.Modifiers == ModifierKeys.Alt) return;
        if (key is System.Windows.Input.Key.ImeProcessed or System.Windows.Input.Key.DeadCharProcessed or System.Windows.Input.Key.None) return;
        KeyTo(key, down, e.IsRepeat);
        // the window's own use of Alt and F10 (its menu) would take the next keys: they're the page's
        if (e.Key == System.Windows.Input.Key.System || key == System.Windows.Input.Key.F10) e.Handled = true;
    }

    internal void KeyTo(Key key, bool down, bool repeat = false)
    {
        if (down) keysDown.Add(key); else keysDown.Remove(key);
        var vk = KeyInterop.VirtualKeyFromKey(key);
        var (code, name) = KeyNames(key, vk);
        var mods = Mods();
        var pad = key is >= System.Windows.Input.Key.NumPad0 and <= System.Windows.Input.Key.Divide;
        var location = pad ? 3 : code.EndsWith("Left") && name is "Shift" or "Control" or "Alt" or "Meta" ? 1 : code.EndsWith("Right") && name is "Shift" or "Control" or "Alt" or "Meta" ? 2 : 0;
        Queue(() => Cdp("Input.dispatchKeyEvent", new { type = down ? "rawKeyDown" : "keyUp", windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, code, key = name, modifiers = mods, autoRepeat = repeat, isKeypad = pad, location }));
    }

    // the characters a key typed (after its down, as Windows sends them): to what has the page's focus
    internal void Chars(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var mods = Mods();
        if (text.Length <= 4) Queue(() => Cdp("Input.dispatchKeyEvent", new { type = "char", text, unmodifiedText = text, key = text, modifiers = mods }));
        else Queue(() => Cdp("Input.insertText", new { text }));
    }

    // the page's names for a key: its place on the keyboard (code) and what it means (key, by the layout in use)
    static (string code, string key) KeyNames(Key k, int vk)
    {
        switch (k)
        {
            case System.Windows.Input.Key.Enter: return ("Enter", "Enter");
            case System.Windows.Input.Key.Tab: return ("Tab", "Tab");
            case System.Windows.Input.Key.Back: return ("Backspace", "Backspace");
            case System.Windows.Input.Key.Escape: return ("Escape", "Escape");
            case System.Windows.Input.Key.Space: return ("Space", " ");
            case System.Windows.Input.Key.Left: return ("ArrowLeft", "ArrowLeft");
            case System.Windows.Input.Key.Right: return ("ArrowRight", "ArrowRight");
            case System.Windows.Input.Key.Up: return ("ArrowUp", "ArrowUp");
            case System.Windows.Input.Key.Down: return ("ArrowDown", "ArrowDown");
            case System.Windows.Input.Key.Home: return ("Home", "Home");
            case System.Windows.Input.Key.End: return ("End", "End");
            case System.Windows.Input.Key.PageUp: return ("PageUp", "PageUp");
            case System.Windows.Input.Key.PageDown: return ("PageDown", "PageDown");
            case System.Windows.Input.Key.Insert: return ("Insert", "Insert");
            case System.Windows.Input.Key.Delete: return ("Delete", "Delete");
            case System.Windows.Input.Key.CapsLock: return ("CapsLock", "CapsLock");
            case System.Windows.Input.Key.NumLock: return ("NumLock", "NumLock");
            case System.Windows.Input.Key.Scroll: return ("ScrollLock", "ScrollLock");
            case System.Windows.Input.Key.Pause: return ("Pause", "Pause");
            case System.Windows.Input.Key.PrintScreen: return ("PrintScreen", "PrintScreen");
            case System.Windows.Input.Key.Apps: return ("ContextMenu", "ContextMenu");
            case System.Windows.Input.Key.LeftShift: return ("ShiftLeft", "Shift");
            case System.Windows.Input.Key.RightShift: return ("ShiftRight", "Shift");
            case System.Windows.Input.Key.LeftCtrl: return ("ControlLeft", "Control");
            case System.Windows.Input.Key.RightCtrl: return ("ControlRight", "Control");
            case System.Windows.Input.Key.LeftAlt: return ("AltLeft", "Alt");
            case System.Windows.Input.Key.RightAlt: return ("AltRight", "Alt");
            case System.Windows.Input.Key.LWin: return ("MetaLeft", "Meta");
            case System.Windows.Input.Key.RWin: return ("MetaRight", "Meta");
        }
        if (k is >= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F24) return (k.ToString(), k.ToString());
        var code = k switch
        {
            >= System.Windows.Input.Key.A and <= System.Windows.Input.Key.Z => "Key" + k,
            >= System.Windows.Input.Key.D0 and <= System.Windows.Input.Key.D9 => "Digit" + (k - System.Windows.Input.Key.D0),
            >= System.Windows.Input.Key.NumPad0 and <= System.Windows.Input.Key.NumPad9 => "Numpad" + (k - System.Windows.Input.Key.NumPad0),
            System.Windows.Input.Key.Multiply => "NumpadMultiply", System.Windows.Input.Key.Add => "NumpadAdd",
            System.Windows.Input.Key.Subtract => "NumpadSubtract", System.Windows.Input.Key.Decimal => "NumpadDecimal",
            System.Windows.Input.Key.Divide => "NumpadDivide",
            System.Windows.Input.Key.OemSemicolon => "Semicolon", System.Windows.Input.Key.OemPlus => "Equal",
            System.Windows.Input.Key.OemComma => "Comma", System.Windows.Input.Key.OemMinus => "Minus",
            System.Windows.Input.Key.OemPeriod => "Period", System.Windows.Input.Key.OemQuestion => "Slash",
            System.Windows.Input.Key.OemTilde => "Backquote", System.Windows.Input.Key.OemOpenBrackets => "BracketLeft",
            System.Windows.Input.Key.OemPipe => "Backslash", System.Windows.Input.Key.OemCloseBrackets => "BracketRight",
            System.Windows.Input.Key.OemQuotes => "Quote", System.Windows.Input.Key.OemBackslash => "IntlBackslash",
            _ => "",
        };
        return (code, Typed(vk));
    }

    // CharSet.Unicode: without it the buffer is marshalled as 1-byte chars and Windows writes 2-byte ones past its end (heap corruption, a crash)
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buf, int size, uint flags, IntPtr hkl);
    [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);

    // what the key means with Shift (and AltGr) as they are, Ctrl and Alt left out (Ctrl+A's key is "a"); the
    // keyboard's state untouched (a dead key stays pending for the character that follows)
    static string Typed(int vk)
    {
        try
        {
            var st = new byte[256];
            GetKeyboardState(st);
            var altGr = (st[0xA5] & 0x80) != 0;
            if (!altGr) st[0x11] = st[0xA2] = st[0xA3] = st[0x12] = st[0xA4] = 0;
            var buf = new char[8];
            var n = ToUnicodeEx((uint)vk, MapVirtualKey((uint)vk, 0), st, buf, buf.Length, 4, GetKeyboardLayout(0));
            return n > 0 && !char.IsControl(buf[0]) ? new string(buf, 0, n) : n < 0 ? "Dead" : "Unidentified";
        }
        catch { return "Unidentified"; }
    }

    // ---------- one stream of frames per tab, for all its mock-ups ----------

    /// For tests: a key raised on the mock-up as Windows would.
    internal void KeyForTest(Key key, bool down)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, key) { RoutedEvent = down ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent };
        RaiseEvent(e);
    }

    sealed class Hub
    {
        static readonly Dictionary<CoreWebView2, Hub> all = new();
        readonly CoreWebView2 c;
        readonly List<PartMockup> list = new();
        readonly CoreWebView2DevToolsProtocolEventReceiver frames;
        bool on, stilling;
        Task<string>? shot; DateTime shotAt;   // the picture asked for (a hidden or busy tab may take long: never a second one meanwhile)
        TimeSpan stillWait = TimeSpan.FromMilliseconds(300);   // between pictures of a still page: longer while nothing changes
        DateTime last;
        // Chromium draws no frames for a tab it can't see (the browser covered by other windows, minimized, the tab in
        // the back): then pictures are taken, a few a second, so the mock-up keeps showing the part as it is
        readonly System.Windows.Threading.DispatcherTimer quiet = new() { Interval = TimeSpan.FromMilliseconds(250) };

        Hub(CoreWebView2 c)
        {
            this.c = c; frames = c.GetDevToolsProtocolEventReceiver("Page.screencastFrame");
            quiet.Tick += async (_, _) => { if (on && !stilling && DateTime.UtcNow - last > stillWait) await Still(); };
        }

        /// A picture of the tab now, for its mock-ups (one that changed what it shows).
        internal static Task Fresh(CoreWebView2 c) => all.TryGetValue(c, out var h) ? h.Still() : Task.CompletedTask;

        internal static void Add(PartMockup m, CoreWebView2 c)
        {
            if (!all.TryGetValue(c, out var h)) { all[c] = h = new Hub(c); h.Start(); }
            h.list.Add(m);
            _ = h.Still();
        }

        internal static void Remove(PartMockup m)
        {
            foreach (var (c, h) in all.ToList())
                if (h.list.Remove(m) && h.list.Count == 0) { all.Remove(c); h.Stop(); }
        }

        Task Call(string method, string json) { try { return c.CallDevToolsProtocolMethodAsync(method, json); } catch (Exception ex) { return Task.FromException(ex); } }

        async void Start()
        {
            on = true;
            frames.DevToolsProtocolEventReceived += OnFrame;
            quiet.Start();
            c.NavigationCompleted += Again;
            try
            {
                // the page keeps acting focused while the mock-up has the keyboard (its caret, its focus styles)
                await Call("Emulation.setFocusEmulationEnabled", "{\"enabled\":true}");
                await Stream();
            }
            catch (Exception ex) { Paths.Log("mock-up frames: " + ex.Message); }
        }

        internal static int Streamed;
        // quality 80: the page's whole view is encoded for each frame, so a smaller JPEG is a faster frame (video)
        async Task Stream() { await Call("Page.enable", "{}"); await Call("Page.startScreencast", "{\"format\":\"jpeg\",\"quality\":80,\"maxWidth\":8192,\"maxHeight\":8192,\"everyNthFrame\":1}"); }

        async void Stop()
        {
            on = false;
            quiet.Stop();
            frames.DevToolsProtocolEventReceived -= OnFrame;
            c.NavigationCompleted -= Again;
            try { await Call("Page.stopScreencast", "{}"); } catch { }
            if (all.ContainsKey(c)) return;   // a new mirror of this tab started meanwhile: its focus emulation stays
            try { await Call("Emulation.setFocusEmulationEnabled", "{\"enabled\":false}"); } catch { }
        }

        // a new page in the tab (it may have a new renderer): the stream again, and a picture of it as it is
        async void Again(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (!on) return;
            foreach (var m in list) m.navigated = true;
            try { await Call("Page.stopScreencast", "{}"); } catch { }
            if (!on) return;   // its last mirror closed meanwhile: no stream without anyone to ack it
            try { await Stream(); } catch { }
            await Still();
        }

        // the frames come when the page changes: a still page gets one picture now
        async Task Still()
        {
            if (shot is { IsCompleted: false } && DateTime.UtcNow - shotAt > TimeSpan.FromSeconds(10)) shot = null;   // never answered: asked again
            if (stilling || shot is { IsCompleted: false }) return;
            stilling = true;
            try
            {
                shot = c.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", "{\"format\":\"jpeg\",\"quality\":92}"); shotAt = DateTime.UtcNow;
                var res = await shot.WaitAsync(TimeSpan.FromSeconds(3));
                if (Decode((string?)JsonNode.Parse(res)?["data"]) is { } img)
                    foreach (var m in list.ToArray()) await m.Frame(img, null, null);
            }
            catch { }
            finally
            {
                stilling = false; last = DateTime.UtcNow;
                stillWait = TimeSpan.FromMilliseconds(Math.Min(2000, stillWait.TotalMilliseconds * 2));   // reset by a frame
            }
        }

        // the newest frame not drawn yet (decoded): a frame that comes while one is drawn replaces it, never piles up
        (BitmapSource Img, double? Sx, double? Sy)? waiting;
        bool drawing;

        async void OnFrame(object? s, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
        {
            var json = e.ParameterObjectAsJson;
            int sid = 0; BitmapSource? img = null; double? sx = null, sy = null;
            // read and decoded off the UI thread (a JPEG of the whole view each time)
            try
            {
                (sid, img, sx, sy) = await Task.Run(() =>
                {
                    var j = JsonNode.Parse(json);
                    var meta = j?["metadata"];
                    return ((int?)j?["sessionId"] ?? 0, Decode((string?)j?["data"]), (double?)meta?["scrollOffsetX"], (double?)meta?["scrollOffsetY"]);
                });
            }
            catch (Exception ex) { Paths.Log("mock-up frame: " + ex.Message); }
            // acked at once: Chromium makes the next frame while this one is drawn (before, a frame waited for the
            // last one's drawing and its page script: a video played at a fraction of its rate)
            if (on) try { _ = Call("Page.screencastFrameAck", "{\"sessionId\":" + sid + "}"); } catch { }
            if (img == null || !on) return;
            Streamed++; last = DateTime.UtcNow; stillWait = TimeSpan.FromMilliseconds(300);
            if (sy is { } y) PageScrolled?.Invoke(c, y);
            waiting = (img, sx, sy);
            if (drawing) return;
            drawing = true;
            try
            {
                while (waiting is { } f && on)
                {
                    waiting = null;
                    foreach (var m in list.ToArray()) await m.Frame(f.Img, f.Sx, f.Sy);
                }
            }
            catch (Exception ex) { Paths.Log("mock-up frame: " + ex.Message); }
            finally { drawing = false; }
        }

        static BitmapSource? Decode(string? b64)
        {
            if (string.IsNullOrEmpty(b64)) return null;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(Convert.FromBase64String(b64));
            img.EndInit();
            img.Freeze();
            return img;
        }
    }
}
