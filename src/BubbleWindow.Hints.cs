using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Assist;

/// Hints after they're shown: a chip in the chat brings them back, and the bubble turns see-through where a hint
/// sits under it (so the bubble never hides what the agent is pointing at).
public partial class BubbleWindow
{
    /// A chip under the reply: "Show again" redraws these hints where they were aimed (the same screenshot's map).
    void AddHintChip(List<HintTag> hints, ScreenMap? map)
    {
        if (hints.Count == 0) return;
        var copies = hints.Select(Clone).ToList();
        string What(HintTag h) => h.Label ?? h.Get("title") ?? h.Get("path") ?? h.Type switch
        {
            "point" or "pointer" or "click" => "a spot",
            "underline" or "line" => "an underline",
            "arrow" => "an arrow",
            "box" or "frame" or "highlight" or "rect" => "an area",
            "draw" or "drawing" or "sketch" or "svg" => "a drawing",
            "window" => "a window",
            "monitor" or "screen" => "a monitor",
            _ => "a hint",
        };
        var names = copies.Take(3).Select(What).ToList();
        var text = (copies.Count == 1 ? "Hint: " : $"{copies.Count} hints: ") + string.Join(", ", names) + (copies.Count > 3 ? "…" : "");
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 11, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new TextBlock
        {
            Text = text.Length > 70 ? text[..68] + "…" : text, FontSize = 12, Foreground = Fg, Margin = new Thickness(6, 0, 0, 1),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var chip = new Border
        {
            Child = line, CornerRadius = new CornerRadius(8), Background = ChipBg, Padding = new Thickness(8, 3, 9, 4),
            Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand,
            ToolTip = "Show again",
        };
        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ShowHints(copies.Select(Clone).ToList(), replay: true, replayMap: map);
        };
        Messages.Children.Add(chip);
    }

    // ---------- numbered hints: a number in the reply shows its hint again ----------

    readonly Dictionary<TextBox, Dictionary<int, (HintTag Tag, ScreenMap? Map)>> numbered = new();

