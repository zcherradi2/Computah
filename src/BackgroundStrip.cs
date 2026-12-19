using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace Assist;

/// Sessions working with their bubble closed: a row of see-through Computah icons next to the floating button,
/// growing toward the side of the screen with room (left of a button on the right half, right of one on the left).
/// Working ones pulse; finished ones stay solid until opened. Hovering one shows its title, what it's doing, and
/// Open / Stop (or Close once it's done). Click the icon to open the conversation.
sealed class BackgroundStrip : Window
{
    readonly Func<Native.RECT?> anchor;       // the floating button's rectangle (null: it's hidden)
    readonly StackPanel row = new() { Orientation = Orientation.Horizontal };
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Dictionary<SessionRecord, Ghost> ghosts = new();
    IReadOnlyList<SessionRecord> current = Array.Empty<SessionRecord>();

    public event Action<SessionRecord>? OpenRequested, StopRequested, CloseRequested, ReviewRequested, HangUpRequested;

    public BackgroundStrip(Func<Native.RECT?> anchor)
    {
        this.anchor = anchor;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight; WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -10000; Top = -10000; Title = "Computah background sessions";
        Content = row;
        SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
        SizeChanged += (_, _) => Place();
        tick.Tick += (_, _) => { foreach (var g in ghosts.Values) g.Update(); };
    }

