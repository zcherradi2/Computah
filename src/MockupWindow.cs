using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace Assist;

/// One imagination on the screen: the agent's HTML + CSS drawn into a picture by MockupRenderer (a few shared hidden
/// browsers), shown in a plain transparent always-on-top window, so any number cost little. Drag it anywhere, resize
/// from the corner grip (stretched while dragging, drawn sharp again on release), hover for the Computah face (talk
/// about it) and x (remove it), right-click for the menu. Double-click (or "Make it live") swaps in the real page
/// (LiveMockupWindow) for hover effects, animations and typing; clicking away turns it back into a picture. In
/// screenshots: the agent sees where the person put it.
public sealed class MockupWindow : Window
{
    public string Id { get; }
    public string Html { get; private set; }
    public string? Label { get; private set; }
    /// "3d": a 3D object (Html is its Sculta script), drawn by Sculta and shown with its background cut away; it
    /// starts as a sphere that turns into each new version (Morph). Null: an HTML mockup.
    public string? Kind { get; }
    public bool Is3D => Kind == "3d";
    /// 3D: how it is seen (its picture is drawn from here; turning it in live mode changes it).
    public View3D View { get; private set; }
    /// The person turned or zoomed it in live mode.
    public event Action<MockupWindow>? ViewChanged;
    /// Where it is, in physical screen pixels.
    public Rectangle PxRect { get; private set; }
    public bool MovedByUser { get; private set; }
    public bool ResizedByUser { get; private set; }

    public event Action<MockupWindow>? RemoveRequested;
    public event Action? RemoveAllRequested;
    public event Action? HideAllRequested;
    public event Action<MockupWindow>? ChatRequested;
    public event Action<MockupWindow>? MiniChatRequested;
    public event Action<MockupWindow>? Changed;
    public event Action<MockupWindow>? HistoryRequested;
    /// Live mode the agent turned on ended (the person stopped it).
    public event Action<MockupWindow>? LiveEnded;
    /// A 3D version was drawn (null) or couldn't be (why).
    public event Action<MockupWindow, string?>? Drawn;
    /// Not closed yet.
    public bool IsLoadedOrPending => !isClosed;
    /// The real page is standing in for the picture (live mode): the picture stays hidden meanwhile.
    public bool IsLive => live != null || live3D != null;
    bool isClosed;

