using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace Assist;

/// Lists the supported console agents, shows which are installed, and lets the user pick one.
public partial class PickerWindow : Window
{
    static readonly Brush Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = Frozen(Color.FromRgb(0x8C, 0x8C, 0x96));
    static readonly Brush Accent = Frozen(Color.FromRgb(0x5C, 0xE1, 0xFF));
    static readonly Brush CardBg = Frozen(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    static readonly Brush CardSel = Frozen(Color.FromArgb(0x1F, 0x5C, 0xE1, 0xFF));
    static readonly Brush Border0 = Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    List<AgentInfo> agents;
    readonly Dictionary<string, (Border card, Ellipse dot)> cards = new();
    string? selected;
    bool checking;

    public string? Chosen { get; private set; }

    public PickerWindow(string? current, bool firstRun)
    {
        InitializeComponent();
        Logo.Source = LoadLogo();
        if (!firstRun)
        {
            Subtitle.Text = "Choose which AI agent answers when you press Alt⁠+⁠A.";
            Hint.Text ="New and resumed sessions use the agent you pick.";
        }

        ListScroll.MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 280);
        agents = Agents.Detect();
        if (agents.Any(a => a.BuiltIn && a.Id == current)) builtinId = current;
        Fill();

        var initial = agents.FirstOrDefault(a => a.Installed && a.Id == current)
                   ?? agents.FirstOrDefault(a => a.Installed && !a.BuiltIn) ?? agents.FirstOrDefault(a => a.Id == builtinId);
        if (initial != null) Select(initial.Id);
        else
        {
            UseBtn.IsEnabled = false;
            Hint.Text = "No supported agent found. Install one with the command shown, then reopen this window.";
        }

        Loaded += async (_, _) =>
        {
            foreach (var a in agents.Where(a => a.Installed && !a.BuiltIn))
            {
                var v = await Agents.VersionAsync(a.Path!);
                if (v != null && cards.TryGetValue(a.Id, out var c) && c.card.Tag is TextBlock meta)
                    meta.Text = $"{a.Vendor} · {v}";
            }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    // ---------- the built-in agents: one card ----------

    /// Which built-in agent (API) the Computah card stands for: chosen in Configure… (ApisWindow).
    string? builtinId;

    /// One "Computah (built-in)" card (its API chosen with Configure…), then the console agents.
    void Fill()
    {
        var builtins = agents.Where(a => a.BuiltIn).ToList();
        if (builtins.Count > 0)
        {
            if (builtinId == null || builtins.All(a => a.Id != builtinId))
                builtinId = builtins.FirstOrDefault(a => a.HasKey)?.Id ?? builtins[0].Id;
            List.Children.Add(MakeCard(builtins.First(a => a.Id == builtinId)));
        }
        foreach (var a in agents.Where(a => !a.BuiltIn)) List.Children.Add(MakeCard(a));
    }

    void Configure()
    {
        var w = new ApisWindow(builtinId) { Owner = this };
        if (w.ShowDialog() == true && w.Chosen != null) builtinId = w.Chosen;
        Rebuild(builtinId);
    }

    FrameworkElement MakeCard(AgentInfo a)
    {
        var dot = new Ellipse { Width = 14, Height = 14, Stroke = Muted, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center };

        var name = new TextBlock { Text = a.BuiltIn ? "Computah (built-in)" : a.Name, Foreground = Fg, FontSize = 15, FontWeight = FontWeights.SemiBold };
        var meta = new TextBlock
        {
            Text = a.BuiltIn ? $"On {a.Provider.Name} · {(Settings.Load().ModelFor(a.Id) is { Length: > 0 } m ? m : a.Provider.DefaultModel)}"
                 : a.Installed ? a.Vendor + " · checking version…" : a.Vendor,
            Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var body = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        body.Children.Add(name);
        body.Children.Add(meta);

        if (a.BuiltIn)
            body.Children.Add(new TextBlock
            {
                Text = a.HasKey ? "No console needed: Computah runs the agent itself on your API key."
                                : $"No {a.Provider.Name} key yet: Configure… to paste one, or pick another API.",
                Foreground = a.HasKey ? Muted : Frozen(Color.FromRgb(0xFF, 0x8A, 0x8A)), FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
            });
        else if (a.Installed)
            body.Children.Add(new TextBlock { Text = a.Path, Foreground = Muted, FontSize = 11, FontFamily = Mono, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        else
        {
            body.Children.Add(new TextBlock { Text = "Not installed. To install, run:", Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 6, 0, 2) });
            body.Children.Add(new TextBox
            {
                Text = a.InstallHint, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
                Foreground = Fg, FontFamily = Mono, FontSize = 12, Padding = new Thickness(0),
            });
        }

        FrameworkElement status = new TextBlock
        {
            Text = a.BuiltIn ? "Built in" : a.Installed ? "Installed" : "Not found",
            Foreground = a.Installed ? Accent : Muted, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (a.BuiltIn)
        {
            var configure = new Button { Content = "Configure…", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 4, 10, 4), FontSize = 12,
                                         Foreground = Accent, Margin = new Thickness(8, 6, 0, 0), ToolTip = "Choose the API, add, edit or delete APIs" };
            configure.Click += (_, e) => { e.Handled = true; Select(a.Id); Configure(); };
            var col = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            col.Children.Add(status); col.Children.Add(configure);
            status = col;
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(body, 1); Grid.SetColumn(status, 2);
        grid.Children.Add(dot); grid.Children.Add(body); grid.Children.Add(status);

        var card = new Border
        {
            Child = grid, Tag = meta, CornerRadius = new CornerRadius(12), Background = CardBg,
            BorderBrush = Border0, BorderThickness = new Thickness(1.5), Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 8), Opacity = a.Installed ? 1 : 0.6,
        };
        if (a.Installed)
        {
            card.Cursor = Cursors.Hand;
            card.MouseLeftButtonUp += (_, _) => Select(a.Id);
            card.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { Select(a.Id); Use_Click(this, new RoutedEventArgs()); } };
        }
        cards[a.Id] = (card, dot);
        return card;
    }

    void Select(string id)
    {
        selected = id;
        foreach (var (key, (card, dot)) in cards)
        {
            bool on = key == id;
            card.BorderBrush = on ? Accent : Border0;
            card.Background = on ? CardSel : CardBg;
            dot.Fill = on ? Accent : Brushes.Transparent;
            dot.Stroke = on ? Accent : Muted;
        }
        var ag = agents.First(a => a.Id == id);
        UseBtn.Content = ag.BuiltIn ? "Use Computah" : $"Use {ag.Name}";
        UseBtn.IsEnabled = true;
    }

    /// Only accept an agent that actually answers: check it first, keep the window open with the reason if not.
    async void Use_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || checking) return;
        var a = agents.First(x => x.Id == selected);
        if (a.BuiltIn && !a.HasKey)
        {
            ShowHint($"Computah has no {a.Provider.Name} key yet: paste one in Configure…, or pick another API there.", error: true);
            Configure();
            return;
        }
        string? key = null;

        checking = true;
        UseBtn.IsEnabled = false;
        var label = UseBtn.Content;
        UseBtn.Content = "Checking…";
        ShowHint($"Checking that {a.Name} works…", error: false);
        string? problem;
        try { problem = await Agents.CheckAsync(a, key); }
        catch (Exception ex) { problem = ex.Message; }
        checking = false;
        UseBtn.Content = label;
        UseBtn.IsEnabled = true;

        if (problem != null) { ShowHint(problem, error: true); return; }
        Chosen = selected;
        Close();
    }

    /// The cards again (an API was added or removed), keeping the choice when it's still there.
    void Rebuild(string? select)
    {
        cards.Clear();
        List.Children.Clear();
        agents = Agents.Detect();
        Fill();
        var pick = agents.FirstOrDefault(a => a.Installed && a.Id == select) ?? agents.FirstOrDefault(a => a.Installed && a.Id == selected);
        if (pick != null) Select(pick.Id);
        else { selected = null; UseBtn.Content = "Continue"; UseBtn.IsEnabled = false; }
    }

    void ShowHint(string text, bool error)
    {
        Hint.Text = text;
        Hint.Foreground = error ? Frozen(Color.FromRgb(0xFF, 0x8A, 0x8A)) : Muted;
        Hint.TextWrapping = TextWrapping.Wrap;
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    void Drag(object sender, MouseButtonEventArgs e) { try { DragMove(); } catch { } }

    static ImageSource? LoadLogo()
    {
        try
        {
            using var s = typeof(PickerWindow).Assembly.GetManifestResourceStream("computah.ico")!;
            var dec = new IconBitmapDecoder(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return dec.Frames.OrderByDescending(f => f.PixelWidth).First();
        }
        catch { return null; }
    }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