    /// The hints of the reply being written, by number: clicking ① in that reply shows hint 1 again.
    void RememberNumbered(List<HintTag> hints, ScreenMap? map)
    {
        if (current is not { } reply) return;
        if (!numbered.TryGetValue(reply, out var byNo))
        {
            numbered[reply] = byNo = new();
            reply.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (NumberUnder(reply, e) is { } hit && reply.SelectionLength == 0)
                {
                    e.Handled = true;
                    ShowHints(new List<HintTag> { Clone(hit.Tag) }, replay: true, replayMap: hit.Map);
                }
            };
            reply.MouseMove += (_, e) => reply.Cursor = NumberUnder(reply, e) != null ? Cursors.Hand : Cursors.IBeam;
        }
        foreach (var h in hints)
            if (int.TryParse(h.Get("n"), out var n) && (map != null || h.Type is "draw" or "drawing" or "sketch" or "svg" or "window" or "monitor" or "screen"))
                byNo[n] = (Clone(h), map);   // only what can be shown again
        UpdatePlaceholder();
    }

    (HintTag Tag, ScreenMap? Map)? NumberUnder(TextBox reply, MouseEventArgs e)
    {
        int i = reply.GetCharacterIndexFromPoint(e.GetPosition(reply), snapToText: false);
        return HintFilter.NumeralAt(reply.Text, i) is { } n && numbered.TryGetValue(reply, out var byNo) && byNo.TryGetValue(n, out var hit) ? hit : null;
    }

    // ---------- an approval card's targets on the screen ----------

    HintOverlay? approvalMarks;
    DispatcherTimer? approvalMarksTimer;

    /// Numbered marks for the steps of an approval card that have a place on screen (as copies: the steps themselves
    /// are never changed): a box on an element or around a point, a line for a drag. Keys, waits and looks get none.
    internal static List<HintTag> ApprovalMarks(List<HintTag> acts)
    {
        var marks = new List<HintTag>();
        for (int i = 0; i < acts.Count; i++)
        {
            var a = acts[i];
            var type = (a.Get("type") ?? "").ToLowerInvariant();
            var m = new HintTag();
            if (a.Get("image") is { } img) m.Attr["image"] = img;
            double x = a.Num("x"), y = a.Num("y");
            if (type is "click" or "type" or "scroll" && a.Get("element") is { } el)
            { m.Attr["type"] = "box"; m.Attr["element"] = el; }
            else if (type is "click" or "scroll" or "move" && !double.IsNaN(x) && !double.IsNaN(y))
            {
                m.Attr["type"] = "box";
                m.Attr["x"] = Fmt(x - 14); m.Attr["y"] = Fmt(y - 14); m.Attr["w"] = "28"; m.Attr["h"] = "28";
            }
            else if (type == "drag" && !double.IsNaN(a.Num("x1")) && !double.IsNaN(a.Num("y1")) && !double.IsNaN(a.Num("x2")) && !double.IsNaN(a.Num("y2")))
            {
                m.Attr["type"] = "underline";
                foreach (var k in new[] { "x1", "y1", "x2", "y2" }) m.Attr[k] = a.Get(k)!;
            }
            else continue;
            m.Attr["label"] = $"Step {i + 1}";
            marks.Add(m);
        }
        return marks;
    }

    static string Fmt(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// While an approval card waits, its steps' targets are marked on the real screen with the card's numbers.
    void ShowApprovalMarks(List<HintTag> acts)
    {
        ClearApprovalMarks();
        if (closed || lastScreen is not { } map) return;
        var marks = ApprovalMarks(acts);
        if (marks.Count == 0) return;
        var o = approvalMarks = new HintOverlay(map.Monitor) { Hold = true };
        o.Closed += (_, _) => { if (approvalMarks == o) approvalMarks = null; };
        o.Show();
        foreach (var m in marks.Take(9)) o.Add(m, map);
        UpdatePlaceholder();
        approvalMarksTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        approvalMarksTimer.Tick += (_, _) => ClearApprovalMarks();
        approvalMarksTimer.Start();
    }

    void ClearApprovalMarks()
    {
        approvalMarksTimer?.Stop();
        approvalMarksTimer = null;
        var o = approvalMarks;
        approvalMarks = null;
        try { o?.Close(); } catch { }
        if (o != null) UpdatePlaceholder();
    }

    /// Tests: the marks shown now (0 when none).
    internal int ApprovalMarkCount => approvalMarks?.Count ?? 0;

    static HintTag Clone(HintTag h)
    {
        var c = new HintTag { Name = h.Name };
        foreach (var kv in h.Attr) c.Attr[kv.Key] = kv.Value;
        return c;
    }

    // ---------- see-through over hints ----------

    DispatcherTimer? holeTimer;
    List<System.Drawing.Rectangle> holes = new();

    /// While hints are on screen, keeps a see-through hole in the bubble over each one (the bubble may move, the hint
    /// fades): checked a few times a second, stopped when they're gone.
    void WatchHintHoles()
    {
        if (holeTimer != null) return;
        holeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        holeTimer.Tick += (_, _) => UpdateHintHoles();
        holeTimer.Start();
        UpdateHintHoles();
    }

    System.Drawing.Size holeWindow;   // the window's size the holes were worked out for
    float[]? maskNow, maskWant;       // the mask's alpha per cell: where it is, where it's going
    int maskW, maskH;
    System.Windows.Media.Imaging.WriteableBitmap? maskBitmap;
    bool maskAnimating;
    const double MaskCell = 4;        // DIPs per mask pixel: the brush's smoothing softens it further
    const double Feather = 16;        // DIPs over which a hole fades into the bubble

    void UpdateHintHoles()
    {
        var areas = !closed && overlay is { IsVisible: true } o ? o.Areas() : new();
        if (closed || overlay is not { IsVisible: true }) { holeTimer?.Stop(); holeTimer = null; }
        var hwnd = new WindowInteropHelper(this).Handle;
        var inside = new List<System.Drawing.Rectangle>();
        System.Drawing.Rectangle wr = default;
        if (hwnd != IntPtr.Zero && IsVisible && Native.GetWindowRect(hwnd, out var r))
        {
            wr = System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            inside = areas.Select(a => System.Drawing.Rectangle.Intersect(a, wr)).Where(a => a.Width > 0 && a.Height > 0)
                          .Select(a => new System.Drawing.Rectangle(a.X - wr.X, a.Y - wr.Y, a.Width, a.Height)).ToList();
        }
        if (inside.SequenceEqual(holes) && (inside.Count == 0 || wr.Size == holeWindow)) return;
        holes = inside;
        holeWindow = wr.Size;
        if (inside.Count == 0 && maskNow == null) return;   // nothing to fade out
        double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        double w = Math.Max(1, ActualWidth), h = Math.Max(1, ActualHeight);
        int mw = Math.Max(1, (int)Math.Ceiling(w / MaskCell)), mh = Math.Max(1, (int)Math.Ceiling(h / MaskCell));
        if (maskNow == null || mw != maskW || mh != maskH)
        {
            // a new size: start from what shows now (no holes if none yet), so the change still fades
            var was = maskNow; int ow = maskW, oh = maskH;
            maskW = mw; maskH = mh;
            maskNow = new float[mw * mh];
            for (int y = 0; y < mh; y++)
                for (int x = 0; x < mw; x++)
                    maskNow[y * mw + x] = was != null && x < ow && y < oh ? was[y * ow + x] : 1f;
            maskBitmap = new System.Windows.Media.Imaging.WriteableBitmap(mw, mh, 96, 96, PixelFormats.Pbgra32, null);
            OpacityMask = new ImageBrush(maskBitmap) { Stretch = Stretch.Fill };
        }
        // each hole: fully clear a little inside its edge, back to the bubble over the feather (a rounded rectangle)
        var want = new float[mw * mh];
        var rects = inside.Select(a => new Rect(a.X / dpi, a.Y / dpi, a.Width / dpi, a.Height / dpi)).ToList();
        for (int y = 0; y < mh; y++)
            for (int x = 0; x < mw; x++)
            {
                double px = (x + 0.5) * w / mw, py = (y + 0.5) * h / mh, alpha = 1;
                foreach (var rc in rects)
                {
                    double d = RoundRectDistance(px, py, rc, 12);
                    alpha = Math.Min(alpha, Math.Clamp((d + 4) / Feather, 0, 1));
                }
                want[y * mw + x] = (float)(alpha * alpha * (3 - 2 * alpha));   // smoothstep: no visible ring
            }
        maskWant = want;
        if (!maskAnimating) { maskAnimating = true; CompositionTarget.Rendering += StepMask; }
    }

    /// Signed distance from a point to a rounded rectangle (negative inside).
    internal static double RoundRectDistance(double px, double py, Rect r, double radius)
    {
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2);
        double qx = Math.Abs(px - (r.X + r.Width / 2)) - (r.Width / 2 - radius);
        double qy = Math.Abs(py - (r.Y + r.Height / 2)) - (r.Height / 2 - radius);
        double outside = Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2));
        return outside + Math.Min(Math.Max(qx, qy), 0) - radius;
    }

    /// One frame of the mask's fade toward where the holes are now (about 150 ms); the mask goes away when clear.
    void StepMask(object? sender, EventArgs e)
    {
        if (maskNow == null || maskWant == null || maskBitmap == null || closed)
        {
            CompositionTarget.Rendering -= StepMask; maskAnimating = false;
            if (closed) return;
            OpacityMask = null; maskNow = null; maskBitmap = null;
            return;
        }
        bool moving = false, allClear = true;
        var px = new byte[maskW * maskH * 4];
        for (int i = 0; i < maskNow.Length; i++)
        {
            float d = maskWant[i] - maskNow[i];
            if (Math.Abs(d) > 0.01f) { maskNow[i] += d * 0.3f; moving = true; }
            else maskNow[i] = maskWant[i];
            if (maskNow[i] < 0.999f) allClear = false;
            px[i * 4 + 3] = (byte)Math.Round(Math.Clamp(maskNow[i], 0, 1) * 255);   // black, premultiplied: alpha only
        }
        if (allClear && !moving)
        {
            CompositionTarget.Rendering -= StepMask; maskAnimating = false;
            OpacityMask = null; maskNow = maskWant = null; maskBitmap = null;   // nothing see-through: no mask at all
            return;
        }
        maskBitmap.WritePixels(new Int32Rect(0, 0, maskW, maskH), px, maskW * 4, 0);
        if (!moving) { CompositionTarget.Rendering -= StepMask; maskAnimating = false; }
    }
}
