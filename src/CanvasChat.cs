using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// The canvas's small chat (Alt in a canvas, or right-click > Ask about this…): one line to say what to spawn,
/// change or imagine. It goes to the canvas's session; the agent's short answer shows here, its changes in the canvas.
sealed class CanvasChat : Window
{
    // closing makes the window lose focus, and losing focus closes it: a second Close while closing throws
    bool closing;
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e) { closing = true; base.OnClosing(e); }
    public new void Close() { if (!closing) base.Close(); }

    /// (text, pasted images as JPEG base64)
    public event Action<string, System.Collections.Generic.List<string>>? Send;
    readonly System.Collections.Generic.List<string> images = new();
    readonly WrapPanel thumbs = new() { Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    readonly WrapPanel chips = new() { Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    readonly TextBox input;
    readonly TextBlock reply;
    readonly TextBlock status;

    static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x96));
    static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x5C, 0xE1, 0xFF));

    /// Shown off the screens and never taking the keyboard (tests).
    public bool Quiet { get; init; }

    public CanvasChat(string canvas, string? about, string? hintText = null)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = 400;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var head = new TextBlock
        {
            Text = about != null ? "About " + about : "Canvas · " + canvas, FontSize = 11.5, Foreground = Muted,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 0, 6),
        };
        input = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x27, 0x28, 0x2D)), Foreground = Fg, CaretBrush = Fg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 7, 8, 7), FontSize = 13.5, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MaxHeight = 120,
        };
        status = new TextBlock { FontSize = 11.5, Foreground = Accent, Margin = new Thickness(2, 6, 0, 0), Visibility = Visibility.Collapsed };
        reply = new TextBlock { FontSize = 12.5, Foreground = Fg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 6, 0, 0), Visibility = Visibility.Collapsed, MaxHeight = 200 };
        var hint = new TextBlock { Text = hintText ?? "Enter: send · click things in the canvas to point at them · Esc: close", FontSize = 10.5, Foreground = Muted, Margin = new Thickness(2, 6, 0, 0) };
        var sp = new StackPanel();
        sp.Children.Add(head);
        sp.Children.Add(chips);
        sp.Children.Add(thumbs);
        sp.Children.Add(input);
        sp.Children.Add(status);
        sp.Children.Add(reply);
        sp.Children.Add(hint);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x1C, 0x1E, 0x28)), CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(10),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.5 },
            Child = sp,
        };

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (input.Text.Trim().Length > 0 || images.Count > 0))
            {
                e.Handled = true;
                var text = input.Text.Trim();
                if (text.Length == 0) text = "Look at the pasted image(s).";
                input.Clear();
                reply.Visibility = Visibility.Collapsed;
                status.Text = "Working on it…";
                status.Visibility = Visibility.Visible;
                var sent = new System.Collections.Generic.List<string>(images);
                images.Clear();
                thumbs.Children.Clear();
                thumbs.Visibility = Visibility.Collapsed;
                Send?.Invoke(text, sent);
            }
        };
        // Ctrl+V with an image on the clipboard: a thumbnail here, sent with the message (text pastes as usual)
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsText() || !System.Windows.Forms.Clipboard.ContainsImage()) return;
                using var img = System.Windows.Forms.Clipboard.GetImage();
                if (img == null) return;
                if (images.Count >= 4) { e.Handled = true; return; }
                var jpeg = Img.ScaledJpeg(img, 1568, 1_250_000).b64;
                images.Add(jpeg);
                var bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit();
                bi.StreamSource = new System.IO.MemoryStream(Convert.FromBase64String(jpeg));
                bi.DecodePixelHeight = 80;
                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                var thumb = new Border
                {
                    Width = 56, Height = 40, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 6, 0),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                    Background = new ImageBrush(bi) { Stretch = Stretch.UniformToFill }, ToolTip = $"{img.Width}×{img.Height} image · click to remove", Cursor = Cursors.Hand,
                };
                var mine = jpeg;
                thumb.MouseLeftButtonUp += (_, _) => { images.Remove(mine); thumbs.Children.Remove(thumb); if (images.Count == 0) thumbs.Visibility = Visibility.Collapsed; };
                thumbs.Children.Add(thumb);
                thumbs.Visibility = Visibility.Visible;
                e.Handled = true;
            }
            catch (Exception ex) { Paths.Log("mini chat paste: " + ex.Message); }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        // clicked elsewhere, nothing pending: it closes; a click in its canvas (pointing at things) keeps it
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() => { if (status.Visibility != Visibility.Visible && Owner?.IsActive != true && !IsActive) Close(); }, System.Windows.Threading.DispatcherPriority.Background);
        SourceInitialized += (_, _) =>
        {
            if (Quiet) { Left = -20000; Top = 0; return; }
            // at the pointer, kept on its screen
            Native.GetCursorPos(out var p);
            var wa = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).WorkingArea;
            var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
            int w = (int)(Width * dpi);
            int x = Math.Clamp(p.X - 20, wa.Left, wa.Right - w), y = Math.Clamp(p.Y + 12, wa.Top, wa.Bottom - (int)(220 * dpi));
            Native.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER);
        };
        Loaded += (_, _) => { if (Quiet) return; Activate(); input.Focus(); };
    }

    /// Sends this at once (a request made from a menu, like baking), showing it as sent.
    Border Chip(string text, Brush bg) => new()
    {
        Background = bg, CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 2, 8, 3), Margin = new Thickness(0, 0, 5, 4),
        Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = Brushes.White, MaxWidth = 340, TextTrimming = TextTrimming.CharacterEllipsis },
    };

    /// Something the user clicked in the canvas while this chat is open: "1 · h2 "Pricing"".
    public void AddPoint(int n, string label)
    {
        chips.Children.Add(Chip($"{n} · {(label.Length > 40 ? label[..40] + "…" : label)}", new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED))));
        chips.Visibility = Visibility.Visible;
        if (!Quiet) { Activate(); input.Focus(); }
    }

    internal int PointCount => chips.Children.Count;
    internal string ReplyText => reply.Visibility == Visibility.Visible ? reply.Text : "";

    /// The element the agent just changed: one click says "not like that" (its before and after go along).
    public void OfferNotLikeThat(Action send)
    {
        var b = Chip("Not like that", new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09)));
        b.Cursor = Cursors.Hand; b.ToolTip = "Tell the agent this last change isn't what you wanted (it gets the before and after)";
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; chips.Children.Remove(b); send(); };
        chips.Children.Insert(0, b);
        chips.Visibility = Visibility.Visible;
    }

    public void SendNow(string text)
    {
        reply.Text = "You: " + text;
        reply.Foreground = Muted;
        reply.Visibility = Visibility.Visible;
        status.Text = "Working on it…";
        status.Visibility = Visibility.Visible;
        Send?.Invoke(text, new System.Collections.Generic.List<string>());
    }

    /// What's happening with the message (the helper thinking, the main agent asked).
    public void Working(string text) { status.Text = text; status.Visibility = Visibility.Visible; }

    /// The agent's answer (its text; its changes are already in the canvas).
    public void ShowReply(string text)
    {
        status.Visibility = Visibility.Collapsed;
        reply.Foreground = Fg;
        text = text.Trim();
        reply.Text = text.Length == 0 ? "Done." : text.Length > 500 ? text[..500] + "…" : text;
        reply.Visibility = Visibility.Visible;
        input.Focus();
    }
}
