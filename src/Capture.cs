using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using WF = System.Windows.Forms;

namespace Assist;

public sealed class CapturedContext
{
    public DateTime Time;
    /// ActionRunner.InputEpoch when this capture began: another session's input since makes it stale.
    public long InputEpoch = ActionRunner.InputEpoch;
    public int CursorX, CursorY;                 // physical screen pixels
    public Rectangle Monitor;
    public string WindowTitle = "", ProcessName = "", ProcessPath = "";
    public int ProcessId;
    public IntPtr ForegroundHwnd;

    public string ScreenshotPath = "";
    public string FullJpeg = ""; public int FullW, FullH, FullCursorX, FullCursorY;
    public string? CropJpeg; public int CropW, CropH, CropCursorX, CropCursorY, CropX, CropY; // CropX/Y: origin within the monitor

    public string? SelectedText, ClipboardText, ClipboardImageJpeg;
    public List<string> ClipboardFiles = new();

    // The user can remove attachments before sending.
    public bool IncludeScreen = true, IncludeSelection = true, IncludeClipboard = true;

    /// The focused control at capture time was a terminal, also one inside an editor (typing there runs commands).
    public bool FocusedTerminal;

    /// Private apps (PrivateApps.cs) greyed out in this screenshot, and whether the window read for elements and the
    /// selection was one (then neither was read).
    public List<string> PrivateShown = new();
    public bool FocusPrivate;

    /// The screen wasn't sent (chip removed, or the capture was replaced): don't keep its full-size PNG.
    public volatile bool ScreenshotDiscarded;
    public void DiscardScreenshot()
    {
        ScreenshotDiscarded = true;
        DropFrame();
        try { if (File.Exists(ScreenshotPath)) File.Delete(ScreenshotPath); } catch { }
    }

    /// perfect | blurry | narrow | none (settings.sight at capture time).
    public string Sight = "perfect";

    /// Changes only (ScreenDiff): this capture's full-resolution frame (to compare the next one with), and what changed
    /// since the previous one: nothing (NoChange) or these areas (physical pixels relative to the monitor).
    public Bitmap? Frame;
    public bool NoChange;
    public List<Rectangle>? Regions;
    public List<string>? RegionJpegs;
    public string? OverviewJpeg;   // a 320-pixel overview of the whole screen, for orientation (Image 1)
    public int DiffChain, Grid;
    public bool ChangesOnly => NoChange || Regions != null;
    volatile bool frameDropped;
    public bool FrameDropped => frameDropped;
    /// Frees the frame, and makes sure one still being encoded is never kept (it's set only after the PNG is saved).
    public void DropFrame() { frameDropped = true; var f = Frame; Frame = null; if (f != null) lock (f) f.Dispose(); }
    /// Second mouse: the agent's window, behind the user's, shown and scanned as if in front (0: none).
    public IntPtr WorkWindow;
    public bool WorkWindowNotPainted;

    /// False when the capture shows a monitor the pointer isn't on (after actions, or look monitor="N").
    public bool PointerOnMonitor = true;
    /// Monitors, the pointer's and focused window's monitor, windows per monitor (null with a single monitor).
    public string? MonitorsText;

    public bool HasClipboard => ClipboardText != null || ClipboardImageJpeg != null || ClipboardFiles.Count > 0;

    /// The focused window's buttons, links, fields... (Windows accessibility), scanned in the background while capturing.
    public Task<UiMap?>? ElementsTask;
    public UiMap? Elements => ElementsTask is { IsCompletedSuccessfully: true } t ? t.Result : null;

    /// Waits a little for the element scan when it is still running (used before sending).
    public async Task WaitForElements(int ms)
    {
        if (ElementsTask is { IsCompleted: false } t) await Task.WhenAny(t, Task.Delay(ms));
    }