    readonly Image picture = new() { Stretch = Stretch.Fill };
    // 3D: the version before, fading out under the new one, and the sphere it all starts from
    readonly Image before = new() { Stretch = Stretch.Uniform, IsHitTestVisible = false };
    readonly System.Windows.Shapes.Ellipse sphere = new()
    {
        IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        RenderTransformOrigin = new Point(0.5, 0.5),
        Fill = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.34, 0.3), Center = new Point(0.42, 0.38), RadiusX = 0.68, RadiusY = 0.68,
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0xF4, 0xFB, 0xFF), 0),
                new GradientStop(Color.FromRgb(0x8F, 0xD8, 0xEE), 0.35),
                new GradientStop(Color.FromRgb(0x3A, 0x7F, 0x9C), 0.8),
                new GradientStop(Color.FromRgb(0x1E, 0x40, 0x52), 1),
            },
        },
    };
    readonly System.Windows.Shapes.Rectangle outline = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(0xF2, 0x5C, 0xE1, 0xFF)), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 2 },
        Visibility = Visibility.Hidden, IsHitTestVisible = false,
    };
    readonly StackPanel tools = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 3, 0), Visibility = Visibility.Hidden };
    readonly Thumb grip = new() { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE, Visibility = Visibility.Hidden };
    IntPtr hwnd;
    int renderGen;
    LiveMockupWindow? live;
    Live3DWindow? live3D;

    public MockupWindow(string id, string html, string? label, Rectangle px, string? kind = null, View3D? view = null)
    {
        View = view ?? new View3D();
        Id = id;
        Html = html;
        Label = label;
        Kind = kind == "3d" ? "3d" : null;
        PxRect = px;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 10; Height = 10;
        Title = "Computah mockup: " + (label ?? id);

        // the grip: a small cyan corner
        var gt = new ControlTemplate(typeof(Thumb));
        var gv = new FrameworkElementFactory(typeof(Border));
        gv.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        gv.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0x5C, 0xE1, 0xFF)));
        gv.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 2, 2));
        gv.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 2, 2));
        gt.VisualTree = gv;
        grip.Template = gt;
        tools.Children.Add(Tool(DockWindow.LoadFace() is { } face ? new Image { Source = face, Width = 15, Height = 15 } : new TextBlock { Text = "C" },
                                "Talk about this imagination", () => MiniChatRequested?.Invoke(this)));
        tools.Children.Add(Tool(new TextBlock { Text = "✕", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold },
                                "Remove this imagination", () => RemoveRequested?.Invoke(this)));
        // the whole box answers the mouse, its transparent parts too: Windows lets clicks fall through fully transparent
        // pixels of a transparent window, so the background is 1/255 opaque (invisible, but there)
        var root = new Grid { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
        if (Is3D)
        {
            picture.Stretch = Stretch.Uniform;
            picture.RenderTransformOrigin = before.RenderTransformOrigin = new Point(0.5, 0.5);
            picture.RenderTransform = new ScaleTransform(1, 1);
            root.Children.Add(sphere);
            root.Children.Add(before);
            Breathe(true);
            root.SizeChanged += (_, _) => sphere.Width = sphere.Height = Math.Max(8, Math.Min(root.ActualWidth, root.ActualHeight) * 0.42);
        }
        root.Children.Add(picture);
        root.Children.Add(outline);
        root.Children.Add(tools);
        root.Children.Add(grip);
        Content = root;

        root.MouseEnter += (_, _) => Hover(true);
        root.MouseLeave += (_, _) => { if (!grip.IsDragging) Hover(false); };
        root.MouseLeftButtonDown += OnPress;
        root.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowMenu(); };
        grip.DragDelta += (_, e) =>
        {
            double dpi = Dpi();
            Place(new Rectangle(PxRect.X, PxRect.Y, PxRect.Width + (int)(e.HorizontalChange * dpi), PxRect.Height + (int)(e.VerticalChange * dpi)));
        };
        grip.DragCompleted += (_, _) =>
        {
            ResizedByUser = true;
            Changed?.Invoke(this);
            _ = Rerender();
        };

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivate(hwnd);
            Place(PxRect);
        };
        // after OwnWindows' class handler (it hides Computah's windows from captures): imaginations stay in screenshots
        Loaded += async (_, _) =>
        {
            Native.SetCaptureExcluded(hwnd, false);
            await Rerender();
        };
    }

    Border Tool(UIElement content, string tip, Action click)
    {
        var b = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Margin = new Thickness(3, 0, 0, 0), Cursor = Cursors.Hand, ToolTip = tip,
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1C, 0x1E, 0x28)), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xBF, 0x5C, 0xE1, 0xFF)),
            Child = new Viewbox { Child = content, Width = 13, Height = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x31, 0x40));
        b.MouseLeave += (_, _) => b.Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1C, 0x1E, 0x28));
        b.MouseLeftButtonDown += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    void Hover(bool on)
    {
        var v = on ? Visibility.Visible : Visibility.Hidden;
        outline.Visibility = tools.Visibility = grip.Visibility = v;
    }

    /// The picture shown now (tests).
    internal System.Windows.Media.Imaging.BitmapSource? Picture => picture.Source as System.Windows.Media.Imaging.BitmapSource;

    double Dpi() => PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;

    void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { e.Handled = true; GoLive(); return; }
        var before = PxRect;
        try { DragMove(); } catch { }
        if (Native.GetWindowRect(hwnd, out var r))
        {
            var now = new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            if (now.Location != before.Location)
            {
                PxRect = now;
                MovedByUser = true;
                Changed?.Invoke(this);
            }
        }
    }

    /// New content from the agent (same id). Position and size follow the agent only until the person changes them.
    public void Update(string html, string? label, Rectangle? px)
    {
        Label = label ?? Label;
        Title = "Computah mockup: " + (Label ?? Id);
        if (px is { } r)
            Place(new Rectangle(MovedByUser ? PxRect.X : r.X, MovedByUser ? PxRect.Y : r.Y,
                                ResizedByUser ? PxRect.Width : r.Width, ResizedByUser ? PxRect.Height : r.Height));
        Html = html;
        live?.Update(html, Label, PxRect);   // the live page shows the new version too
        if (live3D is { } l3 && Html.Trim().Length > 0)
            _ = Sculta.Load(Html).ContinueWith(t => { if (t.Result.Model is { } m && live3D == l3) l3.Load(m); }, TaskScheduler.FromCurrentSynchronizationContext());
        _ = Rerender();
    }

    void Place(Rectangle r)
    {
        PxRect = new Rectangle(r.X, r.Y, Math.Max(16, r.Width), Math.Max(12, r.Height));
        if (hwnd != IntPtr.Zero)
            Native.SetWindowPos(hwnd, IntPtr.Zero, PxRect.X, PxRect.Y, PxRect.Width, PxRect.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// Draws the page again at the current size (the newest request wins).
    async Task Rerender()
    {
        int gen = ++renderGen;
        if (Is3D)
        {
            if (Html.Trim().Length == 0) return;   // nothing yet: the sphere
            var (model, error) = await Sculta.Load(Html);
            if (gen != renderGen || isClosed) return;
            if (model != null) Morph(Scene3D.Picture(model, PxRect.Width, PxRect.Height, View));
            ToolTip = error != null ? "This version didn't draw: " + error : null;
            Drawn?.Invoke(this, error);
            return;
        }
        var bmp = await MockupRenderer.Render(Html, PxRect.Width, PxRect.Height);
        if (gen != renderGen || isClosed) return;
        if (bmp != null) picture.Source = bmp;
    }

    // ---------- 3D: from a sphere to the object ----------

    /// The sphere breathes until the first version is drawn.
    void Breathe(bool on)
    {
        var scale = new ScaleTransform(1, 1);
        sphere.RenderTransform = scale;
        if (!on) return;
        var pulse = new System.Windows.Media.Animation.DoubleAnimation(0.94, 1.05, TimeSpan.FromSeconds(1.4))
        {
            AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
    }

    /// The same version from its new view or size: at once, no morph (it's the same thing, seen as the person left it).
    void Redraw3D()
    {
        int gen = ++renderGen;
        _ = Sculta.Load(Html).ContinueWith(t =>
        {
            if (gen != renderGen || isClosed || t.Result.Model is not { } m) return;
            picture.BeginAnimation(OpacityProperty, null);
            picture.Opacity = 1;
            picture.Source = Scene3D.Picture(m, PxRect.Width, PxRect.Height, View);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// The new version grows out of what showed before (the sphere, then each earlier version), which fades away.
    void Morph(System.Windows.Media.Imaging.BitmapSource next)
    {
        var dur = TimeSpan.FromMilliseconds(1100);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut };
        System.Windows.Media.Animation.DoubleAnimation A(double from, double to) => new(from, to, dur) { EasingFunction = ease };
        if (picture.Source != null)
        {
            before.Source = picture.Source;
            before.RenderTransform = new ScaleTransform(1, 1);
            before.BeginAnimation(OpacityProperty, A(1, 0));
            ((ScaleTransform)before.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, A(1, 1.04));
            ((ScaleTransform)before.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, A(1, 1.04));
        }
        else
        {
            // the first one: the sphere swells into it and dissolves
            Breathe(false);
            var s = (ScaleTransform)sphere.RenderTransform;
            s.BeginAnimation(ScaleTransform.ScaleXProperty, A(1, 1.6));
            s.BeginAnimation(ScaleTransform.ScaleYProperty, A(1, 1.6));
            sphere.BeginAnimation(OpacityProperty, A(1, 0));
        }
        picture.Source = next;
        picture.BeginAnimation(OpacityProperty, A(0, 1));
        var grow = (ScaleTransform)picture.RenderTransform;
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, A(0.9, 1));
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, A(0.9, 1));
    }

    async Task SaveModel()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = string.Join("_", (Label ?? Id).Split(System.IO.Path.GetInvalidFileNameChars())),
            Filter = "glTF model (*.glb)|*.glb|3D printing (*.stl)|*.stl|3D printing (*.3mf)|*.3mf|Wavefront (*.obj)|*.obj|CAD (*.step)|*.step",
        };
        if (dlg.ShowDialog() != true) return;
        var why = await Sculta.Export(Html, dlg.FileName);
        if (why != null) MessageBox.Show(why, "Computah: the model wasn't saved");
    }

    // ---------- live mode ----------

    /// The real page at the same place while the person uses it; back to a picture when they click away.
    void GoLive()
    {
        if (Is3D) { _ = GoLive3D(); return; }
        if (live != null) { live.Activate(); return; }
        live = new LiveMockupWindow(Id, Html, Label, PxRect);
        var l = live;
        l.RemoveRequested += _ => { l.Close(); RemoveRequested?.Invoke(this); };
        l.RemoveAllRequested += () => { l.Close(); RemoveAllRequested?.Invoke(); };
        l.HideAllRequested += () => { l.Close(); HideAllRequested?.Invoke(); };
        l.ChatRequested += _ => ChatRequested?.Invoke(this);
        l.MiniChatRequested += _ => MiniChatRequested?.Invoke(this);
        l.Closed += (_, _) =>
        {
            live = null;
            if (isClosed) return;
            // it may have been moved or resized while live
            if (l.PxRect != PxRect)
            {
                bool resized = l.PxRect.Size != PxRect.Size;
                MovedByUser |= l.PxRect.Location != PxRect.Location;
                ResizedByUser |= resized;
                Place(l.PxRect);
                Changed?.Invoke(this);
                if (resized) _ = Rerender();
            }
            Show();
        };
        Hide();
        l.Show();
        l.Activate();
    }

    /// 3D: the model itself at the same place, to turn and zoom; back to the picture when the person clicks away.
    /// Live mode on or off for the agent (live="true"): a 3D one stays on, turning, until the person stops it; an HTML
    /// one is the live page as usual.
    public void SetLive(bool on)
    {
        if (!on) { try { live3D?.Close(); } catch { } try { live?.Close(); } catch { } return; }
        if (Is3D) { if (live3D == null) _ = GoLive3D(stays: true); }
        else GoLive();
    }

    async Task GoLive3D(bool stays = false)
    {
        if (live3D != null) { if (!live3D.Stays) live3D.Activate(); return; }
        if (Html.Trim().Length == 0) return;   // still the sphere: nothing to turn yet
        var l = live3D = new Live3DWindow(Label, PxRect, View, stays);
        l.ShowStatus("…");
        l.Closed += (_, _) =>
        {
            live3D = null;
            if (isClosed) return;
            if (l.Stays) LiveEnded?.Invoke(this);
            // the picture as the person left it: from the view the live one had
            bool turned = l.View != View;
            if (turned) { View = l.View; ViewChanged?.Invoke(this); }
            if (l.PxRect != PxRect)
            {
                bool resized = l.PxRect.Size != PxRect.Size;
                MovedByUser |= l.PxRect.Location != PxRect.Location;
                ResizedByUser |= resized;
                Place(l.PxRect);
                Changed?.Invoke(this);
                if (resized) turned = true;
            }
            if (turned) Redraw3D();
            Show();
        };
        Hide();
        l.Show();
        if (!stays) l.Activate();
        var (model, error) = await Sculta.Load(Html);
        if (live3D != l) return;
        if (model == null) { l.ShowStatus("It couldn't be shown live: " + error); return; }
        l.Load(model);
    }

    void ShowMenu()
    {
        var menu = new ContextMenu();
        void Item(string header, Action a) { var m = new MenuItem { Header = header }; m.Click += (_, _) => a(); menu.Items.Add(m); }
        menu.Items.Add(new MenuItem { Header = (Is3D ? "3D imagination: " : "Imagination: ") + (Label ?? Id), IsEnabled = false });
        Item("Chat about this", () => ChatRequested?.Invoke(this));
        if (Is3D)
        {
            Item("Make it live (turn it, zoom)", GoLive);
            Item("Save the model… (.glb, .stl, .3mf, .obj, .step)", () => _ = SaveModel());
            Item("Copy its script", () => { try { Clipboard.SetText(Html); } catch { } });
        }
        else
        {
            Item("Make it live (hover, animations, typing)", GoLive);
            Item("Copy its HTML", () => { try { Clipboard.SetText(Html); } catch { } });
        }
        Item("Draw it again", () => _ = Rerender());
        Item("History… (its chat and versions)", () => HistoryRequested?.Invoke(this));
        menu.Items.Add(new Separator());
        Item("Hide all imaginations", () => HideAllRequested?.Invoke());
        Item("Remove", () => RemoveRequested?.Invoke(this));
        Item("Remove all imaginations", () => RemoveAllRequested?.Invoke());
        menu.PlacementTarget = this;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        isClosed = true;   // (before its live window closes: closing with it isn't the person stopping it)
        try { live?.Close(); } catch { }
        try { live3D?.Close(); } catch { }
        base.OnClosed(e);
    }
}
