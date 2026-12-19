using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Assist;

/// A hint tag from the agent, e.g. &lt;hint type="point" x="10" y="20" label="Here"/&gt;.
public sealed class HintTag
{
    /// "hint", "action" or "request-control".
    public string Name { get; set; } = "hint";
    public Dictionary<string, string> Attr { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Get(string key) => Attr.TryGetValue(key, out var v) ? v : null;
    public string Type => Attr.TryGetValue("type", out var t) ? t.ToLowerInvariant() : "";
    public string? Label => Attr.TryGetValue("label", out var l) && l.Trim().Length > 0 ? l.Trim() : null;
    public double Num(string key) =>
        Attr.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN;
    public int Image => Attr.TryGetValue("image", out var v) && int.TryParse(v.Trim(), out var n) && n is >= 1 and <= 9 ? n : 1;
}

/// Streaming filter: removes Computah tags (&lt;hint/&gt;, &lt;action/&gt;, &lt;request-control/&gt;) from the
/// agent's text, even when split across chunks, and hands them out. Everything else passes through unchanged.
public sealed class HintFilter
{
    static readonly Regex AttrRx = new("([\\w-]+)\\s*=\\s*\"([^\"]*)\"", RegexOptions.Compiled);
    static readonly string[] Names = { "hint", "action", "request-control", "request-access", "send-to-phone", "mockup",
                                       "canvas-open", "canvas-add", "canvas-edit", "canvas-remove", "canvas-icon", "canvas-style", "imagination-history", "work-for", "to-session", "wait-for-more", "turn-summary" };
    /// Tags with a body (HTML until the closing tag), handed out as Attr["html"].
    static readonly string[] BodyTags = { "turn-summary", "mockup", "canvas-open", "canvas-add", "canvas-edit", "canvas-icon", "canvas-style" };
    readonly StringBuilder hold = new();
    string? name; // tag name once recognised

    /// The bubble's filter: each screen hint of a reply leaves its number (①..⑨) in the text where its tag was, and
    /// the overlay shows the same number, so the words and the marks on screen match.
    public bool NumberHints { get; init; }
    int hintNo;

    public static string Numeral(int n) => ((char)(0x2460 + n - 1)).ToString();

    /// The hint number of the character at `index` (①..⑨), or null.
    public static int? NumeralAt(string text, int index) =>
        index >= 0 && index < text.Length && text[index] >= '\u2460' && text[index] <= '\u2468' ? text[index] - 0x2460 + 1 : null;

    /// Text for somewhere the numbers mean nothing (Telegram): without them.
    public static string WithoutNumerals(string text) => Regex.Replace(text, " ?[\u2460-\u2468]", "");
    bool inQuote;
    // <mockup …>HTML</mockup>, <canvas-open …>…</canvas-open>…: collected until the closing tag, handed out as Attr["html"]
    HintTag? bodyTag;
    string bodyOpen = "";   // the opening tag as written: given back as text if the body never closes ("ask me for a <mockup> …")
    readonly StringBuilder body = new();
    string BodyEnd = "</mockup>";
    const int MaxBody = 400_000;
    bool bodyTooLong;

    // Code the model writes (``` or ~~~ fences, `inline`) is shown as is: a tag quoted there is an example, not
    // something to run. Every character passes through Code() exactly once, also those of a "<" that wasn't a tag.
    int ticks;
    char tickChar;
    bool inFence, inTick;

    // a fence (``` or ~~~) only at the start of a line, as in Markdown: three backticks inside a sentence are inline code
    bool lineStart = true, runAtLineStart;

    void Code(char ch)
    {
        if (ch is '`' or '~')
        {
            if (ticks > 0 && ch != tickChar) EndRun();
            if (ticks == 0) runAtLineStart = lineStart;
            tickChar = ch;
            ticks++;
            return;
        }
        EndRun();
        if (ch == '\n') inTick = false;
        lineStart = ch == '\n' || (lineStart && ch is ' ' or '\t');
    }

    void EndRun()
    {
        if (ticks >= 3 && runAtLineStart) inFence = !inFence;
        else if (ticks is > 0 and < 3 && tickChar == '`' && !inFence) inTick = !inTick;   // three or more mid-line: plain text
        if (ticks > 0) lineStart = false;
        ticks = 0;
    }

