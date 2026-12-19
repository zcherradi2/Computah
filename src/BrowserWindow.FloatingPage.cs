using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using WF = System.Windows.Forms;

namespace Assist;

public sealed partial class BrowserWindow
{
    /// A floating page: a browser tab as widgets on the screen, each a live mirror of a part of the page, the browser
    /// itself out of sight (still drawing). Its button (FloatingPageButton) shows or hides it and can be moved like
    /// Computah's own; it stays above the widgets.
    ///
    /// The widgets show only once they are arranged: by the agent, or by the layout saved for this kind of page (its
    /// address without the ids: the agent's plan with the person's changes, kept in floating-pages.json). Each widget
    /// can be moved on its own (by its header, which comes above it when the pointer is over it) and resized; where
    /// the person puts it, it stays, also on this kind of page's next visits; one the person closes stays closed.
    ///
    /// Scrolling: the agent plans it with the layout. Some widgets are pinned (they stay where they are on the
    /// screen), the rest flow on a tall canvas in page order. The page is scrolled with the rail at the screen's right
    /// edge (not the wheel over a widget, unless something in it scrolls on its own); the rail scrolls the part of the
    /// page that scrolls (the document, or an app's scrolling element), eased in the page, and the canvas follows it
    /// with the same easing. Flow widgets fade in from the bottom of the screen as their part comes into view and fade
    /// out at the top (under the pins there) as it leaves; out of view they are hidden and not drawn. No agent while
    /// scrolling; content that comes with a scroll (lazy loading) joins the flow below its neighbor. A new address
    /// asks for its saved layout, else the agent; a change to what the page holds asks the agent again.
    internal sealed class FloatingPage
    {
        /// One widget of the plan: what it shows, where it goes, and its mirror once it has been needed.
        sealed class Slot
        {
            public required string Sel;
            public required string[] Stands;
            public string Name = "";
            public bool Pin;
            public double X, Y, W;     // pinned: on the screen; flow: on the canvas (relative to the screen's area)
            public Rect Box;           // its part on the page (CSS px)
            public PartMockup? M;
            public bool Closed;        // the person closed it: not opened again
            public bool Custom;        // the person moved or resized it: where it is stays
            public bool Joined;        // came with a scroll (lazy loading): not part of the saved layout
            public bool Scrolls;       // something in it scrolls on its own: the wheel over it is its
            public Point? From; public DateTime BlendAt;   // gliding from there into the plan
            public Size? Real;         // its mirror's size once it has one (a thin part can't shrink past its own size)
            public double H => Real?.Height ?? W * Box.Height / Math.Max(1, Box.Width);
            public double RealW => Real?.Width ?? W;
        }

        readonly BrowserWindow b;
        internal readonly Tab Tab;
        internal readonly List<PartMockup> Widgets = new();
        List<Slot> slots = new();
        (double D, double C)[] anchors = Array.Empty<(double, double)>();
        double flowTop;                               // the bottom of the pins along the screen's top: flow fades under it
        readonly HashSet<string> known = new();      // every script widget the plan accounts for (shown or left out)
        internal List<Rect>? Placed { get; private set; }
        internal bool Composing { get; private set; }
        internal bool Shown { get; private set; }
        internal int Rebuilds { get; private set; }
        internal int Reflows { get; private set; }
        /// How the last plan came: "agent", "saved" (this kind of page's saved layout), "plain" (no agent).
        internal string Source { get; private set; } = "";
        internal int Customized => slots.Count(s => s.Custom);
        internal double Scroll => sy;
        internal ScrollRail? Rail => rail;
        FloatingPageButton? button;
        ScrollRail? rail;
        Rect area;
        bool ended, moving, busy, again, ticking, arranging, dirty;
        int run, planNo;
        string? signature, href;
        string key = "";
        readonly HashSet<string> closedSels = new();
        readonly Dictionary<string, (double X, double Y, double W)> custom = new();
        long lastM = -1;
        bool changeDue, navDue, elScroller;
        DateTime lastCheck, lastStep, railUntil;
        double sy, targetSy, vh = 800, ph;
        readonly DispatcherTimer watch, motion, saver;
        readonly Action<Microsoft.Web.WebView2.Core.CoreWebView2, double> onScroll;