    /// Closed (Windows closed it, or at shutdown): it can't be shown again; the app makes a new one.
    public bool IsClosed { get; private set; }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        base.OnClosed(e);
    }

    /// Shows these sessions (in this order); hides the strip when there are none.
    public void Show(IReadOnlyList<SessionRecord> recs)
    {
        if (IsClosed) return;
        bool leftwardsNow = GrowsLeft();
        if (recs.SequenceEqual(current) && leftwardsNow == (row.FlowDirection == FlowDirection.RightToLeft) && (recs.Count == 0 || IsVisible))
        {
            foreach (var g in ghosts.Values) g.Update();   // same sessions: just refresh their state
            Place();
            return;
        }
        current = recs.ToList();
        foreach (var gone in ghosts.Keys.Except(recs).ToList()) { ghosts[gone].ClosePopup(); ghosts.Remove(gone); }
        row.Children.Clear();
        // nearest the button first: on the left side the row grows leftwards
        bool leftwards = GrowsLeft();
        row.FlowDirection = leftwards ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        foreach (var r in recs)
        {
            if (!ghosts.TryGetValue(r, out var g)) ghosts[r] = g = new Ghost(this, r);
            g.FlowDirection = FlowDirection.LeftToRight;
            g.Update();
            row.Children.Add(g);
        }
        if (recs.Count == 0) { tick.Stop(); Hide(); return; }
        tick.Start();
        if (!IsVisible) base.Show();
        Place();
    }

    bool GrowsLeft()
    {
        if (anchor() is not { } a) return true;
        var screen = WF.Screen.FromPoint(new System.Drawing.Point((a.Left + a.Right) / 2, (a.Top + a.Bottom) / 2)).WorkingArea;
        return (a.Left + a.Right) / 2 > screen.Left + screen.Width / 2;
    }

    public void Place()
    {
        if (!IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.GetWindowRect(hwnd, out var me);
        int w = me.Right - me.Left, h = me.Bottom - me.Top, x, y;
        if (anchor() is { } a)
        {
            y = (a.Top + a.Bottom) / 2 - h / 2;
            x = GrowsLeft() ? a.Left - w + 6 : a.Right - 6;
        }
        else
        {
            var wa = WF.Screen.PrimaryScreen!.WorkingArea;
            x = wa.Right - w - 18; y = wa.Bottom - h - 18;
        }
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// One session's icon and its hover card.
    sealed class Ghost : Grid
    {
        readonly BackgroundStrip strip;
        readonly SessionRecord rec;
        readonly Image face;
        readonly DropShadowEffect glow = new() { Color = Color.FromRgb(0x5C, 0xE1, 0xFF), ShadowDepth = 0, BlurRadius = 16, Opacity = 0 };
        readonly Ellipse doneDot;
        readonly Border phone;   // on a call: a green phone on the icon
        readonly Popup popup;
        readonly TextBlock title = new() { FontWeight = FontWeights.SemiBold, FontSize = 12.5, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
        readonly TextBlock state = new() { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xB1, 0xC6)), Margin = new Thickness(0, 2, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260 };
        readonly Button stopBtn, hangUpBtn = null!;
        readonly Button reviewBtn = null!;
        readonly DispatcherTimer leave = new() { Interval = TimeSpan.FromMilliseconds(350) };
        bool? wasWorking;
        static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0x9A)), Amber = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x5C));

        public Ghost(BackgroundStrip strip, SessionRecord rec)
        {
            this.strip = strip;
            this.rec = rec;
            Width = 50; Height = 50; Margin = new Thickness(2, 0, 2, 0); Cursor = Cursors.Hand; Background = Brushes.Transparent;
            face = new Image { Source = DockWindow.LoadFace(), Width = 40, Height = 40, Opacity = 0.42, Effect = glow };
            RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
            Children.Add(face);
            doneDot = new Ellipse
            {
                Width = 11, Height = 11, Fill = new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0x9A)), Stroke = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1F)),
                StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            };
            Children.Add(doneDot);
            phone = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Green, BorderBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1F)),
                BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 1, 0), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
                Child = new TextBlock { Text = "\uE717", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 9, Foreground = Brushes.Black,
                                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            Children.Add(phone);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(MakeButton("Open", false, () => { ClosePopup(); strip.OpenRequested?.Invoke(rec); }));
            hangUpBtn = MakeButton("Hang up", true, () => { ClosePopup(); strip.HangUpRequested?.Invoke(rec); });
            buttons.Children.Add(hangUpBtn);
            stopBtn = MakeButton("Stop", true, () => { ClosePopup(); if (IsWorking) strip.StopRequested?.Invoke(rec); else strip.CloseRequested?.Invoke(rec); });
            buttons.Children.Add(stopBtn);
            reviewBtn = MakeButton("Decisions", false, () => { ClosePopup(); strip.ReviewRequested?.Invoke(rec); });
            buttons.Children.Add(reviewBtn);
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1E, 0x28)), CornerRadius = new CornerRadius(10),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(8),
                Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5 },
                Child = new StackPanel { Children = { title, state, buttons } },
            };
            card.MouseEnter += (_, _) => leave.Stop();
            card.MouseLeave += (_, _) => leave.Start();
            popup = new Popup
            {
                Child = card, PlacementTarget = this, Placement = PlacementMode.Top, AllowsTransparency = true,
                StaysOpen = true, PopupAnimation = PopupAnimation.Fade, HorizontalOffset = -20,
            };
            leave.Tick += (_, _) => { leave.Stop(); if (!IsMouseOver && !card.IsMouseOver) ClosePopup(); };

            MouseEnter += (_, _) => { leave.Stop(); Update(); popup.IsOpen = true; face.Opacity = 0.95; };
            MouseLeave += (_, _) => { leave.Start(); Update(); };
            MouseLeftButtonUp += (_, _) => { ClosePopup(); strip.OpenRequested?.Invoke(rec); };
        }

        bool IsWorking => rec.Window?.IsWorking == true;

        public void ClosePopup() { leave.Stop(); popup.IsOpen = false; }

        public void Update()
        {
            bool working = IsWorking, onCall = rec.Window?.OnCall == true;
            phone.Visibility = onCall ? Visibility.Visible : Visibility.Collapsed;
            hangUpBtn.Visibility = onCall ? Visibility.Visible : Visibility.Collapsed;
            stopBtn.Visibility = onCall && !working ? Visibility.Collapsed : Visibility.Visible;   // Close would end the call too: Hang up says it
            title.Text = rec.Title;
            state.Text = rec.Window?.WorkState ?? "";
            ((TextBlock)stopBtn.Content).Text = working ? "Stop" : "Close";
            stopBtn.ToolTip = working ? "Stop everything this session is doing (the conversation is kept)" : "Close this session's bubble (the conversation is kept in Sessions)";
            bool needsYou = rec.Window?.NeedsYou == true;
            int toReview = rec.Decisions.Count(d => d.Status == "pending");
            reviewBtn.Visibility = toReview > 0 ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)reviewBtn.Content).Text = $"{toReview} decision{(toReview == 1 ? "" : "s")}";
            doneDot.Visibility = (working && !needsYou) || (onCall && !needsYou) ? Visibility.Collapsed : Visibility.Visible;
            doneDot.Fill = needsYou ? Amber : Green;
            if (!IsMouseOver) face.Opacity = working ? 0.42 : 0.8;
            if (wasWorking != working)
            {
                glow.BeginAnimation(DropShadowEffect.OpacityProperty, working
                    ? new DoubleAnimation(0.1, 0.9, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
                    : null);
                if (!working) glow.Opacity = 0;
                wasWorking = working;
            }
        }

        static Button MakeButton(string text, bool danger, Action click)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = text, FontSize = 12, Foreground = danger ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x80)) : Brushes.White },
                Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(0), Focusable = false,
            };
            b.Template = Template();
            b.Click += (_, _) => click();
            return b;
        }

        static ControlTemplate Template()
        {
            var t = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            t.VisualTree = bd;
            return t;
        }
    }
}
