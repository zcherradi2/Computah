using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Assist;

/// One imagination's history: its own chat (when it keeps its own history) and every version it has had, each drawn
/// small, with Restore and Copy HTML. Opened from the imagination's menu or the bubble's imagination list.
sealed class ImaginationHistoryWindow : Window
{
    static readonly Dictionary<(string, string), ImaginationHistoryWindow> open = new();
    static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x96));
    static readonly Brush Card = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));

    readonly SessionRecord rec;
    readonly string id;
    readonly StackPanel chat = new();
    readonly StackPanel versions = new();
    string shownVersions = "", shownTurns = "";

    public static void ShowFor(SessionRecord rec, string id)
    {
        if (open.TryGetValue((rec.Id, id), out var w)) { w.Activate(); return; }
        w = new ImaginationHistoryWindow(rec, id);
        open[(rec.Id, id)] = w;
        w.Closed += (_, _) => open.Remove((rec.Id, id));
        w.Show();
    }

    ImaginationHistoryWindow(SessionRecord rec, string id)
    {
        this.rec = rec;
        this.id = id;
        Width = 860; Height = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1D, 0x24));
        Foreground = Fg;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Icon = DockWindow.LoadFace();

        var grid = new Grid { Margin = new Thickness(14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.Children.Add(Heading("Its chat", 0));
        grid.Children.Add(Heading("Versions (newest first)", 2));
        var left = new ScrollViewer { Content = chat, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var right = new ScrollViewer { Content = versions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(left, 1); Grid.SetRow(right, 1); Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(right);
        Content = grid;

        MockupBoard.Changed += OnChanged;
        Closed += (_, _) => MockupBoard.Changed -= OnChanged;
        Fill();
    }

    static TextBlock Heading(string text, int col)
    {
        var t = new TextBlock { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 8), Foreground = Fg };
        Grid.SetColumn(t, col);
        return t;
    }

    void OnChanged(SessionRecord r) { if (r == rec) Dispatcher.BeginInvoke(Fill); }

    MockupState? State => rec.Mockups.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    void Fill()
    {
        var s = State;
        if (s == null) { Title = "Imagination removed"; chat.Children.Clear(); versions.Children.Clear(); return; }
        Title = $"History · {s.Label ?? s.Id}";
        // redrawn when the newest turn or version changes (the counts stay the same once the caps are reached)
        var turns = $"{s.Chat.Count}|{s.Chat.LastOrDefault()?.At.Ticks}";
        if (turns != shownTurns)
        {
            shownTurns = turns;
            chat.Children.Clear();
            if (s.Chat.Count == 0)
                chat.Children.Add(new TextBlock
                {
                    Text = Settings.Load().ImaginationOwnHistory
                        ? "No chat yet: hover the imagination and click the Computah face."
                        : "Its mini chat goes into the session. Turn on tray > Imaginations keep their own history to keep it here.",
                    Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2),
                });
            foreach (var t in s.Chat)
                chat.Children.Add(new Border
                {
                    Background = t.User ? new SolidColorBrush(Color.FromArgb(0x30, 0x5C, 0xE1, 0xFF)) : Card,
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 6, 9, 7), Margin = new Thickness(t.User ? 30 : 0, 0, t.User ? 0 : 30, 6),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = $"{(t.User ? "You" : "Agent")} · {t.At:MMM d HH:mm}", FontSize = 10.5, Foreground = Muted },
                            new TextBox { Text = t.Text, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Foreground = Fg, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0) },
                        },
                    },
                });
        }
        var vers = $"{s.Versions.Count}|{s.Versions.LastOrDefault()?.Id}";
        if (vers != shownVersions)
        {
            shownVersions = vers;
            versions.Children.Clear();
            for (int i = s.Versions.Count - 1; i >= 0; i--) versions.Children.Add(VersionCard(s, i));
        }
    }

    FrameworkElement VersionCard(MockupState s, int i)
    {
        var v = s.Versions[i];
        bool current = i == s.Versions.Count - 1;
        var pic = new Image { MaxHeight = 110, MaxWidth = 380, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 6) };
        _ = Draw(pic, v.Id, v.Html, s.W, s.H, (v.Kind ?? s.Kind) == "3d");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var versionId = v.Id;
        if (!current) buttons.Children.Add(Button("Restore", () => MockupBoard.For(rec).RestoreVersion(id, versionId)));
        buttons.Children.Add(Button((v.Kind ?? s.Kind) == "3d" ? "Copy script" : "Copy HTML", () => { try { Clipboard.SetText(v.Html); } catch { } }));
        return new Border
        {
            Background = Card, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 9), Margin = new Thickness(0, 0, 0, 8),
            BorderBrush = current ? new SolidColorBrush(Color.FromArgb(0x80, 0x5C, 0xE1, 0xFF)) : Brushes.Transparent, BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"v{i + 1}{(current ? " · current" : "")} · {v.At:MMM d HH:mm} · by {v.By}", FontSize = 11.5, Foreground = current ? Fg : Muted },
                    pic, buttons,
                },
            },
        };
    }

    // drawn once per version (a version never changes), and behind the imaginations on screen
    static readonly Dictionary<string, System.Windows.Media.Imaging.BitmapSource> drawn = new();

    static async System.Threading.Tasks.Task Draw(Image target, string versionId, string html, int w, int h, bool is3D = false)
    {
        if (drawn.TryGetValue(versionId, out var cached)) { target.Source = cached; return; }
        var bmp = is3D ? ((await Sculta.Load(html)).Model is { } model ? Scene3D.Picture(model, 256, 256, new View3D()) : null)
                       : await MockupRenderer.Render(html, Math.Max(16, w), Math.Max(12, h), background: true);
        if (bmp == null) return;
        // kept at thumbnail size (the full picture can be thousands of pixels wide)
        double k = Math.Min(1, Math.Min(380.0 / bmp.PixelWidth, 110.0 / bmp.PixelHeight));
        System.Windows.Media.Imaging.BitmapSource small = bmp;
        if (k < 1)
        {
            var t = new System.Windows.Media.Imaging.TransformedBitmap(bmp, new ScaleTransform(k, k));
            var copy = new System.Windows.Media.Imaging.WriteableBitmap(t);   // owns its pixels: the big one can go
            copy.Freeze();
            small = copy;
        }
        if (drawn.Count > 300) drawn.Clear();
        drawn[versionId] = small;
        target.Source = small;
    }

    static Button Button(string text, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 12, Foreground = Fg },
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand,
        };
        b.Click += (_, _) => click();
        return b;
    }
}
