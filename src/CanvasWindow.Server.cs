using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Assist;

/// An app canvas has two tabs: Canvas (the app, to shape) and Server (what Computah did to prepare it, then its dev
/// server's own output, live). While the canvas is being prepared, its page shows the latest step too.
public sealed partial class CanvasWindow
{
    readonly List<(DateTime at, string text)> serverSteps = new();
    CanvasMirror? serverOf;       // the image whose dev server the Server tab shows
    string? serverLog => serverOf?.ServerLog;   // its output file (none for pages Computah serves itself)
    TextBox? term;
    Button? canvasTab, serverTab, restartBtn;
    Ellipse? serverDot;
    DispatcherTimer? termTimer;
    string termShown = "";
    long logSeen = -1;
    bool serverTabOn;

    // (frozen: shared by every canvas window, whatever thread it's on)
    static Brush Fz(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    static readonly Brush TabOn = Fz(0x2A, 0x2C, 0x36);
    static readonly Brush TabOff = Brushes.Transparent;
    static readonly Brush DotWait = Fz(0xF5, 0x9E, 0x0B);
    static readonly Brush DotOk = Fz(0x22, 0xC5, 0x5E);
    static readonly Brush DotFail = Fz(0xEF, 0x44, 0x44);
    static readonly Brush DotIdle = Fz(0x6B, 0x72, 0x80);

    FrameworkElement AppShell()
    {
        Button Tab(string text, Ellipse? dot)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (dot != null) sp.Children.Add(dot);
            sp.Children.Add(new TextBlock { Text = text, Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var b = new Button { Content = sp, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(4, 3, 0, 3), BorderThickness = new Thickness(0), Background = TabOff, Cursor = System.Windows.Input.Cursors.Hand, Focusable = false };
            b.Template = TabTemplate();
            return b;
        }
        serverDot = new Ellipse { Width = 7, Height = 7, Fill = DotIdle, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        canvasTab = Tab("Canvas", null);
        serverTab = Tab("Server", serverDot);
        canvasTab.Click += (_, _) => ShowServer(false);
        serverTab.Click += (_, _) => ShowServer(true);
        var strip = new StackPanel { Orientation = Orientation.Horizontal };
        strip.Children.Add(canvasTab); strip.Children.Add(serverTab);
        restartBtn = Tab("↻ Restart server", null);
        restartBtn.ToolTip = "Stop the dev server and start it again (your changes on the canvas stay)";
        restartBtn.Margin = new Thickness(0, 3, 6, 3);
        restartBtn.Click += (_, _) => { if (!RestartServer()) AppSay(!MirrorEnabled ? "This canvas shows your own dev server: restart it where it runs." : mirrorBusy ? "The changes are being written into the project: it starts again right after." : "It's starting already.", 5000); if (mirrorBusy) restartAfterBusy = true; };
        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(restartBtn, Dock.Right);
        line.Children.Add(restartBtn); line.Children.Add(strip);
        var bar = new Border { Child = line,Background = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1D)), BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2C, 0x36)), BorderThickness = new Thickness(0, 0, 0, 1) };

