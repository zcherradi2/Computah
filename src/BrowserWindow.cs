using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// The Computah browser: a normal browser (tabs, an address bar, its own profile where sign-ins stay) that Computah's
/// agent can also use fully and directly through WebPages: read the page as text, click, type, run scripts, see the
/// network. Its tabs are b1, b2…; the agent opens it when it needs it (never taking the user's keyboard).
public sealed partial class BrowserWindow : Window
{
    static BrowserWindow? one;
    static readonly Brush Bg = Frozen(Color.FromRgb(0x1B, 0x1C, 0x20)), Bar = Frozen(Color.FromRgb(0x24, 0x25, 0x2A)),
                          Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE)), Muted = Frozen(Color.FromRgb(0x8C, 0x8C, 0x96)),
                          TabOn = Frozen(Color.FromRgb(0x33, 0x34, 0x3A)), Field = Frozen(Color.FromRgb(0x2E, 0x2F, 0x35));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    internal sealed class Tab { public WebView2 Web = null!; public WebPage Page = null!; public Border Head = null!; public TextBlock Title = null!; }
    readonly List<Tab> tabs = new();
    Tab? front;
    readonly StackPanel strip = new() { Orientation = Orientation.Horizontal };
    readonly Grid stage = new();
    readonly TextBox address = new();
    static Task<CoreWebView2Environment>? env;
    static System.Windows.Threading.Dispatcher? envThread;

    internal static System.Windows.Threading.Dispatcher? Ui;   // (tests: their own UI thread; the app: its one)
    internal static bool OffScreen;                             // (tests: never on the user's screens)
    static System.Windows.Threading.Dispatcher UiThread => Ui ?? Application.Current.Dispatcher;
    internal static BrowserWindow? Current => one;
    internal int TabCount => tabs.Count;
    internal string AddressText => address.Text;
    internal void FocusAddress() => address.Focus();
    internal string TabTitles => string.Join(" | ", tabs.Select(t => t.Page.Id + ":" + t.Title.Text));

    /// The tab in front, if the browser is open.
    public static WebPage? FrontPage => one?.Dispatcher.Invoke(() => one.front?.Page);

    BrowserWindow()
    {
        Title = "Computah browser";
        Monitors.Work(this);
        Icon = DockWindow.LoadFace("browser.ico");
        Width = 1200; Height = 820; Background = Bg;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var root = new DockPanel();
        var top = new StackPanel { Background = Bar };
        var tabsRow = new DockPanel { Margin = new Thickness(6, 6, 6, 0) };
        var plus = Btn("+", "New tab (Ctrl+T)", () => _ = AddTab("about:blank", true));
        DockPanel.SetDock(plus, Dock.Right);
        tabsRow.Children.Add(plus);
        tabsRow.Children.Add(new ScrollViewer { Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var nav = new DockPanel { Margin = new Thickness(6, 4, 6, 6) };
        var navBtns = new StackPanel { Orientation = Orientation.Horizontal };
        navBtns.Children.Add(Btn("‹", "Back (Alt+Left)", () => front?.Web.CoreWebView2?.GoBack()));
        navBtns.Children.Add(Btn("›", "Forward (Alt+Right)", () => front?.Web.CoreWebView2?.GoForward()));
        navBtns.Children.Add(Btn("⟳", "Reload (F5)", () => front?.Web.CoreWebView2?.Reload()));
        DockPanel.SetDock(navBtns, Dock.Left);
        nav.Children.Add(navBtns);
        widgetBtn = Btn("▦", WidgetTip, () => _ = ToggleWidgets());
        widgetBtn.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(widgetBtn, Dock.Right);
        nav.Children.Add(widgetBtn);
        address.Background = Field; address.Foreground = Fg; address.CaretBrush = Fg; address.BorderThickness = new Thickness(0);
        address.Padding = new Thickness(10, 5, 10, 5); address.FontSize = 13; address.VerticalContentAlignment = VerticalAlignment.Center;
        address.KeyDown += (_, e) => { if (e.Key == Key.Enter && front != null) { front.Web.CoreWebView2?.Navigate(Address(address.Text)); front.Web.Focus(); } };
        address.GotKeyboardFocus += (_, _) => address.SelectAll();
        nav.Children.Add(new Border { Child = address, CornerRadius = new CornerRadius(8), Background = Field, Margin = new Thickness(4, 0, 0, 0) });
        top.Children.Add(tabsRow);
        top.Children.Add(nav);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        root.Children.Add(stage);
        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (ctrl && e.Key == Key.T) { _ = AddTab("about:blank", true); e.Handled = true; }
            else if (ctrl && e.Key == Key.W && front != null) { CloseTab(front); e.Handled = true; }
            else if (ctrl && e.Key == Key.L) { address.Focus(); e.Handled = true; }
            else if (e.Key == Key.F5) { front?.Web.CoreWebView2?.Reload(); e.Handled = true; }
            else KeyDownCz(e);
        };
        PreviewKeyUp += (_, e) => KeyUpCz(e);
        Deactivated += (_, _) => { if (altAlone) { altAlone = false; PageAlt(front, false, false); } altX = false; ctrlHeld = false; };
        Closed += (_, _) => { foreach (var f in floating.Values.ToList()) f.End(); chat?.Close(); foreach (var m in mockups.ToList()) m.Close(); foreach (var t in tabs) { WebPages.Remove(t.Page); t.Web.Dispose(); } tabs.Clear(); one = null; BrowserClosed?.Invoke(); };
    }

    static Button Btn(string text, string tip, Action click)
    {
        var b = new Button { Content = text, ToolTip = tip, Width = 30, Height = 28, Margin = new Thickness(1, 0, 1, 0), FontSize = 15, Foreground = Fg, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
        b.Click += (_, _) => click();
        return b;
    }

    // words typed in the address bar: an address, or a search
    internal static string Address(string t)
    {
        t = t.Trim();
        if (Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "file" or "about") return u.ToString();
        if (!t.Contains(' ') && (t.Contains('.') || t.StartsWith("localhost"))) return (t.StartsWith("localhost") || t.StartsWith("127.") ? "http://" : "https://") + t;
        return "https://duckduckgo.com/?q=" + Uri.EscapeDataString(t);
    }

    /// The browser (opened if it isn't, never taking the keyboard when the agent opens it); on the app's UI thread.
    public static BrowserWindow Get(bool activate)
    {
        if (one == null)
        {
            one = new BrowserWindow { ShowActivated = activate };
            if (OffScreen) { one.WindowStartupLocation = WindowStartupLocation.Manual; one.Left = -20000; one.Top = 0; one.ShowInTaskbar = false; }
            one.Show();
        }
        else if (activate) { if (one.WindowState == WindowState.Minimized) one.WindowState = WindowState.Normal; one.Activate(); }
        return one;
    }

    /// The user opens it (the tray): a tab with the page, in front.
    public static void OpenForUser(string url = "about:blank") => _ = Get(true).AddTab(url, true);

    /// The agent opens a page: a new tab, or the front one; the window shown without taking the keyboard.
    public static Task<WebPage> OpenForAgent(string url, bool newTab) =>
        UiThread.InvokeAsync(async () =>
        {
            var w = Get(false);
            if (!newTab && w.front != null) { await w.front.Page.Navigate(Address(url)); return w.front.Page; }
            // (its page loaded before the agent is answered: its title and parts are there)
            var t = await w.AddTab("about:blank", true);
            await t.Page.Navigate(Address(url));
            return t.Page;
        }).Task.Unwrap();

    /// A page keeps drawing while the browser window is out of sight (covered, or moved off the screens while its
    /// floating page is up): the mirrors stream live frames, not a few pictures a second.
    static CoreWebView2EnvironmentOptions Options => new()
    {
        AdditionalBrowserArguments = "--disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-background-timer-throttling",
    };

    async Task<Tab> AddTab(string url, bool show)
    {
        var web = new WebView2 { Visibility = Visibility.Hidden };
        stage.Children.Add(web);
        // one environment per UI thread (made on another, one that ended: tests, it can't be used here)
        if (env == null || envThread != Dispatcher) { env = CoreWebView2Environment.CreateAsync(null, Path.Combine(Db.DataDir, "browser"), Options); envThread = Dispatcher; }
        await web.EnsureCoreWebView2Async(await env);
        var tab = new Tab { Web = web };
        tab.Page = WebPages.Add(web, "browser", () => "a Computah browser tab");
        // a fixed width: a title that changes ("(1) New Message!") doesn't resize the tab
        tab.Title = new TextBlock { Text = "New tab", Foreground = Fg, FontSize = 12, Width = 150, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var close = new TextBlock { Text = "✕", Foreground = Muted, FontSize = 10, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
        close.MouseLeftButtonUp += (_, e) => { CloseTab(tab); e.Handled = true; };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new TextBlock { Text = tab.Page.Id, Foreground = Muted, FontSize = 10, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "The agent calls this tab " + tab.Page.Id });
        head.Children.Add(tab.Title);
        head.Children.Add(close);
        tab.Head = new Border { Child = head, Padding = new Thickness(10, 6, 8, 6), CornerRadius = new CornerRadius(8, 8, 0, 0), Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 2, 0) };
        tab.Head.MouseLeftButtonUp += (_, _) => Front(tab);
        tab.Head.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) CloseTab(tab); };
        strip.Children.Add(tab.Head);
        tabs.Add(tab);
        var c = web.CoreWebView2;
        // on every page: what's under the pointer (for Computah's keys, which are the window's), its messages checked by token
        await c.AddScriptToExecuteOnDocumentCreatedAsync(PageScript.Replace("__TOKEN__", Token));
        c.WebMessageReceived += (_, e) => OnPageMessage(tab, e);
        c.DocumentTitleChanged += (_, _) => tab.Title.Text = (string)(tab.Head.ToolTip = c.DocumentTitle.Length > 0 ? c.DocumentTitle : c.Source);
        c.SourceChanged += (_, _) => { if (front == tab && !address.IsKeyboardFocused) address.Text = c.Source == "about:blank" ? "" : c.Source; };
        // a page's new window (a link to _blank, window.open): a new tab here
        c.NewWindowRequested += (_, e) => { e.Handled = true; _ = AddTab(e.Uri, true); };
        if (show || front == null) Front(tab);
        if (url != "about:blank") c.Navigate(url);
        return tab;
    }

    void Front(Tab t)
    {
        front = t;
        Arrange();
        WidgetButton();
        var src = t.Web.CoreWebView2?.Source ?? "";
        address.Text = src == "about:blank" ? "" : src;
    }

    /// Which tabs are shown: the front one, and behind it those with a mirror open (a hidden tab stops drawing, and its
    /// mirrors would freeze). Nothing else changes (the address bar the person may be typing in stays as it is).
    void Arrange()
    {
        if (front is not { } t) return;
        foreach (var x in tabs)
        {
            x.Web.Visibility = x == t || mockups.Any(m => m.Web == x.Web) ? Visibility.Visible : Visibility.Hidden;
            x.Head.Background = x == t ? TabOn : Brushes.Transparent;
        }
        OnTop(t);
    }

    /// The front tab's view over the others still shown (all are child windows of this one, stacked as Windows wants).
    void OnTop(Tab t)
    {
        void Raise()
        {
            if (front == t && t.Web is System.Windows.Interop.HwndHost h && h.Handle != IntPtr.Zero)
                SetWindowPos(h.Handle, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE NOMOVE NOACTIVATE */);
        }
        Raise();
        Dispatcher.BeginInvoke(Raise, System.Windows.Threading.DispatcherPriority.Loaded);   // after the views were shown or hidden
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);

    /// For tests: the front tab's view is above every other tab's that is shown (Windows' order of sibling windows).
    internal bool FrontOnTop()
    {
        if (front?.Web is not System.Windows.Interop.HwndHost f) return false;
        var shown = tabs.Where(x => x != front && x.Web.Visibility == Visibility.Visible).Select(x => ((System.Windows.Interop.HwndHost)x.Web).Handle).ToHashSet();
        for (var h = GetWindow(f.Handle, 3 /* GW_HWNDPREV: the ones above it */); h != IntPtr.Zero; h = GetWindow(h, 3))
            if (shown.Contains(h)) return false;
        return true;
    }

    void CloseTab(Tab t)
    {
        var i = tabs.IndexOf(t);
        foreach (var m in mockups.Where(m => m.Web == t.Web).ToList()) m.Close();
        tabs.Remove(t); strip.Children.Remove(t.Head); stage.Children.Remove(t.Web);
        WebPages.Remove(t.Page);
        t.Web.Dispose();
        if (tabs.Count == 0) { Close(); return; }
        if (front == t) Front(tabs[Math.Min(i, tabs.Count - 1)]);
    }

    // ---------- Computah's keys: Alt asks about a part, Ctrl+Alt about the page, Alt+X makes the part a mock-up ----------
    // The window's: WebView2 hands keys pressed in the page to the window when they count as accelerators (Ctrl, Alt,
    // Esc, keys that type nothing), marked handled here so the page never sees them, and the address bar and tab strip
    // are the window's anyway; so they work wherever the keyboard is (a frame in the page, a page the script can't
    // reach) and no page can stop them. If WebView2 ever keeps a bare Alt for the page, the page script reports it
    // instead (token-checked), into the same steps, so the keys never depend on one path. The page script also says
    // what's under the pointer, draws the box, and catches the pointing clicks.

    bool altAlone, altX, ctrlHeld;
    static Key Real(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;
    bool Ctrl => ctrlHeld || Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

    void KeyDownCz(KeyEventArgs e)
    {
        var k = Real(e);
        if (k is Key.LeftCtrl or Key.RightCtrl) { ctrlHeld = true; return; }
        if (k is Key.LeftAlt or Key.RightAlt) { if (!e.IsRepeat) AltDown(front, Ctrl); e.Handled = true; return; }
        // X while Alt is held: the box stays, and letting go makes it a mock-up
        if (k == Key.X && altAlone) { altX = true; e.Handled = true; return; }
        if (OtherKey(k == Key.Escape)) e.Handled = true;
    }

    void KeyUpCz(KeyEventArgs e)
    {
        var k = Real(e);
        if (k is Key.LeftCtrl or Key.RightCtrl) { ctrlHeld = false; return; }
        if (k == Key.X && altX) { e.Handled = true; return; }
        if (k is Key.LeftAlt or Key.RightAlt && AltUp(front, Ctrl)) e.Handled = true;
    }

    // held: the box of the part under the pointer (not with Ctrl: that's about the page)
    void AltDown(Tab? tab, bool ctrl) { altAlone = true; altX = false; PageAlt(tab, true, !ctrl); }

    // let go with nothing else pressed: the chat
    bool AltUp(Tab? tab, bool ctrl)
    {
        PageAlt(tab, false, false);
        if (!altAlone) return false;
        altAlone = false;
        if (altX) { altX = false; _ = Mockup(tab); return true; }
        _ = AskAbout(tab, ctrl);
        return true;
    }

    // Alt with another key is that key's (Alt+Left: back), not Computah's; Esc closes the chat
    bool OtherKey(bool esc)
    {
        if (altAlone) { altAlone = false; PageAlt(front, false, false); }
        altX = false;
        if (esc && chat != null) { chat.Close(); return true; }
        return false;
    }

    void PageAlt(Tab? tab, bool down, bool box) { try { _ = tab?.Web.CoreWebView2?.ExecuteScriptAsync($"window.__czBrowser && __czBrowser.alt({(down ? "true" : "false")}, {(box ? "true" : "false")})"); } catch { } }

    /// Alt let go: the chat about the part under the pointer (from the page script), or the page as a whole (Ctrl+Alt,
    /// nothing under the pointer, or a page without the script).
    async Task AskAbout(Tab? tab, bool page)
    {
        if (tab?.Web.CoreWebView2 is not { } c) return;
        System.Text.Json.Nodes.JsonNode? m = null;
        try
        {
            var r = await c.ExecuteScriptAsync($"window.__czBrowser ? JSON.stringify(__czBrowser.ask({(page ? "true" : "false")})) : null");
            if (System.Text.Json.Nodes.JsonNode.Parse(r) is System.Text.Json.Nodes.JsonValue s && s.TryGetValue<string>(out var json))
                m = System.Text.Json.Nodes.JsonNode.Parse(json);
        }
        catch { }
        // a click while Alt was down: Alt+click is the page's
        if (m?["clicked"]?.GetValue<bool>() == true) return;
        m ??= new System.Text.Json.Nodes.JsonObject { ["page"] = true };
        if (tabs.Contains(tab)) OpenChat(tab, m);
    }

    readonly List<PartMockup> mockups = new();
    internal IReadOnlyList<PartMockup> Mockups => mockups;

    /// Alt+X let go: the part under the pointer as a mock-up (see PartMockup), over where it is.
    async Task Mockup(Tab? tab)
    {
        if (tab?.Web.CoreWebView2 == null) return;
        var m = await PartMockup.Open(tab.Web, tab.Page.Id, OffScreen);
        if (m != null) Track(m, tab);
    }

    void Track(PartMockup m, Tab tab)
    {
        if (!tabs.Contains(tab)) { m.Close(); return; }
        mockups.Add(m);
        Arrange();   // a mirror of a tab behind: that tab keeps drawing
        // the last mock-up of a tab behind: it stops drawing again
        m.Closed += (_, _) => { mockups.Remove(m); if (front != null && tabs.Contains(front)) Arrange(); };
        // words that matched nothing on the page: the agent finds the part
        m.FocusAsked += (mm, words, reply) =>
        {
            if (ChatSend == null) { reply("There's no session to ask. Try other words."); return; }
            ChatSend(MirrorContext(tab, mm), $"Make mirror {mm.Id} show this instead (its part is gone from the page): \"{words}\". " +
                     $"Find it on page {tab.Page.Id} and use the browser tool's mirror_focus.", new List<string>(), reply);
        };
        // its Computah icon: a chat about it
        m.ChatAsked += mm =>
        {
            chat?.Close();
            var c = new CanvasChat("Computah browser", $"mirror {mm.Id}: {mm.Label}",
                                   "Enter: send · e.g. \"click the button\", \"a mirror of what this input changes\", \"focus on the image\" · Esc: close") { Owner = mm, Quiet = OffScreen };
            chat = c; chatTab = tab;
            ChatSession = FocusedSession?.Invoke();
            c.Closed += (_, _) => { if (chat == c) { chat = null; chatTab = null; } };
            c.Send += (text, images) =>
            {
                if (ChatSend == null) { c.ShowReply("There's no session to send it to."); return; }
                ChatSend(MirrorContext(tab, mm), text, images, reply => Dispatcher.BeginInvoke(() => c.ShowReply(reply)));
            };
            c.Show();
        };
    }

    /// What the agent gets with a message from a mirror: which one, what it shows, and how to act on it.
    static string MirrorContext(Tab tab, PartMockup m)
    {
        var title = tab.Web.CoreWebView2?.DocumentTitle ?? ""; var url = tab.Web.CoreWebView2?.Source ?? "";
        return $"[Computah] Message from mirror {m.Id}: a live mock-up of a part of the Computah browser's tab {tab.Page.Id} \"{title}\" " +
               $"at {url}. It shows {m.Label} (selector `{m.Selector}`); what's done on it is done on the page, for real. Act with " +
               $"the browser tool on page \"{tab.Page.Id}\" (read it first; aim with its numbered parts or a selector). Its mirror " +
               $"actions: mirror (page, element or selector: a new mirror of that part), mirror_focus (mirror \"{m.Id}\", element or " +
               "selector: it shows that part instead), mirrors (list them), mirror_close (mirror).\n";
    }

    // ---------- the agent's mirror actions (the browser tool) ----------

    public static Task<string> MirrorsForAgent() =>
        UiThread.InvokeAsync(() => one == null || one.mockups.Count == 0 ? "No mirrors are open."
            : "Mirrors:\n" + string.Join("\n", one.mockups.Select(m => $"{m.Id}  of {m.TabId}: {m.Label}  (selector `{m.Selector}`)"))).Task;

    public static Task<string> MirrorForAgent(string pageId, string selector) =>
        UiThread.InvokeAsync(async () =>
        {
            if (one?.tabs.FirstOrDefault(t => t.Page.Id == pageId) is not { } t) return $"No browser tab {pageId}: mirrors are of the Computah browser's tabs.";
            var m = await PartMockup.Open(t.Web, t.Page.Id, OffScreen, selector);
            if (m == null) return $"Nothing on {pageId} matches `{selector}`: read the page and aim at one of its parts.";
            if (one == null) { m.Close(); return "The browser was closed meanwhile."; }
            one.Track(m, t);
            if (!one.mockups.Contains(m)) return $"Tab {pageId} closed meanwhile: no mirror.";
            return $"Mirror {m.Id} shows {m.Label} of {pageId}.";
        }).Task.Unwrap();

    public static Task<string> MirrorFocusForAgent(string id, string selector) =>
        UiThread.InvokeAsync(async () =>
        {
            if (one?.mockups.FirstOrDefault(m => m.Id == id) is not { } m) return $"No mirror {id}. " + await MirrorsForAgent();
            return await m.FocusSelector(selector) ? $"Mirror {id} shows {m.Label} now." : $"Nothing on {m.TabId} matches `{selector}`; mirror {id} is as it was.";
        }).Task.Unwrap();

    public static Task<string> MirrorCloseForAgent(string id) =>
        UiThread.InvokeAsync(() =>
        {
            if (one?.mockups.FirstOrDefault(m => m.Id == id) is not { } m) return $"No mirror {id}.";
            m.Close(); return $"Closed mirror {id}.";
        }).Task;

    /// For tests: the window's keys, as WebView2 hands them over.
    internal void KeyForTest(Key key, bool down)
    {
        var e = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, key) { RoutedEvent = down ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent };
        RaiseEvent(e);
    }

    /// Where a message from the browser's chat goes (the app: the target session, as a branch): (context, text, pasted
    /// images, reply).
    public static Action<string, string, List<string>, Action<string>>? ChatSend;
    /// The session a chat (Alt's, or a mirror's) was opened for: its messages go there even if focus moved since.
    /// FocusedSession: the app's focused session when a chat opens.
    public static string? ChatSession { get; private set; }
    public static Func<string?>? FocusedSession;
    /// The browser closed (its branch merges).
    public static event Action? BrowserClosed;

    // the page script's messages carry this (a site's own postMessage can't open a chat or point at things)
    static readonly string Token = Guid.NewGuid().ToString("N");
    CanvasChat? chat;
    Tab? chatTab;
    readonly List<System.Text.Json.Nodes.JsonNode> points = new();
    internal CanvasChat? Chat => chat;

    void OnPageMessage(Tab tab, CoreWebView2WebMessageReceivedEventArgs e)
    {
        System.Text.Json.Nodes.JsonNode? m;
        try { m = System.Text.Json.Nodes.JsonNode.Parse(e.TryGetWebMessageAsString()); } catch { return; }
        if (m == null || (string?)m["tok"] != Token) return;
        switch ((string?)m["t"])
        {
            // a click pointing at a part
            case "point":
                if (chat == null || chatTab != tab) break;
                points.Add(m);
                chat.AddPoint(points.Count, (string?)m["label"] ?? "?");
                break;
            // a key the window wasn't handed (see the keys above)
            case "altdown": if (tab == front) AltDown(tab, m["ctrl"]?.GetValue<bool>() == true); break;
            case "altup": if (tab == front) AltUp(tab, m["ctrl"]?.GetValue<bool>() == true); break;
            case "altx": if (tab == front && altAlone) altX = true; break;
            case "other": OtherKey(m["esc"]?.GetValue<bool>() == true); break;
        }
    }

    void Pointing(Tab tab, bool on) { try { _ = tab.Web.CoreWebView2?.ExecuteScriptAsync($"window.__czBrowser && __czBrowser.pointing({(on ? "true" : "false")})"); } catch { } }

    void OpenChat(Tab tab, System.Text.Json.Nodes.JsonNode m)
    {
        chat?.Close();
        points.Clear();
        var page = m["page"]?.GetValue<bool>() == true;
        var c = new CanvasChat("Computah browser", page ? "the page" : (string?)m["label"] ?? "the page",
                               "Enter: send · click things on the page to point at them · Esc: close") { Owner = this, Quiet = OffScreen };
        chat = c; chatTab = tab;
        ChatSession = FocusedSession?.Invoke();
        c.Closed += (_, _) => { if (chat == c) { chat = null; chatTab = null; points.Clear(); } Pointing(tab, false); };
        Pointing(tab, true);
        c.Send += (text, images) =>
        {
            var context = Context(tab, m);
            if (ChatSend == null) { c.ShowReply("There's no session to send it to."); return; }
            ChatSend(context, text, images, reply => Dispatcher.BeginInvoke(() => c.ShowReply(reply)));
        };
        c.Show();
    }

    /// What the agent gets with a message from the browser: the tab (to use with its browser tool), the part meant or
    /// the page, the selected text, the parts pointed at.
    string Context(Tab tab, System.Text.Json.Nodes.JsonNode m)
    {
        var sb = new System.Text.StringBuilder();
        var title = tab.Web.CoreWebView2?.DocumentTitle ?? ""; var url = tab.Web.CoreWebView2?.Source ?? "";
        sb.Append($"[Computah] Message from the Computah browser: tab {tab.Page.Id} \"{title}\" at {url}. Read it and act on it with " +
                  $"the browser tool (page \"{tab.Page.Id}\": read it first; aim with its numbered parts or a selector).\n");
        static string Part(System.Text.Json.Nodes.JsonNode p) =>
            $"{(string?)p["label"]} (selector `{(string?)p["sel"]}`, at {(int?)p["x"]},{(int?)p["y"]} {(int?)p["w"]}x{(int?)p["h"]} in the window" +
            ((string?)p["text"] is { Length: > 0 } t ? $"; its text: \"{t}\"" : "") + ")";
        if (m["page"]?.GetValue<bool>() == true || m["sel"] == null)
            sb.Append("The user means the page as a whole" + (m["px"] != null ? $" (the pointer at {(int?)m["px"]},{(int?)m["py"]} in the window)" : "") + ".\n");
        else
        {
            sb.Append("The user means " + Part(m) + ".\n");
            if ((string?)m["html"] is { Length: > 0 } html) sb.Append("Its HTML starts: " + html + "\n");
        }
        if ((string?)m["selection"] is { Length: > 0 } selection) sb.Append($"Text selected on the page: \"{selection}\"\n");
        if (points.Count > 0)
            sb.Append("The user points at (numbered): " + string.Join("; ", points.Select((p, i) => $"{i + 1} · {Part(p)}")) + "\n");
        return sb.ToString();
    }

    /// Runs in each page (its top frame) before the page's own scripts.
    const string PageScript = """
        (() => {
          if (window.top !== window || window.__czB) return; window.__czB = 1;
          const wv = window.chrome && chrome.webview; if (!wv) return;
          const postRaw = wv.postMessage.bind(wv);
          const post = m => { try { postRaw(JSON.stringify(Object.assign({ tok: '__TOKEN__' }, m))); } catch (e) {} };
          const pins = new Map(); let hovered = null, pointer = { x: 0, y: 0 }, clicked = false, pointing = false, box = null, altOn = false;
          const target = e => { const p = e.composedPath && e.composedPath(); const t = p && p[0]; return t && t.nodeType === 1 ? t : e.target; };
          function label(el) {
            const tag = el.tagName.toLowerCase();
            const name = (el.getAttribute('aria-label') || el.getAttribute('alt') || el.getAttribute('title') || el.getAttribute('placeholder') ||
                          (el.innerText || el.value || '')).trim().replace(/\s+/g, ' ');
            return tag + (name ? ' "' + (name.length > 50 ? name.slice(0, 50) + '…' : name) + '"' : '');
          }
          function selector(el) {
            const parts = [];
            for (let n = el; n && n.nodeType === 1 && parts.length < 6; n = n.parentElement) {
              if (n.id && document.querySelectorAll('#' + CSS.escape(n.id)).length === 1) { parts.unshift('#' + CSS.escape(n.id)); break; }
              let s = n.tagName.toLowerCase();
              const p = n.parentElement;
              if (p) { const same = [...p.children].filter(c => c.tagName === n.tagName); if (same.length > 1) s += ':nth-of-type(' + (same.indexOf(n) + 1) + ')'; }
              parts.unshift(s);
              if (n === document.body) break;
            }
            return parts.join(' > ');
          }
          // a part's steady name: what doesn't change as it's used (its text and typed value do)
          function steady(el) {
            return ['aria-label', 'id', 'name', 'placeholder', 'alt', 'title'].map(a => el.getAttribute(a) || '').join('|');
          }
          function about(el) {
            if (!el || el.nodeType !== 1) return null;
            const r = el.getBoundingClientRect();
            return { label: label(el), key: steady(el), sel: selector(el), text: (el.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 400),
                     html: (el.outerHTML || '').slice(0, 800), x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) };
          }
          // Alt held: the box of the part under the pointer (the one Alt's chat would be about), with its name
          function show(on) {
            altOn = on;
            if (!on) { if (box) box.style.display = 'none'; return; }
            if (!box) {
              box = document.createElement('div'); box.id = '__cz_bbox';
              box.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483646;box-sizing:border-box;border:2px solid #4c8dff;background:rgba(76,141,255,.08);border-radius:3px;display:none';
              const tag = document.createElement('div');
              tag.style.cssText = 'position:absolute;left:-2px;bottom:100%;margin-bottom:2px;padding:1px 6px;font:600 11px/16px system-ui,sans-serif;color:#fff;background:#4c8dff;border-radius:3px;white-space:nowrap;max-width:320px;overflow:hidden;text-overflow:ellipsis';
              box.appendChild(tag);
              document.documentElement.appendChild(box);
            }
            const el = hovered && hovered.isConnected ? hovered : null;
            if (!el) { box.style.display = 'none'; return; }
            const r = el.getBoundingClientRect();
            Object.assign(box.style, { display: 'block', left: r.left + 'px', top: r.top + 'px', width: Math.max(r.width, 2) + 'px', height: Math.max(r.height, 2) + 'px' });
            const tag = box.firstChild;
            tag.textContent = label(el);
            tag.style.bottom = r.top < 20 ? 'auto' : '100%'; tag.style.top = r.top < 20 ? '2px' : 'auto';
          }
          // the part under the pointer (over an embedded frame: the frame, its inside isn't this page's)
          const hover = e => {
            pointer = { x: e.clientX, y: e.clientY };
            const t = target(e);
            if (t && t.nodeType === 1 && t.id !== '__cz_bbox') hovered = t;
            if (altOn) show(true);
          };
          addEventListener('mousemove', hover, true);
          addEventListener('mouseover', hover, true);
          // while the chat is open, a click points at a part (it doesn't reach the page)
          const stop = e => { if (pointing && e.button === 0) { e.preventDefault(); e.stopPropagation(); return true; } return false; };
          addEventListener('mousedown', e => { clicked = true; show(false); stop(e); }, true);
          addEventListener('mouseup', stop, true);
          addEventListener('click', e => { if (stop(e)) post(Object.assign({ t: 'point' }, about(target(e)))); }, true);
          addEventListener('scroll', () => { if (altOn) show(true); }, true);
          // keys reach the page only when WebView2 doesn't hand them to the window first: then they're reported to it
          let altHeld = false;
          addEventListener('keydown', e => {
            if (altHeld && e.code === 'KeyX') { if (!e.repeat) post({ t: 'altx' }); e.preventDefault(); return; }
            if (e.key === 'Alt') { if (!e.repeat) { altHeld = true; post({ t: 'altdown', ctrl: e.ctrlKey }); } e.preventDefault(); return; }
            if (altHeld || (e.key === 'Escape' && pointing)) { altHeld = false; post({ t: 'other', esc: e.key === 'Escape' }); }
          }, true);
          addEventListener('keyup', e => { if (e.code === 'KeyX' && altHeld) { e.preventDefault(); return; } if (e.key === 'Alt' && altHeld) { altHeld = false; e.preventDefault(); post({ t: 'altup', ctrl: e.ctrlKey }); } }, true);
          // the window's keys (Computah's, wherever the keyboard is) call these
          window.__czBrowser = {
            pointing(on) { pointing = !!on; document.documentElement.style.cursor = on ? 'crosshair' : ''; },
            // Alt down (the box, unless Ctrl+Alt) and up
            alt(down, box) { if (down) clicked = false; show(!!(down && box)); },
            // Alt let go: what the chat is about (clicked: Alt+click, the page's own)
            ask(page) {
              const selection = String(getSelection() || '').trim().slice(0, 2000);
              const base = { page: !!page || !hovered || !hovered.isConnected, px: pointer.x, py: pointer.y, selection, clicked };
              clicked = false;
              return base.page ? base : Object.assign(base, about(hovered));
            },
            // Alt+X: the part under the pointer kept (by the mock-up's id; found again by its selector when the page
            // draws it anew), where it is, and the viewport
            pin(id) {
              const el = hovered && hovered.isConnected ? hovered : null;
              clicked = false;
              if (!el) return null;
              pins.set(id, el);
              const r = el.getBoundingClientRect();
              return Object.assign(about(el), { rx: r.left, ry: r.top, rw: r.width, rh: r.height, vw: innerWidth, vh: innerHeight });
            },
            rect(id, sel, tag, name) {
              let el = pins.get(id);
              if (!el || !el.isConnected) {
                try { el = sel ? document.querySelector(sel) : null; } catch (e) { el = null; }
                // a structural selector may match another part now: only the same kind (and, after a new page, the same name)
                if (!el || (tag && el.tagName.toLowerCase() !== tag) || (name != null && steady(el) !== name)) return null;
                pins.set(id, el);
              }
              const r = el.getBoundingClientRect();
              return { x: r.left, y: r.top, w: r.width, h: r.height, sx: scrollX, sy: scrollY, vw: innerWidth, vh: innerHeight };
            },
            reveal(id, sel, tag, name) {
              if (!this.rect(id, sel, tag, name)) return null;
              pins.get(id).scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
              return this.rect(id, sel, tag, name);
            },
            unpin(id) { pins.delete(id); },
            // a mock-up made or moved by its selector (the agent's mirror actions)
            pinSel(id, sel) {
              let el = null; try { el = document.querySelector(sel); } catch (e) {}
              if (!el) return null;
              pins.set(id, el);
              const r = el.getBoundingClientRect();
              return Object.assign(about(el), { rx: r.left, ry: r.top, rw: r.width, rh: r.height, vw: innerWidth, vh: innerHeight });
            },
            // "what to focus on": the one shown part whose name, text or kind has every word said; null when none or unsure
            find(id, said) {
              const stop = new Set(['the','a','an','this','that','on','to','of','in','for','me','my','it','its','show','focus','le','la','les','un','une','des','du','de','sur']);
              const kinds = { img: ['image','img','picture','photo','logo','icon'], video: ['video'], button: ['button','btn'], a: ['link'],
                              input: ['input','field','box','search','textbox'], textarea: ['input','field','box','text','textarea'], select: ['dropdown','select','menu'],
                              form: ['form'], nav: ['nav','navigation','menu'], table: ['table'], h1: ['title','heading'], h2: ['title','heading','header'], header: ['header'], footer: ['footer'] };
              const words = said.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(w => w && !stop.has(w));
              if (!words.length) return null;
              let best = null, bestScore = 0, tie = false;
              for (const el of document.querySelectorAll('body *')) {
                const r = el.getBoundingClientRect();
                if (r.width < 4 || r.height < 4) continue;
                const st = getComputedStyle(el); if (st.visibility === 'hidden' || st.display === 'none') continue;
                const tag = el.tagName.toLowerCase(), role = (el.getAttribute('role') || '').toLowerCase();
                const own = [el.getAttribute('aria-label'), el.getAttribute('alt'), el.getAttribute('title'), el.getAttribute('placeholder'),
                             el.getAttribute('name'), el.id, el.value, el.children.length ? '' : el.innerText].filter(Boolean).join(' ').toLowerCase();
                const kind = (kinds[tag] || []).concat(role ? [role] : []);
                if (!words.every(w => own.includes(w) || kind.includes(w))) continue;
                // the most specific: an element that names it itself, the smaller the better
                const score = 1e9 - r.width * r.height;
                if (best && Math.abs(score - bestScore) < 1) tie = true;
                if (!best || score > bestScore) { best = el; bestScore = score; tie = false; }
              }
              if (!best || tie) return null;
              pins.set(id, best);
              const r = best.getBoundingClientRect();
              return Object.assign(about(best), { rx: r.left, ry: r.top, rw: r.width, rh: r.height, vw: innerWidth, vh: innerHeight });
            }
          };
        })();
        """;

    /// A tab of the agent's closed.
    public static Task<bool> CloseForAgent(string id) =>
        UiThread.InvokeAsync(() =>
        {
            if (one?.tabs.FirstOrDefault(t => t.Page.Id == id) is not { } t) return false;
            one.CloseTab(t); return true;
        }).Task;
}
