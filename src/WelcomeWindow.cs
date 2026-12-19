using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// First run, after the agent picker: one card that says what Computah does, asks how much it may do with the mouse
/// and keyboard (Settings.Control; new installs start at "off"), and offers the tour (FirstLook.StartTour: a practice
/// page in the person's own browser). Esc or "Skip" leaves the setting as it is and skips the tour.
sealed class WelcomeWindow : Window
{
    static readonly Brush Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = Frozen(Color.FromRgb(0x9A, 0x9C, 0xA8));
    static readonly Brush Accent = Frozen(Color.FromRgb(0x5C, 0xE1, 0xFF));

    /// True when the person chose the tour.
    public bool Tour { get; private set; }
    /// The control setting they picked (null: closed without picking).
    public string? Control { get; private set; }

    internal static readonly (string Value, string Title, string Detail)[] Choices =
    {
        ("ask", "Yes, but ask me first", "It shows the clicks and keys it wants to make and waits for your OK. Recommended."),
        ("off", "No, only point and explain", "It shows you where to click. If it wants to do it itself, it asks for permission."),
        ("on", "Yes, without asking", "It just does it, but still asks before risky steps like Send, Pay or Delete. Esc stops it."),
    };

    readonly Border[] options = new Border[Choices.Length];
    string picked = "ask";

    public WelcomeWindow(string name)
    {
        Title = "Welcome to Computah";
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = true; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = name.Length > 0 ? $"Welcome to Computah, {name}" : "Welcome to Computah",
            Foreground = Fg, FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Press Alt+A in any app. Computah sees your screen, answers next to your pointer, and can point at things or do them for you.",
            Foreground = Muted, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 18),
        });
        stack.Children.Add(new TextBlock { Text = "May it use your mouse and keyboard?", Foreground = Fg, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        for (int i = 0; i < Choices.Length; i++)
        {
            var (value, title, detail) = Choices[i];
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = title, Foreground = Fg, FontSize = 14, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = detail, Foreground = Muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            var b = new Border { Child = text, Padding = new Thickness(14, 9, 14, 10), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand };
            b.MouseLeftButtonUp += (_, _) => Pick(value);
            options[i] = b;
            stack.Children.Add(b);
        }
        stack.Children.Add(new TextBlock { Text = "You can change this any time: tray icon → Mouse & keyboard control.", Foreground = Muted, FontSize = 12, Margin = new Thickness(2, 0, 0, 18) });

        var tour = Button("Start the 2-minute tour", primary: true);
        tour.Click += (_, _) => { Tour = true; Control = picked; Close(); };
        var skip = Button("Skip the tour", primary: false);
        skip.Click += (_, _) => { Control = picked; Close(); };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(skip);
        row.Children.Add(tour);
        stack.Children.Add(row);

        Content = new Border
        {
            Child = stack, Padding = new Thickness(26, 22, 26, 20), Margin = new Thickness(16), CornerRadius = new CornerRadius(18),
            Background = Frozen(Color.FromRgb(0x1C, 0x1C, 0x21)), BorderBrush = Frozen(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.55 },
        };
        MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or StackPanel) try { DragMove(); } catch { } };
        Pick(picked);
        Loaded += (_, _) => tour.Focus();
    }

    void Pick(string value)
    {
        picked = value;
        for (int i = 0; i < Choices.Length; i++)
        {
            bool on = Choices[i].Value == value;
            options[i].BorderBrush = on ? Accent : Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            options[i].Background = on ? Frozen(Color.FromArgb(0x22, 0x5C, 0xE1, 0xFF)) : Frozen(Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
        }
    }

    static Button Button(string text, bool primary)
    {
        var bg = primary ? Accent : Brushes.Transparent;
        var face = new Border { CornerRadius = new CornerRadius(10), Background = bg, Padding = new Thickness(16, 8, 16, 9), BorderThickness = new Thickness(primary ? 0 : 1), BorderBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)) };
        face.Child = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = primary ? Frozen(Color.FromRgb(0x10, 0x12, 0x18)) : Fg };
        var b = new Button { Margin = new Thickness(8, 0, 0, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        b.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        b.Content = face;
        return b;
    }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
