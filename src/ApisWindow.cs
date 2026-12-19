using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Assist;

/// The picker's Computah card → Configure…: which API Computah's own agent runs on, and the APIs themselves: the
/// built-in ones (their key) and the ones the person added (add, edit, delete; any OpenAI-compatible URL, or one
/// ending in /anthropic).
public sealed class ApisWindow : Window
{
    static readonly Brush Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = Frozen(Color.FromRgb(0x8C, 0x8C, 0x96));
    static readonly Brush Accent = Frozen(Color.FromRgb(0x5C, 0xE1, 0xFF));
    static readonly Brush CardBg = Frozen(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    static readonly Brush CardSel = Frozen(Color.FromArgb(0x1F, 0x5C, 0xE1, 0xFF));
    static readonly Brush Border0 = Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    static readonly Brush FieldBg = Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    static readonly Brush ErrorFg = Frozen(Color.FromRgb(0xFF, 0x8A, 0x8A));
    static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    /// The built-in agent chosen here (its id), when the window closes with Done.
    public string? Chosen { get; private set; }

    string? selected;
    readonly StackPanel list = new();
    readonly Border formHost = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock hint = new() { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 2, 0) };
    readonly Border addBtn;
    bool busy;

    // the form: adding (editing == null), editing an added API, or a built-in one's key (keyOnly)
    AgentInfo? editing;
    TextBox name = null!, url = null!, model = null!;
    PasswordBox key = null!;
    TextBlock keyNote = null!;
    ListBox models = null!;
    StackPanel urlPart = null!;
    TextBlock formTitle = null!;
    Border saveBtn = null!;

    public ApisWindow(string? current)
    {
        Title = "Computah APIs";
        Width = 520; SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; Topmost = true; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        UseLayoutRounding = true; FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"); FontSize = 14;
        selected = current;

        var root = new StackPanel();
        var head = new StackPanel { Background = Brushes.Transparent };
        head.MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
        head.Children.Add(new TextBlock { Text = "Computah's APIs", Foreground = Fg, FontSize = 18, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = "Computah runs its own agent on one of these, with your key (billed per use by that service). Pick one, or add any OpenAI-compatible API.",
            Foreground = Muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14),
        });
        root.Children.Add(head);

