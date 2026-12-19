using System;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Assist;

/// "Imagine a button here": the chat steps aside (it works on in the background) and a placeholder shows where the
/// chat was opened from (the pointer), with the request and a spinner, until the imagination takes its place. A turn
/// that ends without one (a question back, an error) brings the chat back instead.
public partial class BubbleWindow
{
    ImaginingWindow? imagining;

    /// The person's own message asks for an imagination: "imagine" is Computah's word for one (the prompt says so).
    internal static bool AsksToImagine(string text) => Regex.IsMatch(text, @"^\W*imagine\b", RegexOptions.IgnoreCase);

    /// Placeholder up, chat away. Called once the message is on its way.
    void StartImagining(string text)
    {
        EndImagining(made: true);   // an older one: it's replaced, the chat stays where it is
        if (closed) return;
        imagining = new ImaginingWindow(text, anchorX, anchorY);
        imagining.Show();
        Dismiss();   // busy: hidden, its ghost icon by the Computah button says it's working
    }

    /// The imagination arrived (made), or the turn ended without one: the placeholder goes; without one the chat comes
    /// back so its answer is seen.
    void EndImagining(bool made)
    {
        if (imagining == null) return;
        imagining.Close();
        imagining = null;
        if (!made && !closed && !IsVisible) Show();
    }

    /// Where a new imagination with no position of its own goes while a placeholder is up: on it, at the given size.
    System.Drawing.Rectangle? ImaginingSpot(int w, int h) =>
        imagining == null ? null : new System.Drawing.Rectangle(imagining.CenterX - w / 2, imagining.CenterY - h / 2, w, h);

    internal const string ImagineNote =
        "[Computah] The user asked to imagine something: a placeholder for it is showing at the mouse pointer (where they " +
        "pointed). Put the imagination there, at the pointer, unless they named another place.";
}

/// The placeholder: a dashed card with the request and a spinner, centred on a screen point. It never takes the
/// keyboard and stays out of screenshots.
sealed class ImaginingWindow : Window
{
    public readonly int CenterX, CenterY;
    IntPtr hwnd;

    public ImaginingWindow(string text, int x, int y)
    {
        CenterX = x; CenterY = y;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Left = -32000; Top = -32000; Width = 200; Height = 112;
        var accent = Color.FromRgb(0x5C, 0xE1, 0xFF);

        var said = text.Trim();
        if (said.Length > 90) said = said[..87].TrimEnd() + "…";
        var spinner = new Path
        {
            Data = Geometry.Parse("M 7,1 A 6,6 0 1 1 1,7"), Stroke = new SolidColorBrush(accent), StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Width = 14, Height = 14,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(), Margin = new Thickness(6, 0, 0, -2),
        };
        spinner.RenderTransform.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
        var words = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE)), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 10, 14, 10), FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };
        words.Inlines.Add(new Run(said));
        words.Inlines.Add(new InlineUIContainer(spinner) { BaselineAlignment = BaselineAlignment.Center });

        var frame = new Rectangle
        {
            RadiusX = 12, RadiusY = 12, Stroke = new SolidColorBrush(Color.FromArgb(0xCC, accent.R, accent.G, accent.B)),
            StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 }, Fill = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1E, 0x28)),
        };
        var grid = new Grid { Margin = new Thickness(4) };
        grid.Children.Add(frame);
        grid.Children.Add(words);
        Content = grid;

        // a gentle breathing while it waits
        Opacity = 0;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        frame.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.55, TimeSpan.FromSeconds(1.1)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivate(hwnd);
            Native.MakeClickThrough(hwnd);   // unseen by the agent's screenshots, so it mustn't catch its clicks either
            Native.ExcludeFromCapture(hwnd);
            double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int w = (int)Math.Round(Width * s), h = (int)Math.Round(Height * s);
            Native.SetWindowPos(hwnd, IntPtr.Zero, CenterX - w / 2, CenterY - h / 2, w, h, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        };
    }
}