        internal FloatingPage(BrowserWindow b, Tab tab)
        {
            this.b = b; Tab = tab;
            watch = new DispatcherTimer(DispatcherPriority.Background, b.Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
            watch.Tick += (_, _) => _ = Tick();
            motion = new DispatcherTimer(DispatcherPriority.Render, b.Dispatcher) { Interval = TimeSpan.FromMilliseconds(12) };
            motion.Tick += (_, _) => Step();
            saver = new DispatcherTimer(DispatcherPriority.Background, b.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            saver.Tick += (_, _) => { saver.Stop(); if (dirty) Save(); };
            onScroll = (c, y) => { if (c == C && !elScroller) ScrollTo(y); };
            PartMockup.PageScrolled += onScroll;
        }

        Microsoft.Web.WebView2.Core.CoreWebView2? C => Tab.Web.CoreWebView2;

        // ---------- start, end, show, hide ----------

        internal async Task<bool> Start()
        {
            area = b.Canvas();
            Shown = true;
            await ReadState();
            sy = targetSy;
            var found = await Detect("'page'");
            if (found == null || found.Count == 0 || ended) return false;
            Paths.Log($"floating page: {found.Count} widgets on {C?.Source}");
            try { await C!.ExecuteScriptAsync("__czWidgets.outline(true)"); await Task.Delay(OffScreen ? 50 : 700); await C!.ExecuteScriptAsync("__czWidgets.outline(false)"); } catch { }
            // its button at once (glowing while it's arranged); the widgets only once they have their places
            button = new FloatingPageButton(this, C?.DocumentTitle ?? "page", b.floating.Count - 1, area);
            button.Show();
            href = C?.Source;
            key = FloatingTemplates.Key(href);
            LoadCustom();
            busy = true;
            try { await Arrange(found); }
            finally { busy = false; }
            if (ended) return false;
            await OpenNeeded();
            if (ended || Widgets.Count == 0) return false;
            b.Away(true);
            rail = new ScrollRail(this, area);
            Anchors();
            Update(); Kick();
            Raise();
            await Baseline();
            watch.Start();
            return !ended;
        }

        // this kind of page's saved layout, else the agent's, else the page as it is
        async Task Arrange(JsonArray found)
        {
            if (await FromTemplate(found)) return;
            if (await Compose(found) || ended) return;
            Plan(Default(found), found);
            Source = "plain";
        }

        internal void End()
        {
            if (ended) return;
            if (dirty) Save();
            ended = true; run++;
            PartMockup.PageScrolled -= onScroll;
            watch.Stop(); motion.Stop(); saver.Stop();
            foreach (var m in Widgets.ToList()) m.Close();
            button?.Close();
            rail?.Close();
            b.Ended(this);
        }

        internal void Toggle() { if (Shown) Hide(); else Show(); }

        /// Out of sight, the browser back (on this tab): nothing drawn for it meanwhile.
        internal void Hide()
        {
            if (!Shown || ended) return;
            Shown = false;
            foreach (var m in Widgets) m.Pause();
            rail?.Hide();
            b.Front(Tab);
            b.Away(b.floating.Values.Any(x => x.Shown));
            button?.State(false, Composing);
        }

        internal void Show()
        {
            if (Shown || ended) return;
            Shown = true;
            if (!arranging) b.Away(true);
            button?.State(true, Composing);
            changeDue = true; lastCheck = DateTime.MinValue;   // what happened in the browser meanwhile
            Update();
            Raise();
            _ = ReadState().ContinueWith(_ => { sy = targetSy; Update(); _ = OpenNeeded(); }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// The rail and the button above every widget (a widget shown or clicked comes to the top of the topmost band).
        void Raise() { if (OffScreen || ended) return; rail?.Raise(); button?.Raise(); }

        // ---------- the plan ----------

        /// No agent (yet): the page as it is, scaled to fit the screen's width, all of it flowing.
        List<Placement> Default(JsonArray found)
        {
            var items = found.Where(w => (string?)w?["sel"] != null).ToList();
            var right = items.Max(w => Box(w!).Right);
            var k = Math.Min(1, (area.Width - 120) / Math.Max(1, right));
            return items.Select(w => new Placement(new[] { (string)w!["sel"]! }, new[] { (string)w["sel"]! }, (string?)w["label"] ?? "",
                                                   40 + Box(w).X * k, 24 + Box(w).Y * k, Math.Max(60, Box(w).Width * k), (bool?)w["fixed"] == true, Box(w))).ToList();
        }

        /// A new plan: its slots (mirrors kept where they show the same part, gliding to their new places), the
        /// canvas's anchors (page y → canvas y, in page order, never going back up). knows: the script's widgets the
        /// plan accounts for (all of found when not given).
        void Plan(List<Placement> plan, JsonArray found, Dictionary<Placement, string>? merged = null, IEnumerable<string>? knows = null)
        {
            replacing = true;
            try
            {
                var scrolls = found.Where(w => (bool?)w?["scrolls"] == true).Select(w => (string?)w!["sel"]).OfType<string>().ToHashSet();
                var old = slots.Where(s => s.M != null).ToDictionary(s => s.M!, s => s);
                var fresh = new List<Slot>();
                foreach (var p in plan)
                {
                    var sel = merged != null && merged.TryGetValue(p, out var ms) ? ms : p.Sels[0];
                    if (closedSels.Contains(sel)) continue;   // the person closed it on this kind of page
                    var s = new Slot { Sel = sel, Stands = p.Stands, Name = p.Name, Pin = p.Pin, X = p.X, Y = p.Y, W = p.W, Box = p.Box.Width > 1 ? p.Box : new Rect(0, 0, p.W, p.W / 2), Scrolls = scrolls.Contains(sel) };
                    // where the person put it (and its size), whatever the plan says
                    if (custom.TryGetValue(sel, out var cu)) { s.X = cu.X; s.Y = cu.Y; s.W = cu.W; s.Custom = true; }
                    fresh.Add(s);
                }
                // mirrors that show the same part: kept, gliding from where they are
                var now = DateTime.UtcNow;
                foreach (var s in fresh)
                {
                    var m = old.Keys.FirstOrDefault(x => x.Selector == s.Sel || old[x].Sel == s.Sel);
                    if (m == null) continue;
                    old.Remove(m);
                    s.M = m; s.From = OffScreen || m.Paused || m.Left < -10000 ? null : new Point(m.Left, m.Top); s.BlendAt = now;
                    m.PageWheel = s.Scrolls;
                    s.M.SizeToWidth(s.W);
                    if (s.Name.Length > 0) s.M.Caption(s.Name);
                    s.M.UpdateLayout();
                    s.Real = new Size(s.M.ActualWidth, s.M.ActualHeight);
                }
                // the sizes as they are (kept mirrors) or will be, made to fit: pins on the screen, flow on the canvas
                Fit(fresh.Where(s => s.Pin).ToList(), area.Height);
                Fit(fresh.Where(s => !s.Pin).ToList(), 1e7);
                // the rest: left out of the new plan
                foreach (var m in old.Keys) { m.Pause(); m.Close(); }
                slots = fresh;
                known.Clear();
                foreach (var k in knows ?? found.Select(w => (string?)w?["sel"]).OfType<string>()) known.Add(k);
                planNo++;
                Anchors();
                Update();
                Kick();
            }
            finally { replacing = false; }
        }

        // its real size known: the plan made to fit again if it differs from what was assumed (the rest glides)
        void Refit(Slot s, Size real)
        {
            var was = s.Real ?? new Size(s.W, s.H);
            s.Real = real;
            if (Math.Abs(was.Width - real.Width) < 4 && Math.Abs(was.Height - real.Height) < 4) return;
            var now = DateTime.UtcNow;
            foreach (var x in slots) if (x != s && x.M is { Paused: false } m && !OffScreen && m.Left > -10000) { x.From = new Point(m.Left, m.Top); x.BlendAt = now; }
            Fit(slots.Where(x => x.Pin).ToList(), area.Height);
            Fit(slots.Where(x => !x.Pin).ToList(), 1e7);
            Anchors();
        }

        // places made to fit (no overlaps, inside the screen); the person's own places stay as they are
        void Fit(List<Slot> list, double height)
        {
            list = list.Where(s => !s.Custom && !s.Closed).ToList();
            var spots = Settle(list.Select(s => new Rect(s.X, s.Y, s.RealW, s.H)).ToList(), area.Width - 56, height);
            for (var i = 0; i < list.Count; i++) { list[i].X = spots[i].X; list[i].Y = spots[i].Y; }
        }

        void Anchors()
        {
            var flow = slots.Where(s => !s.Pin && !s.Closed).ToList();
            if (flow.Any(s => !s.Custom)) flow = flow.Where(s => !s.Custom).ToList();   // (one the person moved doesn't move the rest)
            var a = new List<(double D, double C)>();
            var c = double.MinValue;
            foreach (var s in flow.OrderBy(s => s.Box.Y)) { c = Math.Max(c, s.Y); a.Add((s.Box.Y, c)); }
            anchors = a.ToArray();
            // pins along the top (a bar across the screen): flow widgets fade out under them
            flowTop = Math.Min(area.Height * 0.4, slots.Where(s => s.Pin && !s.Closed && s.Y < area.Height * 0.25 && s.RealW > area.Width * 0.3)
                                                      .Select(s => s.Y + s.H).DefaultIfEmpty(0).Max());
            rail?.Marks(planNo, slots.Where(s => !s.Pin && !s.Closed && s.Name.Length > 0).Select(s => (s.Box.Y, s.Name)).ToList());
        }

        // the canvas's y for a page y: through the anchors, a step of the page a step of the canvas past them
        double G(double d)
        {
            var a = anchors;
            if (a.Length == 0) return d;
            if (d <= a[0].D) return a[0].C - (a[0].D - d);
            for (var i = 1; i < a.Length; i++)
                if (d <= a[i].D)
                {
                    var span = a[i].D - a[i - 1].D;
                    return span < 1 ? a[i].C : a[i - 1].C + (a[i].C - a[i - 1].C) * (d - a[i - 1].D) / span;
                }
            return a[^1].C + (d - a[^1].D);
        }

        double Offset() => G(sy) - G(0);

        // ---------- the saved layouts ----------

        // the person's own places and the widgets they closed, for this kind of page
        void LoadCustom()
        {
            closedSels.Clear(); custom.Clear();
            if (FloatingTemplates.Get(key) is not { } t) return;
            var kx = area.Width / Math.Max(1, (double?)t["aw"] ?? area.Width);
            if (t["closed"] is JsonArray cl) foreach (var c in cl) if (c?.GetValueKind() == JsonValueKind.String) closedSels.Add((string)c!);
            if (t["widgets"] is JsonArray ws)
                foreach (var w in ws.OfType<JsonObject>())
                    if ((bool?)w["custom"] == true && (string?)w["sel"] is { } s)
                        custom[s] = (((double?)w["x"] ?? 0) * kx, (double?)w["y"] ?? 0, ((double?)w["w"] ?? 300) * kx);
        }

        /// This kind of page's saved layout, if the page still fits it: most of its widgets found here, and it accounts
        /// for most of what's here. What it doesn't know (more items) joins the flow below its neighbors.
        async Task<bool> FromTemplate(JsonArray found)
        {
            if (FloatingTemplates.Get(key) is not { } t || t["widgets"] is not JsonArray ws || C is not { } c) return false;
            var entries = ws.OfType<JsonObject>().Where(w => (string?)w["sel"] != null).ToList();
            if (entries.Count == 0) return false;
            JsonArray? boxes;
            try
            {
                var sels = JsonSerializer.Serialize(entries.Select(e => (string)e["sel"]!).ToArray());
                boxes = JsonNode.Parse(await c.ExecuteScriptAsync(WidgetScript + $";__czWidgets.boxes({sels})").WaitAsync(TimeSpan.FromSeconds(5))) as JsonArray;
            }
            catch { return false; }
            if (boxes == null || boxes.Count != entries.Count || ended) return false;
            var kx = area.Width / Math.Max(1, (double?)t["aw"] ?? area.Width);
            var plan = new List<Placement>();
            var stands = new HashSet<string>();
            for (var i = 0; i < entries.Count; i++)
            {
                if (boxes[i] is not JsonObject bx) continue;
                var e = entries[i];
                var sel = (string)e["sel"]!;
                var st = (e["stands"] as JsonArray)?.Select(x => x?.GetValueKind() == JsonValueKind.String ? (string?)x : null).OfType<string>().ToArray() ?? new[] { sel };
                foreach (var x in st) stands.Add(x);
                plan.Add(new Placement(new[] { sel }, st, (string?)e["name"] ?? "", ((double?)e["x"] ?? 0) * kx, (double?)e["y"] ?? 0, ((double?)e["w"] ?? 300) * kx,
                                       (bool?)e["pin"] == true || (bool?)bx["fixed"] == true, Box(bx)));
            }
            if (plan.Count < entries.Count * 0.6) { Paths.Log($"floating page: the saved layout for {key} doesn't fit this page ({plan.Count} of {entries.Count} found)"); return false; }
            var skip = (t["skip"] as JsonArray)?.Select(x => x?.GetValueKind() == JsonValueKind.String ? (string?)x : null).OfType<string>().ToHashSet() ?? new HashSet<string>();
            var here = found.Select(w => (string?)w?["sel"]).OfType<string>().ToList();
            var covered = here.Count(s => stands.Contains(s) || skip.Contains(s) || closedSels.Contains(s));
            if (covered < here.Count * 0.5) { Paths.Log($"floating page: the saved layout for {key} knows {covered} of the {here.Count} widgets here: asking the agent"); return false; }
            Plan(plan, found, null, stands.Concat(skip).Concat(closedSels));
            Source = "saved";
            Paths.Log($"floating page: the saved layout for {key} ({plan.Count} widgets)");
            await Join(found);
            return true;
        }

        /// The layout as it is now (the agent's plan, the person's places, what they closed), for this kind of page.
        void Save()
        {
            dirty = false;
            if (key.Length == 0 || slots.Count == 0) return;
            var ws = new JsonArray();
            foreach (var s in slots.Where(s => !closedSels.Contains(s.Sel) && !s.Joined))
                ws.Add(new JsonObject
                {
                    ["sel"] = s.Sel, ["stands"] = new JsonArray(s.Stands.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["name"] = s.Name,
                    ["pin"] = s.Pin, ["x"] = Math.Round(s.X), ["y"] = Math.Round(s.Y), ["w"] = Math.Round(s.W), ["custom"] = s.Custom,
                });
            var used = slots.SelectMany(s => s.Stands).ToHashSet();
            FloatingTemplates.Put(key, new JsonObject
            {
                ["aw"] = Math.Round(area.Width), ["widgets"] = ws,
                ["skip"] = new JsonArray(known.Where(k => !used.Contains(k)).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["closed"] = new JsonArray(closedSels.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
                ["saved"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            });
        }

        void SaveSoon() { dirty = true; saver.Stop(); saver.Start(); }

        // ---------- scrolling ----------

        // the page's scroll, as its frames or its state tell it (not while the rail drives it: then the rail's goal)
        void ScrollTo(double y)
        {
            if (ended || DateTime.UtcNow < railUntil || Math.Abs(y - targetSy) < 0.5) return;
            targetSy = y;
            Kick();
        }

        /// The rail: the page scrolled by this much (CSS px), eased.
        internal void ScrollBy(double d) => Glide((DateTime.UtcNow < railUntil ? targetSy : sy) + d);

        /// The rail: the page scrolled to y (CSS px), eased.
        internal void ScrollToY(double y) => Glide(y);

        void Glide(double y)
        {
            if (ended || C is not { } c) return;
            y = Math.Clamp(y, 0, Math.Max(0, ph - vh));
            railUntil = DateTime.UtcNow.AddMilliseconds(900);
            targetSy = y;
            Kick();
            _ = c.ExecuteScriptAsync($"window.__czWidgets && __czWidgets.glide({y.ToString(CultureInfo.InvariantCulture)})");
        }

        void Kick()
        {
            if (ended) return;
            if (OffScreen) { sy = targetSy; Update(); return; }
            if (!motion.IsEnabled) { lastStep = DateTime.UtcNow; motion.Start(); }
        }

        // eased like the page's own glide (the same time constant): the widgets move with the page, never a jump
        void Step()
        {
            var now = DateTime.UtcNow;
            var dt = Math.Clamp((now - lastStep).TotalMilliseconds, 1, 64); lastStep = now;
            var more = false;
            if (Math.Abs(targetSy - sy) > 0.5) { sy += (targetSy - sy) * (1 - Math.Exp(-dt / 90)); more = true; }
            else sy = targetSy;
            more |= slots.Any(s => s.From != null || s.M is { Frames: 0, Paused: false });   // gliding, or waiting for a first picture
            Update();
            if (!more) motion.Stop();
        }

        /// Every widget where the plan puts it at this scroll, as see-through as its part is out of view or it is
        /// near the screen's edges (fading in at the bottom, out at the top under the pins).
        void Update()
        {
            if (ended) return;
            Reflows++;
            var o = Offset();
            var now = DateTime.UtcNow;
            var need = false; var resumed = false;
            var placed = new List<Rect>();
            foreach (var s in slots)
            {
                if (s.Closed) continue;
                double y = s.Pin ? s.Y : s.Y - o, h = s.M?.ActualHeight > 0 ? s.M.ActualHeight : s.H;
                // how much of its part is in view, how much of it is in the flow's part of the screen
                var inView = Overlap(s.Box.Y, s.Box.Bottom, sy, sy + vh) / Math.Max(1, Math.Min(s.Box.Height, vh));
                var onScreen = Overlap(y, y + h, flowTop, area.Height) / Math.Max(1, Math.Min(h, area.Height - flowTop));
                var a = s.Pin ? (s.M?.Frames > 0 || inView > 0 ? 1 : 0) : Math.Clamp(Math.Min(inView, onScreen) * 2.5, 0, 1);
                if (!Shown || arranging) a = 0;
                var x = area.X + s.X; var top = area.Y + y;
                if (s.From is { } f)
                {
                    var e = Math.Min(1, (now - s.BlendAt).TotalMilliseconds / 520);
                    e = 1 - Math.Pow(1 - e, 3);
                    x = f.X + (x - f.X) * e; top = f.Y + (top - f.Y) * e;
                    if (e >= 1) s.From = null;
                }
                if (a > 0) placed.Add(new Rect(x, top, s.RealW, h));
                if (s.M is not { } m) { if (a > 0) need = true; continue; }
                if (a <= 0.01) { if (!m.Paused) m.Pause(); continue; }
                if (m.Paused) { if (!OffScreen) m.Alpha(0); m.Resume(); resumed = true; }
                if (OffScreen) continue;
                Put(m, x, top);
                m.Alpha(m.Frames > 0 ? a : 0);
            }
            Placed = placed;
            rail?.Set(sy, vh, ph, Shown && !arranging && ph > vh + 4);
            if (resumed) Raise();
            if (need && Shown && !arranging) _ = OpenNeeded();
        }

        static double Overlap(double a0, double a1, double b0, double b1) => Math.Max(0, Math.Min(a1, b1) - Math.Max(a0, b0));

        /// Mirrors for the widgets now in view that have none yet, in page order, one at a time.
        Task OpenNeeded() => openings is { IsCompleted: false } ? openings : openings = OpenLoop();
        Task? openings;

        async Task OpenLoop()
        {
            await Task.Yield();
            try
            {
                while (!ended && Shown && !arranging)
                {
                    var s = slots.Where(x => x.M == null && !x.Closed && (x.Pin || Overlap(x.Box.Y, x.Box.Bottom, sy, sy + vh) > 0))
                                 .OrderBy(x => x.Box.Y).FirstOrDefault();
                    if (s == null) break;
                    var m = await Open(s.Sel);
                    if (ended) { m?.Close(); return; }
                    if (m == null) { s.Closed = true; continue; }
                    if (!slots.Contains(s) || s.Closed) { m.Close(); continue; }   // a new plan came meanwhile
                    s.M = m;
                    m.PageWheel = s.Scrolls;
                    m.SizeToWidth(s.W);
                    if (s.Name.Length > 0) m.Caption(s.Name);
                    m.UpdateLayout();
                    Refit(s, new Size(m.ActualWidth, m.ActualHeight));
                    Update();
                    Kick();   // (shown once its first picture is in)
                    Raise();
                }
            }
            catch (Exception ex) { Paths.Log("floating page: " + ex.Message); }
        }
        bool replacing;

        // ---------- the page, watched ----------

        async Task ReadState()
        {
            if (C is not { } c) return;
            try
            {
                if (JsonNode.Parse(await c.ExecuteScriptAsync(WidgetScript + ";__czWidgets.state()").WaitAsync(TimeSpan.FromSeconds(3))) is { } st) Take(st);
            }
            catch { }
        }

        void Take(JsonNode st)
        {
            vh = Math.Max(100, (double?)st["vh"] ?? vh);
            ph = (double?)st["ph"] ?? ph;
            elScroller = (bool?)st["el"] == true;
            if ((double?)st["sy"] is { } y) ScrollTo(y);
        }

        // a new address, a change to what the page holds: arranged again (a scroll is followed by the frames)
        async Task Tick()
        {
            if (ticking || ended || C is not { } c) return;
            ticking = true;
            try
            {
                if (Shown && !arranging) Raise();
                JsonNode? st;
                try { st = JsonNode.Parse(await c.ExecuteScriptAsync("window.__czWidgets ? __czWidgets.state() : null").WaitAsync(TimeSpan.FromSeconds(3))); }
                catch { return; }
                if (st == null)   // a new document: the script again
                {
                    try { await c.ExecuteScriptAsync(WidgetScript + ";__czWidgets.state()"); } catch { }
                    navDue = true;
                    return;
                }
                Take(st);
                var h = (string?)st["href"];
                if (h != href) { href = h; navDue = true; }
                long m = (long?)st["m"] ?? 0;
                double now = (double?)st["now"] ?? 0, mAt = (double?)st["mAt"] ?? 0, sAt = (double?)st["sAt"] ?? 0, iAt = (double?)st["iAt"] ?? 0;
                if (m != lastM) { lastM = m; changeDue = true; }
                if (!Shown || busy) return;
                if (navDue)
                {
                    if ((string?)st["ready"] != "complete" || now - mAt < 800) return;   // the new page, settled
                    navDue = false; changeDue = false;
                    await Rebuild("a new page", true);
                    return;
                }
                if (changeDue && (now - mAt >= 900 || DateTime.UtcNow - lastCheck > TimeSpan.FromSeconds(3)))
                {
                    changeDue = false; lastCheck = DateTime.UtcNow;
                    var sig = await Signature();
                    if (sig == null || sig == signature) return;
                    signature = sig;
                    // a change soon after a scroll is the scroll's (lazy loading), unless the person clicked or typed since
                    if (now - sAt < 1500 && iAt < sAt) await Join();
                    else await Rebuild("the page changed", false);
                }
            }
            finally { ticking = false; }
        }

        async Task Baseline()
        {
            signature = await Signature();
            try
            {
                if (C is { } c && JsonNode.Parse(await c.ExecuteScriptAsync("__czWidgets.state()")) is { } st) lastM = (long?)st["m"] ?? 0;
            }
            catch { }
            changeDue = false;
        }

        async Task<string?> Signature()
        {
            if (C is not { } c) return null;
            try { return JsonNode.Parse(await c.ExecuteScriptAsync(WidgetScript + ";__czWidgets.signature()").WaitAsync(TimeSpan.FromSeconds(5)))?.GetValue<string>(); }
            catch { return null; }
        }

        async Task<JsonArray?> Detect(string mode)
        {
            if (C is not { } c) return null;
            try
            {
                var r = JsonNode.Parse(await c.ExecuteScriptAsync(WidgetScript + $";(() => {{ try {{ return __czWidgets.detect({mode}); }} catch (e) {{ return {{ error: String(e && e.stack || e) }}; }} }})()").WaitAsync(TimeSpan.FromSeconds(8)));
                if (r is JsonObject o && o["error"] is { } err) { Paths.Log("widgets: the page script failed: " + err); b.LastError = (string?)err; return null; }
                b.LastWidgets = r as JsonArray;
                return r as JsonArray;
            }
            catch (Exception ex) { Paths.Log("widgets: " + ex.Message); return null; }
        }

        /// What the plan doesn't know (more of a feed, after a scroll or on a page seen before): into the flow, each
        /// below the widget before it on the page, in its column, at the same scale. No agent.
        async Task Join(JsonArray? all = null)
        {
            all ??= await Detect("true");
            if (all == null || ended) return;
            var added = 0;
            foreach (var w in all.OrderBy(w => Box(w!).Y))
            {
                if ((string?)w?["sel"] is not { } sel || known.Contains(sel) || closedSels.Contains(sel)) continue;
                known.Add(sel);
                var box = Box(w);
                var flow = slots.Where(s => !s.Pin && !s.Closed).ToList();
                var before = flow.Where(s => s.Box.Y <= box.Y && s.Box.Left < box.Right && box.Left < s.Box.Right).OrderBy(s => s.Box.Y).LastOrDefault()
                             ?? flow.Where(s => s.Box.Y <= box.Y).OrderBy(s => s.Box.Y).LastOrDefault();
                if (before == null) continue;
                var k = before.W / Math.Max(1, before.Box.Width);
                var y = Math.Max(before.Y + before.H + 24, before.Y + (box.Y - before.Box.Y) * k);
                slots.Add(new Slot { Sel = sel, Stands = new[] { sel }, Name = (string?)w["label"] ?? "", X = before.X + (box.X - before.Box.X) * k, Y = y, W = Math.Max(60, box.Width * k), Box = box, Joined = true, Scrolls = (bool?)w["scrolls"] == true });
                added++;
            }
            if (added == 0) return;
            Anchors();
            Update();
        }

        /// The page changed (or is a new one): split again, arranged again (a new page: its saved layout if it has
        /// one, else the agent, the widgets out of sight and the browser back until then). One at a time; a change
        /// meanwhile makes one more.
        async Task Rebuild(string why, bool nav)
        {
            if (busy) { again = true; return; }
            busy = true;
            try
            {
                Rebuilds++;
                Paths.Log($"floating page: {why}, arranging again");
                await ReadState();
                var found = await Detect("'page'");
                if (found == null || found.Count == 0 || ended) return;
                if (nav)
                {
                    key = FloatingTemplates.Key(href);
                    LoadCustom();
                    if (await FromTemplate(found)) { await OpenNeeded(); await Baseline(); return; }
                    // a page with no layout yet: shown only once the agent has arranged it
                    Arranging(true);
                    try { if (!await Compose(found) && !ended) { Plan(Default(found), found); Source = "plain"; } }
                    finally { Arranging(false); }
                }
                else if (!await Compose(found) && !ended) { Plan(Default(found), found); Source = "plain"; }
                await OpenNeeded();
                await Baseline();
            }
            finally
            {
                busy = false;
                if (again && !ended) { again = false; _ = Rebuild("the page changed again", false); }
            }
        }

        // while a new page is arranged: its widgets out of sight, the browser back
        void Arranging(bool on)
        {
            if (ended || arranging == on) return;
            arranging = on;
            if (on)
            {
                foreach (var m in Widgets) m.Pause();
                if (Shown) { b.Front(Tab); b.Away(false); }
            }
            else if (Shown) { b.Away(true); Update(); Raise(); }
        }

        // ---------- the agent's plan ----------

        async Task<bool> Compose(JsonArray found)
        {
            var me = ++run;
            var ask = Composer;
            if (ask == null)
            {
                if (AgentCall.Chosen() is not { } agent) return false;
                ask = (p, imgs) => AgentCall.AskWithImagesAsync(agent, p, imgs, Roles.Tasks, 6000, "widget layout");
            }
            Composing = true; button?.State(Shown, true);
            string? answer = null;
            try
            {
                string? bg = null;
                if (C is { } c0) try { bg = (string?)JsonNode.Parse(await c0.ExecuteScriptAsync(WidgetScript + ";__czWidgets.look()"))?["bg"]; } catch { }
                var shots = new List<string>();
                if (C is { } c && await Shot(c) is { } s) shots.Add(s);
                answer = await ask(ComposePrompt(found, area.Width, area.Height, C?.DocumentTitle, C?.Source, sy, vh, ph, bg), shots);
            }
            catch (Exception ex) { Paths.Log("widgets layout: " + ex.Message); }
            finally { if (me == run) { Composing = false; button?.State(Shown, false); } }
            if (me != run || ended) return true;   // something newer is on its way: not this one
            var plan = ParseLayout(answer, found);
            if (plan.Count == 0) { Paths.Log("widgets layout: nothing usable in the answer: " + (answer is { Length: > 300 } ? answer[..300] : answer ?? "(none)")); return false; }
            // merged widgets: their common container
            var merged = new Dictionary<Placement, string>();
            foreach (var p in plan.Where(p => p.Sels.Length > 1))
                if (C is { } c && await Common(c, p.Sels) is { } sel) merged[p] = sel;
            if (me != run || ended) return true;
            Plan(plan, found, merged);
            Source = "agent";
            Save();
            Paths.Log($"widgets layout: {plan.Count} widgets planned, {plan.Count(p => p.Pin)} pinned");
            return true;
        }

        // ---------- the mirrors ----------

        async Task<PartMockup?> Open(string sel)
        {
            if (ended) return null;
            var m = await PartMockup.Open(Tab.Web, Tab.Page.Id, OffScreen, sel, startHidden: !OffScreen);
            if (m == null) return null;
            if (ended) { m.Close(); return null; }
            b.Track(m, Tab);
            m.MakeFloating();
            Widgets.Add(m);
            at[m] = new Point(m.Left, m.Top);
            if (!OffScreen) Put(m, -32000, -32000);   // out of sight until its place is known
            m.LocationChanged += (_, _) => Moved(m);
            m.Activated += (_, _) => Raise();
            m.UserResized += _ => Resized(m);
            m.Closed += (_, _) =>
            {
                Widgets.Remove(m); at.Remove(m);
                if (slots.FirstOrDefault(x => x.M == m) is { } s)
                {
                    s.M = null;
                    // closed by the person: it stays closed (here and on this kind of page's next visits)
                    if (!ended && !replacing) { s.Closed = true; closedSels.Add(s.Sel); SaveSoon(); }
                }
                if (Widgets.Count == 0 && !ended && !replacing) End();
            };
            return m;
        }

        readonly Dictionary<PartMockup, Point> at = new();

        // moved by the person: that widget alone, and there it stays
        void Moved(PartMockup m)
        {
            var now = new Point(m.Left, m.Top);
            if (moving || !at.TryGetValue(m, out var was)) { at[m] = now; return; }
            at[m] = now;
            if ((now - was).Length < 0.5) return;
            if (slots.FirstOrDefault(x => x.M == m) is not { } s) return;
            s.From = null; s.Custom = true;
            s.X = m.Left - area.X;
            s.Y = m.Top - area.Y + (s.Pin ? 0 : Offset());
            custom[s.Sel] = (s.X, s.Y, s.W);
            SaveSoon();
        }

        // resized by the person (its grip): that size stays
        void Resized(PartMockup m)
        {
            if (slots.FirstOrDefault(x => x.M == m) is not { } s) return;
            m.UpdateLayout();
            s.W = Math.Max(60, m.ActualWidth - 2); s.Real = new Size(m.ActualWidth, m.ActualHeight); s.Custom = true;
            custom[s.Sel] = (s.X, s.Y, s.W);
            SaveSoon();
        }

        void Put(PartMockup m, double x, double y)
        {
            if (Math.Abs(m.Left - x) < 0.5 && Math.Abs(m.Top - y) < 0.5) return;
            moving = true;
            try { m.Left = x; m.Top = y; at[m] = new Point(x, y); }
            finally { moving = false; }
        }
    }

    /// The screen the widgets go on (the browser's), in DIPs.
    Rect Canvas()
    {
        var h = new WindowInteropHelper(this).Handle;
        var wa = h != IntPtr.Zero ? WF.Screen.FromHandle(h).WorkingArea : WF.Screen.PrimaryScreen!.WorkingArea;
        double dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        return new Rect(wa.Left / dpi, wa.Top / dpi, wa.Width / dpi, wa.Height / dpi);
    }
}

/// The floating pages' saved layouts, one per kind of page (its address without ids: news.example.com/item?id),
/// in floating-pages.json next to the settings.
static class FloatingTemplates
{
    static string FilePath => System.IO.Path.Combine(Db.DataDir, "floating-pages.json");
    static JsonObject? all; static string? allPath;

    static JsonObject All()
    {
        if (all != null && allPath == FilePath) return all;
        allPath = FilePath; all = null;
        try { if (File.Exists(FilePath)) all = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject; }
        catch (Exception ex) { Paths.Log("floating-pages.json: " + ex.Message); }
        return all ??= new JsonObject();
    }

    internal static JsonObject? Get(string key) => key.Length > 0 ? All()[key] as JsonObject : null;

    internal static void Put(string key, JsonObject layout)
    {
        var a = All();
        a[key] = layout;
        try { Directory.CreateDirectory(Db.DataDir); File.WriteAllText(FilePath, a.ToJsonString()); }
        catch (Exception ex) { Paths.Log("floating-pages.json: " + ex.Message); }
    }

    /// The kind of page an address is: its host, its path with the ids left out (long or numbered segments), the
    /// names of its query's parameters (not their values).
    internal static string Key(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url ?? "";
        var path = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Length >= 16 || s.Count(char.IsDigit) >= 3 ? "*" : s.ToLowerInvariant());
        var names = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                     .Select(p => p.Split('=')[0].ToLowerInvariant()).Where(n => n.Length > 0 && !n.StartsWith("utm_")).Distinct().OrderBy(n => n, StringComparer.Ordinal);
        var q = string.Join(",", names);
        return u.Authority.ToLowerInvariant() + "/" + string.Join("/", path) + (q.Length > 0 ? "?" + q : "");
    }
}

/// A floating page's scroll rail, at the screen's right edge: the page's scroll as a thumb (its size the part in
/// view), a mark for each flowing widget (its name on hover). The wheel over it, a drag of the thumb or a click on the
/// rail scrolls the page, eased.
sealed class ScrollRail : Window
{
    readonly BrowserWindow.FloatingPage page;
    readonly Canvas lane = new() { Background = Brushes.Transparent, ClipToBounds = true };
    readonly Border thumb;
    readonly Border track;
    double sy, vh = 1, ph = 1, grab;
    int marksOf = -1;
    bool drawn;
    List<(double Y, string Name)> marks = new();
    const double W = 22;

    internal ScrollRail(BrowserWindow.FloatingPage page, Rect area)
    {
        this.page = page;
        Title = "Floating page: scroll";
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Width = W; Height = Math.Max(160, area.Height - 240);
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (BrowserWindow.OffScreen) { Left = -20000; Top = 0; }
        else { Left = area.Right - W - 18; Top = area.Top + (area.Height - Height) / 2; }
        track = new Border { CornerRadius = new CornerRadius(W / 2), Background = new SolidColorBrush(Color.FromArgb(0x8C, 0x14, 0x16, 0x1C)),
                             BorderBrush = new SolidColorBrush(Color.FromArgb(0x50, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1) };
        thumb = new Border
        {
            Width = W - 8, CornerRadius = new CornerRadius((W - 8) / 2), Cursor = Cursors.Hand,
            Background = new LinearGradientBrush(Color.FromRgb(0x5C, 0xE1, 0xFF), Color.FromRgb(0x4C, 0x8D, 0xFF), 90),
            Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 0, Opacity = 0.7, Color = Color.FromRgb(0x5C, 0xE1, 0xFF) },
        };
        Canvas.SetLeft(thumb, 4);
        lane.Children.Add(thumb);
        var root = new Grid { Opacity = 0.7, ToolTip = "Scroll the page: the wheel here, drag, or click" };
        root.Children.Add(track); root.Children.Add(lane);
        Content = root;
        root.MouseEnter += (_, _) => root.Opacity = 1;
        root.MouseLeave += (_, _) => { if (!thumb.IsMouseCaptured) root.Opacity = 0.7; };
        MouseWheel += (_, e) => { page.ScrollBy(-e.Delta * 1.5); e.Handled = true; };
        thumb.MouseLeftButtonDown += (_, e) => { grab = e.GetPosition(thumb).Y; thumb.CaptureMouse(); e.Handled = true; };
        thumb.MouseMove += (_, e) => { if (thumb.IsMouseCaptured) page.ScrollToY(YFor(e.GetPosition(lane).Y - grab)); };
        thumb.MouseLeftButtonUp += (_, e) => { thumb.ReleaseMouseCapture(); e.Handled = true; };
        // a click on the rail: that part of the page in the middle of the view
        lane.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource == lane || e.OriginalSource is Rectangle) page.ScrollToY(e.GetPosition(lane).Y / Math.Max(1, Height) * ph - vh / 2); };
        SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
    }

    double ThumbH => Math.Max(28, Height * Math.Min(1, vh / Math.Max(1, ph)));
    double YFor(double thumbTop) => thumbTop / Math.Max(1, Height - ThumbH) * Math.Max(0, ph - vh);

    /// The page's scroll now (the floating page's eased one), its view and its height.
    internal void Set(double sy, double vh, double ph, bool visible)
    {
        this.sy = sy; this.vh = vh; this.ph = Math.Max(ph, vh);
        if (visible && !IsVisible) Show(); else if (!visible && IsVisible) Hide();
        if (!visible) return;
        thumb.Height = ThumbH;
        Canvas.SetTop(thumb, (Height - ThumbH) * (this.ph - vh <= 0 ? 0 : Math.Clamp(sy / (this.ph - vh), 0, 1)));
        if (!drawn && marks.Count > 0) Draw();
    }

    /// Where the flowing widgets are on the page (plan n: drawn again only for a new plan).
    internal void Marks(int plan, List<(double Y, string Name)> list)
    {
        if (plan == marksOf && list.Count == marks.Count) return;
        marks = list; marksOf = plan;
        Draw();
    }

    void Draw()
    {
        foreach (var r in lane.Children.OfType<Rectangle>().ToList()) lane.Children.Remove(r);
        drawn = ph > 1;
        if (!drawn) return;
        foreach (var (y, name) in marks)
        {
            var r = new Rectangle { Width = 8, Height = 2, RadiusX = 1, RadiusY = 1, Fill = new SolidColorBrush(Color.FromArgb(0xB0, 0xEC, 0xEC, 0xEE)), ToolTip = name, Cursor = Cursors.Hand };
            Canvas.SetLeft(r, (W - 8) / 2); Canvas.SetTop(r, Math.Clamp(y / ph * Height, 2, Height - 4));
            var at = y;
            r.MouseLeftButtonDown += (_, e) => { page.ScrollToY(at - 16); e.Handled = true; };
            lane.Children.Insert(0, r);
        }
    }

    internal void Raise()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero && IsVisible) Native.SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13);
    }
}

/// A floating page's button: the browser's face, moved like Computah's own (drag), a click shows or hides the page,
/// a right-click has the rest. Glows while the agent arranges the page. Always above the page's widgets.
sealed class FloatingPageButton : Window
{
    readonly Image face = new() { Width = 48, Height = 48 };
    readonly DropShadowEffect glow = new() { BlurRadius = 14, ShadowDepth = 3, Direction = 270, Opacity = 0.55, Color = Colors.Black };
    readonly ScaleTransform zoom = new(1, 1);
    readonly MenuItem showItem = new();