    public string Feed(string chunk, List<HintTag> found)
    {
        var output = new StringBuilder(chunk.Length);
        foreach (char ch in chunk)
        {
            if (bodyTag != null)
            {
                body.Append(ch);
                if (ch == '>' && Regex.Match(body.ToString(Math.Max(0, body.Length - 48), Math.Min(48, body.Length)),
                                             "</\\s*" + Regex.Escape(BodyEnd[2..^1]) + "\\s*>$", RegexOptions.IgnoreCase) is { Success: true } end)
                {
                    // "</mockup>", "</mockup >", "</ MOCKUP>": closed
                    if (!bodyTooLong)
                    {
                        bodyTag.Attr["html"] = body.ToString(0, body.Length - end.Length);
                        found.Add(bodyTag);
                    }
                    bodyTag = null;
                    bodyTooLong = false;
                    body.Clear();
                }
                else if (body.Length > MaxBody)
                {
                    // too long to use: dropped, but still swallowed up to its closing tag (never shown from the middle)
                    bodyTooLong = true;
                    body.Remove(0, body.Length - 64);
                }
                continue;
            }
            if (hold.Length == 0)
            {
                Code(ch);
                if (ch == '<' && !inFence && !inTick && ticks == 0) hold.Append(ch); else output.Append(ch);
                continue;
            }
            hold.Append(ch);
            if (name == null)
            {
                var typed = hold.ToString(1, hold.Length - 1);
                // a closing tag of a tag with no body ("<action …></action>"): swallowed
                if (typed.StartsWith('/'))
                {
                    var closing = typed[1..].Trim();
                    if (ch == '>' && Names.Any(n => closing.TrimEnd('>').TrimEnd().Equals(n, StringComparison.OrdinalIgnoreCase)))
                    { hold.Clear(); continue; }
                    if (ch != '>' && Names.Any(n => n.StartsWith(closing, StringComparison.OrdinalIgnoreCase) ||
                                                   closing.StartsWith(n, StringComparison.OrdinalIgnoreCase) && closing[n.Length..].Trim().Length == 0))
                        continue;
                    var restText = hold.ToString(1, hold.Length - 1);
                    hold.Clear();
                    output.Append('<').Append(Feed(restText, found));
                    continue;
                }
                var exact = Names.FirstOrDefault(n => typed.Length == n.Length + 1 && typed.StartsWith(n, StringComparison.OrdinalIgnoreCase)
                                                      && (char.IsWhiteSpace(ch) || ch == '/' || ch == '>'));
                if (exact != null) name = exact;
                else if (!Names.Any(n => n.StartsWith(typed, StringComparison.OrdinalIgnoreCase)))
                {
                    // not a tag: the "<" is text, and what followed it is fed again (it may hold backticks or a real tag)
                    var rest = hold.ToString(1, hold.Length - 1);
                    hold.Clear();
                    output.Append('<').Append(Feed(rest, found));
                    continue;
                }
                else continue;
            }
            if (ch == '"') inQuote = !inQuote;
            if (ch == '>' && !inQuote)
            {
                var tag = new HintTag { Name = name };
                foreach (Match m in AttrRx.Matches(hold.ToString()))
                    tag.Attr[m.Groups[1].Value] = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value);
                if (tag.Get("element") == null && tag.Get("el") is { } el) tag.Attr["element"] = el; // one spelling for hints and actions
                bool selfClosing = hold.Length >= 2 && hold[hold.Length - 2] == '/';
                if (BodyTags.Contains(name) && !selfClosing) { bodyTag = tag; bodyOpen = hold.ToString(); body.Clear(); BodyEnd = "</" + name + ">"; }
                else
                {
                    found.Add(tag);
                    if (NumberHints && name == "hint" && tag.Type is not ("file" or "folder" or "open") && hintNo < 9)
                    {
                        // n is Computah's from here on: a monitor hint written with n="2" means monitor 2
                        if (tag.Type is "monitor" or "screen" && tag.Get("monitor") == null && tag.Get("n") is { } mon) tag.Attr["monitor"] = mon;
                        tag.Attr["n"] = (++hintNo).ToString();
                        output.Append(Numeral(hintNo));
                    }
                }
                hold.Clear();
                name = null;
            }
            // not a real tag: a recognised tag's attributes can be long (an action's task with a script in its context);
            // only an unclosed quote running on and on means it isn't one
            else if (hold.Length > 2000 && (hold.Length > 60_000 || char.IsWhiteSpace(ch) && Runaway() is > 0))
            {
                // shown as text up to where the next tag starts; that tag is read again
                int cut = hold.Length > 60_000 ? hold.Length : Runaway();
                var shown = hold.ToString(0, cut); var again = hold.ToString(cut, hold.Length - cut);
                foreach (var c in shown[1..]) Code(c);
                output.Append(shown); hold.Clear(); name = null; inQuote = false;
                if (again.Length > 0) output.Append(Feed(again, found));
            }
        }
        return output.ToString();
    }

    // a body never closed: dropped (a cut-off mockup isn't shown half-written), unless its tag was bare — "<mockup>"
    // named in prose ("ask me for a <mockup> any time"), which is given back as the text it was
    // a long held tag where another of our tags just started ("… <hint "): a quote never closed, not one long tag
    int Runaway()
    {
        foreach (var n in Names)
        {
            int at = hold.Length - n.Length - 2;
            if (at > 0 && hold[at] == '<' && string.Compare(hold.ToString(at + 1, n.Length), n, StringComparison.OrdinalIgnoreCase) == 0) return at;
        }
        return 0;
    }

    /// A whole reply without its tags (hints, actions, mockups…), as a chat that doesn't act on them shows it.
    public static string Strip(string reply, List<HintTag>? found = null)
    {
        var f = new HintFilter();
        var s = f.Feed(reply, found ?? new List<HintTag>()) + f.Flush();
        return System.Text.RegularExpressions.Regex.Replace(s, @"(\r?\n\s*){3,}", "\n\n").Trim();
    }

    /// A reply whose code block (``` or ~~~ at a line's start) never closed, with action tags after its start: they
    /// were shown as text and nothing ran, while the agent thinks it acted.
    public static bool UnclosedFenceHidesActions(string text)
    {
        bool open = false;
        int openedAt = -1, pos = 0;
        foreach (var line in text.Split('\n'))
        {
            var t = line.TrimStart();
            if (t.StartsWith("```") || t.StartsWith("~~~")) { open = !open; if (open) openedAt = pos; }
            pos += line.Length + 1;
        }
        return open && Regex.IsMatch(text[openedAt..], @"<action\b", RegexOptions.IgnoreCase);
    }

    public string Flush() { var s = (bodyTag != null && bodyTag.Attr.Count == 0 && bodyTag.Name != "turn-summary" ? bodyOpen + body : "") + hold.ToString(); hold.Clear(); name = null; inQuote = false; bodyTag = null; body.Clear(); bodyTooLong = false; return s; }
    public void Reset() { hintNo = 0; hold.Clear(); name = null; inQuote = false; ticks = 0; tickChar = '\0'; inFence = inTick = false; bodyTag = null; body.Clear(); bodyTooLong = false; lineStart = true; }
}

