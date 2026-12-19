using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace Assist;

/// A file the agent changed, said quietly: a small notice in the lower right ("header.component.scss changed").
/// Hovering it shows the changed lines; clicking it opens the change card (the full diff, undo, tabs).
/// Used for the app canvas's image, where the page already shows the change and a big card would cover it.
public sealed class ChangeToast : Window
{
    static readonly Brush Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = Frozen(Color.FromRgb(0x9A, 0x9A, 0xA6));
    static readonly Brush Bg = Frozen(Color.FromArgb(0xF5, 0x1C, 0x1C, 0x21));
    static readonly Brush HoverBg = Frozen(Color.FromArgb(0xFF, 0x26, 0x26, 0x2D));
    static readonly Brush CodeBg = Frozen(Color.FromRgb(0x15, 0x15, 0x19));
    static readonly Brush Green = Frozen(Color.FromRgb(0x4A, 0xDE, 0x80));
    static readonly Brush Red = Frozen(Color.FromRgb(0xF8, 0x71, 0x71));
    static readonly Brush AddBand = Frozen(Color.FromArgb(0x26, 0x4A, 0xDE, 0x80));
    static readonly Brush DelBand = Frozen(Color.FromArgb(0x26, 0xF8, 0x71, 0x71));
    static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    static readonly TimeSpan Life = TimeSpan.FromSeconds(9);
    const int MaxShown = 4;

    static readonly List<ChangeToast> Open = new();

    readonly List<FileChange> changes = new();   // this file's changes, oldest first (they open as tabs)
    readonly Action<IReadOnlyList<FileChange>> openCard;
    readonly Rect area;
    readonly TextBlock title = new() { Foreground = Fg, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 230 };
    readonly TextBlock counts = new() { FontSize = 11.5, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock sub = new() { Foreground = Muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300, Margin = new Thickness(0, 2, 0, 0) };
    readonly Border card;
    readonly Popup peek = new() { Placement = PlacementMode.Left, AllowsTransparency = true, StaysOpen = true, HorizontalOffset = -8 };
    readonly DispatcherTimer life = new() { Interval = Life };
    bool closing;

    string PathOf => changes[^1].Path;

    /// Say a change: one notice per file (a file changed again updates its notice), newest at the bottom.
    public static void Show(FileChange c, Rect workAreaDips, Action<IReadOnlyList<FileChange>> openCard)
    {
        var t = Open.FirstOrDefault(x => !x.closing && string.Equals(x.PathOf, c.Path, StringComparison.OrdinalIgnoreCase));
        if (t == null)
        {
            while (Open.Count(x => !x.closing) >= MaxShown) Open.First(x => !x.closing).FadeOut();
            t = new ChangeToast(workAreaDips, openCard);
            Open.Add(t);
            t.Add(c);
            t.Show();
            Restack();
            t.Enter();
        }
        else { t.Add(c); t.Bump(); }
    }

    /// Every notice goes (the conversation was reset, the canvas closed).
    public static void CloseAll() { foreach (var t in Open.ToList()) t.FadeOut(); }

    ChangeToast(Rect workAreaDips, Action<IReadOnlyList<FileChange>> openCard)
    {
        this.openCard = openCard;
        area = workAreaDips;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = area.Right - 330; Top = area.Bottom - 160;   // where it goes (Restack puts it exactly)

        var icon = new TextBlock { Text = "", FontFamily = Icons, FontSize = 14, Foreground = Green, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var top = new StackPanel { Orientation = Orientation.Horizontal };
        top.Children.Add(title);
        top.Children.Add(counts);
        var text = new StackPanel();
        text.Children.Add(top);
        text.Children.Add(sub);
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(text);

        card = new Border
        {
            Child = row, Background = Bg, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 14, 10),
            BorderThickness = new Thickness(1), BorderBrush = Frozen(Color.FromArgb(0x55, 0x4A, 0xDE, 0x80)),
            Margin = new Thickness(10), Cursor = Cursors.Hand, MinWidth = 220,
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.45 },
            RenderTransform = new TranslateTransform(),
            ToolTip = null,
        };
        Content = card;
        peek.PlacementTarget = card;

        card.MouseEnter += (_, _) => { card.Background = HoverBg; life.Stop(); ShowPeek(); };
        card.MouseLeave += (_, _) => { card.Background = Bg; peek.IsOpen = false; life.Start(); };
        card.MouseLeftButtonUp += (_, _) => { peek.IsOpen = false; openCard(changes.ToList()); FadeOut(); };
        card.MouseRightButtonUp += (_, _) => FadeOut();   // dismiss
        life.Tick += (_, _) => FadeOut();
        Closed += (_, _) => { life.Stop(); peek.IsOpen = false; Open.Remove(this); Restack(); };
    }

