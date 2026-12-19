using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Assist;

static class Native
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
    public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;

    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_NOREPEAT = 0x4000;
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_A = 0x41, VK_C = 0x43;
    public const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int cb);

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder name, ref uint size);

    /// Full exe path; works for elevated processes too (limited-information access).
    public static string? ProcessPath(uint pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);

    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);

    /// A popup window (a context menu, a dropdown) still showing and still covering this point: what was listed in it
    /// is most likely still there, even when hit-testing doesn't name it (Chromium/Electron menus).
    public static bool PopupStillShown(IntPtr hwnd, int x, int y)
    {
        const int GWL_STYLE = -16;
        const long WS_POPUP = 0x80000000L;
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return false;
        if ((GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64() & WS_POPUP) == 0) return false;
        return GetWindowRect(hwnd, out RECT r) && x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
    }

    /// Tool window (not in Alt+Tab) that never takes focus when clicked.
    public static void MakeNoActivate(IntPtr hwnd)
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    /// Layered overlay that mouse clicks pass straight through, never focused, not in Alt+Tab.
    public static void MakeClickThrough(IntPtr hwnd)
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();

    public static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);

    /// Leaves the window out of screenshots and screen recordings (Windows 10 2004+; older versions ignore it).
    public static void ExcludeFromCapture(IntPtr hwnd) => SetCaptureExcluded(hwnd, true);

    /// true: left out of screenshots and recordings; false: captured like any window (OwnWindows: visible in recordings).
    public static void SetCaptureExcluded(IntPtr hwnd, bool excluded) =>
        SetWindowDisplayAffinity(hwnd, excluded ? 0x11u /* WDA_EXCLUDEFROMCAPTURE */ : 0u /* WDA_NONE */);

    public static void SendKeys(params (int vk, bool up)[] keys)
    {
        var inputs = new INPUT[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            inputs[i].type = 1; // INPUT_KEYBOARD
            inputs[i].u.ki.wVk = (ushort)keys[i].vk;
            inputs[i].u.ki.dwFlags = keys[i].up ? 0x0002u : 0u; // KEYEVENTF_KEYUP
        }
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        MarkInjected();
    }

    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] static extern bool SetCursorPosRaw(int x, int y);

    /// Moves the pointer (Computah's own move: not the person's, see PersonUsedInputSinceComputah).
    public static bool SetCursorPos(int x, int y) { MarkInjected(); return SetCursorPosRaw(x, y); }

    /// When Computah last sent input or moved the pointer itself (Environment.TickCount).
    static int lastInjected = Environment.TickCount;
    static void MarkInjected() => lastInjected = Environment.TickCount;

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);

    /// Whether the person touched the mouse or keyboard after Computah's own last input. Windows times every real
    /// input; a pointer that moves without one (a dialog snapping it to its default button, an app placing it, Computah
    /// itself) doesn't count.
    public static bool PersonUsedInputSinceComputah()
    {
        var i = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref i)) return true;   // can't tell: assume they did (the safe side)
        return InputAfter(i.dwTime, (uint)lastInjected);
    }

    /// The last real input came clearly (30 ms: injected input is timestamped at once) after Computah's own (tick
    /// counts wrap: compare by difference).
    internal static bool InputAfter(uint lastInput, uint lastInjectedTick) => unchecked((int)(lastInput - lastInjectedTick)) > 30;

    static void Send(INPUT[] inputs) { SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()); MarkInjected(); }

    static INPUT Mouse(uint flags, int data = 0)
    {
        var i = new INPUT { type = 0 };
        i.u.mi.dwFlags = flags;
        i.u.mi.mouseData = unchecked((uint)data);
        return i;
    }

    static INPUT Key(ushort vk, bool up, bool extended = false)
    {
        var i = new INPUT { type = 1 };
        i.u.ki.wVk = vk;
        i.u.ki.dwFlags = (up ? 0x0002u : 0u) | (extended ? 0x0001u : 0u);
        return i;
    }

    /// Click at the current cursor position. button: "left" | "right" | "middle".
    public static void Click(string button, int count)
    {
        (uint down, uint up) = button switch { "right" => (0x0008u, 0x0010u), "middle" => (0x0020u, 0x0040u), _ => (0x0002u, 0x0004u) };
        for (int i = 0; i < Math.Clamp(count, 1, 3); i++) Send(new[] { Mouse(down), Mouse(up) });
    }

    public static void MouseDown() => Send(new[] { Mouse(0x0002) });
    public static void MouseUp() => Send(new[] { Mouse(0x0004) });

    /// Wheel notches at the current cursor position; positive scrolls down.
    public static void Wheel(int notches) => Send(new[] { Mouse(0x0800, -120 * notches) });

    /// Types any text (Unicode), newlines become Enter.
    public static void TypeText(string text)
    {
        foreach (var ch in text.Replace("\r\n", "\n").Replace('\r', '\n'))
        {
            if (ch == '\n') { Send(new[] { Key(0x0D, false), Key(0x0D, true) }); continue; }
            var down = new INPUT { type = 1 }; down.u.ki.wScan = ch; down.u.ki.dwFlags = 0x0004;            // KEYEVENTF_UNICODE
            var up = new INPUT { type = 1 }; up.u.ki.wScan = ch; up.u.ki.dwFlags = 0x0004 | 0x0002;
            Send(new[] { down, up });
        }
    }

    static readonly HashSet<int> ExtendedKeys = new() { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C };

    /// Presses a shortcut like "ctrl+shift+s", "enter", "alt+f4". Returns false if a key name is unknown.
    public static bool PressKeys(string combo)
    {
        if (ParseCombo(combo) is not { } vks) return false;
        var seq = new List<INPUT>();
        foreach (var vk in vks) seq.Add(Key((ushort)vk, false, ExtendedKeys.Contains(vk)));
        for (int i = vks.Count - 1; i >= 0; i--) seq.Add(Key((ushort)vks[i], true, ExtendedKeys.Contains(vks[i])));
        Send(seq.ToArray());
        return true;
    }

    /// The virtual keys of a combo, or null when any part is unknown or missing: "ctrl+shift+" (unfinished) is null,
    /// "ctrl++" is Ctrl and the plus key, a lone "+" is the plus key.
    public static List<int>? ParseCombo(string combo)
    {
        var s = (combo ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return null;
        string? tail = null;
        if (s is "+" or "plus") return CharKey('+');
        if (s is "-" or "minus") return CharKey('-');
        if (s.EndsWith("++")) { tail = "+"; s = s[..^2]; }
        else if (s.EndsWith('+')) return null;
        var parts = s.Split('+').Select(p => p.Trim()).ToList();
        if (tail != null) parts.Add(tail);
        var vks = new List<int>();
        foreach (var p in parts)
        {
            int vk = p.Length == 0 ? 0 : KeyCode(p);
            if (vk == 0) return null;
            // a character that needs Shift on this layout ("?" is Shift+/ on a US keyboard): Shift goes with it
            if ((vk & NeedsShift) != 0) { vk &= 0xFF; if (!vks.Contains(0x10)) vks.Add(0x10); }
            vks.Add(vk);
        }
        return vks;
    }

    const int NeedsShift = 0x10000;

    /// A character pressed alone, as the layout makes it (with Shift if it takes Shift; "+" alone on a US keyboard is
    /// Shift+=, not "="), or null.
    static List<int>? CharKey(char c)
    {
        int vk = PunctuationKey(c);
        if (vk == 0) return null;
        return (vk & NeedsShift) != 0 ? new List<int> { 0x10, vk & 0xFF } : new List<int> { vk };
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern short VkKeyScanEx(char ch, IntPtr layout);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);

    /// The key for a character on the keyboard layout of the app in front (VkKeyScanEx: the low byte is the key, the
    /// high byte the shift state: 1 Shift, 2 Ctrl, 4 Alt). Replaceable in tests.
    internal static Func<char, short> ScanChar = c =>
    {
        var thread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        return VkKeyScanEx(c, GetKeyboardLayout(thread));
    };

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, out int info, int len, out int retLen);

    /// Elevated (run as administrator), by process id: null when it can't be told.
    static bool? Elevated(uint pid)
    {
        var p = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (p == IntPtr.Zero) return null;
        try
        {
            // a token it can't open: in the person's own Windows session that is a process above Computah (run as
            // administrator); another user's or a service's (another session): can't tell
            if (!OpenProcessToken(p, 0x0008 /* TOKEN_QUERY */, out var tok))
                return ProcessIdToSessionId(pid, out var s) && ProcessIdToSessionId((uint)Environment.ProcessId, out var mine) && s == mine ? true : null;
            try { return GetTokenInformation(tok, 20 /* TokenElevation */, out int e, 4, out _) ? e != 0 : null; }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(p); }
    }

    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(uint pid, out uint session);

    static readonly Lazy<bool> selfElevated = new(() => Elevated((uint)Environment.ProcessId) == true);

    /// Whether Windows keeps Computah's input out of this window: its app runs as administrator and Computah doesn't
    /// (UIPI drops the clicks and keys without an error).
    public static bool InputBlockedByElevation(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || selfElevated.Value) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;
        return Elevated(pid) == true;
    }

    /// The top-level window under a screen point.
    public static IntPtr RootWindowAt(int x, int y) => GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2 /* GA_ROOT */);

    /// The key for a character on the person's keyboard layout ("/" is a different key on a French keyboard), with
    /// NeedsShift when it takes Shift, or 0: not on the layout, or only with Ctrl/Alt (AltGr: on a German keyboard
    /// "@" is AltGr+Q, and pressing ctrl+Q for "ctrl+@" would quit the app).
    internal static int PunctuationKey(char c)
    {
        var r = ScanChar(c);
        if (r == -1) return 0;
        int shift = (r >> 8) & 0xFF, vk = r & 0xFF;
        if ((shift & 0x06) != 0 || vk == 0) return 0;
        return vk | ((shift & 0x01) != 0 ? NeedsShift : 0);
    }

    static int KeyCode(string k) => k switch
    {
        "capslock" or "caps" => 0x14, "printscreen" or "prtsc" or "prtscn" or "print" => 0x2C,
        "apps" or "menu" or "contextmenu" => 0x5D, "pause" or "break" => 0x13, "numlock" => 0x90, "scrolllock" => 0x91,
        // the +/= and -/_ keys by their own codes, unshifted on every layout: "ctrl+plus" / "ctrl++" is zoom in, not
        // Ctrl+Shift+= (superscript in Word)
        "plus" or "+" => 0xBB, "minus" or "dash" or "-" => 0xBD, "comma" => PunctuationKey(','),
        "period" or "dot" => PunctuationKey('.'), "slash" => PunctuationKey('/'), "backslash" => PunctuationKey('\\'),
        "semicolon" => PunctuationKey(';'), "equals" or "equal" => PunctuationKey('='), "backquote" or "backtick" or "grave" => PunctuationKey('`'),
        "quote" or "apostrophe" => PunctuationKey('\''), "bracketleft" or "leftbracket" => PunctuationKey('['), "bracketright" or "rightbracket" => PunctuationKey(']'),
        _ when k.StartsWith("numpad") && int.TryParse(k[6..], out var d) && d is >= 0 and <= 9 => 0x60 + d,
        _ when k.Length == 1 && !char.IsAsciiLetterOrDigit(k[0]) && !char.IsWhiteSpace(k[0]) => PunctuationKey(k[0]),
        "ctrl" or "control" => 0x11, "alt" => 0x12, "shift" => 0x10, "win" or "windows" or "cmd" or "meta" => 0x5B,
        "enter" or "return" => 0x0D, "tab" => 0x09, "esc" or "escape" => 0x1B, "backspace" => 0x08,
        "delete" or "del" => 0x2E, "insert" or "ins" => 0x2D, "space" => 0x20,
        "up" => 0x26, "down" => 0x28, "left" => 0x25, "right" => 0x27,
        "home" => 0x24, "end" => 0x23, "pageup" or "pgup" => 0x21, "pagedown" or "pgdn" => 0x22,
        _ when k.Length == 1 && char.IsAsciiLetterOrDigit(k[0]) => char.ToUpperInvariant(k[0]),
        _ when k.Length >= 2 && k[0] == 'f' && int.TryParse(k[1..], out var n) && n is >= 1 and <= 24 => 0x6F + n,
        _ => 0,
    };

    public static string WindowTitle(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    /// Another app's window to the front for Computah's steps: restored first when minimized (bringing a minimized
    /// window "forward" otherwise leaves it on the taskbar, and the keys go nowhere).
    /// False when the app isn't responding (its keys would be lost, and waiting on it would freeze Computah's UI).
    public static bool BringToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsHungAppWindow(hwnd)) return false;
        if (IsIconic(hwnd)) ShowWindowAsync(hwnd, 9 /* SW_RESTORE */);   // async: never waits on the other app
        ForceForeground(hwnd);
        return true;
    }

    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr h);

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);

    /// Whether our input reaches the desktop the person sees: not while Windows is locked or a security prompt (UAC,
    /// Ctrl+Alt+Del) is up; SendInput then drops every key and click without an error.
    public static bool InputDesktopReachable()
    {
        var d = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
        if (d == IntPtr.Zero) return false;
        CloseDesktop(d);
        return true;
    }
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h, int cmd);

    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);

    /// Whether a screen point is on a taskbar (main or another monitor's), by the window there: needs no element list.
    public static bool IsTaskbarAt(int x, int y)
    {
        var h = GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2 /* GA_ROOT */);
        if (h == IntPtr.Zero) return false;
        var sb = new StringBuilder(64);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    /// Bring our window to the front even though another app had focus.
    public static void ForceForeground(IntPtr hwnd)
    {
        var fg = GetForegroundWindow();
        if (fg == hwnd) return;
        uint fgThread = GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        // a hung app in front: joining its input queue can block, so just ask (it may refuse; nothing hangs)
        if (fgThread != 0 && fgThread != me && !IsHungAppWindow(fg))
        {
            AttachThreadInput(me, fgThread, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            AttachThreadInput(me, fgThread, false);
        }
        else SetForegroundWindow(hwnd);
    }
}