/// Maps screenshot pixel coordinates (Image 1 or the Image 2 crop) back to physical screen pixels.
public sealed class ScreenMap
{
    public System.Drawing.Rectangle Monitor { get; }
    readonly double sx, sy;
    readonly int cropX, cropY;
    readonly bool hasCrop;
    readonly List<System.Drawing.Rectangle>? regions;   // changes only: Image K (2, 3…) = the (K-1)-th changed area (full resolution)

    ScreenMap(System.Drawing.Rectangle monitor)
    {
        Monitor = monitor;
        sx = sy = 1;
    }

    /// Coordinates are already physical pixels relative to the monitor's top-left corner.
    public static ScreenMap Identity(System.Drawing.Rectangle monitor) => new(monitor);

    ScreenMap(ScreenMap images, CapturedContext c)
    {
        Monitor = images.Monitor;
        sx = images.sx; sy = images.sy;
        hasCrop = images.hasCrop; cropX = images.cropX; cropY = images.cropY;
        regions = images.regions;
        Elements = c.Elements;
        Captured = c.Time;
        InputEpoch = c.InputEpoch;
        Foreground = c.WorkWindow != IntPtr.Zero ? c.WorkWindow : c.ForegroundHwnd;
        FocusedTerminal = c.FocusedTerminal;
    }

    /// A "nothing changed" capture sends no image: the agent still aims with the images it has, so keep their
    /// geometry and take only the new elements and time.
    public ScreenMap WithElements(CapturedContext c) => new(this, c);

    /// Checks passed: the agent got the new element list without a screenshot. Element aims are exact; an x/y aim
    /// would come from its older image of a screen that has moved on, so it waits for a real look (CoordsUnseen).
    public ScreenMap WithElementsOnly(CapturedContext c) => new(this, c) { CoordsUnseen = true };

    /// The screen moved on since the images the agent has (it got only the element list): x/y aims wait for a look.
    public bool CoordsUnseen { get; init; }

    /// Whether image="k" was in the latest screenshot (an index that wasn't sent mustn't be guessed at).
    public bool HasImage(int k)
    {
        if (k <= 1) return true;
        if (regions != null) return k - 2 < regions.Count;
        return k == 2 && hasCrop;
    }

    public ScreenMap(CapturedContext c)
    {
        Monitor = c.Monitor;
        sx = (double)c.Monitor.Width / Math.Max(1, c.FullW);
        sy = (double)c.Monitor.Height / Math.Max(1, c.FullH);
        hasCrop = c.CropJpeg != null;
        cropX = c.CropX; cropY = c.CropY;
        if (c.Regions != null) regions = c.Regions.ToList();
        if (c.ChangesOnly) hasCrop = false;   // a changes-only capture never sends the pointer crop
        Elements = c.Elements;
        Captured = c.Time;
        InputEpoch = c.InputEpoch;   // when the capture began, not when the map was made (a hotkey capture is sent later)
        Foreground = c.WorkWindow != IntPtr.Zero ? c.WorkWindow : c.ForegroundHwnd;
        FocusedTerminal = c.FocusedTerminal;
    }

    /// The focused control at capture time was a terminal (ActionSafety asks before typing there).
    public bool FocusedTerminal { get; }

    /// When the screenshot was taken and which window was in front: aimed actions treat it as stale later on.
    public DateTime Captured { get; } = DateTime.Now;
    /// ActionRunner.InputEpoch when its capture began (see there).
    public long InputEpoch { get; } = ActionRunner.InputEpoch;
    public IntPtr Foreground { get; }

    /// The focused window's numbered elements at capture time (element="N" in hints and actions).
    public UiMap? Elements { get; init; }

    /// Turns element="N" into the coordinates the hint or action uses (Image 1): the element's centre, its box for
    /// frames, its bottom edge for underlines. False when the tag names an element that isn't in the list.
    public bool ResolveElement(HintTag t, string kind)
    {
        var raw = t.Get("element") ?? t.Get("el");
        if (raw == null) return true;
        if (!int.TryParse(raw.Trim().TrimStart('#').Trim('[', ']'), out var id) || Elements?.Get(id) is not { } e) return false;
        double X(double px) => (px - Monitor.X) / sx;
        double Y(double py) => (py - Monitor.Y) / sy;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string F(double v) => Math.Round(v, 1).ToString(inv);
        var r = e.Rect;
        t.Attr["image"] = "1";
        switch (kind)
        {
            case "box" or "frame" or "highlight" or "rect":
                t.Attr["x"] = F(X(r.Left)); t.Attr["y"] = F(Y(r.Top)); t.Attr["w"] = F(r.Width / sx); t.Attr["h"] = F(r.Height / sy);
                break;
            case "underline" or "line":
                t.Attr["x1"] = F(X(r.Left)); t.Attr["x2"] = F(X(r.Right)); t.Attr["y1"] = t.Attr["y2"] = F(Y(r.Bottom + 2));
                break;
            default:
                t.Attr["x"] = F(X(r.X + r.Width / 2.0)); t.Attr["y"] = F(Y(r.Y + r.Height / 2.0));
                break;
        }
        return true;
    }

    public Point ToScreen(double x, double y, int image) =>
        regions != null && image >= 2 && image - 2 < regions.Count
            ? new Point(Monitor.X + regions[image - 2].X + x, Monitor.Y + regions[image - 2].Y + y)
            : image == 2 && hasCrop
            ? new Point(Monitor.X + cropX + x, Monitor.Y + cropY + y)
            : new Point(Monitor.X + x * sx, Monitor.Y + y * sy);

    public double ScaleLength(double v, int image) =>
        regions != null && image >= 2 && image - 2 < regions.Count ? v : image == 2 && hasCrop ? v : v * sx;
}

