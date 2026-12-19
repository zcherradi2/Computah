using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// Tripwires (v0): "tell me when this build finishes", "when this turns red, let me know". The agent arms one on a
/// part of a window (&lt;action type="tripwire" element="N" order="…"/&gt;); Computah then watches that area with no
/// model at all: every few seconds it grabs the window (PrintWindow, works when the window is covered) and compares the
/// area with a baseline (ScreenDiff). Only when it really changed (the same cells on two checks in a row, ignoring
/// cells that were already animating while it was armed) does it fire: a note in the session, a tray notification,
/// and a text on Telegram. With a `then` (what the agent planned to do next) a real change also wakes the agent with it
/// (expiry, a closed window or failures only tell). One-shot, expires after 8 h, at most
/// 5 armed, kept in memory only.
static class Tripwires
{
    public const int Grid = 8, MaxArmed = 5, TickMs = 3000, MaxFailures = 5;
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    public sealed class Wire
    {
        public int Id;
        public IntPtr Window;
        public string Title = "", Process = "";
        public Rectangle Area;                 // relative to the window's top-left corner (physical pixels)
        public string Order = "";
        public string Then = "";               // what the agent planned to do once it fires: it's woken with it
        public bool Changed;                   // it fired because the area really changed (not expiry, closing, failures)
        public DateTime Expires;
        public Bitmap Baseline = null!;
        public HashSet<int> Mask = new();      // cells already changing while it was armed (spinners, clocks, carets)
        public HashSet<int>? Pending;          // cells that differed at the last check (a change must hold twice)
        public int Failures;
        public string SessionTitle = "";
        public Action<Wire, string>? Notify;   // the session that armed it (a note there); null once its bubble closed
        public string SessionId = "";           // for the app: Telegram text in that session's topic
        public volatile bool GrabPending;       // a check that hasn't returned yet (a window that stopped answering)
    }

    static readonly List<Wire> armed = new();
    static int nextId;
    static Timer? timer;

    /// Every firing, expiry or failure, with what to tell the person (the app shows it in the tray and on Telegram).
    public static event Action<Wire, string>? Fired;

    public static IReadOnlyList<Wire> Armed { get { lock (armed) return armed.ToList(); } }

