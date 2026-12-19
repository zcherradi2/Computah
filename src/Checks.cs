using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Assist;

/// Beta "deterministic checks": instead of a screenshot after every batch of actions, the agent writes checks that
/// prove each step worked, e.g. <action type="check" window="Save As"/> or <action type="check" value="hello"/>.
/// They're read from Windows itself (the active window, UI Automation, the file system, the clipboard), polled until
/// they hold or time out. Only a failed check costs a screenshot.
static class Checks
{
    /// What Windows says right now (only what the check needs is filled in).
    public sealed record State(string Title, string Process, string FocusedName, string FocusedValue,
                               IReadOnlyList<(string Name, string Role)> Elements, Func<string, bool> FileExists, string? Clipboard,
                               bool ElementsRead = true);   // false: the window's elements couldn't be read (the app didn't answer)

    static readonly string[] Keys = { "window", "process", "element", "gone", "focused", "value", "file", "clipboard" };

    public static bool IsCheck(HintTag a) => (a.Get("type") ?? "").Equals("check", StringComparison.OrdinalIgnoreCase);

    /// "window "Save As" appeared; focused field contains "hello"" (for reports).
    public static string Describe(HintTag a)
    {
        var parts = new List<string>();
        if (a.Get("window") is { } w) parts.Add($"window \"{w}\"");
        if (a.Get("process") is { } p) parts.Add($"app {p}");
        if (a.Get("element") is { } e) parts.Add($"{a.Get("role") ?? "element"} \"{e}\" present");
        if (a.Get("gone") is { } g) parts.Add($"\"{g}\" gone");
        if (a.Get("focused") is { } f) parts.Add($"focus on \"{f}\"");
        if (a.Get("value") is { } v) parts.Add($"focused field contains \"{Short(v)}\"");
        if (a.Get("file") is { } fl) parts.Add($"file {fl} exists");
        if (a.Get("clipboard") is { } c) parts.Add($"clipboard contains \"{Short(c)}\"");
        return parts.Count == 0 ? "check (nothing to check)" : string.Join(", ", parts);
    }

