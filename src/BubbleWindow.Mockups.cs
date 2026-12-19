using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WF = System.Windows.Forms;

namespace Assist;

/// The screen as a workbench: the agent's &lt;mockup&gt; tags become the session's imaginations (MockupBoard): movable
/// HTML widgets on the screen that outlive the chat bubble. The header's lightbulb shows how many there are and
/// toggles them; right-click it for the list. Each message tells the agent where they are now.
public partial class BubbleWindow
{
    int mockupSeq;
    /// The session's board (null for a bubble without a saved session).
    MockupBoard? Board => Record is { } r ? MockupBoard.For(r) : null;

    void InitMockups()
    {
        ImagineChip.MouseLeftButtonDown += (_, e) => { e.Handled = true; Board?.Toggle(); };
        ImagineChip.MouseRightButtonUp += (_, e) => { e.Handled = true; OpenImaginationMenu(); };
        MockupBoard.Changed += OnBoardChanged;
        Closed += (_, _) => { MockupBoard.Changed -= OnBoardChanged; Board?.ArmEsc(); imagining?.Close(); imagining = null; };
        // the chat goes away while imaginations are up: the next Esc hides them; back on screen, Esc is the chat's again
        IsVisibleChanged += (_, _) => { if (IsVisible) Board?.DisarmEsc(); else Board?.ArmEsc(); };
        UpdateImagineChip();
    }

    void OnBoardChanged(SessionRecord rec)
    {
        if (rec == Record) Dispatcher.BeginInvoke(UpdateImagineChip);
    }

    void UpdateImagineChip()
    {
        if (ImagineChip == null) return;
        var b = Board;
        int n = b?.Count ?? 0;
        ImagineChip.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (n == 0) return;
        bool on = b!.Shown;
        ImagineText.Text = n.ToString();
        var color = on ? Color.FromRgb(0x5C, 0xE1, 0xFF) : Color.FromRgb(0x8C, 0x8C, 0x96);
        ImagineGlyph.Foreground = ImagineText.Foreground = new SolidColorBrush(color);
        ImagineChip.Background = new SolidColorBrush(on ? Color.FromArgb(0x2E, 0x5C, 0xE1, 0xFF) : Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        ImagineChip.ToolTip = $"{n} imagination{(n == 1 ? "" : "s")} ({(on ? "shown" : "hidden")}): click to {(on ? "hide" : "show")} them all, right-click for the list";
    }

    void OpenImaginationMenu()
    {
        if (Board is not { } b) return;
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = $"Imaginations in this session ({b.Count})", IsEnabled = false });
        foreach (var m in b.Items.ToList())
        {
            var id = m.Id;
            var item = new MenuItem { Header = (m.Label ?? m.Id) + (m.MovedByUser ? "  (moved)" : "") };
            var front = new MenuItem { Header = "Show in front" };
            front.Click += (_, _) => b.Front(id);
            var history = new MenuItem { Header = $"History… ({m.Chat.Count} chat turns, {m.Versions.Count} versions)" };
            history.Click += (_, _) => { if (Record is { } r) ImaginationHistoryWindow.ShowFor(r, id); };
            item.Items.Add(history);
            var remove = new MenuItem { Header = "Remove" };
            remove.Click += (_, _) => b.Remove(id);
            item.Items.Add(front);
            item.Items.Add(remove);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var show = new MenuItem { Header = b.Shown ? "Hide all" : "Show all" };
        show.Click += (_, _) => b.Toggle();
        menu.Items.Add(show);
        var all = new MenuItem { Header = "Remove all" };
        all.Click += (_, _) => b.RemoveAll();
        menu.Items.Add(all);
        menu.PlacementTarget = ImagineChip;
        menu.IsOpen = true;
    }