    /// Arms a tripwire on `area` (physical screen pixels) of `window`. Returns it, or why not.
    public static async Task<(Wire? Wire, string? Error)> ArmAsync(IntPtr window, Rectangle area, string order, string sessionTitle, Action<Wire, string> notify,
                                                                  string sessionId = "", string then = "")
    {
        lock (armed) if (armed.Count >= MaxArmed) return (null, $"{MaxArmed} tripwires are already armed: disarm one first");
        if (IsHungAppWindow(window)) return (null, "that window isn't responding right now");
        if (PrivateApps.IsPrivate(window, Settings.Load())) return (null, "that's a private app: Computah doesn't watch it");
        if (!SecondMouse.Usable(window) || !Native.GetWindowRect(window, out var r)) return (null, "that window isn't visible");
        var rel = new Rectangle(area.X - r.Left, area.Y - r.Top, area.Width, area.Height);
        rel.Intersect(new Rectangle(0, 0, r.Right - r.Left, r.Bottom - r.Top));
        if (rel.Width < 16 || rel.Height < 16) return (null, "the area to watch is too small or outside the window");
        // three frames over ~2 s: the window must draw in the background, and what already moves is masked
        var frames = new List<Bitmap>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) await Task.Delay(900);
                // off the UI thread: PrintWindow waits for the window to draw itself
                var grab = Task.Run(() => GrabImpl(window, rel));
                if (await Task.WhenAny(grab, Task.Delay(GrabTimeoutMs)) != grab) return (null, "the window didn't answer within 5 s");
                var (frame, why) = await grab;
                if (frame == null) return (null, why == "blank" ? "this window doesn't draw in the background (blank capture: GPU or protected content)" : why);
                frames.Add(frame);
            }
            var mask = new HashSet<int>();
            for (int i = 1; i < frames.Count; i++) mask.UnionWith(ScreenDiff.ChangedIndexes(frames[i - 1], frames[i], Grid) ?? new());
            if (mask.Count >= Grid * Grid) return (null, "everything in that area keeps changing (an animation or video)");
            var w = new Wire
            {
                Id = Interlocked.Increment(ref nextId), Window = window, Title = Native.WindowTitle(window), Area = rel, Order = order.Trim(),
                Expires = DateTime.Now + Lifetime, Baseline = frames[^1], Mask = mask, SessionTitle = sessionTitle, Notify = notify, SessionId = sessionId,
                Then = then.Trim(),
            };
            frames.RemoveAt(frames.Count - 1);
            try { Native.GetWindowThreadProcessId(window, out var pid); w.Process = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { }
            lock (armed)
            {
                if (armed.Count >= MaxArmed) { w.Baseline.Dispose(); return (null, $"{MaxArmed} tripwires are already armed: disarm one first"); }
                armed.Add(w);
                timer ??= new Timer(_ => Tick(), null, TickMs, TickMs);
            }
            return (w, null);
        }
        finally { foreach (var f in frames) f.Dispose(); }
    }

    /// Where a wire's area is on the screen now (its window may have moved), or null when it isn't watching any more.
    public static Rectangle? ScreenAreaOf(int id)
    {
        var w = Armed.FirstOrDefault(x => x.Id == id);
        if (w == null || !Native.GetWindowRect(w.Window, out var r)) return null;
        return ScreenArea(new Point(r.Left, r.Top), w.Area);
    }

    /// A window-relative area back on the screen (the inverse of what ArmAsync stores).
    internal static Rectangle ScreenArea(Point windowTopLeft, Rectangle area) =>
        new(windowTopLeft.X + area.X, windowTopLeft.Y + area.Y, area.Width, area.Height);

    public static Wire? Disarm(int id)
    {
        Wire? w;
        lock (armed)
        {
            w = armed.FirstOrDefault(x => x.Id == id);
            if (w != null) armed.Remove(w);
            if (armed.Count == 0) { timer?.Dispose(); timer = null; }   // nothing to watch: no timer
        }
        if (w != null) lock (w) w.Baseline.Dispose();   // never while Tick compares with it
        return w;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr h);

    /// The watched area of the window now, or why not. A hung window is never asked to draw (PrintWindow would wait).
    static (Bitmap? Frame, string? Why) Grab(IntPtr window, Rectangle area)
    {
        if (IsHungAppWindow(window)) return (null, "the window isn't responding");
        using var whole = SecondMouse.CaptureWindow(window);
        if (whole == null) return (null, "the window can't be captured in the background");
        if (whole.Width < area.Right || whole.Height < area.Bottom) return (null, "the window got smaller than the watched area");
        if (ScreenDiff.Blank(whole)) return (null, "blank");
        return (whole.Clone(area, PixelFormat.Format32bppArgb), null);
    }

    /// A change counts only when the same cells (outside the mask) differ at two checks in a row.
    internal static bool Confirm(IReadOnlyCollection<int>? before, IReadOnlyCollection<int> now) =>
        now.Count > 0 && before != null && before.Intersect(now).Any();

    static int ticking;

    /// How a check grabs the area (replaceable in tests: a window that never answers).
    internal static Func<IntPtr, Rectangle, (Bitmap? Frame, string? Why)> GrabImpl = Grab;
    public const int GrabTimeoutMs = 5000;

    /// One grab with a time limit, off the timer thread. A window that doesn't answer in time counts as a failure,
    /// and that wire isn't asked again until the stuck call has returned (whose late frame is then thrown away).
    static async Task<(Bitmap? Frame, string? Why)> GrabCapped(Wire w)
    {
        if (w.GrabPending) return (null, "the window still hasn't answered the previous check");
        w.GrabPending = true;
        var work = Task.Run(() => GrabImpl(w.Window, w.Area));
        if (await Task.WhenAny(work, Task.Delay(GrabTimeoutMs)) != work)
        {
            _ = work.ContinueWith(t => { w.GrabPending = false; if (t.Status == TaskStatus.RanToCompletion) t.Result.Frame?.Dispose(); });
            return (null, "the window didn't answer within 5 s");
        }
        w.GrabPending = false;
        try { return await work; } catch (Exception ex) { return (null, ex.Message); }
    }

    internal static void Tick()
    {
        if (Interlocked.Exchange(ref ticking, 1) == 1) return;   // never overlap checks
        try { TickAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { Paths.Log("tripwires: " + ex.Message); }
        finally { Interlocked.Exchange(ref ticking, 0); }
    }

    internal static async Task TickAsync()
    {
        foreach (var w in Armed)
        {
            string? end = null;
            // expiry and a closed window first: they never depend on the window answering
            if (DateTime.Now > w.Expires) end = $"Tripwire #{w.Id} expired after {Lifetime.TotalHours:0} h without a change: {w.Order}";
            else if (!Native.IsWindow(w.Window)) end = $"Tripwire #{w.Id}: the window \"{w.Title}\" closed before anything changed. ({w.Order})";
            else if (SecondMouse.Usable(w.Window))   // minimized: just wait
            {
                var (now, why) = await GrabCapped(w);
                using (now)
                {
                    if (why == "blank") { }                     // a cleared or repainting window: skip this check
                    else if (now == null)
                    {
                        if (++w.Failures >= MaxFailures) end = $"Tripwire #{w.Id} stopped: {why} ({MaxFailures} checks in a row), \"{w.Title}\". ({w.Order})";
                    }
                    else
                    {
                        w.Failures = 0;
                        HashSet<int>? changed = null;
                        lock (w)
                            if (Armed.Contains(w))   // not disarmed meanwhile (its baseline would be gone)
                                changed = (ScreenDiff.ChangedIndexes(w.Baseline, now, Grid) ?? new()).Where(i => !w.Mask.Contains(i)).ToHashSet();
                        if (changed == null) continue;
                        if (Confirm(w.Pending, changed))
                        {
                            w.Changed = true;
                            end = $"🔔 Tripwire #{w.Id} fired: the watched area of \"{w.Title}\" changed. {w.Order}";
                        }
                        else w.Pending = changed.Count > 0 ? changed : null;
                    }
                }
            }
            if (end != null && Disarm(w.Id) is { } gone)
            {
                try { gone.Notify?.Invoke(gone, end); } catch { }
                try { Fired?.Invoke(gone, end); } catch { }
            }
        }
    }

    /// What wakes the agent when this wire fired: only for a real change, and only when it planned something.
    public static string? WakeText(Wire w) =>
        !w.Changed || w.Then.Length == 0 ? null :
        $"[Computah] Your tripwire #{w.Id} fired: the watched area of \"{w.Title}\" changed ({w.Order}). You planned: {w.Then}\n" +
        "Look at that window first and confirm it really happened before acting. The user may be at the computer: prefer work " +
        "that doesn't need the screen, and use the mouse and keyboard only if the plan needs them.";

    /// The session's bubble closed: its wires keep watching, but no longer point at the closed window (the app still
    /// tells the tray and Telegram through Fired).
    public static void Detach(string sessionId)
    {
        foreach (var w in Armed) if (w.SessionId == sessionId) w.Notify = null;
    }

    /// Tests: forget everything.
    internal static void Reset()
    {
        lock (armed) { foreach (var w in armed) w.Baseline.Dispose(); armed.Clear(); timer?.Dispose(); timer = null; }
    }

    /// Tests: arm a wire directly (no window capture).
    internal static Wire AddForTest(Wire w)
    {
        lock (armed) armed.Add(w);
        return w;
    }
}
