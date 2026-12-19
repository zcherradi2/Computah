using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Assist;

/// A desktop app's window as a web page, so the canvas works on it as on any page: Computah serves, on the image's port,
/// a page that shows the window's live picture with a box over each of its parts (UI Automation's), marked by the
/// source place the image put on it (XAML: AutomationProperties.ItemStatus). What the user does on the page (a click,
/// keys, the wheel) reaches the app through UI Automation and window messages, never the real mouse or keyboard.
/// The window itself is kept off the screen and out of the taskbar while the canvas shows it.
public sealed class WindowBridge : IDisposable
{
    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    readonly HttpListener listener = new();
    readonly Func<int?> rootPid;          // the process the prototype started (the app is it or one it started)
    readonly Func<string?> stopped;       // why it isn't running (its last output), null while it is
    readonly object gate = new();
    IntPtr hwnd;
    readonly HashSet<IntPtr> placed = new();
    (int w, int h)? wanted;               // the page's size (device pixels): the window's client area follows it
    long frameVer, elsVer;
    byte[]? frame, shown; int frameW, frameH;   // the picture shown (PNG), its pixels
    string elsJson = "[]";
    DateTime elsAt;
    readonly Dictionary<string, AutomationElement> parts = new();
    volatile bool disposed;

    WindowBridge(int port, Func<int?> root, Func<string?>? why) { Port = port; rootPid = root; stopped = why ?? (() => null); foreign = GetForegroundWindow() is var f && !AnyApps(f) ? f : IntPtr.Zero; }

    public static WindowBridge Start(int port, Func<int?> rootPid, Func<string?>? stopped = null)
    {
        var b = new WindowBridge(port, rootPid, stopped);
        b.listener.Prefixes.Add(b.Url + "/");
        b.listener.Start();
        open[b] = 0;
        _ = Task.Run(b.Loop);
        _ = Task.Run(b.Watch);
        b.HookShows();
        return b;
    }

    public void Dispose()
    {
        disposed = true;
        open.TryRemove(this, out _);
        if (hookThread != 0) PostThreadMessage(hookThread, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
        try { listener.Stop(); listener.Close(); } catch { }
        lock (inGate) DropIn();
        // off the UI thread (a hung app's window can't freeze it), but while Computah exits, before it's gone
        if (System.Windows.Application.Current?.Dispatcher.HasShutdownStarted == true) RestorePlaced();
        else _ = Task.Run(RestorePlaced);
    }

    /// Windows it moved out of sight that outlive the canvas (a browser the app started for a link, which isn't the
    /// app's to keep): back on the taskbar, able to take the keyboard, and on the main screen at their own size.
    void RestorePlaced()
    {
        List<KeyValuePair<IntPtr, (int w, int h)>> placed;
        lock (gate) placed = natural.ToList();
        var main = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1280, 720);
        foreach (var (h, size) in placed)
        {
            try
            {
                if (!IsWindow(h)) continue;
                SetWindowLongPtr(h, -20 /*GWL_EXSTYLE*/, (IntPtr)((long)GetWindowLongPtr(h, -20) & ~0x08000000L /*WS_EX_NOACTIVATE*/));
                int w = Math.Min(size.w, main.Width), hh = Math.Min(size.h, main.Height);
                SetWindowPos(h, IntPtr.Zero, main.X + (main.Width - w) / 2, main.Y + (main.Height - hh) / 2, w, hh, 0x0010 /*NOACTIVATE*/ | 0x0004 /*NOZORDER*/ | 0x4000 /*ASYNCWINDOWPOS*/);
                Taskbar.Show(h);
            }
            catch (Exception ex) { Paths.Log("window bridge restore: " + ex.Message); }
        }
    }

    // ---------- the hook inside the app (a desktop app the canvas built: see hook\Computah.Hook.targets) ----------

    /// The secret naming the app's pipe (only an app started with it answers).
    public readonly string InToken = Guid.NewGuid().ToString("N");
    /// Computah's hook build file, when it ships with it.
    public static string? InTargets => Path.Combine(AppContext.BaseDirectory, "hook", "Computah.Hook.targets") is var t && File.Exists(t) ? t : null;
    /// What the app's build and run are given: its build compiles the hook in, its run turns it on.
    public Dictionary<string, string> InEnv() => InTargets is { } t ? new() { ["CZ_HOOK"] = InToken, ["CustomAfterMicrosoftCommonTargets"] = t } : new();

    readonly object inGate = new();
    System.IO.Pipes.NamedPipeClientStream? inPipe; StreamReader? inRead; StreamWriter? inWrite;
    uint inPid; DateTime inRetry;

    /// A question to the hook in the app that owns the window; null when it has none (or doesn't answer).
    JsonNode? AskIn(IntPtr win, JsonObject q)
    {
        GetWindowThreadProcessId(win, out var pid);
        if (pid == 0) return null;
        q["hwnd"] = (long)win;
        lock (inGate)
        {
            if (inPipe is not { IsConnected: true } || inPid != pid)
            {
                var again = inPid == pid;
                DropIn();
                inPid = pid;
                if (again && DateTime.UtcNow < inRetry) return null;
                try
                {
                    var c = new System.IO.Pipes.NamedPipeClientStream(".", $"czhook-{InToken}-{pid}", System.IO.Pipes.PipeDirection.InOut);
                    c.Connect(250);
                    inPipe = c; inRead = new StreamReader(c, new UTF8Encoding(false)); inWrite = new StreamWriter(c, new UTF8Encoding(false)) { AutoFlush = true };
                }
                catch { DropIn(); inPid = pid; inRetry = DateTime.UtcNow.AddSeconds(3); return null; }   // (none: asked again in a while)
            }
            try
            {
                inWrite!.WriteLine(q.ToJsonString());
                var line = inRead!.ReadLineAsync();
                if (!line.Wait(TimeSpan.FromSeconds(6)) || line.Result is not { } l) throw new TimeoutException();
                Diag($"in {q.ToJsonString()} -> {l}");
                return JsonNode.Parse(l);
            }
            catch (Exception ex) { Diag("in failed: " + ex.Message); DropIn(); inRetry = DateTime.UtcNow.AddSeconds(1); return null; }
        }
    }

    void DropIn()
    {
        try { inPipe?.Dispose(); } catch { }
        inPipe = null; inRead = null; inWrite = null; inPid = 0;
    }

    IntPtr InWin() { lock (gate) return hwnd; }

    // a part used by the hook in the app, there (UI Automation's patterns from outside make WPF activate its window)
    bool UseIn(AutomationElement e, string kind)
    {
        var w = InWin();
        if (w == IntPtr.Zero || Middle(e) is not { } m) return false;
        string name; try { name = e.Current.Name; } catch { return false; }
        return AskIn(w, new JsonObject { ["op"] = "use", ["key"] = kind, ["x"] = m.x, ["y"] = m.y, ["text"] = name }) is { } r && (bool?)r["ok"] == true;
    }