/// Transparent, click-through, always-on-top window over one monitor that draws hints:
/// a cartoon pointing hand, a glowing underline, or a glowing frame. Each hint fades out after
/// its time is up or as soon as the mouse reaches it.
public sealed class HintOverlay : Window
{
    static readonly Color Glow = Color.FromRgb(0x5C, 0xE1, 0xFF);
    static readonly Brush GlowBrush = Frozen(Glow);
    static readonly Brush Ink = Frozen(Color.FromRgb(0x1B, 0x1E, 0x2B));
    static readonly Brush Glove = Frozen(Colors.White);
    static readonly Brush Cuff = Frozen(Color.FromRgb(0xE6, 0xEA, 0xF4));

    sealed class Item
    {
        public required FrameworkElement Visual;
        public required Func<Point, bool> Hit;   // cursor (in overlay DIPs) is on the target
        public DateTime Expires;
        public bool Leaving;
        public Window? CloseButton;   // drawings: a small clickable × (the overlay itself lets clicks through)
        public bool Punch = true;     // the chat bubble turns see-through over it (not for whole-window / monitor frames)
    }

    readonly System.Drawing.Rectangle monitor;
    readonly List<Item> items = new();
    readonly List<(HintTag tag, ScreenMap map)> queued = new();
    readonly Canvas canvas = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    double dpi = 1;
    bool ready;

    /// Marks that stay until the overlay is closed (an approval card's targets): no time limit, the pointer doesn't
    /// chase them away.
    public bool Hold { get; init; }

    /// Tests: how many marks are shown.
    internal int Count => items.Count(i => !i.Leaving);

