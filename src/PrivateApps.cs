using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;

namespace Assist;

/// Private apps (tray → Private apps…): password managers and anything else the person lists are never shown to the
/// agent. Their visible parts become a flat grey box in every screenshot Computah takes (before anything is encoded,
/// saved, compared or cropped), their elements and selected text aren't read when they're in front, tripwires can't
/// watch them and actions can't land on them.
static class PrivateApps
{
    public static readonly string[] Preset = { "1password", "bitwarden", "keepass", "keepassxc", "dashlane", "lastpass", "enpass", "keeper", "proton pass" };

    public static readonly Color Fill = Color.FromArgb(0x5A, 0x5D, 0x66);

    /// The names in force (process names, lower case, without .exe).
    public static HashSet<string> Names(Settings s) =>
        (s.PrivateApps ?? Preset.ToList()).Select(Norm).Where(n => n.Length > 0).ToHashSet();

    public static string Norm(string name)
    {
        name = name.Trim().ToLowerInvariant();
        return name.EndsWith(".exe") ? name[..^4] : name;
    }

    public static bool IsPrivate(string? process, Settings s) => process != null && Names(s).Contains(Norm(process));

    public static bool IsPrivate(IntPtr window, Settings s) => IsPrivate(ProcessOf(window), s);

    static string? ProcessOf(IntPtr h)
    {
        if (h == IntPtr.Zero) return null;
        Native.GetWindowThreadProcessId(h, out var pid);
        return NameOf(pid);
    }

    /// A process's name (exe without .exe), cheaply: no Process object, no system-wide snapshot.
    static string? NameOf(uint pid)
    {
        if (PathOf(pid) is { Length: > 0 } path) return System.IO.Path.GetFileNameWithoutExtension(path);
        // a process that refuses even limited queries (protected, some services): ask the slower way, never fail open
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; } catch { return null; }
    }

    /// How a process's exe path is read (replaceable in tests).
    internal static Func<uint, string?> PathOf = Native.ProcessPath;
    internal static string? NameOfForTest(uint pid) => NameOf(pid);

    /// The parts of the private windows that show, given the windows front to back: each private window minus
    /// everything opaque in front of it, cut to `area`. See-through windows (overlays) never count as cover: when
    /// unsure, mask more. Pure (tested).
    public static List<(Rectangle Rect, string Name)> Visible(IReadOnlyList<(Rectangle Rect, string? Private)> frontToBack, Rectangle area) =>
        Visible(frontToBack.Select(w => (w.Rect, w.Private, true)).ToList(), area);

    public static List<(Rectangle Rect, string Name)> Visible(IReadOnlyList<(Rectangle Rect, string? Private, bool Covers)> frontToBack, Rectangle area)
    {
        var shown = new List<(Rectangle, string)>();
        using var covered = new Region(Rectangle.Empty);
        foreach (var (rect, name, covers) in frontToBack)
        {
            var r = Rectangle.Intersect(rect, area);
            if (r.IsEmpty) continue;
            if (name != null)
            {
                using var part = new Region(r);
                part.Exclude(covered);
                foreach (var scan in part.GetRegionScans(new System.Drawing.Drawing2D.Matrix()))
                {
                    var s = Rectangle.Round(scan);
                    if (s.Width > 0 && s.Height > 0) shown.Add((s, name));
                }
            }
            if (covers) covered.Union(r);
        }
        return shown;
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    const long WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;

    /// The visible top-level windows front to back, each with its process name when it's private, and whether it hides
    /// what's behind it (click-through and layered windows may be see-through: they don't).
    static List<(Rectangle, string?, bool)> Windows(HashSet<string> names)
    {
        var list = new List<(Rectangle, string?, bool)>();
        var procs = new Dictionary<uint, string?>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == (uint)Environment.ProcessId) return true;   // Computah's own windows are hidden while it captures
            if (!procs.TryGetValue(pid, out var name)) procs[pid] = name = NameOf(pid);
            var r = Monitors.Bounds(h);
            bool covers = (GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */).ToInt64() & (WS_EX_TRANSPARENT | WS_EX_LAYERED)) == 0;
            if (r.Width > 0 && r.Height > 0) list.Add((r, name != null && names.Contains(Norm(name)) ? name : null, covers));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// Greys out the private apps in a screenshot whose top-left corner is `origin` on the screen. Returns the names
    /// of the apps it covered (empty: nothing private showed).
    public static List<string> Mask(Bitmap bmp, Point origin, Settings s)
    {
        var names = Names(s);
        if (names.Count == 0) return new();
        List<(Rectangle Rect, string Name)> parts;
        var sw = Stopwatch.StartNew();
        try { parts = Visible(Windows(names), new Rectangle(origin, bmp.Size)); }
        catch (Exception ex) { Paths.Log("private apps: " + ex.Message); return new(); }
        if (sw.ElapsedMilliseconds > 30) Paths.Log($"private apps: finding windows took {sw.ElapsedMilliseconds} ms");
        Paint(bmp, origin, parts);
        return parts.Select(p => p.Name).Distinct().ToList();
    }

    internal static void Paint(Bitmap bmp, Point origin, List<(Rectangle Rect, string Name)> parts)
    {
        if (parts.Count == 0) return;
        using var g = Graphics.FromImage(bmp);
        using var fill = new SolidBrush(Fill);
        using var font = new Font("Segoe UI", 13f, FontStyle.Regular, GraphicsUnit.Pixel);
        foreach (var (r, name) in parts)
        {
            var local = new Rectangle(r.X - origin.X, r.Y - origin.Y, r.Width, r.Height);
            g.FillRectangle(fill, local);
            if (local.Width > 140 && local.Height > 30)
                g.DrawString($"private ({name})", font, Brushes.Gainsboro, local.X + 10, local.Y + 8);
        }
    }
}
