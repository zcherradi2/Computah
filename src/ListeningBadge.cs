using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Assist;

/// Shown for as long as Computah records the computer's sound (computah_listen), so listening never runs unseen:
/// a round icon with a pulsing red ring, on top of everything, that can be dragged anywhere. Clicking it offers
/// Open the session (the one that started it) and Stop listening. It never takes the keyboard.
sealed class ListeningBadge : Window
{
    const double Size = 46;
    static Point? lastSpot;   // where the person left it (for this run of Computah)

    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Func<string> describe;
    readonly Border face;

    public event Action? OpenRequested, StopRequested;
    public Func<bool> CanOpen { get; set; } = () => true;
    public bool IsClosed { get; private set; }

    /// describe: who is listening ("for “Taxes 2026”"), shown on the icon's tip and menu.
    public ListeningBadge(Func<string> describe)
    {
        this.describe = describe;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Width = Size + 16; Height = Size + 16; WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "Computah is listening";

        var ring = new Ellipse
        {
            Width = Size + 10, Height = Size + 10, Stroke = new SolidColorBrush(Color.FromRgb(0xE5, 0x53, 0x4B)), StrokeThickness = 3,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
        var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromSeconds(0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        ring.BeginAnimation(OpacityProperty, pulse);
        face = new Border
        {
            Width = Size, Height = Size, CornerRadius = new CornerRadius(Size / 2),
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x2B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand,
            Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.45 },
            Child = new TextBlock
            {
                Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 20,
                Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var root = new Grid { Background = Brushes.Transparent };
        root.Children.Add(ring);
        root.Children.Add(face);
        Content = root;
        ToolTipService.SetInitialShowDelay(face, 200);
        UpdateTip();

        face.MouseLeftButtonDown += OnMouseDown;
        face.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowMenu(); };
        SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => Place();
        clock.Tick += (_, _) => UpdateTip();
        clock.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        clock.Stop();
        base.OnClosed(e);
    }

    string Elapsed() => SystemAudio.Since is { } t ? ListenTool.Clock(DateTime.Now - t) : "";

    internal string Headline() => $"Listening to the computer's sound {describe()} · {Elapsed()}".Replace("  ", " ").Trim(' ', '·');

    void UpdateTip() => face.ToolTip = Headline() + "\nClick to stop it or open the session. Drag to move.";

    void Place()
    {
        var area = SystemParameters.WorkArea;
        var spot = lastSpot ?? new Point(area.Right - Width - 24, area.Bottom - Height - 120);
        Left = Math.Clamp(spot.X, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width);
        Top = Math.Clamp(spot.Y, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height);
    }

    void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        double x = Left, y = Top;
        try { DragMove(); } catch { }
        if (Math.Abs(Left - x) + Math.Abs(Top - y) < 4) ShowMenu();
        else lastSpot = new Point(Left, Top);
    }

    void ShowMenu()
    {
        var menu = new ContextMenu { PlacementTarget = face, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = Headline(), IsEnabled = false });
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "Open the session", IsEnabled = CanOpen() };
        open.Click += (_, _) => OpenRequested?.Invoke();
        var stop = new MenuItem { Header = "Stop listening", FontWeight = FontWeights.SemiBold };
        stop.Click += (_, _) => StopRequested?.Invoke();
        menu.Items.Add(open);
        menu.Items.Add(stop);
        menu.IsOpen = true;
    }
}