    static (double x, double y)? Middle(AutomationElement e)
    {
        try { var b = e.Current.BoundingRectangle; return b.IsEmpty ? null : (b.X + b.Width / 2, b.Y + b.Height / 2); } catch { return null; }
    }

    // Tab: the next (or the one before) box the user can type in, in the window's order
    void NextBox(IntPtr win, bool back)
    {
        List<string> boxes;
        lock (gate) boxes = parts.Where(kv => { try { return kv.Value.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && !((ValuePattern)vp).Current.IsReadOnly && kv.Value.Current.IsEnabled; } catch { return false; } }).Select(kv => kv.Key).ToList();
        if (boxes.Count == 0) return;
        var i = focused == null ? -1 : boxes.IndexOf(focused);
        var to = boxes[((i < 0 ? (back ? 0 : -1) : i) + (back ? -1 : 1) + boxes.Count) % boxes.Count];
        focused = to;
        AutomationElement? e; lock (gate) parts.TryGetValue(to, out e);
        if (e != null && Middle(e) is { } m) AskIn(win, new JsonObject { ["op"] = "caret", ["x"] = m.x, ["y"] = m.y, ["end"] = true });
    }

    IntPtr foreign;   // the last window in front that isn't the app's (the canvas, mostly): it gets the keyboard back
    static readonly System.Collections.Concurrent.ConcurrentDictionary<WindowBridge, byte> open = new();
    // a window of any app a canvas shows (another canvas's too): never the one the keyboard goes back to
    static bool AnyApps(IntPtr h) => open.Keys.Any(b => b.Owned(h));