        addBtn = Pill("+ Add an API", primary: false, () => OpenForm(null));
        addBtn.HorizontalAlignment = HorizontalAlignment.Left;
        addBtn.Margin = new Thickness(0, 0, 0, 8);
        root.Children.Add(addBtn);
        root.Children.Add(formHost);
        root.Children.Add(new ScrollViewer
        {
            Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 420),
        });
        root.Children.Add(hint);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(Pill("Cancel", primary: false, Close));
        var done = Pill("Done", primary: true, Done);
        done.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(done);
        root.Children.Add(buttons);

        Content = new Grid
        {
            Margin = new Thickness(20),
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(18), Background = Frozen(Color.FromRgb(0x1C, 0x1C, 0x21)),
                    Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Direction = 270, Opacity = 0.55, Color = Colors.Black },
                },
                new Border
                {
                    CornerRadius = new CornerRadius(18), Background = Frozen(Color.FromRgb(0x1C, 0x1C, 0x21)), BorderBrush = Frozen(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1), Padding = new Thickness(24, 22, 24, 18), Child = root,
                },
            },
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (formHost.Visibility == Visibility.Visible) CloseForm(); else Close();
            e.Handled = true;
        };
        Fill();
    }

    // ---------- the list ----------

    List<AgentInfo> Builtins() => Agents.All().Where(a => a.BuiltIn).ToList();

    void Fill()
    {
        list.Children.Clear();
        var all = Builtins();
        if (selected == null || all.All(a => a.Id != selected)) selected = all.FirstOrDefault(a => a.HasKey)?.Id ?? all.FirstOrDefault()?.Id;
        foreach (var a in all) list.Children.Add(Row(a));
    }

    FrameworkElement Row(AgentInfo a)
    {
        var p = a.Provider;
        bool on = a.Id == selected;
        var dot = new Ellipse
        {
            Width = 14, Height = 14, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center,
            Stroke = on ? Accent : Muted, Fill = on ? Accent : Brushes.Transparent,
        };
        var text = new StackPanel { Margin = new Thickness(12, 0, 8, 0) };
        text.Children.Add(new TextBlock { Text = p.Name, Foreground = Fg, FontSize = 14, FontWeight = FontWeights.SemiBold });
        var modelNow = Settings.Load().ModelFor(a.Id) is { Length: > 0 } m ? m : p.DefaultModel;
        text.Children.Add(new TextBlock
        {
            Text = p.Custom ? $"{(p.OpenAi ? "OpenAI" : "Anthropic")}-compatible · {modelNow}" : $"Built in · {modelNow}",
            Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (p.Custom) text.Children.Add(new TextBlock { Text = p.BaseUrl, Foreground = Muted, FontSize = 11, FontFamily = Mono, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock
        {
            Text = a.HasKey ? (BuiltinProviders.Key(p) == null && p.Custom ? "No key needed (on this PC)." : "Key saved.") : "No key yet: Edit to paste one.",
            Foreground = a.HasKey ? Muted : ErrorFg, FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0),
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Link(p.Custom ? "Edit" : (a.HasKey ? "Change key" : "Add key"), () => OpenForm(a)));
        if (p.Custom) actions.Children.Add(Link("Delete", () => Delete(a)));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 1); Grid.SetColumn(actions, 2);
        grid.Children.Add(dot); grid.Children.Add(text); grid.Children.Add(actions);
        var card = new Border
        {
            Child = grid, CornerRadius = new CornerRadius(12), Background = on ? CardSel : CardBg, BorderBrush = on ? Accent : Border0,
            BorderThickness = new Thickness(1.5), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 8), Cursor = Cursors.Hand,
        };
        card.MouseLeftButtonUp += (_, _) => { selected = a.Id; Fill(); };
        return card;
    }

    void Delete(AgentInfo a)
    {
        if (MessageBox.Show(this, $"Delete {a.Provider.Name} and its saved key?", "Computah", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        CustomApis.Remove(a.Provider.Id);
        if (selected == a.Id) selected = null;
        if (editing?.Id == a.Id) CloseForm();
        Fill();
        Say($"{a.Provider.Name} deleted.");
    }

    async void Done()
    {
        var a = Builtins().FirstOrDefault(x => x.Id == selected);
        if (a == null) { Close(); return; }
        if (!a.HasKey) { Say($"{a.Provider.Name} has no key yet: paste one first.", error: true); OpenForm(a); return; }
        Chosen = a.Id;
        DialogResult = true;
        await Task.CompletedTask;
    }

    // ---------- the form ----------

    void OpenForm(AgentInfo? a)
    {
        editing = a;
        formHost.Child ??= MakeForm();
        bool keyOnly = a != null && !a.Provider.Custom;
        formTitle.Text = a == null ? "Add an API" : keyOnly ? $"{a.Provider.Name}: API key" : $"Edit {a.Provider.Name}";
        urlPart.Visibility = keyOnly ? Visibility.Collapsed : Visibility.Visible;
        name.Text = a?.Provider.Name ?? "";
        url.Text = a?.Provider.BaseUrl ?? "";
        model.Text = a?.Provider.DefaultModel ?? "";
        key.Clear();
        models.Items.Clear(); models.Visibility = Visibility.Collapsed;
        keyNote.Text = a == null ? "Saved encrypted for your Windows user."
                     : a.HasKey ? "Leave empty to keep the saved key." : $"Create a key at {a.Provider.KeySite}.";
        ((TextBlock)saveBtn.Child).Text = a == null ? "Check and add" : "Check and save";
        formHost.Visibility = Visibility.Visible;
        addBtn.Visibility = Visibility.Collapsed;
        Dispatcher.BeginInvoke(() => (keyOnly ? (Control)key : a == null ? url : model).Focus(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void CloseForm()
    {
        formHost.Visibility = Visibility.Collapsed;
        addBtn.Visibility = Visibility.Visible;
        editing = null;
    }

    TextBox Field(string tip) => new()
    {
        Foreground = Fg, CaretBrush = Fg, Background = FieldBg, BorderBrush = Border0, BorderThickness = new Thickness(1),
        Padding = new Thickness(6, 4, 6, 4), FontFamily = Mono, FontSize = 12, ToolTip = tip,
    };

    static TextBlock Label(string text) => new() { Text = text, Foreground = Muted, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 3) };

    FrameworkElement MakeForm()
    {
        var form = new StackPanel();
        form.Children.Add(formTitle = new TextBlock { Foreground = Fg, FontSize = 14, FontWeight = FontWeights.SemiBold });

        urlPart = new StackPanel();
        urlPart.Children.Add(new TextBlock
        {
            Text = "Any OpenAI-compatible API, or one whose URL ends in /anthropic. A preset fills the name and URL:",
            Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
        });
        var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var pr in CustomApis.Presets)
        {
            var chip = new Border
            {
                Child = new TextBlock { Text = pr.Name, Foreground = Fg, FontSize = 11.5 }, CornerRadius = new CornerRadius(8),
                Background = Frozen(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 4, 6, 0),
                Cursor = Cursors.Hand, ToolTip = pr.Url,
            };
            chip.MouseLeftButtonUp += (_, _) =>
            {
                name.Text = pr.Name; url.Text = pr.Url;
                keyNote.Text = CustomApis.IsLocal(pr.Url) ? "No key needed for a server on this PC." : $"Create a key at {pr.KeySite}.";
                models.Items.Clear(); models.Visibility = Visibility.Collapsed;
                if (CustomApis.IsLocal(pr.Url)) _ = LoadModels(); else key.Focus();
            };
            chips.Children.Add(chip);
        }
        urlPart.Children.Add(chips);
        urlPart.Children.Add(Label("Name"));
        urlPart.Children.Add(name = Field("Shown in Computah, e.g. Venice"));
        urlPart.Children.Add(Label("API URL (the part before /chat/completions)"));
        urlPart.Children.Add(url = Field("e.g. https://api.venice.ai/api/v1"));
        form.Children.Add(urlPart);

        form.Children.Add(Label("API key"));
        form.Children.Add(key = new PasswordBox
        {
            Foreground = Fg, CaretBrush = Fg, Background = FieldBg, BorderBrush = Border0, BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4), FontFamily = Mono, FontSize = 12, ToolTip = "Paste your API key",
        });
        key.LostFocus += (_, _) => { if (urlPart.Visibility == Visibility.Visible && key.Password.Trim().Length > 0 && models.Items.Count == 0) _ = LoadModels(); };
        form.Children.Add(keyNote = new TextBlock { Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });

        var modelPart = new StackPanel();
        var modelRow = new Grid { Margin = new Thickness(0, 8, 0, 3) };
        modelRow.ColumnDefinitions.Add(new ColumnDefinition());
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var listLink = Link("List models", () => _ = LoadModels());
        Grid.SetColumn(listLink, 1);
        modelRow.Children.Add(new TextBlock { Text = "Model (it needs tool calls; vision lets it see screenshots)", Foreground = Muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
        modelRow.Children.Add(listLink);
        modelPart.Children.Add(modelRow);
        modelPart.Children.Add(model = Field("The model's id, e.g. deepseek-v3.2"));
        modelPart.Children.Add(models = new ListBox
        {
            Visibility = Visibility.Collapsed, MaxHeight = 140, Margin = new Thickness(0, 4, 0, 0), FontFamily = Mono, FontSize = 11.5,
            Foreground = Fg, Background = Frozen(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)), BorderBrush = Border0,
        });
        models.SelectionChanged += (_, _) => { if (models.SelectedItem is string m) model.Text = m; };
        // the model belongs to an added API (a built-in one's is chosen in tray → Models…): shown with the URL
        form.Children.Add(modelPart);
        modelPart.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = urlPart });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(Pill("Cancel", primary: false, CloseForm));
        saveBtn = Pill("Check and add", primary: true, () => _ = Save());
        saveBtn.Margin = new Thickness(6, 0, 0, 0);
        buttons.Children.Add(saveBtn);
        form.Children.Add(buttons);

        return new Border
        {
            Child = form, CornerRadius = new CornerRadius(12), Background = Frozen(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)), BorderBrush = Accent,
            BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10),
        };
    }

    async Task LoadModels()
    {
        var u = url.Text.Trim();
        if (!Uri.TryCreate(u, UriKind.Absolute, out _)) { Say("Fill in the API URL first.", error: true); return; }
        var k = key.Password.Trim();
        if (k.Length == 0 && editing != null) k = BuiltinProviders.Key(editing.Provider) ?? "";
        Say("Listing the models…");
        try
        {
            var found = await OpenAiChat.ModelsAsync(u, k);
            models.Items.Clear();
            foreach (var m in found) models.Items.Add(m);
            models.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Say(found.Count > 0 ? $"{found.Count} models: pick one, or type its id." : "The API listed no models: type the model's id.");
        }
        catch (Exception ex)
        {
            Say((ex is OpenAiChat.ApiError { Status: 401 or 403 } ? "The key was refused" : "Couldn't list the models") + ": " + ex.Message +
                " (you can still type the model's id)", error: true);
        }
    }

    async Task Save()
    {
        if (busy) return;
        var was = editing;
        var k = key.Password.Trim();

        // a built-in API: only its key
        if (was != null && !was.Provider.Custom)
        {
            if (k.Length == 0) { Say("Paste the key.", error: true); key.Focus(); return; }
            busy = true; Say($"Checking the {was.Provider.Name} key…");
            string? problem;
            try { problem = await Agents.CheckAsync(was, k); } catch (Exception ex) { problem = ex.Message; }
            busy = false;
            if (problem != null) { Say(problem, error: true); return; }
            Agents.SaveApiKey(was, k);
            selected = was.Id;
            CloseForm(); Fill(); Say($"{was.Provider.Name} key saved.");
            return;
        }

        var n = name.Text.Trim();
        var u = url.Text.Trim().TrimEnd('/');
        var m = model.Text.Trim();
        if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) u = u[..^"/chat/completions".Length];
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) { Say("The API URL should start with https://", error: true); url.Focus(); return; }
        if (n.Length == 0) n = uri.Host.Replace("api.", "");
        if (k.Length == 0 && was != null) k = BuiltinProviders.Key(was.Provider) ?? "";   // editing: the saved key stays
        if (k.Length == 0 && !CustomApis.IsLocal(u)) { Say("Paste the API key.", error: true); key.Focus(); return; }
        if (m.Length == 0) { Say("Choose a model (List models), or type its id.", error: true); model.Focus(); return; }
        if (Builtins().Any(a => !a.Provider.Custom && a.Provider.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) n += " (added)";

        busy = true;
        Say($"Checking {n} with {m}…");
        string? fail = null;
        var probe = CustomApis.ToProvider(new CustomApi { Id = "api-check", Name = n, BaseUrl = u, Model = m });
        try
        {
            if (probe.OpenAi)
            {
                var once = OpenAiChat.OnceAsync(probe, m, "Reply with just the word OK.", null, 64, key: k.Length > 0 ? k : null);
                if (await Task.WhenAny(once, Task.Delay(60000)) != once) fail = $"{n} didn't answer within a minute.";
                else await once;
            }
            else
                await BuiltinProviders.Client(probe, k).Messages.Create(new Anthropic.Models.Messages.MessageCreateParams
                {
                    Model = m, MaxTokens = 16, Messages = [new Anthropic.Models.Messages.UserMessageParam { Content = "Say OK" }],
                });
        }
        catch (Exception ex)
        {
            fail = ex is OpenAiChat.ApiError { Status: 401 or 403 } || ex.Message.Contains("401") ? $"{n} refused the key: {ex.Message}" : $"{n} didn't work with {m}: {ex.Message}";
        }
        busy = false;
        if (fail != null) { Say(fail, error: true); return; }

        try
        {
            var added = CustomApis.Add(n, u, m, k.Length > 0 ? k : null);
            if (was != null && was.Provider.Id != added.Id) CustomApis.Remove(was.Provider.Id);   // renamed: the old entry goes
            selected = "computah-" + added.Id;
        }
        catch (Exception ex) { Say("Couldn't save it: " + ex.Message, error: true); return; }
        CloseForm(); Fill();
        Say(was == null ? $"{n} added and chosen. Computah's agent will run on {m}." : $"{n} saved.");
    }

    // ---------- bits ----------

    void Say(string text, bool error = false) { hint.Text = text; hint.Foreground = error ? ErrorFg : Muted; }

    static TextBlock Link(string text, Action click)
    {
        var t = new TextBlock { Text = text, Foreground = Accent, FontSize = 12, Cursor = Cursors.Hand, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        t.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return t;
    }

    static Border Pill(string text, bool primary, Action click)
    {
        var normal = primary ? Accent : Brushes.Transparent;
        var hover = primary ? Frozen(Color.FromRgb(0x8A, 0xEB, 0xFF)) : Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        var b = new Border
        {
            Child = new TextBlock { Text = text, Foreground = primary ? Frozen(Color.FromRgb(0x0B, 0x12, 0x20)) : Fg, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, FontSize = 13 },
            CornerRadius = new CornerRadius(10), Background = normal, Padding = new Thickness(14, 7, 14, 7), Cursor = Cursors.Hand,
            BorderBrush = primary ? Brushes.Transparent : Border0, BorderThickness = new Thickness(primary ? 0 : 1),
        };
        b.MouseEnter += (_, _) => b.Background = hover;
        b.MouseLeave += (_, _) => b.Background = normal;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
