using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// The decisions Responsible made for one session, in their own window (from the bubble's Decisions button, the
/// Sessions list or a ghost icon). Waiting ones come with their answer in an editable box: leave it to keep it, type
/// to change it. Apply sends the changes to the agent (starting it in the background if its bubble is closed), which
/// swaps them in where it applied them. Changes saved earlier (from Telegram) but not yet sent are listed too.
sealed class DecisionsWindow : Window
{
    static readonly Dictionary<string, DecisionsWindow> Open = new();

    readonly SessionRecord rec;
    readonly Func<SessionRecord, BubbleWindow?> ensureWindow;
    readonly Action save;
    readonly List<(Decision D, TextBox Box)> rows = new();
    readonly HashSet<Decision> touched = new();   // rows the person clicked into or edited (their track record counts only those)
    readonly TextBlock status = new() { FontSize = 12, Foreground = B(0x5C, 0xE1, 0xFF), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 0xFF) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
    static readonly Brush Fg = B(0xEC, 0xEC, 0xEE), Muted = B(0x8C, 0x8C, 0x96), Amber = B(0xFF, 0xC1, 0x5C), Line = B(0xFF, 0xFF, 0xFF, 0x40);

    /// Shows the window for this session (bringing back the one already open).
    /// Every decision in every session (for the track record line); set by the app.
    public static Func<IEnumerable<Decision>>? allDecisions;

    public static DecisionsWindow ShowFor(SessionRecord rec, Func<SessionRecord, BubbleWindow?> ensureWindow, Action save)
    {
        if (Open.TryGetValue(rec.Id, out var w)) { w.Activate(); return w; }
        w = new DecisionsWindow(rec, ensureWindow, save);
        Open[rec.Id] = w;
        w.Closed += (_, _) => Open.Remove(rec.Id);
        w.Show();
        w.Activate();
        return w;
    }

    DecisionsWindow(SessionRecord rec, Func<SessionRecord, BubbleWindow?> ensureWindow, Action save)
    {
        this.rec = rec;
        this.ensureWindow = ensureWindow;
        this.save = save;
        Title = "Decisions · " + rec.Title;
        Width = 520; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height * 0.85;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; ShowInTaskbar = true; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Build();
    }

    void Build()
    {
        rows.Clear();
        var waiting = rec.Decisions.Where(d => d.Status == "pending").ToList();
        var unsent = rec.Decisions.Where(d => d.Status == "changed" && !d.Delivered).ToList();
        var done = rec.Decisions.Except(waiting).Except(unsent).ToList();

        var root = new StackPanel();
        // header: title + close, drag to move
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
        var close = new Button { Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Foreground = Muted },
                                 Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Padding = new Thickness(6), Focusable = false };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Decisions made for you", Foreground = Fg, FontSize = 15, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = rec.Title, Foreground = Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        head.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
        root.Children.Add(head);

        var list = new StackPanel();
        if (rec.Decisions.Count == 0)
            list.Children.Add(Text("Responsible hasn't decided anything in this session yet. During a shift (type \"/shift 1h\" and the task in the bubble) " +
                                   "it answers the agent's questions in your place; each decision then shows up here for you to keep or change.", Muted));
        if (waiting.Count > 0)
        {
            list.Children.Add(Section($"Waiting for you ({waiting.Count})", "Leave an answer to keep it, or type the one you want."));
            foreach (var d in waiting) AddRow(list, d, d.Answer);
        }
        if (unsent.Count > 0)
        {
            list.Children.Add(Section($"Changed, not sent to the agent yet ({unsent.Count})", "Apply sends them. Put Responsible's answer back to keep it after all."));
            foreach (var d in unsent) AddRow(list, d, d.NewAnswer ?? d.Answer);
        }
        if (done.Count > 0)
        {
            list.Children.Add(Section($"Done ({done.Count})", null));
            foreach (var d in done)
                list.Children.Add(Text($"{d.Id}  {d.Question} → " + (d.Status == "changed" ? $"{d.NewAnswer}  (changed from \"{d.Answer}\", sent)" : $"{d.Answer}  (kept)"), Muted, 12));
        }
        // Responsible's track record with this person (all sessions): how often they kept its answers, per kind
        if (allDecisions?.Invoke() is { } everything && Responsible.TrackRecord(everything) is { Count: > 0 } record)
        {
            var line = string.Join("   ", record.Select(r => r.Reviewed < 5 ? $"{r.Category}: not enough yet ({r.Reviewed})"
                                                                         : $"{r.Category}: kept {r.Kept} of {r.Reviewed}"));
            root.Children.Add(Text("Responsible's track record with you · " + line, Muted, 11.5, new Thickness(0, 0, 0, 6)));
        }
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = SystemParameters.WorkArea.Height * 0.6, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        if (rows.Count > 0)
        {
            buttons.Children.Add(Btn("Apply", true, Apply));
            buttons.Children.Add(Btn("Keep all", false, () => { foreach (var (d, b) in rows) b.Text = d.Answer; Apply(bulk: true); }));
        }
        buttons.Children.Add(Btn(rows.Count > 0 ? "Later" : "Close", false, Close));
        root.Children.Add(buttons);
        root.Children.Add(status);