        term = new TextBox
        {
            IsReadOnly = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Padding = new Thickness(10),
            Background = new SolidColorBrush(Color.FromRgb(0x11, 0x12, 0x17)), Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)),
            BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Visibility = Visibility.Collapsed,
        };
        var body = new Grid();
        body.Children.Add(web); body.Children.Add(term);
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar); dock.Children.Add(body);
        ShowServer(false);

        termTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        termTimer.Tick += (_, _) => { if (serverTabOn) RefreshTerm(); };
        termTimer.Start();
        Closed += (_, _) => termTimer.Stop();
        return dock;
    }

    static ControlTemplate TabTemplate()
    {
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        return new ControlTemplate(typeof(Button)) { VisualTree = bd };
    }

    void ShowServer(bool on)
    {
        serverTabOn = on;
        if (term == null) return;
        web.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        term.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        canvasTab!.Background = on ? TabOff : TabOn;
        serverTab!.Background = on ? TabOn : TabOff;
        if (on) { logSeen = -1; RefreshTerm(); }
    }

    /// An app canvas opened or closed, or its server's state changed (workspace chips show it).
    public static event Action? AppCanvasesChanged;

    /// Its server: "starting", "on" or "failed" (Computah couldn't serve it); "direct" for a server Computah didn't start.
    public string ServerState => mirrorState switch
    {
        "on" => "on",
        "starting" or "" => "starting",
        _ => Ref.Url?.StartsWith(CanvasBoard.ProjectUrl) == true || serverSteps.Any(s => s.text.StartsWith("Failed")) ? "failed" : "direct",
    };

    /// The app canvases open on a folder: the canvas's project is the folder, inside it, or holds it.
    public static List<CanvasWindow> AppCanvasesOn(string folder)
    {
        static string N(string p) => System.IO.Path.GetFullPath(p).TrimEnd('\\') + "\\";
        string f;
        try { f = N(folder); } catch { return new(); }
        return Opened.Where(w => !w.closedFlag && w.Ref.Url != null && w.Ref.Root is { Length: > 0 } r
            && (N(r).StartsWith(f, StringComparison.OrdinalIgnoreCase) || f.StartsWith(N(r), StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// Brought to the front (restored if minimized).
    public void Bring()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show(); Activate();
    }

    /// The dev server stopped and started again: the canvas is prepared once more (the image, with every change pending
    /// in it, is reused as it is), then shows the app on the new server.
    bool restartAfterBusy;   // a restart asked while a commit wrote: done right after
    void AfterBusy()
    {
        if (closedFlag) return;
        if (restartAfterBusy) { restartAfterBusy = false; Dispatcher.BeginInvoke(() => RestartServer()); }
        // the project's changes made while a commit wrote: followed now
        List<string> later;
        lock (followGate) { later = followLater.ToList(); followLater.Clear(); }
        foreach (var p in later) MirrorFollow(p);
    }

    bool RestartServer()
    {
        if (!MirrorEnabled || mirrorState == "starting" || mirrorBusy) return false;
        ServerStep("Restarting the dev server");
        try { mirror?.Stop(); } catch { }
        mirror = null; mirrorState = ""; mirrorWhy = null;
        NavigateApp();
        return true;
    }

    /// A step of preparing the canvas: in the Server tab, and on the preparing page. Any thread.
    void ServerStep(string text) => ServerStep(text, false, false);
    void ServerStep(string text, bool failed = false, bool ok = false)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // "waiting… 10 s" replaces "waiting… 5 s"
            if (text.StartsWith("Waiting") && serverSteps.Count > 0 && serverSteps[^1].text.StartsWith("Waiting")) serverSteps[^1] = (DateTime.Now, text);
            else serverSteps.Add((DateTime.Now, text));
            if (serverDot != null) serverDot.Fill = failed ? DotFail : ok ? DotOk : DotWait;
            AppCanvasesChanged?.Invoke();
            // (a failure is said on the page, with "See why": the raw output never opens by itself)
            if (downShown && web.CoreWebView2 != null && mirrorState == "starting")
                _ = web.CoreWebView2.ExecuteScriptAsync($"(()=>{{const e=document.getElementById('st'); if(e) e.textContent={J(text)};}})()");
            if (serverTabOn) RefreshTerm();
        });
    }

    static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07]*\x07", RegexOptions.Compiled);

    void RefreshTerm()
    {
        if (term == null) return;
        // only read again when the output grew
        long len = -1;
        if (serverLog != null) try { len = new FileInfo(serverLog).Length; } catch { }
        if (len == logSeen && termShown.Length > 0 && serverSteps.Count > 0 && termShown.Contains(serverSteps[^1].text)) return;
        logSeen = len;
        var sb = new StringBuilder();
        if (serverSteps.Count == 0)
            sb.AppendLine(mirrorState == "off"
                ? "This canvas shows a dev server Computah didn't start (" + (mirrorWhy ?? "no image") + "): its output is wherever it was started."
                : "Nothing started yet.");
        foreach (var (at, text) in serverSteps) sb.Append(at.ToString("HH:mm:ss")).Append("  ").AppendLine(text);
        if (serverLog != null && len > 0)
        {
            sb.AppendLine().AppendLine("──── dev server output ────");
            sb.Append(Ansi.Replace(TailOf(serverLog, 96_000), "").Replace("\r\n", "\n").Replace("\r", "\n"));
        }
        var all = sb.ToString();
        if (all == termShown) return;
        var atEnd = term.VerticalOffset + term.ViewportHeight >= term.ExtentHeight - 4;
        termShown = all;
        term.Text = all;
        if (atEnd) term.ScrollToEnd();
    }

    static string TailOf(string file, int max)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > max) fs.Seek(-max, SeekOrigin.End);
            using var r = new StreamReader(fs, Encoding.UTF8);
            var s = r.ReadToEnd();
            return fs.Length > max && s.IndexOf('\n') is var i and >= 0 ? "…\n" + s[(i + 1)..] : s;
        }
        catch { return ""; }
    }
}