    void Add(FileChange c)
    {
        changes.Add(c);
        title.Text = Path.GetFileName(c.Path) + (c.Before == null ? " created" : c.After == null ? " deleted" : " changed");
        var (add, del) = Count(Plain(changes[0].Before), Plain(c.After));
        counts.Inlines.Clear();
        counts.Inlines.Add(new System.Windows.Documents.Run($"+{add}") { Foreground = Green });
        counts.Inlines.Add(new System.Windows.Documents.Run($"  −{del}") { Foreground = Red });
        var dir = Path.GetDirectoryName(c.Path) ?? "";
        sub.Text = (changes.Count > 1 ? $"{changes.Count} edits · " : "") + $"{c.AgentName} · {Short(dir)}";
        card.ToolTip = null;
        if (peek.IsOpen) ShowPeek();
    }

    // a canvas image's file as the project has it: Computah's marks aren't the change
    internal static string? Plain(string? t) => t == null ? null : CanvasMirror.Unmarked(t);

    static (int add, int del) Count(string? before, string? after)
    {
        var lines = Diff.Lines(before, after);
        return (lines.Count(l => l.Kind == DiffKind.Added), lines.Count(l => l.Kind == DiffKind.Removed));
    }

    /// The tail of a folder path: the image's own folders, not the machine's.
    static string Short(string dir)
    {
        var parts = dir.Split('\\', '/').Where(p => p.Length > 0).ToArray();
        var at = Array.FindIndex(parts, p => p.Equals("canvas-images", StringComparison.OrdinalIgnoreCase));
        var keep = at >= 0 && at + 2 < parts.Length ? parts[(at + 2)..] : parts.Skip(Math.Max(0, parts.Length - 3)).ToArray();
        return string.Join("/", keep.Skip(Math.Max(0, keep.Length - 4)));
    }

    /// The changed lines with a little around them (the whole of this file's edits since the notice came).
    void ShowPeek()
    {
        var lines = Diff.Lines(Plain(changes[0].Before), Plain(changes[^1].After));
        var near = new bool[lines.Count];
        for (int i = 0; i < lines.Count; i++)
            if (lines[i].Kind != DiffKind.Same)
                for (int j = Math.Max(0, i - 2); j <= Math.Min(lines.Count - 1, i + 2); j++) near[j] = true;

        var body = new StackPanel();
        int shown = 0, left = 0;
        bool gap = false;
        for (int i = 0; i < lines.Count; i++)
        {
            if (!near[i]) { gap = true; continue; }
            if (shown >= 24) { left += lines[i].Kind != DiffKind.Same ? 1 : 0; continue; }
            if (gap && shown > 0) body.Children.Add(new TextBlock { Text = "⋯", Foreground = Muted, FontFamily = Mono, FontSize = 11.5, Margin = new Thickness(6, 1, 0, 1) });
            gap = false;
            var l = lines[i];
            var no = l.Kind == DiffKind.Removed ? l.OldNo : l.NewNo;
            var sign = l.Kind == DiffKind.Added ? "+" : l.Kind == DiffKind.Removed ? "−" : " ";
            body.Children.Add(new TextBlock
            {
                Text = $"{no,4} {sign} {l.Text.Replace("\t", "    ")}",
                FontFamily = Mono, FontSize = 11.5, Padding = new Thickness(4, 0, 8, 0),
                Foreground = l.Kind == DiffKind.Same ? Muted : Fg,
                Background = l.Kind == DiffKind.Added ? AddBand : l.Kind == DiffKind.Removed ? DelBand : Brushes.Transparent,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 620,
            });
            shown++;
        }
        if (shown == 0) body.Children.Add(new TextBlock { Text = "No line changed", Foreground = Muted, FontSize = 11.5 });
        if (left > 0) body.Children.Add(new TextBlock { Text = $"…and {left} more changed lines", Foreground = Muted, FontSize = 11, Margin = new Thickness(6, 4, 0, 0) });
        body.Children.Add(new TextBlock { Text = "Click to open the change", Foreground = Muted, FontSize = 11, Margin = new Thickness(6, 8, 0, 0) });

        peek.Child = new Border
        {
            Child = body, Background = CodeBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 8, 6, 8),
            BorderThickness = new Thickness(1), BorderBrush = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 0, 0, 10), Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.5 },
        };
        peek.IsOpen = true;
    }

    /// Lower right, newest at the bottom, above the bubble's corner.
    static void Restack()
    {
        double bottom = double.NaN;
        foreach (var t in Open.Where(x => !x.closing).Reverse())
        {
            t.UpdateLayout();
            var w = t.ActualWidth > 0 ? t.ActualWidth : 300;
            var h = t.ActualHeight > 0 ? t.ActualHeight : 70;
            if (double.IsNaN(bottom)) bottom = t.area.Bottom - 84;
            t.Left = t.area.Right - w - 8;
            t.Top = bottom - h;
            bottom = t.Top + 4;
        }
    }

    void Enter()
    {
        var tr = (TranslateTransform)card.RenderTransform;
        tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(40, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        life.Start();
    }

    void Bump()
    {
        if (!card.IsMouseOver) { life.Stop(); life.Start(); }
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(260)));
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Restack);
    }

    void FadeOut()
    {
        if (closing) return;
        closing = true;
        life.Stop();
        peek.IsOpen = false;
        var a = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(180));
        a.Completed += (_, _) => Close();
        card.BeginAnimation(OpacityProperty, a);
        Restack();
    }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
