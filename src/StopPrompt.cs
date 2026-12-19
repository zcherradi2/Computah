using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Assist;

/// The user moved the mouse while Computah was acting: a small card by the pointer asks "Stop Computah?".
/// Stop (or Esc) stops; Continue, or no answer within a few seconds, lets it carry on. It never takes the focus.
static class StopPrompt
{
    public static Task<bool> AskAsync(EscWatch esc, int seconds = 8)
    {
        var tcs = new TaskCompletionSource<bool>();
        int left = seconds;
        var countdown = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xB1, 0xC6)), Margin = new Thickness(0, 2, 0, 9) };
        void Count() => countdown.Text = $"Computah continues in {left} s if you don't answer.";
        Count();

        Window? w = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        int ticks = 0;
        void Finish(bool stop)
        {
            if (!tcs.TrySetResult(stop)) return;
            timer.Stop();
            w?.Close();
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(Btn("Stop", Color.FromRgb(0xE5, 0x48, 0x4D), Brushes.White, () => Finish(true)));
        buttons.Children.Add(Btn("Continue", Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), Brushes.White, () => Finish(false)));
        w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Topmost = true, ShowActivated = false, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, Title = "Computah: stop?",
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x1C, 0x1E, 0x28)), CornerRadius = new CornerRadius(12),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0x8A, 0x80)), BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 11, 14, 12), Margin = new Thickness(10),
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55 },
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "You moved the mouse. Stop Computah?", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White },
                        countdown, buttons,
                    },
                },
            },
        };
        w.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            Native.MakeNoActivate(h);
            // next to the pointer (below-right, or above-left near the screen's edge), in physical pixels
            Native.GetCursorPos(out var p);
            Native.GetWindowRect(h, out var r);
            int ww = r.Right - r.Left, wh = r.Bottom - r.Top;
            var wa = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).WorkingArea;
            int x = p.X + 18 + ww > wa.Right ? p.X - ww - 8 : p.X + 18;
            int y = p.Y + 18 + wh > wa.Bottom ? p.Y - wh - 8 : p.Y + 18;
            Native.SetWindowPos(h, IntPtr.Zero, Math.Max(wa.Left, x), Math.Max(wa.Top, y), 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        };
        w.Closed += (_, _) => { timer.Stop(); tcs.TrySetResult(false); };
        timer.Tick += (_, _) =>
        {
            if (esc.Pressed) { Finish(true); return; }      // Esc during the question is a clear stop
            if (++ticks % 10 != 0) return;
            if (--left <= 0) { Finish(false); return; }
            Count();
        };
        w.Show();
        timer.Start();
        return tcs.Task;
    }

    static Button Btn(string text, Color bg, Brush fg, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
            Background = new SolidColorBrush(bg), Padding = new Thickness(16, 5, 16, 6), Margin = new Thickness(0, 0, 8, 0),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Focusable = false,
        };
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        t.VisualTree = bd;
        b.Template = t;
        b.Click += (_, _) => click();
        return b;
    }
}