    internal FloatingPageButton(BrowserWindow.FloatingPage page, string title, int index, Rect area)
    {
        Title = "Floating page: " + title;
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Width = 64; Height = 64;
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (BrowserWindow.OffScreen) { Left = -20000; Top = 0; }
        else { Left = area.Right - 112; Top = area.Top + 24 + index * 72; }
        RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
        face.Source = DockWindow.LoadFace("browser.ico");
        face.Effect = glow;
        var root = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = zoom,
                              ToolTip = $"Floating page: {title}\nClick: show or hide it · drag: move · right-click: more" };
        root.Children.Add(face);
        Content = root;
        root.MouseEnter += (_, _) => { zoom.ScaleX = zoom.ScaleY = 1.07; };
        root.MouseLeave += (_, _) => { zoom.ScaleX = zoom.ScaleY = 1.0; };
        root.MouseLeftButtonDown += (_, e) =>
        {
            double x = Left, y = Top;
            try { DragMove(); } catch { }
            if (Math.Abs(Left - x) + Math.Abs(Top - y) < 4) page.Toggle();
            e.Handled = true;
        };
        showItem.Click += (_, _) => page.Toggle();
        var close = new MenuItem { Header = "Close the floating page" };
        close.Click += (_, _) => page.End();
        ContextMenu = new ContextMenu { Items = { showItem, close } };
        SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(this).Handle);
        State(true, false);
    }

    /// Shown or hidden (dimmed), arranging (a cyan glow).
    internal void State(bool shown, bool arranging)
    {
        Opacity = shown ? 1 : 0.55;
        showItem.Header = shown ? "Hide the floating page (back to the browser)" : "Show the floating page";
        glow.Color = arranging ? Color.FromRgb(0x5C, 0xE1, 0xFF) : Colors.Black;
        glow.Opacity = arranging ? 0.95 : 0.55;
        glow.BlurRadius = arranging ? 22 : 14;
        glow.ShadowDepth = arranging ? 0 : 3;
    }

    /// To the top of the topmost windows (above the widgets), without taking the keyboard.
    internal void Raise()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero) Native.SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13);
    }
}