    public List<object> ImageBlocks()
    {
        var list = new List<object>();
        if (IncludeScreen && ChangesOnly)
        {
            if (OverviewJpeg != null && Regions != null) list.Add(Img.Block(OverviewJpeg));
            foreach (var j in RegionJpegs ?? new()) list.Add(Img.Block(j));
            return list;
        }
        if (IncludeScreen && Sight is "perfect" or "blurry")
        {
            list.Add(Img.Block(FullJpeg));
            if (CropJpeg != null) list.Add(Img.Block(CropJpeg));
        }
        else if (IncludeScreen && Sight == "narrow" && CropJpeg != null) list.Add(Img.Block(CropJpeg));
        if (IncludeClipboard && ClipboardImageJpeg != null) list.Add(Img.Block(ClipboardImageJpeg));
        return list;
    }

    public string ContextText()
    {
        var sb = new StringBuilder();
        int n = 1;
        sb.AppendLine($"[New desktop context captured with the hotkey at {Time:yyyy-MM-dd HH:mm:ss}]");
        sb.AppendLine("Focused app at capture time:");
        sb.AppendLine($"  Id: {ProcessId}");
        sb.AppendLine($"  ProcessName: {ProcessName}");
        sb.AppendLine($"  WindowTitle: {WindowTitle}");
        sb.AppendLine($"  Path: {(ProcessPath.Length > 0 ? ProcessPath : "unknown")}");
        if (PointerOnMonitor)
            sb.AppendLine($"Mouse pointer: ({CursorX - Monitor.X}, {CursorY - Monitor.Y}) on a {Monitor.Width}x{Monitor.Height} monitor " +
                          $"(monitor origin {Monitor.X}, {Monitor.Y} in virtual-screen coordinates).");
        else
            sb.AppendLine($"This capture shows a {Monitor.Width}x{Monitor.Height} monitor (origin {Monitor.X}, {Monitor.Y} in virtual-screen " +
                          "coordinates). The mouse pointer is on another monitor, so it is not in this capture.");
        if (MonitorsText != null) sb.AppendLine(MonitorsText);
        if (WorkWindow != IntPtr.Zero)
            sb.AppendLine($"SECOND MOUSE: the user is working in another window; your window \"{Native.WindowTitle(WorkWindow)}\" is behind it" +
                          (WorkWindowNotPainted ? " and couldn't be drawn into this screenshot: rely on the element list (it lists your window)."
                                                : ", drawn into the screenshot where it is, and its elements are listed. Aim with element=\"N\" so your steps run in the background."));
        double s = (double)FullW / Math.Max(1, Monitor.Width);
        if (IncludeScreen && NoChange)
            sb.AppendLine($"SIGHT: {Sight}, changes only. No change detected since your previous screenshot (compared in a {Grid}x{Grid} grid; " +
                          "very small changes can be missed: <action type=\"look\" force=\"true\"/> to be sure). " +
                          $"Screen space is still {FullW}x{FullH}.");
        else if (IncludeScreen && Regions != null)
        {
            sb.AppendLine($"SIGHT: {Sight}, changes only. The screen is your previous screenshot EXCEPT these areas (compared in a {Grid}x{Grid} grid), " +
                          $"each sent at full resolution. Screen space is still {FullW}x{FullH}. Image 1 is only a small overview of the whole screen (don't aim at it):");
            for (int i = 0; i < Regions.Count; i++)
            {
                var r = Regions[i];
                sb.AppendLine($"Image {i + 2}: screen-space box ({(int)(r.X * s)},{(int)(r.Y * s)})-({(int)(r.Right * s)},{(int)(r.Bottom * s)}), " +
                              $"{r.Width}x{r.Height} pixels" + (r.Contains(CursorX - Monitor.X, CursorY - Monitor.Y) ? ", pointer inside (red circle)" : "") + ".");
            }
            sb.AppendLine("Aim with element=\"N\", or image=\"K\" (K = 2, 3…) with pixel coordinates inside Image K. For a whole new screenshot: <action type=\"look\" force=\"true\"/>.");
            n = Regions.Count + 2;   // a clipboard image comes after the overview and the areas
        }
        if (IncludeScreen && ChangesOnly) { }
        else if (IncludeScreen && Sight == "perfect")
        {
            sb.AppendLine($"SIGHT: perfect (whole screen). Screen space = Image 1 = {FullW}x{FullH}.");
            sb.AppendLine($"Image {n++}: the whole monitor scaled to {FullW}x{FullH}" +
                          (PointerOnMonitor ? $"; pointer at ({FullCursorX}, {FullCursorY}), marked with a red circle." : "."));
            if (CropJpeg != null)
                sb.AppendLine(PointerOnMonitor
                    ? $"Image {n++}: full-resolution {CropW}x{CropH} crop around the pointer; pointer at ({CropCursorX}, {CropCursorY}), red circle."
                    : $"Image {n++}: full-resolution {CropW}x{CropH} crop around the focused window's centre.");
        }
        else if (IncludeScreen && Sight == "blurry")
        {
            sb.AppendLine($"SIGHT: blurry. Screen space = Image 1 = {FullW}x{FullH}: the whole monitor at low resolution, for the layout " +
                          "(small text is unreadable in it; read names from the element list).");
            sb.AppendLine($"Image {n++}: the whole monitor at {FullW}x{FullH}" + (PointerOnMonitor ? $"; pointer at ({FullCursorX}, {FullCursorY}), red circle." : "."));
            if (CropJpeg != null)
            {
                int x0 = (int)(CropX * s), y0 = (int)(CropY * s), x1 = (int)((CropX + CropW) * s), y1 = (int)((CropY + CropH) * s);
                sb.AppendLine($"Image {n++}: a SHARP full-resolution {CropW}x{CropH} view of screen-space box ({x0},{y0})-({x1},{y1})" +
                              (CropCursorX >= 0 && CropCursorX < CropW && CropCursorY >= 0 && CropCursorY < CropH ? $"; pointer at ({CropCursorX}, {CropCursorY}), red circle." : "."));
            }
            sb.AppendLine("Aim with element=\"N\" (exact), or image=\"2\" with pixels in the sharp view; plain x/y on the blurry Image 1 are rough. " +
                          "To see another area sharply, end with <action type=\"look\" element=\"N\"/> or <action type=\"look\" x=\"...\" y=\"...\"/> (screen space).");
        }
        else if (IncludeScreen && Sight == "narrow" && CropJpeg != null)
        {
            int x0 = (int)(CropX * s), y0 = (int)(CropY * s), x1 = (int)((CropX + CropW) * s), y1 = (int)((CropY + CropH) * s);
            n = 3;   // the view is aimed at as image="2": a clipboard image after it is Image 3
            sb.AppendLine($"SIGHT: narrow. You see only one image: a full-resolution {CropW}x{CropH} view of part of the screen. " +
                          $"Screen space (used by the element list and by plain x/y) is {FullW}x{FullH}; this view covers screen-space box ({x0},{y0})-({x1},{y1}).");
            sb.AppendLine("To aim at something you see in the view, use image=\"2\" with pixel coordinates in the view (or element=\"N\"). " +
                          "To see another area, end with <action type=\"look\" element=\"N\"/> or <action type=\"look\" x=\"...\" y=\"...\"/> (screen space): the next view is centred there.");
            if (CropCursorX >= 0 && CropCursorX < CropW && CropCursorY >= 0 && CropCursorY < CropH)
                sb.AppendLine($"The pointer is in the view at ({CropCursorX}, {CropCursorY}), red circle.");
        }
        else if (IncludeScreen && Sight == "none")
        {
            sb.AppendLine($"SIGHT: none. No image is shared: rely on the element list. Screen space is {FullW}x{FullH}; " +
                          $"pointer at ({FullCursorX}, {FullCursorY}). Aim with element=\"N\"; plain x/y are screen-space guesses.");
        }

        var withheld = new List<string>();
        if (!IncludeScreen) withheld.Add("screenshot");
        if (!IncludeSelection && SelectedText != null) withheld.Add("selected text");
        if (!IncludeClipboard && HasClipboard) withheld.Add("clipboard");
        if (withheld.Count > 0)
            sb.AppendLine($"The user chose NOT to share: {string.Join(", ", withheld)}. Do not try to obtain it any other way.");
        if (PrivateShown.Count > 0 || FocusPrivate)
            sb.AppendLine($"Private apps ({string.Join(", ", PrivateShown.DefaultIfEmpty(ProcessName))}) are greyed out and not shared" +
                          (FocusPrivate ? "; the focused one's elements and selection weren't read" : "") +
                          ". Don't try to see, read or act on them any other way; ask the user if you need something from them."); 

        bool sel = IncludeSelection && SelectedText != null;
        bool clip = IncludeClipboard;
        bool sameAsClip = sel && clip && SelectedText == ClipboardText;
        if (sel)
            sb.AppendLine("Selected text (grabbed with Ctrl+C; some editors copy the current line when nothing is selected):")
              .AppendLine("<<<").AppendLine(Trunc(SelectedText!)).AppendLine(">>>");

        if (clip)
        {
            if (sameAsClip) sb.AppendLine("Clipboard text: same as the selected text.");
            else if (ClipboardText != null)
                sb.AppendLine("Clipboard text:").AppendLine("<<<").AppendLine(Trunc(ClipboardText)).AppendLine(">>>");
            if (ClipboardImageJpeg != null) sb.AppendLine($"Clipboard image: attached as Image {n++}.");
            if (ClipboardFiles.Count > 0) sb.AppendLine("Clipboard files: " + string.Join(", ", ClipboardFiles.Take(30)));
        }
        return sb.ToString().TrimEnd();
    }

