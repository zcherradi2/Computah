using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// Tray → Models…: which model each of Computah's roles uses (Roles), inside the agent the person chose. The lists
/// come from that harness (ModelCatalog); a name can also be typed. Empty = the role's default.
sealed class ModelsWindow : Window
{
    static ModelsWindow? open;
    readonly AgentInfo agent;
    readonly List<(string Role, ComboBox Box)> rows = new();
    readonly TextBlock status = new() { FontSize = 12, Foreground = B(0x8C, 0x8C, 0x96), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    static SolidColorBrush B(byte r, byte g, byte b, byte a = 0xFF) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
    static readonly Brush Fg = B(0xEC, 0xEC, 0xEE), Muted = B(0x8C, 0x8C, 0x96);

    public static void ShowFor(AgentInfo? agent)
    {
        if (agent == null) { MessageBox.Show("Choose an agent first (tray → Choose agent…).", "Computah"); return; }
        if (open != null) { open.Activate(); return; }
        open = new ModelsWindow(agent);
        open.Closed += (_, _) => open = null;
        open.Show();
        open.Activate();
    }

    ModelsWindow(AgentInfo agent)
    {
        this.agent = agent;
        Title = "Computah · Models";
        Width = 560; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = true; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        var s = Settings.Load();
        var root = new StackPanel();
        var head = new StackPanel { Background = Brushes.Transparent };
        head.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
        head.Children.Add(new TextBlock { Text = "Models", Foreground = Fg, FontSize = 16, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock { Text = $"For {agent.Name}, the agent you chose. Only this agent ever runs; pick which of its models does each job.",
                                          Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        root.Children.Add(head);

        foreach (var (role, name, what) in Roles.All)
        {
            bool usable = role != Roles.Blocks || agent.BuiltIn;
            root.Children.Add(new TextBlock { Text = name, Foreground = Fg, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
            root.Children.Add(new TextBlock { Text = what + (usable ? "" : " — not available with this agent"), Foreground = Muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
            var box = new ComboBox
            {
                IsEditable = true, IsEnabled = usable, FontSize = 13, Margin = new Thickness(0, 4, 0, 0),
                Text = s.RoleModel(agent.Id, role),
                ToolTip = "Empty = default: " + DefaultLabel(role, s),
            };
            box.Items.Add(new ComboBoxItem { Content = "(default: " + DefaultLabel(role, s) + ")", Tag = "" });
            rows.Add((role, box));
            root.Children.Add(box);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(DecisionsWindow.Btn("Save", true, Save));
        buttons.Children.Add(DecisionsWindow.Btn("Cancel", false, Close));
        root.Children.Add(buttons);
        root.Children.Add(status);
        status.Text = "Loading the models " + agent.Name + " offers…";

        Content = new Border
        {
            Child = root, Padding = new Thickness(20, 16, 20, 18), Margin = new Thickness(12), CornerRadius = new CornerRadius(14),
            Background = B(0x1C, 0x1E, 0x28, 0xF7), BorderBrush = B(0xFF, 0xFF, 0xFF, 0x30), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.5 },
        };
        Loaded += async (_, _) =>
        {
            var list = await ModelCatalog.ListAsync(agent);
            if (!IsLoaded) return;
            foreach (var (_, box) in rows)
            {
                var typed = box.Text;
                foreach (var c in list) box.Items.Add(new ComboBoxItem { Content = c.Label, Tag = c.Id });
                box.Text = typed;
            }
            status.Text = list.Count > 0 ? $"{list.Count} models from {agent.Name}. You can also type a model name."
                                         : $"{agent.Name} didn't give a list: type a model name, or leave it empty for the default.";
        };
    }

    string DefaultLabel(string role, Settings s)
    {
        var copy = Settings.Load();
        copy.SetRoleModel(agent.Id, role, "");
        var d = AgentCall.ModelFor(agent, role, copy);
        return d.Length > 0 ? d : agent.Name + "'s own default";
    }

    /// What the box holds as a model id: a picked item's id, or the typed text (a picked label shows the id in brackets).
    static string Value(ComboBox box)
    {
        if (box.SelectedItem is ComboBoxItem { Tag: string id } && box.Text == (string)((ComboBoxItem)box.SelectedItem).Content) return id;
        var t = box.Text.Trim();
        if (t.StartsWith("(default")) return "";
        // "Display (id)" typed or picked: the id
        if (t.EndsWith(")") && t.LastIndexOf('(') is var i and > 0) return t[(i + 1)..^1].Trim();
        return t;
    }

    void Save()
    {
        var s = Settings.Load();
        foreach (var (role, box) in rows.Where(r => r.Box.IsEnabled)) s.SetRoleModel(agent.Id, role, Value(box));
        s.Save();
        Close();
    }
}