    public HintOverlay(System.Drawing.Rectangle monitor)
    {
        this.monitor = monitor;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 10; Height = 10;
        Content = canvas;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeClickThrough(hwnd);
            Native.SetWindowPos(hwnd, IntPtr.Zero, monitor.X, monitor.Y, monitor.Width, monitor.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        };
        Loaded += (_, _) =>
        {
            dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
            ready = true;
            foreach (var (t, m) in queued) AddNow(t, m);
            queued.Clear();
        };
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    public System.Drawing.Rectangle MonitorRect => monitor;

    /// Where the hints are now (hand, label and target), in screen pixels; whole-window and monitor frames left out.
    /// A chat bubble over one of them turns see-through there (BubbleWindow.Hints.cs).
    public List<System.Drawing.Rectangle> Areas()
    {
        var list = new List<System.Drawing.Rectangle>();
        if (!ready) return list;
        foreach (var it in items)
        {
            if (it.Leaving || !it.Punch) continue;
            var b = VisualTreeHelper.GetDescendantBounds(it.Visual);
            if (b.IsEmpty || double.IsInfinity(b.Width) || double.IsInfinity(b.Height)) continue;
            b.Inflate(14, 14);
            list.Add(new System.Drawing.Rectangle((int)(monitor.X + b.X * dpi), (int)(monitor.Y + b.Y * dpi), (int)Math.Ceiling(b.Width * dpi), (int)Math.Ceiling(b.Height * dpi)));
        }
        return list;
    }

    public void Add(HintTag tag, ScreenMap map)
    {
        if (ready) AddNow(tag, map); else queued.Add((tag, map));
    }

    // ---------- building hints ----------

    void AddNow(HintTag tag, ScreenMap map)
    {
        if (!map.ResolveElement(tag, tag.Type)) { Paths.Log($"hint: element {tag.Get("element")} not found"); return; }
        bool drawing = tag.Type is "draw" or "drawing" or "sketch" or "svg";
        double seconds = Math.Clamp(double.IsNaN(tag.Num("seconds")) ? 10 : tag.Num("seconds"), 2, drawing ? 120 : 30);
        Item? item = tag.Type switch
        {
            "point" or "pointer" or "click" => PointAt(tag, map),
            "underline" or "line" => Underline(tag, map),
            "arrow" => Arrow(tag, map),
            "box" or "frame" or "highlight" or "rect" => Box(tag, map),
            "window-frame" => Box(tag, map, sticky: true),
            "monitor-frame" => Edge(tag),
            "draw" or "drawing" or "sketch" or "svg" => Draw(tag, map),
            _ => null,
        };
        if (item == null) return;
        if (tag.Type is "window-frame" or "monitor-frame") item.Punch = false;
        item.Expires = Hold ? DateTime.MaxValue : DateTime.Now.AddSeconds(seconds);
        item.Visual.Opacity = 0;
        canvas.Children.Add(item.Visual);
        item.Visual.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)));
        items.Add(item);
    }

    /// A hint's label as shown: its number first when it has one ("② Save").
    internal static string? Shown(HintTag t) =>
        int.TryParse(t.Get("n"), out var n) && n is >= 1 and <= 9 ? HintFilter.Numeral(n) + (t.Label != null ? " " + t.Label : "") : t.Label;

    Point Local(double x, double y, int image, ScreenMap map)
    {
        var p = map.ToScreen(x, y, image);
        return new Point((p.X - monitor.X) / dpi, (p.Y - monitor.Y) / dpi);
    }

    Item? PointAt(HintTag t, ScreenMap map)
    {
        double x = t.Num("x"), y = t.Num("y");
        if (double.IsNaN(x) || double.IsNaN(y)) return null;
        var p = Local(x, y, t.Image, map);
        double w = monitor.Width / dpi, h = monitor.Height / dpi;
        bool flipX = p.X > w - 150, flipY = p.Y > h - 170;

        var root = new Canvas();

        // pulsing target ring + dot
        var ring = new Ellipse { Width = 26, Height = 26, Stroke = GlowBrush, StrokeThickness = 3, RenderTransformOrigin = new Point(0.5, 0.5) };
        var rs = new ScaleTransform(0.5, 0.5);
        ring.RenderTransform = rs;
        Canvas.SetLeft(ring, p.X - 13); Canvas.SetTop(ring, p.Y - 13);
        var pulse = new DoubleAnimation(0.5, 1.9, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever };
        rs.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        rs.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        ring.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(1100)) { RepeatBehavior = RepeatBehavior.Forever });
        var dot = new Ellipse { Width = 8, Height = 8, Fill = GlowBrush, Effect = new DropShadowEffect { Color = Glow, BlurRadius = 12, ShadowDepth = 0, Opacity = 1 } };
        Canvas.SetLeft(dot, p.X - 4); Canvas.SetTop(dot, p.Y - 4);
        root.Children.Add(ring);
        root.Children.Add(dot);

        // the hand, fingertip at (0,0) pointing up, then tilted/flipped so it stays on screen
        var hand = MakeHand();
        var bob = new TranslateTransform(0, 10);
        double angle = flipY ? (flipX ? 208 : 152) : (flipX ? 28 : -28);
        var tg = new TransformGroup();
        tg.Children.Add(new TranslateTransform(0, 6));                 // keep the tip just off the target
        tg.Children.Add(bob);
        tg.Children.Add(new ScaleTransform(flipX ^ flipY ? -0.9 : 0.9, 0.9));
        tg.Children.Add(new RotateTransform(angle));
        tg.Children.Add(new TranslateTransform(p.X, p.Y));
        hand.RenderTransform = tg;
        bob.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(420))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        root.Children.Add(hand);

        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double lx = flipX ? p.X - label.DesiredSize.Width - 70 : p.X + 70;
            double ly = flipY ? p.Y - 120 : p.Y + 92;
            Canvas.SetLeft(label, Math.Clamp(lx, 4, Math.Max(4, w - label.DesiredSize.Width - 4)));
            Canvas.SetTop(label, Math.Clamp(ly, 4, Math.Max(4, h - label.DesiredSize.Height - 4)));
            root.Children.Add(label);
        }

        return new Item { Visual = root, Hit = c => (c - p).Length < 30 };
    }

    Item? Underline(HintTag t, ScreenMap map)
    {
        double x1 = t.Num("x1"), y1 = t.Num("y1"), x2 = t.Num("x2"), y2 = t.Num("y2");
        if (new[] { x1, y1, x2, y2 }.Any(double.IsNaN)) return null;
        var a = Local(x1, y1, t.Image, map);
        var b = Local(x2, y2, t.Image, map);
        double len = Math.Max(1, (b - a).Length);

        var root = new Canvas();
        var glow = new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = GlowBrush, StrokeThickness = 12, Opacity = 0.35,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Effect = new BlurEffect { Radius = 10 } };
        var core = new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = GlowBrush, StrokeThickness = 3.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect { Color = Glow, BlurRadius = 10, ShadowDepth = 0, Opacity = 1 } };
        // draw-in animation
        double units = len / core.StrokeThickness;
        core.StrokeDashArray = new DoubleCollection { units, units };
        core.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(units, 0, TimeSpan.FromMilliseconds(450)) { EasingFunction = new CubicEase() });
        glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 0.5, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        root.Children.Add(glow);
        root.Children.Add(core);

        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(label, Math.Max(4, Math.Min(a.X, b.X)));
            Canvas.SetTop(label, Math.Max(4, Math.Min(a.Y, b.Y) - label.DesiredSize.Height - 10));
            root.Children.Add(label);
        }

        return new Item { Visual = root, Hit = c => DistToSegment(c, a, b) < 18 };
    }

    /// The curve of an arrow from a to b: a gentle bow (its control point off the middle by a fifth of the length, on
    /// the upper side) and the two wings of its head along the curve's end. Null when the ends are on top of each other.
    internal static (Point Control, Point WingA, Point WingB)? ArrowGeometry(Point a, Point b)
    {
        var d = b - a;
        double len = d.Length;
        if (len < 4) return null;
        var perp = new Vector(-d.Y, d.X) / len;
        if (perp.Y > 0 || (perp.Y == 0 && perp.X < 0)) perp = -perp;   // bow upwards (or right for a vertical arrow)
        var control = a + d / 2 + perp * (len * 0.2);
        var back = control - b;
        back.Normalize();
        Vector Rot(Vector v, double deg) { double r = deg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r); return new Vector(v.X * c - v.Y * s, v.X * s + v.Y * c); }
        double wing = Math.Min(16, len / 3);
        return (control, b + Rot(back, 28) * wing, b + Rot(back, -28) * wing);
    }

    /// One end of an arrow: an element ("from"/"to") or a point (x1/y1, x2/y2). Null when it can't be found.
    Point? ArrowEnd(HintTag t, ScreenMap map, string elementKey, string xKey, string yKey)
    {
        if (t.Get(elementKey) is { } el)
        {
            var c = new HintTag { Name = "hint" };
            c.Attr["element"] = el;
            if (!map.ResolveElement(c, "point")) return null;
            return Local(c.Num("x"), c.Num("y"), c.Image, map);
        }
        double x = t.Num(xKey), y = t.Num(yKey);
        return double.IsNaN(x) || double.IsNaN(y) ? null : Local(x, y, t.Image, map);
    }

    /// &lt;hint type="arrow" from="12" to="31"/&gt; (elements) or x1/y1 → x2/y2: "drag this there", "this feeds that".
    Item? Arrow(HintTag t, ScreenMap map)
    {
        if (ArrowEnd(t, map, "from", "x1", "y1") is not { } a || ArrowEnd(t, map, "to", "x2", "y2") is not { } b) return null;
        if (ArrowGeometry(a, b) is not { } g) return null;
        var geo = new PathGeometry(new[] { new PathFigure(a, new PathSegment[] { new QuadraticBezierSegment(g.Control, b, true) }, false) });
        var head = new PathGeometry(new[] { new PathFigure(g.WingA, new PathSegment[] { new LineSegment(b, true), new LineSegment(g.WingB, true) }, false) });
        var root = new Canvas();
        Path Stroke(Geometry geometry, double thickness, double opacity, Effect effect) => new()
        {
            Data = geometry, Stroke = GlowBrush, StrokeThickness = thickness, Opacity = opacity, Effect = effect,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };
        var glow = Stroke(geo, 12, 0.35, new BlurEffect { Radius = 10 });
        var core = Stroke(geo, 3.5, 1, new DropShadowEffect { Color = Glow, BlurRadius = 10, ShadowDepth = 0, Opacity = 1 });
        var tip = Stroke(head, 3.5, 0, new DropShadowEffect { Color = Glow, BlurRadius = 10, ShadowDepth = 0, Opacity = 1 });
        // draws itself in from the start, then the head appears
        double units = (b - a).Length * 1.15 / core.StrokeThickness;
        core.StrokeDashArray = new DoubleCollection { units, units };
        core.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(units, 0, TimeSpan.FromMilliseconds(500)) { EasingFunction = new CubicEase() });
        tip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { BeginTime = TimeSpan.FromMilliseconds(420) });
        glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 0.5, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        root.Children.Add(glow);
        root.Children.Add(core);
        root.Children.Add(tip);

        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // at the top of the bow, beside the curve
            var top = new Point((a.X + 2 * g.Control.X + b.X) / 4, (a.Y + 2 * g.Control.Y + b.Y) / 4);
            double w = monitor.Width / dpi, h = monitor.Height / dpi;
            Canvas.SetLeft(label, Math.Clamp(top.X - label.DesiredSize.Width / 2, 4, Math.Max(4, w - label.DesiredSize.Width - 4)));
            Canvas.SetTop(label, Math.Clamp(top.Y - label.DesiredSize.Height - 10, 4, Math.Max(4, h - label.DesiredSize.Height - 4)));
            root.Children.Add(label);
        }
        return new Item { Visual = root, Hit = c => (c - b).Length < 24 };
    }

    /// sticky: stays until its time is up instead of vanishing when the mouse reaches it (whole windows).
    Item? Box(HintTag t, ScreenMap map, bool sticky = false)
    {
        double x = t.Num("x"), y = t.Num("y"), bw = t.Num("w"), bh = t.Num("h");
        if (new[] { x, y, bw, bh }.Any(double.IsNaN) || bw <= 0 || bh <= 0) return null;
        var a = Local(x, y, t.Image, map);
        var b = Local(x + bw, y + bh, t.Image, map);
        var r = new Rect(a, b);
        r.Inflate(4, 4);
        double sw = monitor.Width / dpi, sh = monitor.Height / dpi;
        r.Intersect(new Rect(2, 2, Math.Max(1, sw - 4), Math.Max(1, sh - 4))); // a maximized window: keep the frame on screen
        if (r.IsEmpty) return null;

        var root = new Canvas();
        var glow = new Rectangle { Width = r.Width, Height = r.Height, RadiusX = 10, RadiusY = 10, Stroke = GlowBrush, StrokeThickness = 10,
            Opacity = 0.35, Effect = new BlurEffect { Radius = 12 } };
        var frame = new Rectangle { Width = r.Width, Height = r.Height, RadiusX = 10, RadiusY = 10, Stroke = GlowBrush, StrokeThickness = 3,
            Fill = Frozen(Color.FromArgb(0x16, 0x5C, 0xE1, 0xFF)), Effect = new DropShadowEffect { Color = Glow, BlurRadius = 12, ShadowDepth = 0, Opacity = 1 } };
        foreach (var s in new Shape[] { glow, frame }) { Canvas.SetLeft(s, r.X); Canvas.SetTop(s, r.Y); root.Children.Add(s); }
        frame.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.55, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });

        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double lh = label.DesiredSize.Height;
            Canvas.SetLeft(label, Math.Clamp(r.X, 4, Math.Max(4, sw - label.DesiredSize.Width - 4)));
            double above = r.Y - lh - 8, below = r.Bottom + 8;
            Canvas.SetTop(label, above >= 4 ? above : below + lh <= sh - 4 ? below : r.Y + 10); // above, else below, else inside
            root.Children.Add(label);
        }

        var hit = r; hit.Inflate(6, 6);
        return new Item { Visual = root, Hit = c => !sticky && hit.Contains(c) };
    }

    /// A whole monitor: its edges glow and a label sits at the top, e.g. "Pro-Q opened here".
    Item Edge(HintTag t)
    {
        double sw = monitor.Width / dpi, sh = monitor.Height / dpi;
        var root = new Canvas();
        var glow = new Rectangle { Width = sw - 8, Height = sh - 8, RadiusX = 14, RadiusY = 14, Stroke = GlowBrush, StrokeThickness = 18,
            Opacity = 0.45, Effect = new BlurEffect { Radius = 22 } };
        var frame = new Rectangle { Width = sw - 8, Height = sh - 8, RadiusX = 14, RadiusY = 14, Stroke = GlowBrush, StrokeThickness = 5,
            Effect = new DropShadowEffect { Color = Glow, BlurRadius = 18, ShadowDepth = 0, Opacity = 1 } };
        foreach (var s in new Shape[] { glow, frame }) { Canvas.SetLeft(s, 4); Canvas.SetTop(s, 4); root.Children.Add(s); }
        frame.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 0.6, TimeSpan.FromMilliseconds(800)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            if (label.Child is TextBlock tb) { tb.FontSize = 18; tb.MaxWidth = 520; }
            label.Padding = new Thickness(16, 8, 16, 9);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(label, Math.Max(4, (sw - label.DesiredSize.Width) / 2));
            Canvas.SetTop(label, 36);
            root.Children.Add(label);
        }
        return new Item { Visual = root, Hit = _ => false };
    }

    /// A drawing from the agent: SVG path data (`d`, in a `viewbox`, default 0 0 100 100), drawn as a glowing line that
    /// traces itself in. Placed in the x/y/w/h box (screenshot pixels) if given, else in the middle of the screen.
    Item? Draw(HintTag t, ScreenMap map)
    {
        var d = t.Get("d") ?? t.Get("path") ?? t.Get("svg");
        if (string.IsNullOrWhiteSpace(d)) return null;
        Geometry src;
        try { src = Geometry.Parse(d.Trim()); }
        catch (Exception ex) { Paths.Log("draw: bad path: " + ex.Message); return null; }

        // the drawing's own coordinate box
        Rect view = src.Bounds;
        if (t.Get("viewbox") is { } vb)
        {
            var n = vb.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN).ToArray();
            if (n.Length == 4 && n.All(v => !double.IsNaN(v)) && n[2] > 0 && n[3] > 0) view = new Rect(n[0], n[1], n[2], n[3]);
        }
        if (view.IsEmpty || view.Width <= 0 || view.Height <= 0) return null;

        // where it goes on screen
        double sw = monitor.Width / dpi, sh = monitor.Height / dpi;
        Rect box;
        double x = t.Num("x"), y = t.Num("y"), w = t.Num("w"), h = t.Num("h");
        if (!double.IsNaN(x) && !double.IsNaN(y) && !double.IsNaN(w) && !double.IsNaN(h) && w > 0 && h > 0)
            box = new Rect(Local(x, y, t.Image, map), Local(x + w, y + h, t.Image, map));
        else
        {
            double size = Math.Min(sw, sh) * 0.5;
            box = new Rect((sw - size) / 2, (sh - size) / 2 - sh * 0.04, size, size);
        }
        double scale = Math.Min(box.Width / view.Width, box.Height / view.Height);
        double ox = box.X + (box.Width - view.Width * scale) / 2 - view.X * scale;
        double oy = box.Y + (box.Height - view.Height * scale) / 2 - view.Y * scale;
        var geo = src.Clone();
        geo.Transform = new MatrixTransform(scale, 0, 0, scale, ox, oy);

        var color = Glow;
        if (t.Get("color") is { Length: > 0 } cs)
            try { color = (Color)ColorConverter.ConvertFromString(cs.Trim()); } catch { }
        var brush = Frozen(color);
        double thick = Math.Clamp(double.IsNaN(t.Num("stroke")) ? 4 : t.Num("stroke"), 1, 20);

        // total line length, for the trace-in animation
        double length = 0;
        foreach (var fig in geo.GetFlattenedPathGeometry().Figures)
        {
            var prev = fig.StartPoint;
            foreach (var seg in fig.Segments)
            {
                IEnumerable<Point> pts = seg switch
                {
                    PolyLineSegment pl => pl.Points,
                    LineSegment ls => new[] { ls.Point },
                    _ => Array.Empty<Point>(),
                };
                foreach (var p in pts) { length += (p - prev).Length; prev = p; }
            }
            if (fig.IsClosed) length += (fig.StartPoint - prev).Length;
        }
        double units = Math.Max(1, length / thick);
        var drawTime = TimeSpan.FromMilliseconds(Math.Clamp(length * 1.6, 700, 3200));

        var root = new Canvas();
        if (t.Get("fill") is { Length: > 0 } fs && fs.Trim().ToLowerInvariant() != "none")
        {
            Color fc = color;
            try { fc = (Color)ColorConverter.ConvertFromString(fs.Trim()); } catch { }
            var fill = new Path { Data = geo, Fill = Frozen(Color.FromArgb(0x55, fc.R, fc.G, fc.B)), Opacity = 0 };
            fill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(500)) { BeginTime = drawTime });
            root.Children.Add(fill);
        }
        var glow = new Path
        {
            Data = geo, Stroke = brush, StrokeThickness = thick * 3, Opacity = 0.3, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Effect = new BlurEffect { Radius = thick * 3 },
        };
        var core = new Path
        {
            Data = geo, Stroke = brush, StrokeThickness = thick, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeDashArray = new DoubleCollection { units, units }, StrokeDashOffset = units,
            Effect = new DropShadowEffect { Color = color, BlurRadius = thick * 3, ShadowDepth = 0, Opacity = 0.9 },
        };
        core.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation(units, 0, drawTime) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        // the glow follows once the line is drawn, then breathes
        glow.Opacity = 0;
        glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 0.4, TimeSpan.FromMilliseconds(1100))
        { BeginTime = drawTime, AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        root.Children.Add(glow);
        root.Children.Add(core);

        if (Shown(t) != null)
        {
            var label = MakeLabel(Shown(t)!);
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var b = geo.Bounds;
            Canvas.SetLeft(label, Math.Clamp(b.X + (b.Width - label.DesiredSize.Width) / 2, 4, Math.Max(4, sw - label.DesiredSize.Width - 4)));
            Canvas.SetTop(label, Math.Clamp(b.Bottom + 14, 4, Math.Max(4, sh - label.DesiredSize.Height - 4)));
            root.Children.Add(label);
        }
        var item = new Item { Visual = root, Hit = _ => false }; // stays until its time is up or the user closes it
        var gb = geo.Bounds;
        item.CloseButton = MakeCloseButton(new Point(Math.Min(gb.Right + 6, sw - 34), Math.Max(gb.Top - 30, 4)), () => { if (!item.Leaving) Leave(item); });
        return item;
    }

    /// A white cartoon glove pointing up, fingertip at (0,0).
    static Canvas MakeHand()
    {
        var c = new Canvas { Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 3, Direction = 300, Opacity = 0.45, Color = Colors.Black } };
        static Geometry R(double x, double y, double w, double h, double r, double angle = 0)
        {
            var g = new RectangleGeometry(new Rect(x, y, w, h), r, r);
            if (angle != 0) g.Transform = new RotateTransform(angle, x + w / 2, y + h / 2);
            return g;
        }
        // One merged silhouette so there are no inner outlines where the parts overlap.
        Geometry body = R(-8, 0, 16, 54, 8);                                  // index finger
        foreach (var part in new[]
        {
            R(-13, 34, 50, 40, 13),                                          // palm
            R(8, 31, 10, 18, 5), R(18, 32, 10, 18, 5), R(28, 34, 9.5, 16, 4.75), // curled fingers (knuckles)
            R(-23, 40, 15, 28, 7.5, -28),                                    // thumb
        })
            body = Geometry.Combine(body, part, GeometryCombineMode.Union, null);
        c.Children.Add(new Path { Data = body, Fill = Glove, Stroke = Ink, StrokeThickness = 2.4, StrokeLineJoin = PenLineJoin.Round });

        // creases: between the finger and the knuckles, between knuckles, and the thumb's edge
        var creases = new StreamGeometry();
        using (var g = creases.Open())
        {
            foreach (var x in new[] { 8.0, 18, 28 }) { g.BeginFigure(new Point(x, x == 8 ? 36 : 35), false, false); g.LineTo(new Point(x, 43), true, false); }
            g.BeginFigure(new Point(-9, 49), false, false);
            g.QuadraticBezierTo(new Point(-2, 60), new Point(8, 61), true, false);
        }
        c.Children.Add(new Path { Data = creases, Stroke = Ink, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });

        var cuff = new Rectangle { Width = 46, Height = 14, RadiusX = 4, RadiusY = 4, Fill = Cuff, Stroke = Ink, StrokeThickness = 2.4 };
        Canvas.SetLeft(cuff, -10); Canvas.SetTop(cuff, 71);
        c.Children.Add(cuff);

        var shine = new Rectangle { Width = 4, Height = 18, RadiusX = 2, RadiusY = 2, Fill = Frozen(Color.FromArgb(0x38, 0x5C, 0xE1, 0xFF)) };
        Canvas.SetLeft(shine, -3.5); Canvas.SetTop(shine, 6);
        c.Children.Add(shine);
        return c;
    }

    static Border MakeLabel(string text) => new()
    {
        Child = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 13.5, FontWeight = FontWeights.SemiBold, MaxWidth = 280, TextWrapping = TextWrapping.Wrap },
        Background = Frozen(Color.FromArgb(0xEE, 0x1C, 0x1C, 0x21)),
        BorderBrush = GlowBrush, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 5, 10, 6),
        Effect = new DropShadowEffect { Color = Glow, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.6 },
    };

    // ---------- lifetime ----------

    void Tick()
    {
        if (!ready) return;
        Native.GetCursorPos(out var cp);
        var cursor = new Point((cp.X - monitor.X) / dpi, (cp.Y - monitor.Y) / dpi);
        var now = DateTime.Now;
        foreach (var it in items.Where(i => !i.Leaving).ToList())
        {
            if (now >= it.Expires || (!Hold && it.Hit(cursor))) Leave(it);
        }
        if (items.Count == 0 && queued.Count == 0) Close();
    }

    void Leave(Item it)
    {
        it.Leaving = true;
        try { it.CloseButton?.Close(); } catch { }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260));
        fade.Completed += (_, _) => { canvas.Children.Remove(it.Visual); items.Remove(it); };
        it.Visual.BeginAnimation(OpacityProperty, fade);
    }

    /// A round × button in its own small clickable window, at a point of this overlay (DIPs).
    Window MakeCloseButton(Point at, Action close)
    {
        const double size = 28;
        var glyph = new TextBlock
        {
            Text = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11,
            Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var dot = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Child = glyph,
            Background = Frozen(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x21)), BorderBrush = GlowBrush, BorderThickness = new Thickness(1.2),
            Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Close the drawing",
            Effect = new DropShadowEffect { Color = Glow, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.6 },
        };
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true,
            ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize, Width = size + 8, Height = size + 8,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000,
            Content = new Grid { Children = { dot } }, Opacity = 0,
        };
        dot.MouseEnter += (_, _) => dot.Background = Frozen(Color.FromArgb(0xFF, 0x2A, 0x2A, 0x33));
        dot.MouseLeave += (_, _) => dot.Background = Frozen(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x21));
        dot.MouseLeftButtonUp += (_, _) => close();
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            Native.MakeNoActivate(hwnd);
            Native.SetWindowPos(hwnd, IntPtr.Zero, monitor.X + (int)Math.Round((at.X - 4) * dpi), monitor.Y + (int)Math.Round((at.Y - 4) * dpi), 0, 0,
                                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        };
        w.Show();
        w.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)) { BeginTime = TimeSpan.FromMilliseconds(400) });
        Closed += (_, _) => { try { w.Close(); } catch { } }; // the overlay goes away: so does the button
        return w;
    }

    static double DistToSegment(Point p, Point a, Point b)
    {
        var ab = b - a;
        double t = ab.LengthSquared == 0 ? 0 : Math.Clamp(((p - a) * ab) / ab.LengthSquared, 0, 1);
        return (p - (a + t * ab)).Length;
    }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