    static string Trunc(string s, int max = 15000) => s.Length <= max ? s : s[..max] + $"\n…[truncated, {s.Length - max} more chars]";
}

static class ContextCapture
{
    /// Editors and IDEs with a built-in terminal.
    internal static readonly HashSet<string> Editors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code", "Code - Insiders", "Cursor", "Windsurf", "devenv", "idea64", "pycharm64", "rider64", "webstorm64",
        "clion64", "goland64", "phpstorm64", "rubymine64", "datagrip64", "studio64", "zed", "sublime_text", "fleet",
    };

    internal static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wezterm-gui", "alacritty",
        "mintty", "kitty", "Hyper", "Tabby", "wsl", "bash", "ubuntu", "putty", "kitty", "warp", "ConEmu64", "ConEmu",
        // remote machines and VMs: Ctrl+C and typing go to another computer's programs
        "mstsc", "vmconnect", "VirtualBoxVM", "vmware", "vmware-vmx", "MobaXterm", "Termius", "ssh", "msrdc",
    };

    /// focus: where a narrow view should be centred (physical screen pixels); default: the pointer.
    /// monitor: which monitor to capture; default: the one under the pointer.
    /// workWindow (second mouse): the window the agent works in; when it's behind the user's, it is painted over the
    /// screenshot where it is and its elements are listed, so the agent sees its window without taking the screen.
    /// previous (changes only, settings.screenGrid): the last screenshot this conversation got; when the new one can be
    /// compared with it, only the changed areas are sent (ScreenDiff).
    /// Waits until the screen stops changing after actions: two grabs 60 ms apart that look the same on the 8×8 grid,
    /// at least `minMs` (window animations), at most `maxMs`. Returns how long it waited.
    public static async Task<int> SettleAsync(Rectangle monitor, int minMs = 150, int maxMs = 450)
    {
        var sw = Stopwatch.StartNew();
        await Task.Delay(minMs);
        Bitmap? before = null;
        try
        {
            // each round is a small grab + compare (~10 ms) and 60 ms: stop early enough not to overshoot the cap
            while (sw.ElapsedMilliseconds + 80 < maxMs)
            {
                var now = await Task.Run(() => GrabSmall(monitor));
                if (before != null && ScreenDiff.ChangedCells(before, now, 8) is { Count: 0 }) { now.Dispose(); break; }
                before?.Dispose();
                before = now;
                await Task.Delay(60);
            }
        }
        catch (Exception ex) { Paths.Log("settle: " + ex.Message); }
        finally { before?.Dispose(); }
        return (int)sw.ElapsedMilliseconds;
    }

    /// The monitor at a quarter of its size, straight from the screen (StretchBlt): enough to see whether things still
    /// move, cheap even at 4K.
    static Bitmap GrabSmall(Rectangle m)
    {
        int w = Math.Max(1, m.Width / 4), h = Math.Max(1, m.Height / 4);
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bits = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bits);
        try
        {
            SetStretchBltMode(mem, 3 /* COLORONCOLOR */);
            StretchBlt(mem, 0, 0, w, h, screen, m.X, m.Y, m.Width, m.Height, 0x00CC0020 /* SRCCOPY */);
            SelectObject(mem, old);
            return Image.FromHbitmap(bits);
        }
        finally
        {
            DeleteObject(bits);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);

    public static async Task<CapturedContext> CaptureAsync(Settings s, Point? focus = null, Rectangle? monitor = null, IntPtr workWindow = default,
                                                          CapturedContext? previous = null)
    {
        var c = new CapturedContext { Time = DateTime.Now, Sight = s.SightMode };
        Native.GetCursorPos(out var pt);
        c.CursorX = pt.X; c.CursorY = pt.Y;

        var fg = Native.GetForegroundWindow();
        c.WindowTitle = Native.WindowTitle(fg);
        Native.GetWindowThreadProcessId(fg, out uint pid);
        c.ProcessId = (int)pid;
        try { c.ProcessName = Process.GetProcessById((int)pid).ProcessName; } catch { c.ProcessName = "unknown"; }
        try { c.ProcessPath = Native.ProcessPath(pid) ?? ""; } catch { }

        // 1) Screenshot of the chosen monitor (grabbed first, before anything changes).
        c.Monitor = monitor ?? WF.Screen.FromPoint(new Point(pt.X, pt.Y)).Bounds;
        // The element list comes from the focused window, or, when that is on another monitor, the front-most window here.
        var scan = fg;
        Rectangle? scanRect = null;
        if (Monitors.MonitorOf(fg) != c.Monitor && Monitors.Windows().FirstOrDefault(w => Monitors.Get(w.Monitor) == c.Monitor) is { } here)
        {
            scan = here.Handle;
            scanRect = here.Rect;
        }
        bool behind = s.SecondMouse && workWindow != fg && SecondMouse.Usable(workWindow) && Monitors.MonitorOf(workWindow) == c.Monitor
                      && !PrivateApps.IsPrivate(workWindow, s);   // never painted in front of what covers it
        if (behind)
        {
            Native.GetWindowThreadProcessId(workWindow, out var wpid);
            if (wpid == (uint)Environment.ProcessId) behind = false;
            else { scan = workWindow; scanRect = Monitors.Bounds(workWindow); c.WorkWindow = workWindow; }
        }
        // a private app in front: its elements (and selected text) are never read
        c.FocusPrivate = PrivateApps.IsPrivate(c.ProcessName, s) || PrivateApps.IsPrivate(scan, s);
        c.ElementsTask = c.FocusPrivate ? Task.FromResult<UiMap?>(null) : UiElements.ScanAsync(scan, c.Monitor); // runs alongside the screenshot
        var terminalCheck = Task.Run(FocusedIsTerminal);       // is the focused control a terminal (VS Code, JetBrains...)?
        bool pointerHere = c.Monitor.Contains(pt.X, pt.Y);
        if (focus == null && !pointerHere) // narrow view: centre on the window instead of a pointer that isn't here
        {
            var r = scanRect ?? Monitors.Bounds(fg);
            focus = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        }
        c.PointerOnMonitor = pointerHere;
        c.MonitorsText = Monitors.Describe(c.Monitor, fg, new Point(pt.X, pt.Y));
        var bmp = await OwnWindows.GrabAsync(() =>
        {
            var b = new Bitmap(c.Monitor.Width, c.Monitor.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(b))
                g.CopyFromScreen(c.Monitor.X, c.Monitor.Y, 0, 0, c.Monitor.Size, CopyPixelOperation.SourceCopy);
            if (behind && !SecondMouse.PaintOver(b, c.Monitor, workWindow)) c.WorkWindowNotPainted = true;
            c.PrivateShown = PrivateApps.Mask(b, c.Monitor.Location, s);   // before anything is encoded, saved, compared or cropped
            return b;
        });

        Directory.CreateDirectory(Paths.Screenshots);
        c.ScreenshotPath = Path.Combine(Paths.Screenshots, $"{c.Time:yyyy-MM-dd_HH-mm-ss-fff}.png");
        int mx = pt.X - c.Monitor.X, my = pt.Y - c.Monitor.Y;

        var encoded = new TaskCompletionSource();
        _ = Task.Run(() =>
        {
            try
            {
                // blurry: the whole screen at a third of the size (layout only; ~300 tokens instead of ~1,600) with a
                // smaller sharp crop. Screen space is that small image: element positions and x/y use it, and Computah
                // maps them back to real pixels as for any scaled screenshot.
                bool blurry = c.Sight == "blurry";
                (c.FullJpeg, c.FullW, c.FullH, double sc) = Img.ScaledJpeg(bmp, blurry ? 640 : 1568, blurry ? 260_000 : 1_250_000,
                    (g, scale) => Img.Marker(g, (float)(mx * scale), (float)(my * scale), blurry ? 7 : 13));
                c.FullCursorX = (int)(mx * sc); c.FullCursorY = (int)(my * sc);
                c.Grid = s.ScreenGrid;

                // changes only: compare with the previous screenshot of this conversation, cell by cell
                if (previous?.Frame is { } before && s.ScreenGrid > 0 && c.Sight is "perfect" or "blurry" && previous.Sight == c.Sight
                    && previous.Monitor == c.Monitor && previous.DiffChain < ScreenDiff.MaxChain && DateTime.Now - previous.Time < TimeSpan.FromMinutes(3))
                {
                    List<Rectangle>? cells;
                    lock (before) cells = ReferenceEquals(previous.Frame, before) ? ScreenDiff.ChangedCells(before, bmp, s.ScreenGrid) : null; // freed meanwhile: no diff
                    if (cells != null)
                    {
                        var regions = ScreenDiff.Merge(cells);
                        double share = regions.Sum(r => (double)r.Width * r.Height) / ((double)bmp.Width * bmp.Height);
                        if (cells.Count == 0) { c.NoChange = true; c.DiffChain = previous.DiffChain + 1; }
                        else if (share <= ScreenDiff.MaxChangedShare && regions.All(r => r.Width <= 1568 && r.Height <= 1568)
                                 && ScreenDiff.RegionTokens(regions) < 0.8 * ScreenDiff.FullTokens(bmp.Width, bmp.Height, blurry))
                        {
                            c.Regions = regions;
                            c.RegionJpegs = regions.Select(r => Img.CropJpeg(bmp, r, g => { if (r.Contains(mx, my)) Img.Marker(g, mx - r.X, my - r.Y, 16); })).ToList();
                            c.OverviewJpeg = Img.ScaledJpeg(bmp, 320, 60_000).b64;
                            c.DiffChain = previous.DiffChain + 1;
                        }
                    }
                }

                bool narrow = c.Sight == "narrow";
                if (narrow || blurry || c.Sight == "perfect" && s.SendCursorCrop && (bmp.Width > 1100 || bmp.Height > 700))
                {
                    // centred on the pointer, or on the spot the agent asked to look at
                    int fx = focus is { } f ? f.X - c.Monitor.X : mx, fy = focus is { } f2 ? f2.Y - c.Monitor.Y : my;
                    int cw = Math.Min(blurry ? 640 : 1000, bmp.Width), ch = Math.Min(blurry ? 400 : 640, bmp.Height);
                    int cx = Math.Clamp(fx - cw / 2, 0, bmp.Width - cw), cy = Math.Clamp(fy - ch / 2, 0, bmp.Height - ch);
                    c.CropJpeg = Img.CropJpeg(bmp, new Rectangle(cx, cy, cw, ch), g => Img.Marker(g, mx - cx, my - cy, 16));
                    c.CropW = cw; c.CropH = ch; c.CropCursorX = mx - cx; c.CropCursorY = my - cy;
                    c.CropX = cx; c.CropY = cy;
                }
                encoded.TrySetResult();
                bmp.Save(c.ScreenshotPath, ImageFormat.Png);
                if (c.ScreenshotDiscarded) try { File.Delete(c.ScreenshotPath); } catch { }
            }
            catch (Exception ex) { encoded.TrySetException(ex); }
            finally
            {
                // kept to compare the next one with, unless the capture was already let go of
                if (s.ScreenGrid > 0 && !c.FrameDropped) { c.Frame = bmp; if (c.FrameDropped) c.DropFrame(); }
                else bmp.Dispose();
            }
        });

        // 2) Clipboard as it was before we touch anything.
        c.ForegroundHwnd = fg;
        if (s.AttachClipboard) ReadClipboard(c);

        await encoded.Task;
        // unknown (slow or unreadable) counts as a terminal inside editors that embed one
        bool? isTerminal = await Task.WhenAny(terminalCheck, Task.Delay(300)) == terminalCheck ? terminalCheck.Result : null;
        c.FocusedTerminal = isTerminal ?? Editors.Contains(c.ProcessName);
        return c;
    }

    /// Selected text via a synthetic Ctrl+C. Runs after the bubble is shown (without focus) and only once the
    /// user has released the hotkey keys, so no modifier juggling is needed. Skipped in terminals, where
    /// Ctrl+C means "interrupt", and if focus moved away from the original window.
    public static async Task GrabSelectionAsync(CapturedContext c, Settings s)
    {
        if (!s.CaptureSelection || c.FocusPrivate || Terminals.Contains(c.ProcessName) || c.ProcessId == Environment.ProcessId) return;

        var sw = Stopwatch.StartNew();
        int[] held = { Native.VK_MENU, Native.VK_CONTROL, Native.VK_SHIFT, Native.VK_A, Native.VK_LWIN, Native.VK_RWIN };
        while (held.Any(Native.IsDown))
        {
            if (sw.ElapsedMilliseconds > 125000) return; // keys still held (hold-to-talk lasts up to 2 min): give up rather than send a wrong combo
            await Task.Delay(10);
        }
        if (Native.GetForegroundWindow() != c.ForegroundHwnd) return;
        // Ctrl+C in a terminal stops the running program. Editors embed terminals (VS Code, JetBrains, Visual Studio),
        // so check the focused control too; if Windows can't say quickly, don't risk it.
        var focus = Task.Run(FocusedIsTerminal);
        if (await Task.WhenAny(focus, Task.Delay(400)) != focus || focus.Result != false) return;

        try { c.SelectedText = await GetSelectionAsync(); }
        catch (Exception ex) { Paths.Log("selection: " + ex.Message); }
    }

    /// True when the focused control is a terminal (by its UI Automation class or name); null when it can't be read.
    internal static bool? FocusedIsTerminal()
    {
        try
        {
            var el = System.Windows.Automation.AutomationElement.FocusedElement;
            if (el == null) return null;
            var cls = el.Current.ClassName ?? "";
            var name = el.Current.Name ?? "";
            return LooksLikeTerminal(cls, name);
        }
        catch { return null; }
    }

    internal static bool LooksLikeTerminal(string className, string name) =>
        className.Contains("xterm", StringComparison.OrdinalIgnoreCase) ||          // VS Code, Cursor, browser terminals
        className.Contains("TermControl", StringComparison.OrdinalIgnoreCase) ||    // Windows Terminal
        className.Contains("Terminal", StringComparison.OrdinalIgnoreCase) ||       // JetBrains, Visual Studio, others
        name.StartsWith("Terminal", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("terminal input", StringComparison.OrdinalIgnoreCase);

    static void ReadClipboard(CapturedContext c)
    {
        Retry(() => { if (WF.Clipboard.ContainsText()) c.ClipboardText = WF.Clipboard.GetText(); });
        Retry(() => { if (WF.Clipboard.ContainsFileDropList()) c.ClipboardFiles = WF.Clipboard.GetFileDropList().Cast<string>().ToList(); });
        Retry(() =>
        {
            if (!WF.Clipboard.ContainsImage()) return;
            using var img = WF.Clipboard.GetImage();
            if (img != null) c.ClipboardImageJpeg = Img.ScaledJpeg(img, 1568, 1_250_000).b64;
        });
        if (string.IsNullOrWhiteSpace(c.ClipboardText)) c.ClipboardText = null;
    }

    static async Task<string?> GetSelectionAsync()
    {
        var snapshot = Snapshot();
        uint seq = Native.GetClipboardSequenceNumber();
        Native.SendKeys((Native.VK_CONTROL, false), (Native.VK_C, false), (Native.VK_C, true), (Native.VK_CONTROL, true));

        bool changed = false;
        for (int i = 0; i < 25 && !changed; i++)
        {
            await Task.Delay(12);
            changed = Native.GetClipboardSequenceNumber() != seq;
        }
        if (!changed) return null;

        await Task.Delay(20);
        string? text = null;
        Retry(() => { if (WF.Clipboard.ContainsText()) text = WF.Clipboard.GetText(); });
        Restore(snapshot);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    static readonly string[] Formats =
    {
        WF.DataFormats.UnicodeText, WF.DataFormats.Text, WF.DataFormats.Rtf, WF.DataFormats.Html,
        WF.DataFormats.CommaSeparatedValue, WF.DataFormats.FileDrop, WF.DataFormats.Bitmap, "PNG",
    };

    static WF.DataObject? Snapshot()
    {
        WF.DataObject? copy = null;
        Retry(() =>
        {
            var src = WF.Clipboard.GetDataObject();
            if (src == null) return;
            var d = new WF.DataObject();
            int count = 0;
            foreach (var f in Formats)
            {
                try
                {
                    if (!src.GetDataPresent(f, false)) continue;
                    var v = src.GetData(f, false);
                    if (v != null) { d.SetData(f, false, v); count++; }
                }
                catch { }
            }
            copy = count > 0 ? d : null;
        });
        return copy;
    }

    static void Restore(WF.DataObject? snapshot)
    {
        try
        {
            if (snapshot == null) WF.Clipboard.Clear();
            else WF.Clipboard.SetDataObject(snapshot, true, 5, 40);
        }
        catch (Exception ex) { Paths.Log("clipboard restore: " + ex.Message); }
    }

    static void Retry(Action a)
    {
        for (int i = 0; i < 4; i++)
        {
            try { a(); return; }
            catch (System.Runtime.InteropServices.ExternalException) { System.Threading.Thread.Sleep(25); }
            catch (Exception ex) { Paths.Log("clipboard: " + ex.Message); return; }
        }
    }
}

static class Img
{
    public static object Block(string jpegB64) =>
        new { type = "image", source = new { type = "base64", media_type = "image/jpeg", data = jpegB64 } };

    public static (string b64, int w, int h, double scale) ScaledJpeg(Image src, int maxLong, double maxPixels,
        Action<Graphics, double>? overlay = null)
    {
        double scale = Math.Min(1.0, Math.Min((double)maxLong / Math.Max(src.Width, src.Height),
                                              Math.Sqrt(maxPixels / ((double)src.Width * src.Height))));
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, w, h));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            overlay?.Invoke(g, scale);
        }
        return (Jpeg(bmp), w, h, scale);
    }

    public static string CropJpeg(Bitmap src, Rectangle r, Action<Graphics> overlay)
    {
        using var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.DrawImage(src, new Rectangle(0, 0, r.Width, r.Height), r, GraphicsUnit.Pixel);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            overlay(g);
        }
        return Jpeg(bmp);
    }

    public static void Marker(Graphics g, float x, float y, float r)
    {
        using var pen = new Pen(Color.FromArgb(235, 255, 45, 45), 3f);
        g.DrawEllipse(pen, x - r, y - r, 2 * r, 2 * r);
        using var dot = new SolidBrush(Color.FromArgb(235, 255, 45, 45));
        g.FillEllipse(dot, x - 2.5f, y - 2.5f, 5, 5);
    }

    static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);

    static string Jpeg(Bitmap b)
    {
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
        using var ms = new MemoryStream();
        b.Save(ms, JpegCodec, ps);
        return Convert.ToBase64String(ms.ToArray());
    }
}