        Content = new Border
        {
            Child = root, Padding = new Thickness(18, 14, 18, 16), Margin = new Thickness(12), CornerRadius = new CornerRadius(14),
            Background = B(0x1C, 0x1E, 0x28, 0xF7), BorderBrush = B(0xFF, 0xFF, 0xFF, 0x30), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.5 },
        };
    }

    void AddRow(Panel list, Decision d, string current)
    {
        list.Children.Add(new TextBlock
        {
            Text = $"{d.Id}  {d.Question}", Foreground = Fg, FontWeight = FontWeights.SemiBold, FontSize = 13,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 4),
        });
        var box = new TextBox
        {
            Text = current, FontSize = 13, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(7, 5, 7, 5),
            Background = B(0xFF, 0xFF, 0xFF, 0x18), Foreground = Fg, CaretBrush = Fg, BorderThickness = new Thickness(1),
        };
        void Mark() => box.BorderBrush = box.Text.Trim() != d.Answer ? Amber : Line;
        Mark();
        box.TextChanged += (_, _) => { Mark(); touched.Add(d); };
        box.GotKeyboardFocus += (_, _) => touched.Add(d);
        list.Children.Add(box);
        var notes = new List<string>();
        if (d.Status == "changed") notes.Add($"Responsible chose \"{d.Answer}\"");
        if (d.Why.Length > 0) notes.Add(d.Why);
        if (d.Confidence == "low") notes.Add("Responsible was unsure");
        if (d.TelegramMessageId != null) notes.Add("also on Telegram");
        if (notes.Count > 0) list.Children.Add(Text(string.Join(" · ", notes), Muted, 11.5, new Thickness(2, 3, 0, 0)));
        rows.Add((d, box));
    }

    void Apply() => Apply(bulk: false);

    void Apply(bool bulk)
    {
        var (changed, kept) = BubbleWindow.Mark(rows.Select(r => (r.D, r.Box.Text)), reviewed: false);
        if (!bulk) foreach (var d in kept.Where(touched.Contains)) d.Reviewed = true;
        foreach (var d in changed) d.Delivered = false;
        save();
        int sent = 0;
        if (changed.Count > 0)
        {
            var w = ensureWindow(rec);
            sent = w?.ApplyPendingCorrections() ?? 0;
            if (w == null) { status.Foreground = Amber; status.Text = "Saved, but this session's agent couldn't be started. Open the session to send the changes."; Build(); return; }
        }
        else rec.Window?.RefreshDecisions();
        save();
        Close();
        if (rec.Window is { } bw)
            bw.Notice(sent > 0 ? $"You changed {sent} decision(s): the agent is applying them." : "You kept Responsible's decisions.");
    }

    static TextBlock Text(string s, Brush fg, double size = 12.5, Thickness? margin = null) =>
        new() { Text = s, Foreground = fg, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0, 2, 0, 2) };

    static StackPanel Section(string title, string? hint)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        sp.Children.Add(new TextBlock { Text = title.ToUpperInvariant(), Foreground = Amber, FontSize = 11, FontWeight = FontWeights.Bold });
        if (hint != null) sp.Children.Add(Text(hint, Muted, 11.5));
        return sp;
    }

    internal static Button Btn(string text, bool primary, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 13, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, Foreground = primary ? B(0x0B, 0x12, 0x20) : Fg },
            Cursor = Cursors.Hand, Focusable = false, Margin = new Thickness(0, 0, 8, 0),
        };
        b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
            $"<Border x:Name='Bd' CornerRadius='8' Padding='16,6' Background='{(primary ? "#5CE1FF" : "#22FFFFFF")}'><ContentPresenter VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>" +
            $"<Setter TargetName='Bd' Property='Background' Value='{(primary ? "#8AEBFF" : "#33FFFFFF")}'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");
        b.Click += (_, _) => click();
        return b;
    }
}
