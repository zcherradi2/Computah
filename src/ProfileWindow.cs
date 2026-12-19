using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// The user's profile (Profile.cs): on the first start it asks for a name and an optional description; from the tray
/// (Profile…) it also lists everything Computah has learned, each fact editable and removable. A learned fact the
/// user edits becomes theirs (the learner never touches it again).
sealed class ProfileWindow : Window
{
    static ProfileWindow? open;

    readonly bool firstRun;
    readonly HashSet<string> shownIds;
    readonly List<(Profile.Fact Fact, TextBox Box)> rows = new();
    readonly HashSet<string> deleted = new();
    readonly List<string> addedTexts = new();
    readonly List<(Profile.Suggestion S, bool Accept)> decided = new();
    readonly TextBox name, about;
    readonly CheckBox learn;
    readonly StackPanel factsPanel = new();

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 0xFF) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
    static readonly Brush Fg = B(0xEC, 0xEC, 0xEE), Muted = B(0x8C, 0x8C, 0x96), Amber = B(0xFF, 0xC1, 0x5C), Field = B(0xFF, 0xFF, 0xFF, 0x18);

    /// First start: modal, before anything else. Skipping still creates the (empty) profile so it isn't asked again.
    public static void FirstRun()
    {
        var w = new ProfileWindow(true);
        w.ShowDialog();
        if (!Profile.Exists) Profile.Update(_ => { });
    }

    public static void ShowEditor()
    {
        if (open != null) { open.Activate(); return; }
        open = new ProfileWindow(false);
        open.Closed += (_, _) => open = null;
        open.Show();
        open.Activate();
    }

    ProfileWindow(bool firstRun)
    {
        this.firstRun = firstRun;
        var p = Profile.Load();
        shownIds = p.Facts.Select(f => f.Id).ToHashSet();
        Title = "Computah · Profile";
        Width = 560; SizeToContent = SizeToContent.Height; MaxHeight = SystemParameters.WorkArea.Height * 0.9;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent; ResizeMode = ResizeMode.NoResize;
        Topmost = true; ShowInTaskbar = true; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        name = Box(p.Name, false);
        about = Box(p.About, true);
        learn = new CheckBox
        {
            IsChecked = p.Learn, Foreground = Fg, Margin = new Thickness(0, 12, 0, 0),
            Content = new TextBlock { Text = "Learn about me from my conversations (you can see and edit everything here)", Foreground = Fg, TextWrapping = TextWrapping.Wrap },
        };

        var root = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6), Background = Brushes.Transparent };
        head.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
        head.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = firstRun ? "Welcome to Computah" : "Your profile", Foreground = Fg, FontSize = 16, FontWeight = FontWeights.SemiBold },
                Text(firstRun ? "A few words about you help every agent work the way you would, and the stand-in decide like you during shifts."
                              : "What every agent knows about you. Facts you write or edit are never changed by Computah.", Muted),
            },
        });
        root.Children.Add(head);
        root.Children.Add(Label("What should Computah call you?"));
        root.Children.Add(name);
        root.Children.Add(Label("About you (optional): what you do, what you're working on, how you like things done"));
        root.Children.Add(about);
        root.Children.Add(learn);

        if (!firstRun && p.Suggestions.Count > 0)
        {
            root.Children.Add(Label($"SUGGESTED CHANGES ({p.Suggestions.Count})", Amber, 11, FontWeights.Bold, 16));
            root.Children.Add(Text("Computah thinks these facts changed. Nothing changes until you accept.", Muted));
            foreach (var sg in p.Suggestions)
            {
                var fact = p.Facts.FirstOrDefault(f => f.Id == sg.FactId);
                if (fact == null) continue;
                var row = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
                row.Children.Add(Text(sg.Kind == "remove" ? $"Remove: {fact.Text}" : $"Change: {fact.Text}\n→ {sg.Text}", Fg));
                var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                var s0 = sg;
                bar.Children.Add(DecisionsWindow.Btn("Accept", true, () => { decided.Add((s0, true)); row.IsEnabled = false; row.Opacity = 0.4; }));
                bar.Children.Add(DecisionsWindow.Btn("Reject", false, () => { decided.Add((s0, false)); row.IsEnabled = false; row.Opacity = 0.4; }));
                row.Children.Add(bar);
                root.Children.Add(row);
            }
        }
        if (!firstRun)
        {
            root.Children.Add(Label("WHAT COMPUTAH KNOWS ABOUT YOU", Amber, 11, FontWeights.Bold, 16));
            foreach (var f in p.Facts.OrderBy(f => Array.IndexOf(Profile.Categories, f.Category)).ThenBy(f => f.Added)) AddRow(f);
            if (p.Facts.Count == 0) factsPanel.Children.Add(Text("Nothing yet. Computah adds what it learns here as you work with it.", Muted));
            root.Children.Add(new ScrollViewer { Content = factsPanel, MaxHeight = SystemParameters.WorkArea.Height * 0.45, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            var newFact = Box("", false);
            newFact.ToolTip = "Something Computah should always know about you";
            var add = DecisionsWindow.Btn("Add", false, () =>
            {
                var t = newFact.Text.Trim();
                if (t.Length == 0) return;
                addedTexts.Add(t);
                factsPanel.Children.Add(Text("+ " + t, Fg));
                newFact.Text = "";
            });
            var addRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(add, Dock.Right);
            add.Margin = new Thickness(8, 0, 0, 0);
            addRow.Children.Add(add);
            addRow.Children.Add(newFact);
            root.Children.Add(addRow);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(DecisionsWindow.Btn(firstRun ? "Continue" : "Save", true, Save));
        buttons.Children.Add(DecisionsWindow.Btn(firstRun ? "Skip" : "Cancel", false, Close));
        if (!firstRun && p.Facts.Any(f => f.Source == "learned"))
            buttons.Children.Add(DecisionsWindow.Btn("Forget what it learned", false, () =>
            {
                if (MessageBox.Show(this, "Remove every fact Computah learned (yours stay)?", "Computah", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                foreach (var (f, _) in rows.Where(r => r.Fact.Source == "learned")) deleted.Add(f.Id);
                Save();
            }));
        root.Children.Add(buttons);

        Content = new Border
        {
            Child = root, Padding = new Thickness(20, 16, 20, 18), Margin = new Thickness(12), CornerRadius = new CornerRadius(14),
            Background = B(0x1C, 0x1E, 0x28, 0xF7), BorderBrush = B(0xFF, 0xFF, 0xFF, 0x30), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.5 },
        };
        Loaded += (_, _) => { name.Focus(); name.CaretIndex = name.Text.Length; };
    }

    void AddRow(Profile.Fact f)
    {
        var box = Box(f.Text, true);
        box.MinHeight = 0;
        var x = new Button
        {
            Content = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, Foreground = Muted },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Padding = new Thickness(8, 4, 4, 4),
            ToolTip = "Remove", VerticalAlignment = VerticalAlignment.Top, Focusable = false,
        };
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        x.Click += (_, _) => { deleted.Add(f.Id); factsPanel.Children.Remove(row); };
        DockPanel.SetDock(x, Dock.Right);
        row.Children.Add(x);
        var inner = new StackPanel();
        inner.Children.Add(Text(f.Category + (f.Source == "user" ? " · yours" : " · learned " + f.Updated.ToString("MMM d")), Muted, 11));
        inner.Children.Add(box);
        row.Children.Add(inner);
        factsPanel.Children.Add(row);
        rows.Add((f, box));
    }

    void Save()
    {
        var nm = name.Text.Trim();
        var ab = about.Text.Trim();
        var on = learn.IsChecked == true;
        var edits = rows.Where(r => !deleted.Contains(r.Fact.Id) && r.Box.Text.Trim() != r.Fact.Text)
                        .ToDictionary(r => r.Fact.Id, r => r.Box.Text.Trim());
        Profile.Update(p =>
        {
            p.Name = nm;
            p.About = ab;
            p.Learn = on;
            // only what this window showed is affected: facts learned meanwhile stay
            p.Facts.RemoveAll(f => deleted.Contains(f.Id) && shownIds.Contains(f.Id));
            foreach (var f in p.Facts)
                if (edits.TryGetValue(f.Id, out var t)) { f.Text = t; f.Source = "user"; f.Updated = DateTime.Now; }
            foreach (var t in addedTexts)
                p.Facts.Add(new Profile.Fact { Id = p.NewId(), Text = t, Category = "other", Source = "user" });
            foreach (var (sg, accept) in decided)
                if (p.Suggestions.FirstOrDefault(x => x.FactId == sg.FactId && x.Kind == sg.Kind) is { } live)
                    if (accept) p.Accept(live); else p.Suggestions.Remove(live);
            p.Suggestions.RemoveAll(x => p.Facts.All(f => f.Id != x.FactId || f.Source != "learned"));
        });
        Close();
    }

    TextBox Box(string text, bool multi) => new()
    {
        Text = text, FontSize = 13, Padding = new Thickness(7, 5, 7, 5), Background = Field, Foreground = Fg, CaretBrush = Fg,
        BorderThickness = new Thickness(1), BorderBrush = B(0xFF, 0xFF, 0xFF, 0x40),
        TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap, AcceptsReturn = multi, MinHeight = multi ? 54 : 0,
    };

    static TextBlock Label(string s, Brush? fg = null, double size = 12.5, FontWeight? weight = null, double top = 12) =>
        new() { Text = s, Foreground = fg ?? Fg, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 4) };

    static TextBlock Text(string s, Brush fg, double size = 12) =>
        new() { Text = s, Foreground = fg, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
}