    /// The app's window now (found again after a restart), or zero.
    public IntPtr Window()
    {
        lock (gate)
        {
            // the app never keeps the keyboard: a window off the screen taking the user's typing (and blinking its caret)
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != hwnd && !AnyApps(fg)) foreign = fg;
            else if (fg != IntPtr.Zero && foreign != IntPtr.Zero && IsWindow(foreign) && Owned(fg)) GiveBack(foreign);
            if (hwnd != IntPtr.Zero && IsWindow(hwnd) && IsWindowVisible(hwnd) && IsWindowEnabled(hwnd) && Owned(hwnd))
            {
                if (IsIconic(hwnd)) ShowWindow(hwnd, 4 /*SW_SHOWNOACTIVATE: back from a minimize-all*/);
                return hwnd;
            }
            hwnd = Find();
            if (hwnd != IntPtr.Zero && placed.Add(hwnd)) { Place(hwnd); ReleaseForeground(); if (foreign != IntPtr.Zero && IsWindow(foreign) && GetForegroundWindow() is var f && f != foreign && (f == hwnd || Owned(f))) GiveBack(foreign); }
            return hwnd;
        }
    }

    HashSet<int> tree = new();
    DateTime treeAt;
    bool Owned(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        if (DateTime.UtcNow - treeAt > TimeSpan.FromSeconds(2)) { tree = Descendants(rootPid()); treeAt = DateTime.UtcNow; }
        return tree.Contains((int)pid);
    }

    // the biggest visible top-level window of the app's processes (not a console, not a tool window)
    IntPtr Find()
    {
        tree = Descendants(rootPid()); treeAt = DateTime.UtcNow;
        if (tree.Count == 0) return IntPtr.Zero;
        // the biggest window the user can use: the main one, or the dialog it waits on (it's disabled meanwhile)
        IntPtr best = IntPtr.Zero; long area = 0; var bestOn = false;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (!tree.Contains((int)pid)) return true;
            var cls = new StringBuilder(64); GetClassName(h, cls, 64);
            if (cls.ToString() is "ConsoleWindowClass" or "PseudoConsoleWindow" or "IME" or "MSCTFIME UI") return true;
            if (!GetClientRect(h, out var r)) return true;
            long a = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
            var on = IsWindowEnabled(h);
            if (a >= 40 * 40 && (on && !bestOn || on == bestOn && a > area)) { area = a; best = h; bestOn = on; }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    // out of sight: behind every window, at the right edge of the rightmost screen with only its first pixel column on
    // it (its invisible resize border). Wholly off the screens, a WPF window stops painting: its picture would freeze.
    // Out of the taskbar, never active, at the page's size.
    void Place(IntPtr h)
    {
        Diag($"place {h}");
        try
        {
            var edge = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => s.Bounds.Right).First().Bounds;
            if (IsZoomed(h)) ShowWindow(h, 4 /*SW_SHOWNOACTIVATE: restored*/);
            GetWindowRect(h, out var wr);
            int w = wr.Right - wr.Left, hh = wr.Bottom - wr.Top;
            lock (gate) natural[h] = (w, hh);
            if (wanted is { } s && GetWindow(h, 4 /*GW_OWNER*/) == IntPtr.Zero) { var (fw, fh) = Frame(h); w = s.w + fw; hh = s.h + fh; }
            SetWindowPos(h, (IntPtr)1 /*HWND_BOTTOM*/, edge.Right - 1, edge.Top + 40, w, hh, 0x0010 /*NOACTIVATE*/);
            Taskbar.Hide(h);
            // never the active window (not when the window in front closes, not on a click): the keyboard stays the user's
            SetWindowLongPtr(h, -20 /*GWL_EXSTYLE*/, (IntPtr)((long)GetWindowLongPtr(h, -20) | 0x08000000 /*WS_EX_NOACTIVATE*/));
        }
        catch (Exception ex) { Paths.Log("window bridge place: " + ex.Message); }
    }

    /// Before the app starts (Computah in front): no other process may take the foreground until its window is placed
    /// (a new window would take the keyboard from the user, even for a moment). The user's own click or Alt lifts it.
    static int holdGen;
    public static void HoldForeground() => HoldForeground(TimeSpan.FromSeconds(20));
    public static void HoldForeground(TimeSpan most)
    {
        try { LockSetForegroundWindow(1); } catch { }
        var gen = Interlocked.Increment(ref holdGen);
        _ = Task.Delay(most).ContinueWith(_ => { if (Volatile.Read(ref holdGen) == gen) ReleaseForeground(); });   // (a long build: the user's own windows come forward again; a later hold keeps its own)
    }
    public static void ReleaseForeground() { try { LockSetForegroundWindow(2); } catch { } }

    // every 60 ms: the app's window placed the moment it's there; the keyboard back if the app ever takes it
    async Task Watch()
    {
        while (!disposed)
        {
            var w = IntPtr.Zero;
            try { w = Window(); } catch { }
            await Task.Delay(w != IntPtr.Zero ? 60 : 400);   // (no window yet: the show hook places it; this is the fallback)
        }
    }

    uint hookThread;
    WinEventProc? onShow;   // (kept: the hook calls it)
    // a window shown anywhere: one of the app's, placed at once (the 60 ms watch is the fallback)
    void HookShows()
    {
        var t = new Thread(() =>
        {
            hookThread = GetCurrentThreadId();
            onShow = (_, _, h, obj, _, _, _) =>
            {
                if (obj != 0 || disposed || h == IntPtr.Zero || GetAncestor(h, 2 /*GA_ROOT*/) != h) return;
                GetWindowThreadProcessId(h, out var pid);
                if (!tree.Contains((int)pid)) { if (DateTime.UtcNow - treeAt < TimeSpan.FromMilliseconds(150)) return; tree = Descendants(rootPid()); treeAt = DateTime.UtcNow; if (!tree.Contains((int)pid)) return; }
                // a popup (a combo's list, a menu): out of sight at once, never a moment on the user's screen
                var st = (long)GetWindowLongPtr(h, -16);
                if ((st & 0x80000000L) != 0 && (st & 0x00C00000L) != 0x00C00000L && h != hwnd)
                {
                    var edge = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => s.Bounds.Right).First().Bounds;
                    SetWindowPos(h, IntPtr.Zero, edge.Right - 1, edge.Top + 40, 0, 0, 0x0001 | 0x0004 | 0x0010);
                }
                try { Window(); } catch { }
            };
            var hook = SetWinEventHook(0x8002 /*EVENT_OBJECT_SHOW*/, 0x8002, IntPtr.Zero, onShow, 0, 0, 0 /*OUTOFCONTEXT*/);
            while (!disposed && GetMessage(out var m, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref m); DispatchMessage(ref m); }
            if (hook != IntPtr.Zero) UnhookWinEvent(hook);
        }) { IsBackground = true, Name = "window bridge shows" };
        t.Start();
    }

    static void GiveBack(IntPtr to)
    {
        Diag($"give back to {to}");
        try
        {
            var fg = GetForegroundWindow();
            uint theirs = GetWindowThreadProcessId(fg, out _), mine = GetCurrentThreadId();
            var joined = theirs != mine && AttachThreadInput(mine, theirs, true);
            SetForegroundWindow(to);
            if (joined) AttachThreadInput(mine, theirs, false);
        }
        catch { }
    }

    // the window's frame around its client area (borders, title bar), in device pixels
    static (int w, int h) Frame(IntPtr h)
    {
        GetWindowRect(h, out var wr); GetClientRect(h, out var cr);
        return ((wr.Right - wr.Left) - (cr.Right - cr.Left), (wr.Bottom - wr.Top) - (cr.Bottom - cr.Top));
    }

    readonly Dictionary<IntPtr, (int w, int h)> natural = new();   // each window's own size, as the app opened it
    // the window at its own size again (it stops following the page's)
    void OwnSize()
    {
        wanted = null;
        var win = Window();
        if (win == IntPtr.Zero) return;
        (int w, int h) n; lock (gate) if (!natural.TryGetValue(win, out n)) return;
        SetWindowPos(win, IntPtr.Zero, 0, 0, n.w, n.h, 0x0002 | 0x0004 | 0x0010);
        Invalidate();
    }

    void Resize(int w, int h)
    {
        if (w < 50 || h < 50 || w > 10000 || h > 10000) return;
        wanted = (w, h);
        var win = Window();
        if (win == IntPtr.Zero || GetWindow(win, 4 /*GW_OWNER*/) != IntPtr.Zero) return;
        GetClientRect(win, out var cr);
        if (cr.Right - cr.Left == w && cr.Bottom - cr.Top == h) return;
        var (fw, fh) = Frame(win);
        SetWindowPos(win, IntPtr.Zero, 0, 0, w + fw, h + fh, 0x0002 | 0x0004 | 0x0010 /*NOMOVE|NOZORDER|NOACTIVATE*/);
        Invalidate();
    }

    void Invalidate() { lock (gate) elsAt = DateTime.MinValue; }

    // ---------- its popups ----------

    readonly Dictionary<IntPtr, (int x, int y, string? owner)> popupAt = new();   // where each is drawn (x = int.MinValue: a tooltip, not drawn)
    (string? key, int x, int y, bool right, DateTime at, System.Windows.Rect? rect) lastClick;
    readonly HashSet<string> popupKeys = new();   // the parts that are a popup's

    /// The app's popups now, each with where it's drawn in the picture (client pixels, kept inside it). A new one is
    /// placed where the app meant it (under what was clicked, at a right-click) and moved out of sight; one that shows
    /// with no click before it (a tooltip) is only moved out of sight.
    List<(IntPtr h, int x, int y)> Popups(IntPtr main) { lock (gate) return PopupsLocked(main); }
    List<(IntPtr h, int x, int y)> PopupsLocked(IntPtr main)
    {
        var seen = new List<IntPtr>();
        var mainOwner = GetWindow(main, 4 /*GW_OWNER*/);
        EnumWindows((h, _) =>
        {
            if (h == main || h == mainOwner || !IsWindowVisible(h)) return true;   // (a borderless main window under its dialog: not a popup)
            GetWindowThreadProcessId(h, out var pid);
            if (!tree.Contains((int)pid)) return true;
            var st = (long)GetWindowLongPtr(h, -16 /*GWL_STYLE*/);
            if ((st & 0x80000000L) == 0 || (st & 0x00C00000L) == 0x00C00000L) return true;   // (a popup: WS_POPUP, no caption)
            seen.Add(h);
            return true;
        }, IntPtr.Zero);
        foreach (var gone in popupAt.Keys.Where(k => !seen.Contains(k)).ToList()) popupAt.Remove(gone);
        var res = new List<(IntPtr, int, int)>();
        GetClientRect(main, out var mc);
        var edge = System.Windows.Forms.Screen.AllScreens.OrderByDescending(s => s.Bounds.Right).First().Bounds;
        foreach (var p in seen)
        {
            GetWindowRect(p, out var pr);
            int pw = pr.Right - pr.Left, ph = pr.Bottom - pr.Top;
            // (one taken for a tooltip is looked at again while a click is recent: a slow machine sees a combo's list late)
            if (!popupAt.TryGetValue(p, out var at) || at.x == int.MinValue && DateTime.UtcNow - lastClick.at < TimeSpan.FromSeconds(8))
            {
                var c = lastClick;
                at = DateTime.UtcNow - c.at > TimeSpan.FromSeconds(8) ? (int.MinValue, 0, null)
                   : c.right || c.rect is not { } rc ? (c.x, c.y, c.key) : ((int)rc.X, (int)(rc.Y + rc.Height), c.key);
                if (at.x != int.MinValue) at = (Math.Clamp(at.x, 0, Math.Max(0, mc.Right - pw)), Math.Clamp(at.y, 0, Math.Max(0, mc.Bottom - ph)), at.owner);
                popupAt[p] = at;
            }
            // out of sight like the window (one pixel column on a screen: it keeps painting); the app may move it back
            if (pr.Left != edge.Right - 1) SetWindowPos(p, IntPtr.Zero, edge.Right - 1, edge.Top + 40, 0, 0, 0x0001 | 0x0004 | 0x0010 /*NOSIZE|NOZORDER|NOACTIVATE*/);
            if (at.x != int.MinValue) res.Add((p, at.x, at.y));
        }
        return res;
    }

    // ---------- the picture ----------

    /// The client area's picture (PNG), taken anew; its version moves only when its pixels changed.
    void Capture(IntPtr h)
    {
        if (!GetClientRect(h, out var cr)) return;
        int w = cr.Right - cr.Left, hh = cr.Bottom - cr.Top;
        if (w <= 0 || hh <= 0) return;
        using var bmp = new Bitmap(w, hh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            var dc = g.GetHdc();
            try { PrintWindow(h, dc, 1 | 2 /*PW_CLIENTONLY | PW_RENDERFULLCONTENT*/); } finally { g.ReleaseHdc(dc); }
            // its popups, where the app meant them
            foreach (var (p, px0, py0) in Popups(h))
            {
                if (!GetWindowRect(p, out var pr)) continue;
                int pw = pr.Right - pr.Left, ph = pr.Bottom - pr.Top;
                if (pw <= 0 || ph <= 0 || pw > 4000 || ph > 4000) continue;
                using var pb = new Bitmap(pw, ph, PixelFormat.Format32bppArgb);
                using (var pg = Graphics.FromImage(pb)) { var pdc = pg.GetHdc(); try { PrintWindow(p, pdc, 2); } finally { pg.ReleaseHdc(pdc); } }
                g.DrawImage(pb, px0, py0, pw, ph);
            }
        }
        var data = bmp.LockBits(new Rectangle(0, 0, w, hh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new byte[w * hh * 4];
        try { for (int y = 0; y < hh; y++) Marshal.Copy(data.Scan0 + y * data.Stride, px, y * w * 4, w * 4); }
        finally { bmp.UnlockBits(data); }
        if (frame != null && frameW == w && frameH == hh && shown != null)
        {
            // what changed since the picture shown: nothing, or only a caret's blink (a thin upright strip): the same picture
            int x0 = int.MaxValue, x1 = -1, y0 = int.MaxValue, y1 = -1;
            for (int i = 0; i < px.Length; i += 4)
                if (px[i] != shown[i] || px[i + 1] != shown[i + 1] || px[i + 2] != shown[i + 2])
                {
                    int x = i / 4 % w, y = i / 4 / w;
                    if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                }
            if (x1 < 0 || x1 - x0 < 3 && y1 - y0 < 80) return;
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        lock (gate) { frame = ms.ToArray(); shown = px; frameW = w; frameH = hh; frameVer++; elsAt = DateTime.MinValue; }
    }

    // ---------- its parts ----------

    static readonly CacheRequest Cache = MakeCache();
    static CacheRequest MakeCache()
    {
        var c = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.ControlViewCondition };
        foreach (var p in new AutomationProperty[] { AutomationElement.BoundingRectangleProperty, AutomationElement.NameProperty, AutomationElement.ControlTypeProperty,
                     AutomationElement.ItemStatusProperty, AutomationElement.AutomationIdProperty, AutomationElement.IsOffscreenProperty, AutomationElement.RuntimeIdProperty,
                     AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsEnabledProperty, ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty })
            c.Add(p);
        return c;
    }

    /// The window's parts: pre-order, each with its parent's index, its box (client pixels), words, kind, mark.
    void ReadParts(IntPtr h)
    {
        var origin = new POINT(); ClientToScreen(h, ref origin);
        GetClientRect(h, out var cr);
        var list = new JsonArray();
        var map = new Dictionary<string, AutomationElement>();
        AutomationElement root;
        using (Cache.Activate()) root = AutomationElement.FromHandle(h);
        int ox = origin.X, oy = origin.Y; var clip = true; string? owned = null;
        var inPopup = new HashSet<string>();
        void Walk(AutomationElement e, int parent, int depth)
        {
            if (list.Count >= 1500 || depth > 40) return;
            System.Windows.Rect r;
            try { r = (System.Windows.Rect)e.GetCachedPropertyValue(AutomationElement.BoundingRectangleProperty); } catch { return; }
            var idx = parent;
            if (!r.IsEmpty && r.Width >= 1 && r.Height >= 1 && depth > 0)
            {
                int x = (int)Math.Round(r.X) - ox, y = (int)Math.Round(r.Y) - oy;
                if (!clip || x < cr.Right && y < cr.Bottom && x + r.Width > 0 && y + r.Height > 0)
                {
                    var rid = e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty) as int[];
                    var key = rid != null ? string.Join(".", rid) : "i" + list.Count;
                    string S(AutomationProperty p) { try { return e.GetCachedPropertyValue(p, true) is string s && s != null ? s : ""; } catch { return ""; } }
                    bool B(AutomationProperty p) { try { return e.GetCachedPropertyValue(p, true) is bool b && b; } catch { return false; } }
                    var type = (e.GetCachedPropertyValue(AutomationElement.ControlTypeProperty) as ControlType)?.ProgrammaticName.Replace("ControlType.", "") ?? "";
                    var name = S(AutomationElement.NameProperty);
                    var editable = B(AutomationElement.IsValuePatternAvailableProperty) && !B(ValuePattern.IsReadOnlyProperty);
                    if (name.Length == 0 && B(AutomationElement.IsValuePatternAvailableProperty)) name = S(ValuePattern.ValueProperty);
                    var status = S(AutomationElement.ItemStatusProperty);
                    var o = new JsonObject
                    {
                        ["k"] = key, ["p"] = parent, ["x"] = x, ["y"] = y, ["w"] = (int)Math.Round(r.Width), ["h"] = (int)Math.Round(r.Height),
                        ["n"] = name.Length > 400 ? name[..400] : name, ["t"] = type,
                    };
                    if (CanvasMirror.IsXaml(status) && status.Contains(':')) o["m"] = status;
                    if (S(AutomationElement.AutomationIdProperty) is { Length: > 0 } aid) o["id"] = aid;
                    if (editable) o["ed"] = true;
                    if (!B(AutomationElement.IsEnabledProperty)) o["off"] = true;
                    idx = list.Count;
                    list.Add(o);
                    map[key] = e;
                    if (owned != null) { o["pop"] = true; inPopup.Add(key); }
                }
            }
            AutomationElementCollection kids;
            try { kids = e.CachedChildren; } catch { return; }
            foreach (AutomationElement k in kids) Walk(k, idx, depth + 1);
        }
        Walk(root, -1, 0);
        // the popups' parts, where they're drawn (over the window's)
        foreach (var (p, px0, py0) in Popups(h))
        {
            if (!GetWindowRect(p, out var pr)) continue;
            ox = pr.Left - px0; oy = pr.Top - py0; clip = false; owned = "popup";
            try { AutomationElement proot; using (Cache.Activate()) proot = AutomationElement.FromHandle(p); Walk(proot, -1, 0); } catch { }
        }
        lock (gate) { popupKeys.Clear(); foreach (var k in inPopup) popupKeys.Add(k); }
        var json = list.ToJsonString();
        lock (gate)
        {
            parts.Clear(); foreach (var kv in map) parts[kv.Key] = kv.Value;
            if (json != elsJson) { elsJson = json; elsVer++; }
            elsAt = DateTime.UtcNow;
        }
    }

    // ---------- the user's actions on the page ----------

    string? focused;   // the editable part last clicked: keys go to it

    void Act(JsonNode a)
    {
        var win = Window();
        if (win == IntPtr.Zero) return;
        var what = (string?)a["a"];
        Diag($"act {what} {(string?)a["key"]}");
        if (what == "size" && (bool?)a["own"] == true) { OwnSize(); return; }
        if (what == "size") { Resize((int?)a["w"] ?? 0, (int?)a["h"] ?? 0); return; }
        AutomationElement? part = null;
        if ((string?)a["k"] is { } k) lock (gate) parts.TryGetValue(k, out part);
        try
        {
            switch (what)
            {
                case "click":
                {
                    focused = null;
                    var k0 = (string?)a["k"];
                    bool inPop; lock (gate) inPop = k0 != null && popupKeys.Contains(k0);
                    System.Windows.Rect? rect = null;
                    try { if (part != null) { var b = part.Current.BoundingRectangle; var o0 = new POINT(); ClientToScreen(win, ref o0); if (!inPop) rect = new System.Windows.Rect(b.X - o0.X, b.Y - o0.Y, b.Width, b.Height); } } catch { }
                    lastClick = (k0, (int?)a["x"] ?? 0, (int?)a["y"] ?? 0, (bool?)a["right"] == true, DateTime.UtcNow, rect);
                    var used = false;
                    if (part != null && (bool?)a["right"] != true)
                    {
                        used = Use(part, k0, valueToo: true);
                        var up = part;
                        for (var i = 0; !used && i < 3 && (up = TreeWalker.ControlViewWalker.GetParent(up)) != null; i++) used = UseLabelOf(up);
                    }
                    // an item of a popup, read from the popup's own window, may have no pattern there (a combo's item): the
                    // same item under the control that opened it is the one that's picked
                    if (!used && inPop && part != null) used = UseAtOwner(part);
                    var onPop = inPop || OnPopup((int?)a["x"] ?? 0, (int?)a["y"] ?? 0);
                    Diag($"click {k0} part {(part == null ? "none" : part.Current.ControlType.ProgrammaticName)} inPop {inPop} onPop {onPop} used {used} lastUse {lastUse}");
                    if (!used && !onPop) Click(win, (int?)a["x"] ?? 0, (int?)a["y"] ?? 0, (bool?)a["right"] == true);
                    // a box clicked to type in: its caret where the click was (the hook in the app, when it has one)
                    if (used && focused != null && focused == k0)
                    {
                        var o = new POINT(); ClientToScreen(win, ref o);
                        if (a["x"] != null) AskIn(win, new JsonObject { ["op"] = "caret", ["x"] = o.X + ((int?)a["x"] ?? 0), ["y"] = o.Y + ((int?)a["y"] ?? 0) });
                        else if (Middle(part!) is { } mid) AskIn(win, new JsonObject { ["op"] = "caret", ["x"] = mid.x, ["y"] = mid.y, ["end"] = true });   // (no point: at its end)
                    }
                    // a pick in a combo's list or a menu closes it; a click elsewhere closes what's open; a submenu opened, the
                    // popup's own empty space or scrollbar: nothing closed
                    if (onPop ? used && lastUse != "expand" : true) CloseOpen(except: onPop ? null : k0);
                    break;
                }
                case "key" when focused != null:
                {
                    AutomationElement? f; lock (gate) parts.TryGetValue(focused, out f);
                    // the hook in the app types and presses keys there as the app's own events (Enter, Tab, arrows too)
                    if (f != null && Middle(f) is { } m
                        && AskIn(win, new JsonObject { ["op"] = "key", ["x"] = m.x, ["y"] = m.y, ["key"] = (string?)a["key"] ?? "", ["text"] = (string?)a["text"], ["shift"] = (bool?)a["shift"] == true }) is { } said
                        && (bool?)said["ok"] == true)
                    {
                        if ((string?)said["tab"] is { } dir) NextBox(win, dir == "prev");
                        break;
                    }
                    // without it: words and Backspace through UI Automation (no key messages: they'd make a WPF window
                    // the active one, which takes the user's keyboard)
                    if (f?.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) == true)
                    {
                        var v = (ValuePattern)vp; var now = v.Current.Value ?? "";
                        var key = (string?)a["key"] ?? "";
                        var next = key == "Backspace" ? (now.Length > 0 ? now[..^1] : now) : key.Length == 1 ? now + key : (string?)a["text"] is { } t ? now + t : null;
                        if (next != null && next != now) { HoldForeground(TimeSpan.FromSeconds(2)); v.SetValue(next); }
                    }
                    break;
                }
                case "wheel":
                {
                    for (var e = part; e != null; e = TreeWalker.ControlViewWalker.GetParent(e))
                        if (e.TryGetCurrentPattern(ScrollPattern.Pattern, out var sp) && ((ScrollPattern)sp).Current.VerticallyScrollable)
                        {
                            var dy = (double?)a["dy"] ?? 0;
                            // a notch (100) is three lines, as the app's own wheel; a trackpad's small steps add up
                            var n = Math.Clamp((int)Math.Round(Math.Abs(dy) / 33), 1, 30);
                            for (var i = 0; i < n; i++) ((ScrollPattern)sp).ScrollVertical(dy > 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement);
                            break;
                        }
                    break;
                }
            }
        }
        catch (Exception ex) { Paths.Log("window bridge act: " + ex.Message); }
        Invalidate();
    }

    // a part used the way UI Automation says it's used (a button pressed, a box ticked, an item picked)
    // a control the clicked words are the label of: a button pressed, a box ticked (never a row selected or an expander
    // folded: those are the app's own click, its handlers run)
    bool UseLabelOf(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { if (!UseIn(e, "invoke")) ((InvokePattern)ip).Invoke(); return true; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) { if (!UseIn(e, "toggle")) ((TogglePattern)tp).Toggle(); return true; }
        return false;
    }

    // the open combos and menus closed (but the one just clicked)
    static readonly string? DiagFile = Environment.GetEnvironmentVariable("CZ_BRIDGE_LOG");   // (tests only)
    static void Diag(string s) { if (DiagFile != null) try { File.AppendAllText(DiagFile, DateTime.Now.ToString("HH:mm:ss.fff ") + s + Environment.NewLine); } catch { } }

    void CloseOpen(string? except)
    {
        List<(IntPtr, (int, int, string? owner))> open; lock (gate) open = popupAt.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var (p, at) in open)
        {
            Diag($"close? popup {p} owner {at.owner} except {except}");
            if (at.owner == null || at.owner == except) continue;
            AutomationElement? o; lock (gate) parts.TryGetValue(at.owner, out o);
            Diag($"  owner element {(o == null ? "missing" : o.Current.ControlType.ProgrammaticName)}");
            var closed = false;
            try
            {
                var e = o;
                for (var i = 0; e != null && i < 2; i++, e = TreeWalker.ControlViewWalker.GetParent(e))
                {
                    var ct = e.Current.ControlType;
                    if (ct != ControlType.ComboBox && ct != ControlType.MenuItem && ct != ControlType.SplitButton) continue;
                    if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep)) { var x = (ExpandCollapsePattern)ep; if (x.Current.ExpandCollapseState == ExpandCollapseState.Expanded && !UseIn(e, "expand")) x.Collapse(); closed = true; }
                    break;
                }
            }
            catch { }
            // a context menu (opened on a part that isn't a combo or a menu): told to close, as a click elsewhere would
            if (!closed) PostMessage(p, 0x001F /*WM_CANCELMODE*/, IntPtr.Zero, IntPtr.Zero);
        }
    }

    bool UseAtOwner(AutomationElement item)
    {
        string name; ControlType type;
        try { name = item.Current.Name; type = item.Current.ControlType; } catch { return false; }
        if (name.Length == 0) return false;
        List<string?> owners; lock (gate) owners = popupAt.Values.Select(v => v.owner).Where(o => o != null).Distinct().ToList();
        foreach (var ok in owners)
        {
            AutomationElement? o; lock (gate) parts.TryGetValue(ok!, out o);
            if (o == null) continue;
            try
            {
                var same = o.FindFirst(TreeScope.Descendants, new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name), new PropertyCondition(AutomationElement.ControlTypeProperty, type)));
                if (same != null && Use(same, null, valueToo: false)) return true;
            }
            catch { }
        }
        return false;
    }

    // a point of the picture on a popup drawn there (its list's empty space, its scrollbar)
    bool OnPopup(int x, int y)
    {
        lock (gate)
            foreach (var (p, at) in popupAt)
            {
                if (at.x == int.MinValue || !GetWindowRect(p, out var r)) continue;
                if (x >= at.x && y >= at.y && x < at.x + (r.Right - r.Left) && y < at.y + (r.Bottom - r.Top)) return true;
            }
        return false;
    }

    [ThreadStatic] static string? lastUse;   // how the last part was used (per acting thread) (an expand inside a menu opens its submenu: the menu stays)

    bool Use(AutomationElement e, string? key, bool valueToo = true)
    {
        lastUse = "";
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { if (!UseIn(e, "invoke")) ((InvokePattern)ip).Invoke(); lastUse = "invoke"; return true; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) { if (!UseIn(e, "toggle")) ((TogglePattern)tp).Toggle(); lastUse = "toggle"; return true; }
        if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { if (!UseIn(e, "select")) ((SelectionItemPattern)sp).Select(); lastUse = "select"; return true; }
        if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep))
        {
            lastUse = "expand";
            if (UseIn(e, "expand")) return true;
            var x = (ExpandCollapsePattern)ep;
            if (x.Current.ExpandCollapseState == ExpandCollapseState.Expanded) x.Collapse(); else x.Expand();
            return true;
        }
        if (valueToo && e.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && !((ValuePattern)vp).Current.IsReadOnly)
        {
            focused = key;   // (never UIA's SetFocus: it makes the app the active window, taking the user's keyboard)
            return true;
        }
        return false;
    }

    // a click said to the window as messages (no real mouse): to the child window under the point, in its coordinates
    static void Click(IntPtr win, int x, int y, bool right)
    {
        var target = win; var pt = new POINT { X = x, Y = y };
        for (var i = 0; i < 20; i++)
        {
            var c = ChildWindowFromPointEx(target, pt, 0x0001 | 0x0004 /*SKIPINVISIBLE|SKIPTRANSPARENT*/);
            if (c == IntPtr.Zero || c == target) break;
            var s = pt; ClientToScreen(target, ref s); ScreenToClient(c, ref s);
            target = c; pt = s;
        }
        var lp = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
        PostMessage(target, 0x0200 /*WM_MOUSEMOVE*/, IntPtr.Zero, lp);
        if (right) { PostMessage(target, 0x0204, (IntPtr)2, lp); PostMessage(target, 0x0205, IntPtr.Zero, lp); }
        else { PostMessage(target, 0x0201, (IntPtr)1, lp); PostMessage(target, 0x0202, IntPtr.Zero, lp); }
    }

    // ---------- the page ----------

    async Task Loop()
    {
        while (!disposed)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync(); } catch { break; }
            _ = Task.Run(() => Serve(c));
        }
    }

    readonly SemaphoreSlim reading = new(1, 1), acting = new(1, 1);

    async Task Serve(HttpListenerContext c)
    {
        try
        {
            var path = c.Request.Url!.AbsolutePath;
            c.Response.Headers["Cache-Control"] = "no-store";
            if (path == "/ready")
            {
                var w = Window();
                if (w != IntPtr.Zero) { await reading.WaitAsync(); try { Capture(w); } finally { reading.Release(); } }
                await Send(c, w != IntPtr.Zero && frame != null ? 200 : 503, "text/plain", w != IntPtr.Zero ? "window" : "no window yet");
            }
            else if (path == "/state")
            {
                var w = Window();
                if (w != IntPtr.Zero && await reading.WaitAsync(2000))
                    try
                    {
                        Capture(w);
                        if (DateTime.UtcNow - elsAt > TimeSpan.FromMilliseconds(1200))
                        {
                            var read = Task.Run(() => ReadParts(w));
                            if (await Task.WhenAny(read, Task.Delay(4000)) != read) Paths.Log("window bridge: its parts took too long");
                        }
                    }
                    catch (Exception ex) { Paths.Log("window bridge state: " + ex.Message); }
                    finally { reading.Release(); }
                long.TryParse(c.Request.QueryString["e"], out var hadEls);
                var title = new StringBuilder(256); if (w != IntPtr.Zero) GetWindowText(w, title, 256);
                var o = new JsonObject { ["window"] = w != IntPtr.Zero, ["stopped"] = w == IntPtr.Zero ? stopped() : null, ["title"] = title.ToString(), ["frame"] = frameVer, ["w"] = frameW, ["h"] = frameH, ["ev"] = elsVer };
                string json;
                lock (gate) { if (hadEls != elsVer) o["els"] = JsonNode.Parse(elsJson); json = o.ToJsonString(); }
                await Send(c, 200, "application/json", json);
            }
            else if (path == "/frame")
            {
                byte[]? f; lock (gate) f = frame;
                if (f == null) await Send(c, 404, "text/plain", "no picture yet");
                else { c.Response.ContentType = "image/png"; c.Response.ContentLength64 = f.Length; await c.Response.OutputStream.WriteAsync(f); c.Response.Close(); }
            }
            else if (path == "/act" && c.Request.HttpMethod == "POST")
            {
                using var r = new StreamReader(c.Request.InputStream, Encoding.UTF8);
                var body = JsonNode.Parse(await r.ReadToEndAsync());
                if (body != null) { await acting.WaitAsync(); try { await Task.WhenAny(Task.Run(() => Act(body)), Task.Delay(6000)); } finally { acting.Release(); } }   // (an app that hangs doesn't hold every later action)
                await Send(c, 200, "text/plain", "ok");
            }
            else if (path == "/" || path == "/index.html") await Send(c, 200, "text/html; charset=utf-8", Page);
            else await Send(c, 404, "text/plain", "not here");
        }
        catch { try { c.Response.Abort(); } catch { } }
    }

    static async Task Send(HttpListenerContext c, int code, string type, string text)
    {
        var b = Encoding.UTF8.GetBytes(text);
        c.Response.StatusCode = code; c.Response.ContentType = type; c.Response.ContentLength64 = b.Length;
        await c.Response.OutputStream.WriteAsync(b);
        c.Response.Close();
    }

    /// The page: the window's picture, its parts as boxes over it (marked: the canvas's elements), what's done on it
    /// sent to the app.
    internal const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><title>App window</title><style>
        html,body{margin:0;height:100%;overflow:hidden;background:#1C1D24;user-select:none}
        .czw::selection{background:transparent}
        .czw[contenteditable]{user-select:text}
        .czw[contenteditable]::selection{background:#5CE1FF55}
        #czf{position:absolute;left:0;top:0;user-select:none;-webkit-user-drag:none;pointer-events:none}
        #czr{position:absolute;left:0;top:0;width:0;height:0}
        .czw{position:absolute;box-sizing:border-box;color:transparent;font:12px "Segoe UI",sans-serif;white-space:pre;overflow:visible}
        .czw[contenteditable],.czw[data-cz-pending]{color:#111;background:rgba(255,255,255,.94);outline:1px solid #5CE1FF}
        #czwait{position:fixed;inset:0;display:none;place-items:center;color:#9CA3AF;font:14px "Segoe UI",sans-serif;pointer-events:none;padding:40px;text-align:center;white-space:pre-wrap}
        #czstop{position:fixed;left:50%;top:50%;transform:translate(-50%,-50%);display:none;max-width:560px;padding:18px 22px;border-radius:10px;background:#111318ee;color:#E5E7EB;font:14px "Segoe UI",sans-serif;line-height:1.5;box-shadow:0 8px 30px #0008}
        #czstop b{display:block;margin-bottom:4px}#czstop small{color:#9CA3AF}#czstop button{margin:12px 8px 0 0;font:600 13px "Segoe UI",sans-serif;border:0;border-radius:6px;padding:7px 14px;background:#4F46E5;color:#fff;cursor:pointer}#czstop button.no{background:#374151}
        </style></head><body><img id="czf" alt=""><div id="czr"></div><div id="czwait">Waiting for the app's window…</div>
        <div id="czstop"><b>The app stopped</b><span id="czstopwhy"></span><br><small><a href="#" style="color:#A5B4FC" onclick="chrome.webview.postMessage(JSON.stringify({t:'stage',do:'showServer'}));return false">See why</a> (its full output)</small><br>
        <span id="czstopdo"><button onclick="czStop('fixBuild','The agent is fixing it…')">Ask the agent to fix it</button><button class="no" onclick="czStop('undoLast','Taking back the last change…')">Take back the last change</button><button class="no" onclick="czStop('restartApp','Starting it again…')">Start it again</button></span></div>
        <script>function czStop(what, said) { chrome.webview.postMessage(JSON.stringify({ t: 'stage', do: what })); const d = document.getElementById('czstopdo'); d.textContent = said; setTimeout(() => { d.innerHTML = d.dataset.was; }, 20000); }
        addEventListener('DOMContentLoaded', () => { const d = document.getElementById('czstopdo'); d.dataset.was = d.innerHTML; });</script>
        <script>
        (() => {
          const img = document.getElementById('czf'), root = document.getElementById('czr'), wait = document.getElementById('czwait'), stop = document.getElementById('czstop'), stopWhy = document.getElementById('czstopwhy');
          const nodes = new Map();
          let frame = -1, els = -1, busy = false, editing = null;
          const R = () => window.devicePixelRatio || 1;
          let line = Promise.resolve();   // (one at a time, in order: typed letters never cross)
          const act = o => line = line.then(() => fetch('/act', { method: 'POST', body: JSON.stringify(o) })).then(() => { setTimeout(tick, 120); }, () => {});
          function draw(list) {
            const keep = new Set(list.map(e => e.k));
            for (const [k, d] of nodes) if (!keep.has(k) && !d.hasAttribute('data-cz-pending')) {
              d.querySelectorAll(':scope > .czw').forEach(c => root.appendChild(c)); d.remove(); nodes.delete(k);
            }
            const at = [], r = R();
            list.forEach((e, i) => {
              let d = nodes.get(e.k);
              if (!d) { d = document.createElement('div'); d.className = 'czw'; d.dataset.czk = e.k; d.appendChild(document.createTextNode('')); nodes.set(e.k, d); }
              at[i] = d;
              const par = e.p >= 0 ? at[e.p] : root, pe = e.p >= 0 ? list[e.p] : { x: 0, y: 0 };
              if (d.parentNode !== par) par.appendChild(d);
              const s = d.style;
              s.left = (e.x - pe.x) / r + 'px'; s.top = (e.y - pe.y) / r + 'px'; s.width = e.w / r + 'px'; s.height = e.h / r + 'px';
              s.fontSize = Math.max(9, Math.min(18, e.h / r * 0.55)) + 'px'; s.lineHeight = e.h / r + 'px';
              if (e.m) d.setAttribute('data-cz-src', e.m); else d.removeAttribute('data-cz-src');
              d.dataset.czRole = e.t; if (e.id) d.dataset.czName = e.id; else delete d.dataset.czName;
              if (e.ed) d.dataset.czEdit = '1'; else delete d.dataset.czEdit;
              const busy = d.isContentEditable || d.closest('[data-cz-pending]');
              if (!busy) {
                const t = e.n || '';
                if (d.firstChild && d.firstChild.nodeType === 3) { if (d.firstChild.textContent !== t) d.firstChild.textContent = t; }
                else d.insertBefore(document.createTextNode(t), d.firstChild);
              }
            });
          }
          async function tick() {
            if (busy) return; busy = true;
            try {
              const s = await (await fetch('/state?e=' + els, { cache: 'no-store' })).json();
              wait.style.display = s.window ? 'none' : 'grid';
              wait.textContent = s.window ? '' : s.stopped ? '' : "Waiting for the app's window…";
              const showStop = !s.window && s.stopped && !/^Starting it again/.test(s.stopped);
              if (showStop && (stop.style.display !== 'block' || stopWhy.textContent !== s.stopped)) { const d = document.getElementById('czstopdo'); if (d.dataset.was) d.innerHTML = d.dataset.was; }
              stop.style.display = showStop ? 'block' : 'none';
              if (!s.window && s.stopped) { if (/^Starting it again/.test(s.stopped)) wait.textContent = s.stopped; else stopWhy.textContent = s.stopped; }
              if (s.title) document.title = s.title;
              if (s.window && s.frame !== frame && s.w > 0) {
                const n = new Image(); n.src = '/frame?v=' + s.frame;
                await n.decode().catch(() => {});
                img.src = n.src; img.style.width = s.w / R() + 'px'; img.style.height = s.h / R() + 'px'; frame = s.frame;
              }
              if (s.els) { draw(s.els); els = s.ev; }
            } catch { }
            busy = false;
          }
          setInterval(tick, 300); tick();
          // the window fills the canvas, or keeps its own size: the user's choice (the canvas's menu), kept for next time
          let fit = localStorage.getItem('czFit') !== '0';
          const size = () => act(fit ? { a: 'size', w: Math.round(innerWidth * R()), h: Math.round(innerHeight * R()) } : { a: 'size', own: true });
          window.__czFit = on => { fit = on === undefined ? !fit : !!on; localStorage.setItem('czFit', fit ? '1' : '0'); size(); return fit; };
          window.__czFits = () => fit;
          let sz; addEventListener('resize', () => { if (!fit) return; clearTimeout(sz); sz = setTimeout(size, 250); }); size();
          const xy = ev => { const b = img.getBoundingClientRect(); return { x: Math.round((ev.clientX - b.left) * R()), y: Math.round((ev.clientY - b.top) * R()) }; };
          const part = ev => ev.target && ev.target.closest ? ev.target.closest('.czw') : null;
          // what the canvas doesn't take for itself (it stops what's its own) is the app's
          document.addEventListener('click', ev => { if (ev.defaultPrevented) return; const d = part(ev); editing = d && d.dataset.czEdit ? d : null; act({ a: 'click', k: d && d.dataset.czk, ...xy(ev) }); });
          document.addEventListener('contextmenu', ev => { if (ev.defaultPrevented) return; const d = part(ev); act({ a: 'click', right: true, k: d && d.dataset.czk, ...xy(ev) }); });
          let wheel = 0, wheelAt = null;
          document.addEventListener('wheel', ev => {
            if (ev.defaultPrevented) return;
            wheel += ev.deltaY; const d = part(ev); if (d) wheelAt = d;
            if (Math.abs(wheel) < 33) return;
            const dy = wheel; wheel = 0; act({ a: 'wheel', k: wheelAt && wheelAt.dataset.czk, dy });
          }, { passive: true });
          document.addEventListener('keydown', ev => {
            if (ev.defaultPrevented || ev.ctrlKey || ev.metaKey || ev.altKey || !editing || document.activeElement && document.activeElement.isContentEditable) return;
            if (ev.key.length === 1 || ['Backspace', 'Enter', 'Tab', 'Delete', 'ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End'].includes(ev.key)) { ev.preventDefault(); act({ a: 'key', key: ev.key, shift: ev.shiftKey }); }
          });
          document.addEventListener('paste', ev => { if (!editing || ev.defaultPrevented) return; const t = ev.clipboardData && ev.clipboardData.getData('text'); if (t) { ev.preventDefault(); act({ a: 'key', key: '', text: t }); } });
        })();
        </script></body></html>
        """;

    // ---------- the processes it started ----------

    /// The process and every process under it.
    static HashSet<int> Descendants(int? root)
    {
        var set = new HashSet<int>();
        if (root is not int r) return set;
        var children = new Dictionary<int, List<int>>();
        var snap = CreateToolhelp32Snapshot(2 /*TH32CS_SNAPPROCESS*/, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return set;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (var ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
            {
                if (!children.TryGetValue((int)e.th32ParentProcessID, out var l)) children[(int)e.th32ParentProcessID] = l = new();
                l.Add((int)e.th32ProcessID);
            }
        }
        finally { CloseHandle(snap); }
        var q = new Queue<int>(); q.Enqueue(r); set.Add(r);
        while (q.Count > 0)
            if (children.TryGetValue(q.Dequeue(), out var l))
                foreach (var c in l) if (set.Add(c)) q.Enqueue(c);
        return set;
    }

    // ---------- Windows ----------

    static class Taskbar
    {
        [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ITaskbarList { void HrInit(); void AddTab(IntPtr h); void DeleteTab(IntPtr h); void ActivateTab(IntPtr h); void SetActiveAlt(IntPtr h); }
        public static void Hide(IntPtr h) => Do(h, show: false);
        public static void Show(IntPtr h) => Do(h, show: true);

        static void Do(IntPtr h, bool show)
        {
            var t = new Thread(() =>
            {
                try
                {
                    var tl = (ITaskbarList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"))!)!;
                    tl.HrInit();
                    if (show) tl.AddTab(h); else tl.DeleteTab(h);
                }
                catch (Exception ex) { Paths.Log("window bridge taskbar: " + ex.Message); }
            });
            t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); t.Join(3000);
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr h, POINT p, uint flags);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc f, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool LockSetForegroundWindow(uint code);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32First(IntPtr s, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(IntPtr s, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