    /// Whether the state satisfies every condition of the check; else what's different.
    public static (bool Ok, string Why) Evaluate(HintTag a, State s)
    {
        // zero-width characters (Edge puts one in its title: "Microsoft\u200B Edge") don't count
        static string Plain(string t) => System.Text.RegularExpressions.Regex.Replace(t, "[\u200B-\u200D\u2060\uFEFF]", "");
        static bool Has(string hay, string needle) => Plain(hay).Contains(Plain(needle).Trim(), StringComparison.OrdinalIgnoreCase);
        var fails = new List<string>();
        // an empty value would match anything: not a check
        foreach (var k in Keys.Append("role"))
            if (a.Get(k) is { } given && given.Trim().Length == 0) fails.Add($"{k}=\"\" checks nothing (give the text to look for)");
        if (a.Get("file") is { Length: > 0 } rel && !Path.IsPathFullyQualified(rel)) fails.Add($"file=\"{rel}\" needs a full path");
        if (a.Get("window") is { } w && !Has(s.Title, w)) fails.Add($"the active window is \"{s.Title}\", not \"{w}\"");
        if (a.Get("process") is { } p && !Has(s.Process, p.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)))
            fails.Add($"the active app is {s.Process}, not {p}");
        var role = a.Get("role");
        bool Present(string name) =>
            Has(s.Title, name) && role == null ||
            s.Elements.Any(e => Has(e.Name, name) && (role == null || Has(e.Role, role)));
        // an app that didn't answer has an empty list: that proves nothing gone (or present), it is a failed read
        if (!s.ElementsRead && (a.Get("element") != null || a.Get("gone") != null))
            fails.Add("couldn't read the window's elements (the app didn't answer in time)");
        else
        {
            if (a.Get("element") is { } el && !Present(el)) fails.Add($"no {(role ?? "element")} named \"{el}\" in the active window");
            if (a.Get("gone") is { } g && (Has(s.Title, g) && role == null || s.Elements.Any(e => Has(e.Name, g) && (role == null || Has(e.Role, role)))))
                fails.Add($"\"{g}\" is still there");
        }
        if (a.Get("focused") is { } f && !Has(s.FocusedName, f)) fails.Add($"the focus is on \"{Short(s.FocusedName)}\", not \"{f}\"");
        if (a.Get("value") is { } v && !Has(s.FocusedValue, v)) fails.Add($"the focused field contains \"{Short(s.FocusedValue)}\", not \"{Short(v)}\"");
        if (a.Get("file") is { } file && !s.FileExists(file)) fails.Add($"{file} doesn't exist");
        if (a.Get("clipboard") is { } c && !Has(s.Clipboard ?? "", c)) fails.Add($"the clipboard holds \"{Short(s.Clipboard ?? "")}\"");
        if (!Keys.Any(k => a.Get(k) != null)) fails.Add("the check names nothing to check");
        return (fails.Count == 0, string.Join("; ", fails));
    }

    /// Runs one check: polls until it holds or its timeout (default 3 s, at most 15 s) runs out. Clipboard reads
    /// happen on the calling (UI) thread; UI Automation on a worker.
    /// Each read is capped: an app that stops answering accessibility calls (busy, frozen) makes the check fail at its
    /// timeout instead of freezing the batch, and Esc stops it at once.
    public static async Task<(bool Ok, string Why)> RunAsync(HintTag a, EscWatch esc)
    {
        int timeout = Math.Clamp(int.TryParse(a.Get("timeout"), out var t) ? t : 3000, 200, 15000);
        var sw = Stopwatch.StartNew();
        (bool, string) last = (false, "");
        while (true)
        {
            var read = ReadOnce(a);
            int remaining = Math.Max(250, timeout - (int)sw.ElapsedMilliseconds);
            var first = await Task.WhenAny(read, Task.Delay(remaining), esc.PressedTask);
            if (esc.Pressed) return (false, "you pressed Esc");
            if (first != read) return last.Item2.Length > 0 ? last : (false, "the app isn't responding (its accessibility read timed out)");
            last = Evaluate(a, await read);
            if (last.Item1 || sw.ElapsedMilliseconds >= timeout) return last;
            await Task.WhenAny(Task.Delay(250), esc.PressedTask);
            if (esc.Pressed) return (false, "you pressed Esc");
        }
    }

    /// How a check reads Windows (replaceable in tests: an app that never answers).
    internal static Func<HintTag, Task<State>> Reader = ReadAsync;

    // a read still running for a window (it stopped answering): the next check of the same kind waits on it instead
    // of starting another. The kind counts: a read without the element list can't answer a gone= check.
    static readonly Dictionary<(IntPtr, string), Task<State>> inflight = new();

    /// Tests: forget reads left running.
    internal static void ResetInflight() { lock (inflight) inflight.Clear(); }

    /// What a check's read includes (the element list, the focused control, the clipboard).
    internal static string ReadKind(HintTag a) =>
        $"{a.Get("element") != null || a.Get("gone") != null}|{a.Get("focused") != null || a.Get("value") != null}|{a.Get("clipboard") != null}";

    static Task<State> ReadOnce(HintTag a)
    {
        var key = (Native.GetForegroundWindow(), ReadKind(a));
        lock (inflight)
        {
            if (inflight.TryGetValue(key, out var running) && !running.IsCompleted) return running;
            var task = Reader(a);
            inflight[key] = task;
            _ = task.ContinueWith(_ => { lock (inflight) if (inflight.TryGetValue(key, out var t) && t == task) inflight.Remove(key); });
            return task;
        }
    }

    static async Task<State> ReadAsync(HintTag a)
    {
        string? clip = null;
        if (a.Get("clipboard") != null)
            try { clip = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : ""; } catch { clip = ""; }
        bool needElements = a.Get("element") != null || a.Get("gone") != null;
        bool needFocus = a.Get("focused") != null || a.Get("value") != null;
        return await Task.Run(async () =>
        {
            var fg = Native.GetForegroundWindow();
            var title = Native.WindowTitle(fg) ?? "";
            Native.GetWindowThreadProcessId(fg, out var pid);
            string proc = "";
            try { proc = Process.GetProcessById((int)pid).ProcessName; } catch { }
            string fname = "", fvalue = "";
            if (needFocus)
                try
                {
                    var el = AutomationElement.FocusedElement;
                    fname = el?.Current.Name ?? "";
                    fvalue = Value(el);
                }
                catch { }
            var elements = new List<(string, string)>();
            bool read = true;
            if (needElements)
            {
                var map = await UiElements.ScanAsync(fg, Monitors.MonitorOf(fg), 2000);
                if (map != null) elements.AddRange(map.Items.Select(e => (e.Name + (e.Value != null ? " " + e.Value : ""), e.Type)));
                else read = false;
            }
            return new State(title, proc, fname, fvalue, elements, File.Exists, clip, read);
        });
    }

    /// The text in a control: its value (fields), else the start of its text (documents, editors).
    static string Value(AutomationElement? el)
    {
        if (el == null) return "";
        try { if (el.GetCurrentPattern(ValuePattern.Pattern) is ValuePattern vp) return vp.Current.Value ?? ""; } catch { }
        try
        {
            if (el.GetCurrentPattern(TextPattern.Pattern) is TextPattern tp)
            {
                var text = tp.DocumentRange.GetText(2000) ?? "";   // value= matches the start; a big document mustn't be read whole
                return text;
            }
        }
        catch { }
        return "";
    }

    /// The short "where are we" line for the report after passing checks.
    public static async Task<string> NowAsync()
    {
        var read = ReadAsync(new HintTag { Name = "action", Attr = { ["focused"] = "x" } });
        if (await Task.WhenAny(read, Task.Delay(1000)) != read) return "unknown (the app isn't answering)";
        var s = await read;
        return $"active window \"{s.Title}\" ({s.Process}); focus on \"{Short(s.FocusedName)}\"";
    }

    static string Short(string s) { s = s.Replace('\n', ' ').Trim(); return s.Length <= 60 ? s : s[..60] + "…"; }
}