    void ShowMockups(List<HintTag> tags)
    {
        if (closed || Board is not { } b) return;
        NoteDid(tags);
        foreach (var t in tags)
        {
            var id = (t.Get("id") ?? "").Trim();
            if (id.Length == 0)
            {
                do id = "m" + ++mockupSeq;
                while (b.Items.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)));
            }
            if (t.Get("remove") is "true" or "yes" or "1")
            {
                if (id == "all") b.RemoveAll(); else b.Remove(id);
                continue;
            }
            var html = t.Get("html") ?? "";
            var live = t.Get("live") is { Length: > 0 } lv ? lv is "true" or "yes" or "1" : (bool?)null;
            if (live != null && html.Trim().Length == 0 && b.Items.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                b.SetLive(id, live.Value);   // <mockup id="x" live="true"/>: only that
                continue;
            }
            // kind="3d": a 3D object (its body is a Sculta script); empty, it shows the sphere it will grow out of
            var kind = (t.Get("kind") ?? "").Trim().ToLowerInvariant() switch { "3d" or "3-d" or "model" => "3d", "html" => "html", _ => null };
            var existing = b.Items.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            bool is3D = kind == "3d" || (kind == null && existing?.Is3D == true);
            if (html.Trim().Length == 0 && !(kind == "3d" && existing?.Is3D != true)) continue;
            var label = t.Get("label");
            bool isNew = existing == null;
            var (dw, dh) = is3D ? (320, 320) : (240, 48);
            // a new one the agent gave no place: where its placeholder is (BubbleWindow.Imagine.cs)
            var rect = MockupRect(t, dw, dh) ?? (isNew ? ImaginingSpot(dw, dh) : null);
            if (!b.Upsert(id, html, label, rect, () => DefaultMockupRect(t, b.Count, dw, dh), kind: kind))
            {
                AddNote($"This session already has {MockupBoard.Max} imaginations, the most it may have: remove some (right-click one), " +
                        "or allow more in the tray menu (Imaginations per session).");
                break;
            }
            if (isNew) AddMockupChip(id, label, html, is3D ? "3d" : null);
            EndImagining(made: true);
            if (live != null) b.SetLive(id, live.Value);
        }
    }

    /// Where the agent asked for it, in screen pixels (x/y/w/h in Image N like hints, or element="N" to cover an
    /// element); null when it gave no position (DefaultMockupRect then).
    System.Drawing.Rectangle? MockupRect(HintTag t, int dw = 240, int dh = 48)
    {
        var map = lastScreen;
        if (map == null) return null;
        if (!map.ResolveElement(t, "box")) return null;
        double x = t.Num("x"), y = t.Num("y"), w = t.Num("w"), h = t.Num("h");
        if (double.IsNaN(x) || double.IsNaN(y)) return null;
        var p = map.ToScreen(x, y, t.Image);
        double pw = double.IsNaN(w) || w <= 0 ? dw : map.ScaleLength(w, t.Image);
        double ph = double.IsNaN(h) || h <= 0 ? dh : map.ScaleLength(h, t.Image);
        var mapped = new System.Drawing.Rectangle((int)Math.Round(p.X), (int)Math.Round(p.Y), (int)Math.Round(pw), (int)Math.Round(ph));
        // the same numbers read as real pixels of that monitor (what models often write when Image 1 is scaled down)
        var raw = new System.Drawing.Rectangle(map.Monitor.X + (int)x, map.Monitor.Y + (int)y,
                                               double.IsNaN(w) || w <= 0 ? dw : (int)w, double.IsNaN(h) || h <= 0 ? dh : (int)h);
        return FitMockup(mapped, raw, map.Monitor);
    }

    /// The agent's box as mapped from the screenshot; when its centre falls off the monitor but the same numbers read
    /// as real pixels fit, the agent meant real pixels. Either way it's kept on the monitor.
    internal static System.Drawing.Rectangle FitMockup(System.Drawing.Rectangle mapped, System.Drawing.Rectangle raw, System.Drawing.Rectangle monitor)
    {
        static bool CentreIn(System.Drawing.Rectangle r, System.Drawing.Rectangle m) => m.Contains(r.X + r.Width / 2, r.Y + r.Height / 2);
        var r = !CentreIn(mapped, monitor) && CentreIn(raw, monitor) ? raw : mapped;
        int w = Math.Clamp(r.Width, 16, monitor.Width), h = Math.Clamp(r.Height, 12, monitor.Height);
        return new System.Drawing.Rectangle(Math.Clamp(r.X, monitor.Left, monitor.Right - w), Math.Clamp(r.Y, monitor.Top, monitor.Bottom - h), w, h);
    }

    /// No position: in the middle of the screen the bubble is on (sized from w/h if given, else 240×48), a little
    /// apart from the others so they don't stack exactly.
    System.Drawing.Rectangle DefaultMockupRect(HintTag t, int already, int dw = 240, int dh = 48)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var wa = hwnd != IntPtr.Zero ? WF.Screen.FromHandle(hwnd).WorkingArea : WF.Screen.PrimaryScreen!.WorkingArea;
        double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        int w = (int)((double.IsNaN(t.Num("w")) ? dw : t.Num("w")) * dpi), h = (int)((double.IsNaN(t.Num("h")) ? dh : t.Num("h")) * dpi);
        w = Math.Clamp(w, 16, wa.Width); h = Math.Clamp(h, 12, wa.Height);
        int k = already * 24;
        return new System.Drawing.Rectangle(wa.Left + (wa.Width - w) / 2 + k, wa.Top + (wa.Height - h) / 2 + k, w, h);
    }

    /// A chip under the reply: click it to bring the imagination back (if it was removed) or to the front.
    void AddMockupChip(string id, string? label, string html, string? kind = null)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 11, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new TextBlock
        {
            Text = (kind == "3d" ? "3D imagination: " : "Imagination: ") + (label ?? id), FontSize = 12, Foreground = Fg, Margin = new Thickness(6, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center,
        });
        var chip = new Border
        {
            Child = line, CornerRadius = new CornerRadius(8), Background = ChipBg, Padding = new Thickness(8, 3, 9, 4),
            Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand,
            ToolTip = "On your screen: drag it where you want it, resize from its corner, right-click it for more. Click here to show it again.",
        };
        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (Board is not { } b) return;
            if (b.Items.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))) { b.Front(id); return; }
            var (dw, dh) = kind == "3d" ? (320, 320) : (240, 48);
            b.Upsert(id, html, label, null, () => DefaultMockupRect(new HintTag(), b.Count, dw, dh), kind: kind ?? "html");   // it was removed: back as it first came
        };
        Messages.Children.Add(chip);
    }

    /// "Chat about this" on an imagination: this chat opens beside it with the imagination attached, ready to type.
    public void ChatAbout(string id)
    {
        if (closed || Board is not { } b) return;
        var m = b.Items.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (m == null) return;
        if (!attachments.Any(a => a.Kind == "imagination" && string.Equals(a.Ref, m.Id, StringComparison.OrdinalIgnoreCase)))
        {
            var name = m.Label ?? m.Id;
            AddAttachment("imagination", "Imagination: " + name, null, "Your message is about this imagination", "\uE82F",
                          name.Length > 28 ? name[..26] + "…" : name, refId: m.Id);
        }
        UpdatePlaceholder();
        var r = m.Rect;
        ShowFocused(r.X + r.Width / 2, r.Y + r.Height);   // just below it
    }

    /// Which imaginations the person's message is about, for the agent.
    string? ImaginationNote(List<string> ids)
    {
        if (ids.Count == 0 || Board is not { } b) return null;
        var items = ids.Select(id => b.Items.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
                       .Where(m => m != null).Select(m => m!).ToList();
        if (items.Count == 0) return null;
        var list = string.Join("; ", items.Select(m => $"{m.Id}{(m.Label != null ? $" \"{m.Label}\"" : "")} (now at x={m.X} y={m.Y}, {m.W}x{m.H} screen pixels{(m.MovedByUser ? ", moved by the user" : "")})"));
        return $"[Computah] The user's message is about your imagination{(items.Count > 1 ? "s" : "")} {list}: they asked from the imagination itself. " +
               "To change it, send the same id again.";
    }

    // the agent's <imagination-history/> look-ups: answered in one message right after its turn (at most 3 rounds
    // in a row, so it can't loop)
    readonly List<HintTag> historyAsks = new();
    int historyRounds;

    void AnswerHistoryAsks()
    {
        if (historyAsks.Count == 0 || Board is not { } b) { historyAsks.Clear(); return; }
        var asks = historyAsks.Take(6).ToList();
        historyAsks.Clear();
        if (++historyRounds > 3) { AddNote("The agent kept asking for imagination history: stopped answering until your next message."); return; }
        var answer = "[Computah] The imagination history you asked for:\n\n" +
                     string.Join("\n\n", asks.Select(t => b.Lookup((t.Get("id") ?? "").Trim(), t.Get("show"))));
        Dispatch(new List<object> { new { type = "text", text = answer } }, "(imagination history for the agent)", "Computah, automatically");
    }

    /// For the next message: where the imaginations are now (only when something changed).
    string? MockupReport() => Board?.Report();
}
