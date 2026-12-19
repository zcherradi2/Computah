using System;
using System.Windows.Automation;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Assist;

/// Runs the agent's &lt;action/&gt; tags with the real mouse and keyboard.
/// Stops on Esc; when the user moves the mouse it pauses and asks whether to stop (StopPrompt), else carries on.
static class ActionRunner
{
    /// Look: take a screenshot afterwards. Stopped: why it stopped early (the user interrupted, an error).
    /// NeedsAim: actions that were held back because there was no up-to-date screenshot to aim them with (and why);
    /// Computah then takes one and asks the agent to re-issue them.
    /// LookAt: where the next screenshot should be centred (narrow sight), when the look action named a spot.
    public sealed record Result(bool Look, string? Stopped, List<string> Done, List<string>? HeldBack = null, string? HeldBackWhy = null,
                                System.Drawing.Point? LookAt = null, int? LookMonitor = null,
                                string? CheckFailed = null, List<string>? ChecksPassed = null, bool ForceLook = false,
                                IntPtr Minimized = default,    // an app whose taskbar button was clicked on purpose while it was in front (minimized)
                                bool AskedForLook = false);    // the agent's own look force="true" (not Computah's: a dialog opened, the screen changed)
    // (Minimized: an app whose taskbar button was clicked on purpose while it was in front (minimized)

    /// Second mouse: the window the last borrowed steps ended in (before the person's was given back the front): where
    /// the agent works, and where its next borrowed steps go. One session at a time holds the input (InputGate).
    public static IntPtr LastWorkedIn { get; private set; }

    /// Plain-language description, for the approval card and the report back to the agent.
    /// full: the whole typed text (approval cards); otherwise shortened (logs, reports).
    public static string Describe(HintTag a) => Describe(a, false);

    public static string Describe(HintTag a, bool full) => (a.Get("type") ?? "").ToLowerInvariant() switch
    {
        "click" => $"{(a.Get("count") == "2" ? "Double-click" : a.Get("button") == "right" ? "Right-click" : "Click")} " +
                   (Named(a) is { } nm ? $"\"{nm}\"" : a.Get("element") is { } el ? $"element {el}" : $"at ({a.Get("x")}, {a.Get("y")})"),
        "type" => $"Type \"{(full ? (a.Get("text") ?? "").Replace("\r", "⏎").Replace("\n", "⏎") : Short(a.Get("text") ?? ""))}\"" +
                  (Named(a) is { } tn ? $" into \"{tn}\"" : a.Get("element") is { } te ? $" into element {te}" : ""),
        "key" => $"Press {a.Get("keys")}",
        "scroll" => $"Scroll {(int.TryParse(a.Get("amount"), out var n) && n < 0 ? "up" : "down")} " + (Named(a) is { } sn ? $"over \"{sn}\"" : $"at ({a.Get("x")}, {a.Get("y")})"),
        "drag" => $"Drag from ({a.Get("x1")}, {a.Get("y1")}) to ({a.Get("x2")}, {a.Get("y2")})",
        "move" => $"Move the mouse to ({a.Get("x")}, {a.Get("y")})",
        "wait" => $"Wait {a.Get("ms")} ms",
        "look" => a.Get("monitor") is { } lm ? $"Look at monitor {lm}" : a.Get("element") is { } le ? $"Look around element {le}" : a.Get("x") != null ? $"Look around ({a.Get("x")}, {a.Get("y")})" : "Take a new screenshot",
        "focus" => $"Bring playground {a.Get("playground") ?? a.Get("title")} to the front",
        "check" => "Check: " + Checks.Describe(a),
        var t => $"Unknown action \"{t}\"",
    };

    /// name="Save": a click, type or scroll aimed at the control with that name, found in the window when the step runs
    /// (not from a list the agent saw): the steps of a batch can go on past a click that opens a page or a dialog.
    /// Null when the step aims some other way (element, x/y win over it).
    public static string? Named(HintTag a) =>
        (a.Get("type") ?? "").ToLowerInvariant() is "click" or "type" or "scroll" && a.Get("name") is { } n && n.Trim().Length > 0
        && !Checks.IsCheck(a) && (a.Attr.ContainsKey(NamedMark) || a.Get("element") == null && !a.Attr.ContainsKey("x")) ? n.Trim() : null;

    /// Set on a named step once its control was found (its element is then a stand-in id added to the map's list).
    internal const string NamedMark = "_named";
    static int namedIds = 900_000;

    /// The control a name aims at, among a window's elements: the exact name first, then one that starts with it, then
    /// one that contains it (name or value); role narrows it (button, link, field...). The same spot listed twice (a list
    /// item and its text, a control inside another of that name) counts once, the innermost. Several left: nth picks one
    /// in reading order, else none (why says which, so the agent aims another way instead of a guess).
    internal static UiElement? PickNamed(IReadOnlyList<UiElement> items, string name, string? role, int nth, out string why)
    {
        static string Plain(string t) => System.Text.RegularExpressions.Regex.Replace(t, "[\u200B-\u200D\u2060\uFEFF]", "").Trim();
        var want = Plain(name);
        var pool = items.Where(e => e.Rect.Width > 0 && e.Rect.Height > 0 && (role == null || e.Type.Contains(role.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
        var tier = pool.Where(e => Plain(e.Name).Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
        if (tier.Count == 0) tier = pool.Where(e => Plain(e.Name).StartsWith(want, StringComparison.OrdinalIgnoreCase)).ToList();
        if (tier.Count == 0) tier = pool.Where(e => Plain(e.Name + " " + (e.Value ?? "")).Contains(want, StringComparison.OrdinalIgnoreCase)).ToList();
        // something you act on over plain text of the same name
        if (tier.Any(e => e.Type != "text") && role == null) tier = tier.Where(e => e.Type != "text").ToList();
        // one spot once: the innermost of controls nested in each other
        tier = tier.Where(e => !tier.Any(o => !ReferenceEquals(o, e) && o.Rect != e.Rect && e.Rect.Contains(o.Rect)))
                   .GroupBy(e => e.Rect).Select(g => g.First())
                   .OrderBy(e => e.Rect.Y).ThenBy(e => e.Rect.X).ToList();
        if (tier.Count > 1 && tier.Any(e => e.Enabled) && tier.Any(e => !e.Enabled)) tier = tier.Where(e => e.Enabled).ToList();
        var what = role?.Trim() is { Length: > 0 } r ? r : "control";
        if (tier.Count == 0) { why = $"no {what} named \"{name}\" in the window"; return null; }
        if (nth > 0)
        {
            if (nth <= tier.Count) { why = ""; return tier[nth - 1]; }
            why = $"nth=\"{nth}\", but only {tier.Count} {what}(s) named \"{name}\" in the window"; return null;
        }
        if (tier.Count > 1)
        {
            why = $"{tier.Count} controls match \"{name}\" ({string.Join(", ", tier.Take(4).Select(e => $"{e.Type} \"{Short(e.Name)}\""))}): " +
                  "add role=\"…\" or nth=\"N\" (in reading order), or aim with element=\"N\" from a list";
            return null;
        }
        why = "";
        return tier[0];
    }

    /// Looks for a named step's control in the window the steps work in, again and again until it's there (a page still
    /// loading) or its timeout (default 3 s, at most 15 s). Several matching isn't waited out: that won't change.
    static async Task<(UiElement? El, string Why)> FindNamed(HintTag a, string name, IntPtr window, EscWatch esc)
    {
        int timeout = Math.Clamp(int.TryParse(a.Get("timeout"), out var t) ? t : 3000, 200, 15000);
        int nth = int.TryParse(a.Get("nth"), out var k) ? k : 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string why = "";
        while (true)
        {
            var w = window != IntPtr.Zero && Native.IsWindow(window) ? window : Native.GetForegroundWindow();
            var scan = await UiElements.ScanAsync(w, Monitors.MonitorOf(w), 2000);
            if (esc.Pressed) return (null, "you pressed Esc");
            if (scan == null) why = "couldn't read the window's elements (the app didn't answer in time)";
            else if (PickNamed(scan.Items, name, a.Get("role"), nth, out why) is { } el) return (el, "");
            else if (why.Contains(" controls match ")) return (null, why);
            if (sw.ElapsedMilliseconds >= timeout) return (null, why);
            if (!await esc.Wait(300)) return (null, "you pressed Esc");
        }
    }

    public static bool NeedsScreen(HintTag a) => (a.Get("type") ?? "").ToLowerInvariant() is "click" or "scroll" or "drag" or "move";

    /// Second mouse, the steps done: the person's window is put back in front only when they were in a window of
    /// their own (not Computah's chat, where they asked for the steps), it can take it, and another is in front now.
    internal static bool GivesFrontBack(bool askedFromChat, bool usable, bool anotherInFront) => !askedFromChat && usable && anotherInFront;

    /// Keys that switch apps (Alt+Tab, the Windows key alone or with a number, Win+Tab): the app they end in is wanted.
    internal static bool SwitchesApp(string keys)
    {
        var parts = keys.ToLowerInvariant().Split('+').Select(k => k.Trim()).ToList();
        bool win = parts.Any(k => k is "win" or "windows" or "lwin" or "rwin" or "super" or "meta");
        bool alt = parts.Any(k => k is "alt" or "lalt" or "ralt");
        bool tab = parts.Contains("tab");
        return (alt && tab) || (win && (parts.Count == 1 || tab || parts.Any(k => k.Length == 1 && char.IsDigit(k[0]))));
    }

    /// Second mouse: the window borrowed steps work in. The window the agent's last steps ended in when that's newer than
    /// its latest screenshot (batches whose checks passed take none: the screenshot's window was often the person's,
    /// and keys went to Chrome instead of Notepad); else the screenshot's.
    internal static IntPtr WorkWindow(IntPtr shotFront, DateTime? shotAt, IntPtr lastTarget, DateTime? lastTargetAt) =>
        lastTarget != IntPtr.Zero && lastTargetAt is { } t && (shotAt == null || t > shotAt) ? lastTarget
        : shotFront != IntPtr.Zero ? shotFront : lastTarget;

    internal enum TaskbarClick { Click, Skip, Minimize }

    /// A left click on the taskbar button of the app already in front (ownButton): skipped when it was brought forward
    /// to be used (more input follows) or only came forward because Computah's chat stepped aside (not in front in the
    /// screenshot the agent aimed with); let through as "minimize it" only for an app the agent saw in front, with
    /// nothing after. Any other click: as it is.
    internal static TaskbarClick OwnTaskbarClick(bool ownButton, bool laterInput, bool seenInFront) =>
        !ownButton ? TaskbarClick.Click : laterInput || !seenInFront ? TaskbarClick.Skip : TaskbarClick.Minimize;

    public static async Task<Result> RunAsync(List<HintTag> actions, ScreenMap? map, IntPtr focusTarget, Action<Point>? flash,
                                             Func<HintTag, Task<string?>>? focusPlayground = null, EscWatch? stop = null,
                                             Func<EscWatch, Task<bool>>? askStop = null, bool secondMouse = false,
                                             ContinueMemo? memo = null, DateTime? targetSeen = null, IntPtr personFront = default)
    {
        var done = new List<string>();
        // second mouse: the user keeps their mouse; real input is only borrowed for steps that need it, then given back
        bool borrowed = false;
        LastWorkedIn = IntPtr.Zero;
        // the steps switched apps (a taskbar button, Alt+Tab, the Windows key): the app they brought forward is the point
        // of them, so second mouse doesn't put the person's window back over it
        bool switchedApp = false;
        IntPtr userFg = IntPtr.Zero;
        Native.POINT userCursor = default;
        try
        {
        bool look = false;
        // the bubble's watcher spans the whole look → act loop; without one, watch just this batch
        using var own = stop == null ? new EscWatch() : null;
        var esc = stop ?? own!;
        if (esc.Pressed) return new(false, "you pressed Esc", done);
        if (ActionSafety.PrivateStep(actions, map, focusTarget) is { } off) return new(false, off, done);
        if (actions.Any(x => (x.Get("type") ?? "").ToLowerInvariant() is "click" or "move" or "scroll" or "drag" or "type" or "key" && !Checks.IsCheck(x)) && !InputReachable())
            return new(false, "the screen is locked or a Windows security prompt is in front, where Computah's clicks and keys don't reach: nothing was run", done);
        Native.GetCursorPos(out var start);
        var expected = new Point(start.X, start.Y);

        // Keys go to the app the user was in, not to Computah's bubble. Only a batch that starts with keys brings that
        // window forward: a look or a check must see the screen as it is (bringing back the window of an older
        // screenshot covered the app the last steps opened, and the look then showed it gone).
        var first = actions.FirstOrDefault(a => (a.Get("type") ?? "") != "wait");
        if (first != null && (first.Get("type") ?? "").ToLowerInvariant() is "type" or "key" && focusTarget != IntPtr.Zero && !secondMouse)
        {
            // keys go to the window seen last: not if it closed (they'd land wherever Windows put focus), it's
            // Computah's own (the chat, hidden while acting), or it was seen long ago (a message typed into the open
            // chat later doesn't look again): a fresh look first. Other first steps (look, check, focus) go ahead.
            if ((first.Get("type") ?? "").ToLowerInvariant() is "type" or "key"
                && KeyboardHoldBack(Native.IsWindow(focusTarget), IsOwn(focusTarget), DateTime.Now - (targetSeen ?? map?.Captured ?? DateTime.Now)) is { } why)
                return new(true, null, done, actions.Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(), why);
            if (Native.IsWindow(focusTarget) && !Native.BringToFront(focusTarget) && (first.Get("type") ?? "").ToLowerInvariant() is "type" or "key")
                return new(false, "the app the keys were for isn't responding", done);
            await Task.Delay(150);
        }

        System.Drawing.Point? lookAt = null;
        bool coordsStale = false;   // set after Enter / a window change: plain x/y aims wait for a fresh screenshot
        var passed = new List<string>();   // deterministic checks that held
        bool forceLook = false;
        int? lookMonitor = null;
        IntPtr minimizedOnPurpose = IntPtr.Zero;
        // no screenshot yet, an old one, or another window in front since: aimed actions wait for a fresh screenshot
        bool stale = true;
        string staleWhy = "there was no current screenshot to aim with";
        if (map != null)
        {
            var fg = Native.GetForegroundWindow();
            Native.GetWindowThreadProcessId(fg, out var fgPid);
            if (DateTime.Now - map.Captured > MaxScreenshotAge) staleWhy = "the latest screenshot is more than 90 seconds old";
            // (second mouse: the agent's window may sit behind the user's; borrowed steps bring it back to the front)
            else if (!secondMouse && map.Foreground != IntPtr.Zero && fg != map.Foreground && fgPid != (uint)Environment.ProcessId && actions.Any(x => NeedsScreen(x) || (x.Get("element") != null && !Checks.IsCheck(x))))
                staleWhy = "a different window is in front now than in the latest screenshot";
            else if (map.InputEpoch != InputEpoch && actions.Any(x => NeedsScreen(x) || (x.Get("element") != null && !Checks.IsCheck(x))))
                staleWhy = "Computah's clicks and keys (another session's, or ones with no screenshot after them) changed the screen since the latest screenshot";
            else stale = false;
        }
        // The user moved the mouse: ask whether to stop (askStop; true = stop) instead of stopping outright. On
        // Continue the pointer goes back where the step needs it; if another window came to the front meanwhile,
        // the aimed steps wait for a fresh screenshot. Without askStop any movement stops, as before.
        // the person chose Continue in the last 2 minutes (this batch or an earlier one): moves wait for a pause, no new card
        // this session's own memory of a Continue (never another session's), and only for a short while
        bool continued = memo != null && Environment.TickCount64 - memo.At < ContinueMemo.GraceMs;
        async Task<Result?> MovedCheck(int ai, Point? target)
        {
            if (!Moved(expected)) return null;
            if (!Native.PersonUsedInputSinceComputah())
            {
                // the pointer moved, but not by the person (a dialog snapped it, an app placed it). A click goes where the
                // pointer is, so put it back on the step's target first; with no target, carry on from where it is.
                if (target is { } back)
                {
                    Native.SetCursorPos((int)back.X, (int)back.Y);
                    await Task.Delay(30);
                    expected = back;
                    if (!Moved(back)) return null;
                    // Still not there, and no real input: something else keeps moving it (a remote-control app, a pen
                    // tablet, a virtual machine's mouse sync). Asking the person would loop: the card comes back every
                    // step. Stop with the reason instead.
                    Native.GetCursorPos(out var at);
                    Paths.Log($"pointer: moved without user input (wanted {back.X},{back.Y}, it stays at {at.X},{at.Y}, idle {SecondMouse.IdleMs()} ms)");
                    return new(false, "something other than you keeps moving the pointer (a remote-control app, a pen tablet or a virtual machine?), so clicks can't land where they should", done);
                }
                else
                {
                    Native.GetCursorPos(out var now);
                    expected = new Point(now.X, now.Y);
                    return null;
                }
            }
            var fgBefore = Native.GetForegroundWindow();
            if (askStop == null) return new(false, "you moved the mouse", done);
            if (!continued)
            {
                bool stopIt = await askStop(esc);
                if (esc.Pressed) return new(false, "you pressed Esc", done);
                if (stopIt) return new(false, "you moved the mouse and chose Stop", done);
                continued = true;
                if (memo != null) memo.At = Environment.TickCount64;
                Paths.Log($"pointer: you moved the mouse, chose Continue (idle {SecondMouse.IdleMs()} ms)");
            }
            // After Continue (or the card timing out) the hand is usually still on the mouse: wait for them to let go
            // instead of grabbing the pointer back and asking again, which they'd see as the card coming back in a loop.
            // Later moves in this batch wait the same way, without a new card. Esc still stops.
            await SecondMouse.WaitForPause(esc, 900, 15000);
            if (esc.Pressed) return new(false, "you pressed Esc", done);
            if (SecondMouse.IdleMs() < 900)
            {
                Paths.Log("pointer: still in use after 15 s, stopped");
                return new(false, "you kept using the mouse, so Computah stopped", done);
            }
            Native.GetCursorPos(out var c);
            expected = new Point(c.X, c.Y);
            if (!stale && Native.GetForegroundWindow() != fgBefore)
            {
                stale = true;
                staleWhy = "you used the mouse meanwhile and a different window is in front now";
            }
            if (target is not { } t) return null;
            if (stale) return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(), staleWhy);
            await Glide(esc, expected, t);
            expected = t;
            await Task.Delay(120);
            if (esc.Pressed) return new(false, "you pressed Esc", done);
            return await MovedCheck(ai, target); // moved again while it went back
        }

        for (int ai = 0; ai < actions.Count; ai++)
        {
            var a = actions[ai];
            if (esc.Pressed) return new(false, "you pressed Esc", done);
            if (secondMouse && !borrowed) { Native.GetCursorPos(out var mine); expected = new Point(mine.X, mine.Y); } // the mouse is theirs
            else if (await MovedCheck(ai, null) is { } r0) return r0;

            var type = (a.Get("type") ?? "").ToLowerInvariant();
            // name="…": the control is looked up now, in the window as it is (fresh by nature: no screenshot needed to
            // be recent); it joins the map's list as a stand-in element, so it's aimed, checked and clicked like one
            bool fresh = false;
            if (Named(a) is { } wanted)
            {
                if (map?.Elements == null)
                    return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                               "there was no screenshot yet to aim from (look once first)");
                var into = secondMouse ? (LastWorkedIn != IntPtr.Zero ? LastWorkedIn : WorkWindow(map.Foreground, map.Captured, focusTarget, targetSeen)) : IntPtr.Zero;
                var (found, notFound) = await FindNamed(a, wanted, into, esc);
                if (esc.Pressed) return new(false, "you pressed Esc", done);
                if (found == null) return new(true, null, done, CheckFailed: $"{Describe(a)}: {notFound}", ChecksPassed: passed);
                var stand = found with { Id = System.Threading.Interlocked.Increment(ref namedIds) };
                map.Elements.Items.Add(stand);
                a.Attr["element"] = stand.Id.ToString();
                a.Attr[NamedMark] = "1";
                fresh = true;
            }
            // second mouse: an element step in the background (UI Automation), without touching the user's mouse
            if (secondMouse && type is "click" or "type" or "scroll" && (!stale || fresh) && map?.Elements != null && !Checks.IsCheck(a)
                && int.TryParse((a.Get("element") ?? "").Trim().TrimStart('#').Trim('[', ']'), out var bgId) && map.Elements.Get(bgId) is { } bgEl)
            {
                await SecondMouse.ShowAsync(new Point(bgEl.Rect.X + bgEl.Rect.Width / 2.0, bgEl.Rect.Y + bgEl.Rect.Height / 2.0), type == "click");
                var bg = await SecondMouse.TryAsync(bgEl, type, a);
                if (esc.Pressed) return new(false, "you pressed Esc", done);
                if (bg.Outcome == SecondMouse.Outcome.Done)
                {
                    done.Add(Describe(a) + " (in the background" + (bg.Why != null ? ": " + bg.Why : "") + ")");
                    if (!await esc.Wait(140)) return new(false, "you pressed Esc", done);
                    // a dialog it opened is in front of what the remaining steps aimed at: they wait for a fresh look
                    if (bg.Why == "it opened a dialog")
                        return new(true, null, done, actions.Skip(ai + 1).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                                   $"\"{Describe(a)}\" opened a dialog", ForceLook: true);
                    continue;
                }
                // it may have happened: never redo it with the real mouse (a second Pay / Send); look first
                if (bg.Outcome == SecondMouse.Outcome.Unknown)
                    return new(true, null, done, actions.Skip(ai + 1).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                               $"the app was slow or errored after \"{Describe(a)}\" ({bg.Why}): it may or may not have happened, so check the screen before redoing it",
                               ForceLook: true);
                // NotRun: nothing was touched, the real mouse may do it
            }
            // second mouse: any other step that needs the real mouse or keyboard borrows them while the user pauses
            if (secondMouse && !borrowed && type is "click" or "move" or "scroll" or "drag" or "type" or "key" or "focus")
            {
                await SecondMouse.WaitForPause(esc);
                if (esc.Pressed) return new(false, "you pressed Esc", done);
                // no pause in 15 s: borrowing now would bring the agent's window up under their typing
                if (SecondMouse.IdleMs() < 900) return new(false, "you kept using the mouse or keyboard, so Computah didn't borrow them", done);
                userFg = Native.GetForegroundWindow();
                Native.GetCursorPos(out userCursor);
                var work = WorkWindow(map?.Foreground ?? IntPtr.Zero, map?.Captured, focusTarget, targetSeen);
                if (SecondMouse.Usable(work) && work != userFg) { Native.BringToFront(work); await Task.Delay(180); }
                expected = new Point(userCursor.X, userCursor.Y);
                borrowed = true;
            }
            if (type == "look")
            {
                look = true;
                if (a.Get("force") is "true" or "1" or "yes") forceLook = true;
                // look monitor="N": the next capture shows that monitor
                if (int.TryParse(a.Get("monitor"), out var mn) && Monitors.Get(mn) != null) { lookMonitor = mn; continue; }
                // look element="N" / x,y: centre the next (narrow) view there
                if (map != null && !stale && (a.Get("element") != null || a.Get("x") != null) && map.ResolveElement(a, "look") && Target(a, "x", "y", map) is { } at)
                    lookAt = new System.Drawing.Point((int)at.X, (int)at.Y);
                continue;
            }
            // element="N": aim at that element (exact). Typing into one clicks it first.
            if (a.Get("element") != null && (!stale || fresh) && map != null && !Checks.IsCheck(a))
            {
                if (!map.ResolveElement(a, "click"))
                    return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                               $"element {a.Get("element")} is not in the latest element list");
                // the screen may have moved on since the list (a click navigated, Enter opened a page): make sure the
                // element is really still there before clicking it
                if (type is "click" or "type" && int.TryParse((a.Get("element") ?? "").Trim().TrimStart('#').Trim('[', ']'), out var eid)
                    && map.Elements?.Get(eid) is { } listed && await StillThere(listed) == false)
                    return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                               $"the screen changed since the element list (element {eid} \"{listed.Name}\" isn't there any more)", ForceLook: true);
                if ((a.Get("type") ?? "").ToLowerInvariant() == "type")
                {
                    var at = Target(a, "x", "y", map);
                    if (at != null)
                    {
                        flash?.Invoke(at.Value);
                        await Glide(esc, expected, at.Value);
                        expected = at.Value;
                        await Task.Delay(180);
                        if (esc.Pressed) return new(false, "you pressed Esc", done);
                        if (await MovedCheck(ai, at.Value) is { } r1) return r1;
                        if (ClickBlocked(at.Value) is { } no1) return new(false, no1, done);
                        Native.Click("left", 1);
                        await Task.Delay(150);
                    }
                }
            }
            // image="K" that the latest screenshot didn't have: never guess where it was
            if (map != null && a.Get("image") != null && a.Get("element") == null && !map.HasImage(a.Image))
                return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                           $"image {a.Image} wasn't in the latest screenshot (aim with element=\"N\" or plain x/y)");
            // after Enter or a window change, plain x/y aims come from a screen that may be gone (element aims are checked above)
            if ((coordsStale || map?.CoordsUnseen == true) && NeedsScreen(a) && a.Get("element") == null)
                return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                           coordsStale ? "the screen may have changed (Enter was pressed or another window came up): aim from a fresh screenshot"
                                       : "your last screenshot is older than the screen now (the result after your checks had only the element list): aim with element=\"N\" or name=\"…\", or look with force=\"true\" before aiming with x/y",
                           ForceLook: true);
            if ((NeedsScreen(a) || (a.Get("element") != null && !Checks.IsCheck(a))) && stale && !fresh)
                return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(), staleWhy);

            // where it aims must be a point of the screenshot, on a monitor that's still there: a missing x/y was
            // skipped silently before (the next steps then typed into whatever had focus), and a point off the
            // screenshot lands blind on another monitor or is clamped by Windows onto a screen edge
            if (map != null && NeedsScreen(a) && AimProblem(a, map, Monitors.All()) is { } aimWhy)
                return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(), aimWhy, ForceLook: true);

            // a step before may have locked the screen or raised a security prompt (win+l, an installer): what follows
            // would be dropped by Windows and still listed as done
            if (ai > 0 && type is "click" or "move" or "scroll" or "drag" or "type" or "key" && !InputReachable())
                return new(false, "the screen locked or a Windows security prompt came up, where Computah's clicks and keys don't reach: the rest didn't run", done);

            // an app running as administrator: Windows drops a normal app's clicks and keys there without an error,
            // so they'd be listed as done while nothing happened (and the agent would retry blind)
            if (type is "click" or "scroll" or "drag" or "type" or "key")
            {
                var into = type is "type" or "key" ? Native.GetForegroundWindow()
                         : map != null && Target(a, type == "drag" ? "x1" : "x", type == "drag" ? "y1" : "y", map) is { } at0 ? Native.RootWindowAt((int)at0.X, (int)at0.Y)
                         : IntPtr.Zero;
                if (ElevationBlocks(into))
                    return new(false, $"\"{Native.WindowTitle(into)}\" runs with more rights than Computah (as administrator, or protected), and Windows doesn't let Computah's clicks and keys reach it " +
                                      "(start Computah as administrator to control it): nothing more was run", done);
            }

            // another session's card or chat may have come to the front meanwhile (it asked for an OK): a typed text or
            // Enter would land in it, maybe on its Run button
            if (type is "type" or "key" && !TakesKeys(Native.GetForegroundWindow()) && Native.GetForegroundWindow() != IntPtr.Zero)
                return new(false, "a Computah window came to the front, so the keys weren't sent (they'd have gone into it)", done);

            // a step before may have brought a private app to the front: typing never goes into it
            if (type is "type" or "key" && PrivateApps.IsPrivate(Native.GetForegroundWindow(), Settings.Load()))
                return new(false, $"step {ai + 1} ({Describe(a)}) would type into a private app, which the user keeps off limits: it wasn't run", done);

            switch (type)
            {
                case "click":
                case "move":
                {
                    var p = Target(a, "x", "y", map!);
                    if (p == null) continue;
                    flash?.Invoke(p.Value);
                    await Glide(esc, expected, p.Value);
                    expected = p.Value;
                    await Task.Delay(type == "click" ? 100 : 60);
                    if (esc.Pressed) return new(false, "you pressed Esc", done);
                    if (await MovedCheck(ai, p.Value) is { } r2) return r2;
                    if (type == "click")
                    {
                        // a taskbar button of the app already in front minimizes it (a toggle): undo that at once, so
                        // "click its taskbar button to bring it forward" never ends up hiding it
                        var front = Native.GetForegroundWindow();
                        bool onTaskbar = OnTaskbar(a, map) || Native.IsTaskbarAt((int)p.Value.X, (int)p.Value.Y);
                        // the other open windows: if they go down with it, the click minimized everything (Show desktop),
                        // which is what was asked
                        var others = onTaskbar ? Monitors.Windows(8).Select(w => w.Handle).Where(h => h != front).ToList() : new List<IntPtr>();
                        if (ClickBlocked(p.Value) is { } no2) return new(false, no2, done);
                        // the button of the app already in front (it often came to the front when Computah's chat
                        // stepped aside for the steps): the click would only minimize it, and it would be put back
                        // while the next screenshot is taken. It's where it should be: no click.
                        // (a right-click opens its jump list, a middle-click a new window: those go ahead). Only when
                        // more input follows (it was brought forward to be used); a click with nothing after may mean
                        // "minimize it": that goes ahead and isn't undone
                        bool leftClick = (a.Get("button")?.ToLowerInvariant() ?? "left") == "left";
                        bool laterInput = actions.Skip(ai + 1).Any(x => SendsInput(x) && !Checks.IsCheck(x))
                                          // a check after it (app="notepad"…) means it's wanted in front: not "minimize it"
                                          || actions.Skip(ai + 1).Any(Checks.IsCheck);
                        bool ownButton = onTaskbar && leftClick && front != IntPtr.Zero && !Native.IsIconic(front) && !IsOwn(front) && ActionSafety.TaskbarButtonIsFor(front, p.Value);
                        // "minimize it" only for an app that was in front in the screenshot the agent aimed with (it
                        // saw it there and chose its button). One that came forward only because Computah's chat stepped
                        // aside (Windows gave it the focus: seen on some PCs, not others) was clicked to bring it forward,
                        // and it's there already: the click would minimize it right as the chat comes back.
                        bool seenInFront = map != null && map.Foreground == front;
                        if (ownButton)
                            Paths.Log($"taskbar click: \"{Native.WindowTitle(front)}\" already in front ({(seenInFront ? "in front in the screenshot" : "came forward when the chat stepped aside")}, {(laterInput ? "more input after" : "nothing after")})");
                        var decided = OwnTaskbarClick(ownButton, laterInput, seenInFront);
                        if (decided == TaskbarClick.Minimize) minimizedOnPurpose = front;
                        if (decided == TaskbarClick.Skip)
                        {
                            switchedApp = true;
                            done.Add("(that app was already in front, so Computah didn't click its taskbar button: that would have minimized it)");
                            break;
                        }
                        if (onTaskbar) switchedApp = true;
                        int clicks = int.TryParse(a.Get("count"), out var c) ? c : 1;
                        // a double-click on a taskbar button opens the app and minimizes it again at once
                        if (onTaskbar && leftClick && clicks > 1) { clicks = 1; done.Add("(a taskbar button takes one click: a second one would have minimized the app again)"); }
                        Native.Click(a.Get("button")?.ToLowerInvariant() ?? "left", clicks);
                        if (onTaskbar && front != IntPtr.Zero && front != minimizedOnPurpose)
                        {
                            await Task.Delay(350);
                            if (Native.IsIconic(front) && !AllWentDown(others, h => Native.IsIconic(h) || !Native.IsWindowVisible(h)))
                            {
                                Native.BringToFront(front);
                                done.Add($"(that app was already in front: its taskbar button would have minimized it, so Computah kept it open)");
                            }
                        }
                    }
                    break;
                }
                case "scroll":
                {
                    var p = Target(a, "x", "y", map!);
                    if (p == null) continue;
                    await Glide(esc, expected, p.Value);
                    expected = p.Value;
                    if (esc.Pressed) return new(false, "you pressed Esc", done);
                    if (await MovedCheck(ai, p.Value) is { } r3) return r3;
                    int amount = ScrollAmount(a.Get("amount"));
                    for (int i = 0; i < Math.Abs(amount); i++)
                    {
                        if (esc.Pressed) return new(false, "you pressed Esc", done);
                        Native.Wheel(Math.Sign(amount));
                        await Task.Delay(35);
                    }
                    break;
                }
                case "drag":
                {
                    var p1 = Target(a, "x1", "y1", map!);
                    var p2 = Target(a, "x2", "y2", map!);
                    if (p1 == null || p2 == null) continue;
                    await Glide(esc, expected, p1.Value);
                    expected = p1.Value;
                    if (esc.Pressed) return new(false, "you pressed Esc", done);
                    if (await MovedCheck(ai, p1.Value) is { } r4) return r4;
                    Native.MouseDown();
                    await Task.Delay(80);
                    await Glide(esc, p1.Value, p2.Value, 18);
                    if (esc.Pressed)
                    {
                        // never leave the button down, and don't drop at a random spot: let go where it started
                        Native.SetCursorPos((int)p1.Value.X, (int)p1.Value.Y);
                        Native.MouseUp();
                        return new(false, "you pressed Esc", done);
                    }
                    await Task.Delay(60);
                    Native.MouseUp();
                    expected = p2.Value;
                    break;
                }
                case "type":
                {
                    // in small chunks, so Esc stops a long text part-way
                    var text = a.Get("text") ?? "";
                    foreach (var chunk in TypeChunks(text))
                    {
                        if (esc.Pressed) return new(false, "you pressed Esc", done);
                        if (!InputReachable()) return new(false, "the screen locked or a Windows security prompt came up while typing", done);
                        Native.TypeText(chunk);
                        await Task.Delay(8);
                    }
                    // a line break is Enter: it can send or submit, and the screen the next aims come from may be gone
                    if (text.IndexOfAny(new[] { '\n', '\r' }) >= 0) coordsStale = true;
                    break;
                }
                case "key":
                {
                    var keys = a.Get("keys") ?? "";
                    if (SwitchesApp(keys)) switchedApp = true;
                    bool ok = true;
                    // the agent's own Esc must not count as the user stopping it
                    esc.Ignoring(() => ok = Native.PressKeys(keys), keys.Split('+').Any(k => k.Trim().ToLowerInvariant() is "esc" or "escape"));
                    // skipping it and going on ran the next steps on a premise that was false (typing into the wrong place)
                    if (!ok) return new(true, null, done, actions.Skip(ai).Where(x => (x.Get("type") ?? "") != "look").Select(Describe).ToList(),
                                        $"\"{keys}\" isn't a key combination Computah knows (write it like ctrl+shift+s, enter, f5, ctrl+plus, ctrl+/; a character that needs AltGr on this keyboard, like @ on a German one, is typed with <action type=\"type\" text=\"@\"/>), so it and the steps after it didn't run");
                    if (keys.Split('+').Any(k => k.Trim().ToLowerInvariant() is "enter" or "return")) coordsStale = true;
                    break;
                }
                case "wait":
                    if (!await esc.Wait(Math.Clamp(int.TryParse(a.Get("ms"), out var ms) ? ms : 500, 0, 5000)))
                        return new(false, "you pressed Esc", done);
                    break;
                case "check":
                {
                    // a deterministic check: proves the steps before it worked; a failure stops the batch
                    var (ok, why) = await Checks.RunAsync(a, esc);
                    if (esc.Pressed) return new(false, "you pressed Esc", done);
                    if (!ok) return new(true, null, done, CheckFailed: $"{Checks.Describe(a)}: {why}", ChecksPassed: passed);
                    passed.Add(Checks.Describe(a));
                    if (a.Get("window") != null) coordsStale = true;   // a window came up: its contents weren't in the screenshot
                    continue;
                }
                case "focus":
                {
                    var err = focusPlayground == null ? "no playgrounds in this session" : await WithDeadline(focusPlayground(a), esc, 8000);
                    if (err != null)
                    {
                        if (esc.Pressed) return new(false, "you pressed Esc", done);
                        // it may still come up late, in the middle of the next steps: they aim from a fresh look
                        done.Add($"(couldn't bring playground {a.Get("playground") ?? a.Get("title")} to the front: {err})");
                        stale = true; staleWhy = "a playground was still coming to the front";
                        continue;
                    }
                    await Task.Delay(600); // let it come up and repaint before the next step or the screenshot
                    stale = true; staleWhy = "a different window came to the front, so the old screenshot no longer matches";
                    break;
                }
                default:
                    done.Add($"(skipped unknown action \"{type}\")");
                    continue;
            }
            done.Add(Describe(a));
            // a moment for the app to take it in: longer after keys (focus may move: Win, Alt+Tab, Ctrl+L)
            if (!await esc.Wait(type == "key" ? 140 : 60)) return new(false, "you pressed Esc", done);
        }
        return new(look, null, done, LookAt: lookAt, LookMonitor: lookMonitor, ChecksPassed: passed, ForceLook: forceLook, Minimized: minimizedOnPurpose, AskedForLook: forceLook);
        }
        finally
        {
            // give the mouse and the user's window back
            if (borrowed)
            {
                LastWorkedIn = Native.GetForegroundWindow();
                Native.SetCursorPos(userCursor.X, userCursor.Y);
                // personFront: the window the person was in before Computah's chat stepped aside. In Computah's own
                // chat (they asked for these steps there) they had no window of their own: what was in front after the
                // chat hid is only what Windows picked, and putting it back would cover (or, from its taskbar button,
                // look like it minimized) the app the steps just brought forward. Seen on another PC with Notepad.
                bool fromChat = personFront != IntPtr.Zero && IsOwn(personFront);
                if (switchedApp && Native.GetForegroundWindow() != userFg)
                    Paths.Log($"second mouse: the steps switched to \"{Native.WindowTitle(Native.GetForegroundWindow())}\", it stays in front (not \"{Native.WindowTitle(userFg)}\")");
                else if (GivesFrontBack(fromChat || switchedApp, SecondMouse.Usable(userFg), Native.GetForegroundWindow() != userFg))
                {
                    Paths.Log($"second mouse: \"{Native.WindowTitle(userFg)}\" given back the front (was \"{Native.WindowTitle(Native.GetForegroundWindow())}\")");
                    Native.BringToFront(userFg);
                }
                else if (fromChat && Native.GetForegroundWindow() != userFg)
                    Paths.Log($"second mouse: steps asked from the chat, \"{Native.WindowTitle(Native.GetForegroundWindow())}\" stays in front");
            }
        }
    }

    /// The windows that were open all went down at once (minimized, or hidden by Show desktop): not one app's toggle.
    internal static bool AllWentDown(List<IntPtr> others, Func<IntPtr, bool> down) => others.Count > 0 && others.All(down);

    /// How long the window keys go to may have gone unseen: past this, they wait for a fresh look. Longer than the
    /// 90 s of aimed steps: a slow model's step or a card approved later must not loop on looks.
    internal static readonly TimeSpan KeyboardTargetAge = TimeSpan.FromMinutes(5);

    /// Why a keyboard batch waits for a fresh look, or null.
    internal static string? KeyboardHoldBack(bool exists, bool own, TimeSpan seenAgo) =>
        !exists ? "the window they were meant for has closed"
        : own ? "the window in front was Computah's own, not the app they're meant for"
        : seenAgo > KeyboardTargetAge ? "the window they'd go to was last seen more than 5 minutes ago, so it may not be the one you mean"
        : null;

    /// Whether keys may go to this window: not Computah's own chat or cards (a canvas or the browser may).
    public static bool TakesKeys(IntPtr h) => h != IntPtr.Zero && !IsOwn(h);

    /// Computah's own chat or cards (not a canvas or the browser, which are the user's work and take keys).
    static bool IsOwn(IntPtr h)
    {
        Native.GetWindowThreadProcessId(h, out var pid);
        return pid == (uint)Environment.ProcessId && !Monitors.IsWork(h);
    }

    /// Whether Windows keeps our input out of a window (its app runs as administrator; replaceable in tests).
    internal static Func<IntPtr, bool> ElevationBlocks = Native.InputBlockedByElevation;

    /// Why a click at this spot can't happen now, or null: checked at the moment of the click, since a step before
    /// may have brought another window there (a private app, one running as administrator) or locked the screen.
    static string? ClickBlocked(Point p)
    {
        if (!InputReachable()) return "the screen locked or a Windows security prompt came up, where Computah's clicks don't reach: the rest didn't run";
        var under = Native.RootWindowAt((int)p.X, (int)p.Y);
        if (under != IntPtr.Zero && IsOwn(under)) return "a Computah window is at that spot now (it isn't in screenshots): it wasn't clicked. Look again, or wait for it to go";
        if (PrivateApps.IsPrivate(under, Settings.Load())) return "that spot is on a private app now, which the user keeps off limits: it wasn't clicked";
        if (ElevationBlocks(under)) return $"\"{Native.WindowTitle(under)}\" runs with more rights than Computah (as administrator, or protected), and Windows doesn't let Computah's clicks reach it (start Computah as administrator to control it)";
        return null;
    }

    /// A step's own wait, with a deadline and Esc (a hung browser kept "focus" waiting, Esc unheard).
    internal static async Task<string?> WithDeadline(Task<string?> work, EscWatch esc, int ms)
    {
        var done = await Task.WhenAny(work, Task.Delay(ms), esc.PressedTask);
        if (done == work) return await work;
        return esc.Pressed ? "you pressed Esc" : $"it didn't answer within {ms / 1000} s";
    }

    /// The real mouse and keyboard, for one session at a time (BubbleWindow.RunActions holds it while its steps run).
    public static readonly System.Threading.SemaphoreSlim InputGate = new(1, 1);

    /// Goes up each time a session's steps end (the gate is let go): a screenshot captured before another session's
    /// steps shows a screen that may be gone, even with the same window in front.
    static long inputEpoch;
    public static long InputEpoch => System.Threading.Interlocked.Read(ref inputEpoch);
    public static void InputDone() => System.Threading.Interlocked.Increment(ref inputEpoch);

    /// A step that sends real clicks or keys (not a look, wait, check or tripwire).
    public static bool SendsInput(HintTag a) =>
        (a.Get("type") ?? "").ToLowerInvariant() is "click" or "move" or "scroll" or "drag" or "type" or "key" or "focus" && !Checks.IsCheck(a);

    /// Whether clicks and keys reach the screen (replaceable in tests).
    internal static Func<bool> InputReachable = Native.InputDesktopReachable;

    /// What's at a screen point right now: the element there and up to 3 of its parents (replaceable in tests).
    internal static Func<Point, List<(string Name, ControlType Type, System.Drawing.Rectangle Rect)>> HitTest = HitTestNow;

    static List<(string Name, ControlType Type, System.Drawing.Rectangle Rect)> HitTestNow(Point p)
    {
        var list = new List<(string, ControlType, System.Drawing.Rectangle)>();
        var e = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
        // web pages nest deep (div > span > text inside a button): up to 8 levels
        for (int i = 0; e != null && i < 9; i++, e = TreeWalker.ControlViewWalker.GetParent(e))
        {
            var r = e.Current.BoundingRectangle;
            list.Add((UiElements.ListName(e), e.Current.ControlType,
                      r.IsEmpty ? System.Drawing.Rectangle.Empty : new System.Drawing.Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height)));
        }
        return list;
    }

    /// Whether the listed element is still what's at its spot: the thing there (or a parent) has its name and kind, or
    /// its box. Null when Windows didn't answer in 150 ms (then the click goes ahead as before: never worse than now).
    internal static async Task<bool?> StillThere(UiElement listed)
    {
        var centre = new Point(listed.Rect.X + listed.Rect.Width / 2.0, listed.Rect.Y + listed.Rect.Height / 2.0);
        var look = Task.Run(() => HitTest(centre));
        if (await Task.WhenAny(look, Task.Delay(150)) != look) return null;
        List<(string Name, ControlType Type, System.Drawing.Rectangle Rect)> hits;
        try { hits = await look; } catch { return null; }
        if (hits.Count == 0) return null;
        var types = UiElements.TypesOf(listed.Type);
        static bool Near(System.Drawing.Rectangle a, System.Drawing.Rectangle b) =>
            Math.Abs(a.X - b.X) <= 4 && Math.Abs(a.Y - b.Y) <= 4 && Math.Abs(a.Width - b.Width) <= 4 && Math.Abs(a.Height - b.Height) <= 4;
        // the element itself (or one of its up to 8 parents: the hit is the innermost thing at that spot) by name and
        // kind, or by box
        if (hits.Any(h => (h.Name == listed.Name && (types.Count == 0 || types.Contains(h.Type))) || Near(h.Rect, listed.Rect))) return true;
        // a context menu or dropdown that's still open where the item was (Slack/Chrome menus don't hit-test by item):
        // not proven gone, so the click goes ahead
        if (Native.PopupStillShown((IntPtr)listed.Window, (int)centre.X, (int)centre.Y)) return null;
        return false;
    }

    /// The click aims at a button of the Windows taskbar (by element, or a point inside a taskbar element).
    static bool OnTaskbar(HintTag a, ScreenMap? map)
    {
        var els = map?.Elements;
        if (els == null) return false;
        UiElement? el = int.TryParse((a.Get("element") ?? "").Trim().TrimStart('#').Trim('[', ']'), out var id) ? els.Get(id) : null;
        if (el == null && Target(a, "x", "y", map!) is { } p)
            el = els.Items.Where(e => e.Rect.Contains((int)p.X, (int)p.Y)).OrderBy(e => e.Rect.Width * e.Rect.Height).FirstOrDefault();
        return el != null && els.Windows.Any(w => w.Handle == el.Window && w.Taskbar);
    }

    static Point? Target(HintTag a, string kx, string ky, ScreenMap map)
    {
        double x = a.Num(kx), y = a.Num(ky);
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return null;
        var p = map.ToScreen(x, y, a.Image);
        var m = map.Monitor;
        // aimed at the very edge (a scrollbar, a corner): up to EdgeSlack past it counts as the edge
        if (m.Width > 0 && Inflate(m, EdgeSlack).Contains((int)Math.Floor(p.X), (int)Math.Floor(p.Y)))
            p = new Point(Math.Clamp(p.X, m.Left, m.Right - 1), Math.Clamp(p.Y, m.Top, m.Bottom - 1));
        return new Point(Math.Round(p.X), Math.Round(p.Y));
    }

    const int EdgeSlack = 3;
    static System.Drawing.Rectangle Inflate(System.Drawing.Rectangle r, int by) => System.Drawing.Rectangle.Inflate(r, by, by);

    /// Why an aimed step can't run where it aims, or null: no usable x/y, a point outside the screenshot, or on a
    /// monitor that's gone.
    internal static string? AimProblem(HintTag a, ScreenMap map, List<System.Drawing.Rectangle> monitors)
    {
        var type = (a.Get("type") ?? "").ToLowerInvariant();
        var pairs = type == "drag" ? new[] { ("x1", "y1"), ("x2", "y2") } : new[] { ("x", "y") };
        foreach (var (kx, ky) in pairs)
        {
            if (Target(a, kx, ky, map) is not { } p)
                return $"step \"{Describe(a)}\" has no usable {kx}/{ky} (write {kx}=\"…\" {ky}=\"…\" in double quotes, or element=\"N\")";
            // a drag's end may be on another monitor ("move it to my second screen"); where it starts must be seen
            if (kx != "x2" && map.Monitor.Width > 0 && !map.Monitor.Contains((int)p.X, (int)p.Y))
                return "that point is outside the screenshot: aim at something in it";
            if (!OnAnyScreen(p, monitors))
                return "that point is off every screen now (the monitors changed): aim from a fresh screenshot";
        }
        return null;
    }

    /// The text to type in chunks of about 12 (Esc is checked between them): line breaks made one "\n" each over
    /// the whole text first (a "\r\n" split across two chunks was two Enters), and never a chunk ending half-way
    /// through a character made of two UTF-16 units (an emoji).
    internal static List<string> TypeChunks(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var chunks = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            int n = Math.Min(12, text.Length - i);
            if (n > 1 && i + n < text.Length && char.IsHighSurrogate(text[i + n - 1])) n--;
            chunks.Add(text.Substring(i, n));
            i += n;
        }
        return chunks;
    }

    /// Wheel notches from amount="…": whole or not, padded or not, its sign kept (-2.5 is 3 up, not 3 down); 3 down
    /// when missing or unreadable; at most 30.
    internal static int ScrollAmount(string? raw)
    {
        if (raw == null || !double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            || double.IsNaN(v) || double.IsInfinity(v)) return 3;
        return (int)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), -30, 30);
    }

    /// Whether a screen point is on one of the monitors.
    internal static bool OnAnyScreen(Point p, List<System.Drawing.Rectangle> monitors) =>
        monitors.Any(m => p.X >= m.Left && p.X < m.Right && p.Y >= m.Top && p.Y < m.Bottom);

    /// Visible, quick cursor glide so the user sees where Computah is going.
    static async Task Glide(EscWatch esc, Point from, Point to, int steps = 6)
    {
        for (int i = 1; i <= steps; i++)
        {
            if (esc.Pressed) return;
            double t = i / (double)steps, e = 1 - Math.Pow(1 - t, 3);
            Native.SetCursorPos((int)Math.Round(from.X + (to.X - from.X) * e), (int)Math.Round(from.Y + (to.Y - from.Y) * e));
            await Task.Delay(12);
        }
    }

    static readonly TimeSpan MaxScreenshotAge = TimeSpan.FromSeconds(90);

    /// A session's last "Continue" on the stop card: for a short while after it, moving the mouse waits for a pause
    /// instead of asking again (the hand is still on it). One per session: another session's Continue never counts.
    public sealed class ContinueMemo
    {
        public const long GraceMs = 30_000;
        public long At = -1_000_000;
    }

    static bool Moved(Point expected)
    {
        Native.GetCursorPos(out var c);
        return Math.Abs(c.X - expected.X) > 8 || Math.Abs(c.Y - expected.Y) > 8;   // a few pixels of sensor drift aren't a move
    }

    static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";
}

/// Watches Esc every few milliseconds while actions run (or for a whole look → act loop), so even a quick tap
/// stops them, whichever window has focus.
public sealed class EscWatch : IDisposable
{
    volatile bool pressed, done;
    public bool Pressed => pressed;
    readonly TaskCompletionSource pressedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// Completes on the first Esc (or Stop): for whoever waits without polling (a control block's worker thinking).
    public Task PressedTask => pressedTcs.Task;
    void MarkPressed() { pressed = true; pressedTcs.TrySetResult(); }

    volatile bool ignoring;
    // an Esc a session's own step presses is seen by every watch (another session's too): none takes it as the person
    static volatile int ignoringAll;

    public EscWatch()
    {
        // clear the "pressed since last call" bit; an Esc still held from before (the one that stopped the last
        // batch) only counts once it's let go and pressed again
        bool heldAtStart = (Native.GetAsyncKeyState(0x1B) & 0x8000) != 0;
        _ = Task.Run(async () =>
        {
            while (!done)
            {
                var state = Native.GetAsyncKeyState(0x1B);
                if (heldAtStart) { if ((state & 0x8000) == 0) heldAtStart = false; }
                else if ((state & 0x8001) != 0 && !ignoring && ignoringAll == 0) MarkPressed();
                await Task.Delay(8);
            }
        });
    }

    /// Runs `press`; when it injects Esc itself (when), that Esc is not taken as the user stopping the actions.
    public void Ignoring(Action press, bool when)
    {
        if (!when) { press(); return; }
        ignoring = true;
        System.Threading.Interlocked.Increment(ref ignoringAll);
        try
        {
            press();
            System.Threading.Thread.Sleep(40);   // let the watcher see the key go up again
            Native.GetAsyncKeyState(0x1B);       // and forget the "was pressed" bit it left behind
        }
        finally { ignoring = false; System.Threading.Interlocked.Decrement(ref ignoringAll); }
    }

    /// Stops the actions as if Esc had been pressed (the hotkey was pressed to talk instead).
    public void Stop() => MarkPressed();

    /// Waits, but returns false as soon as Esc is pressed.
    public async Task<bool> Wait(int ms)
    {
        for (int t = 0; t < ms && !pressed; t += 15) await Task.Delay(Math.Min(15, ms - t));
        return !pressed;
    }

    public void Dispose() => done = true;
}

/// Actions that can't be taken back or that reach other people (sending, submitting, paying, deleting, typing into a
/// terminal) need the user's OK even when control is "on". Screen text can contain instructions written by someone
/// else (a web page, an email), so the agent's judgement alone is not enough for these.
static class ActionSafety
{
    static readonly System.Text.RegularExpressions.Regex Outward = new(
        // English, French, Spanish, German, Arabic
        @"\b(send|submit|pay|buy|purchase|order|checkout|check out|place order|delete|remove|erase|discard|post|publish|tweet|reply( all)?|forward|transfer|confirm|sign( in| up)?|accept|agree|install|uninstall|format|shut ?down|restart|log ?out|unsubscribe" +
        @"|envoyer|soumettre|valider|payer|acheter|commander|supprimer|effacer|publier|r[ée]pondre|transf[ée]rer|confirmer|accepter|installer|d[ée]sinstaller|d[ée]connexion|se d[ée]connecter" +
        @"|enviar|pagar|comprar|eliminar|borrar|publicar|responder|confirmar|aceptar" +
        @"|senden|absenden|bezahlen|kaufen|l[öo]schen|entfernen|ver[öo]ffentlichen|antworten|best[äa]tigen" +
        @"|merge|push|archive|trash|move to trash|share|empty|wipe|reset|allow|grant|run|execute|ex[ée]cuter|autoriser|partager|fusionner|corbeille" +
        @"|download|launch|upload|attach|t[ée]l[ée]charger|lancer|joindre|descargar|subir|adjuntar|herunterladen|hochladen|anh[äa]ngen|تحميل|تنزيل|رفع|إرفاق" +
        @"|إرسال|ارسال|أرسل|حذف|دفع|شراء|نشر|تأكيد|رد)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// Why this batch needs confirmation (empty: it can run).
    public static List<string> Reasons(List<HintTag> acts, ScreenMap? map, IntPtr target)
    {
        bool tab = false;
        return Reasons(acts, map, target, ref tab);
    }

    /// sawTab: a Tab was pressed earlier in the same look → act loop (focus may now sit on a button).
    public static List<string> Reasons(List<HintTag> acts, ScreenMap? map, IntPtr target, ref bool sawTabInLoop)
    {
        var why = new List<string>();
        bool terminal = false;
        if (target != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(target, out var pid);
            try { terminal = ContextCapture.Terminals.Contains(System.Diagnostics.Process.GetProcessById((int)pid).ProcessName); } catch { }
        }
        bool sawTab = sawTabInLoop;
        int lookupMs = NameLookupBudgetMs;   // asking Windows what's at a point: this much in all, per batch (the UI waits)
        if (map?.FocusedTerminal == true) terminal = true;
        foreach (var a in acts)
        {
            var type = (a.Get("type") ?? "").ToLowerInvariant();
            var keys = (a.Get("keys") ?? "").ToLowerInvariant().Replace(" ", "");
            if (type is "click" or "type" && ClickLandsOnTerminal(a, map)) terminal = true;
            if (type == "type" && sawTab && (a.Get("text") ?? "x").Trim().Length == 0 && (a.Get("text") ?? "").Length > 0)
                why.Add("types a space after moving with Tab, which presses whatever button has focus");
            if (type == "key" && keys is "space" or "enter" && sawTab)
                why.Add($"presses {a.Get("keys")} after moving with Tab, which presses whatever button has focus");
            if (type == "key" && keys.Split('+').Contains("tab")) sawTab = true;
            if (type == "key" && (keys.Split('+').Any(k => k is "enter" or "return") || keys is "ctrl+m" or "ctrl+j"))
                why.Add($"presses {a.Get("keys")}, which can send or submit");
            if (type == "key" && keys is "alt+f4" or "ctrl+w" or "ctrl+shift+w" or "shift+delete" or "ctrl+shift+delete")
                why.Add($"presses {a.Get("keys")}, which closes or deletes");
            if (type == "type" && (a.Get("text") ?? "").IndexOfAny(new[] { '\n', '\r' }) >= 0)
                why.Add("types a line break (Enter), which can send or submit");
            if (type is "type" or "key" && terminal)
                why.Add("types into a terminal, where text runs as commands");
            if (type is "click" or "type")
            {
                var name = TargetName(a, map, ref lookupMs, out var unknown);
                if (name != null && Outward.IsMatch(name)) why.Add($"clicks \"{name}\"");
                else if (unknown) why.Add("clicks in an app that didn't say in time what is at that spot");
            }
            if (type == "key" && System.Text.RegularExpressions.Regex.IsMatch(keys, @"^alt\+[a-z0-9]$"))
                why.Add($"presses {a.Get("keys")}, a menu or button shortcut (e.g. Send, Yes)");
            if (type == "click" && a.Get("count") == "2" && ProcessAt(a, map) is "explorer")
                why.Add("double-clicks in File Explorer, which opens files or starts programs");
        }
        sawTabInLoop = sawTab;
        return why.Distinct().ToList();
    }

    /// Why the batch can't run because a step lands on a private app (its point, or keys going to a private window in
    /// front), or null. Checked before anything runs.
    internal static string? PrivateStep(List<HintTag> actions, ScreenMap? map, IntPtr focusTarget)
    {
        var s = Settings.Load();
        if (PrivateApps.Names(s).Count == 0) return null;
        for (int i = 0; i < actions.Count; i++)
        {
            var a = actions[i];
            var type = (a.Get("type") ?? "").ToLowerInvariant();
            var proc = ProcessAt(a, map);
            if (proc == null && type is "type" or "key" && focusTarget != IntPtr.Zero && PrivateApps.IsPrivate(focusTarget, s))
                proc = "the window in front";
            if (proc != null && (proc == "the window in front" || PrivateApps.IsPrivate(proc, s)))
                return $"step {i + 1} ({ActionRunner.Describe(a)}) lands on a private app ({proc}), which the user keeps off limits: nothing was run";
        }
        return null;
    }

    /// The process of the window under an action's target point (null when unknown).
    static string? ProcessAt(HintTag a, ScreenMap? map)
    {
        if (map == null) return null;
        Point p;
        double x = a.Num("x"), y = a.Num("y");
        if (int.TryParse((a.Get("element") ?? "").Trim().TrimStart('#').Trim('[', ']'), out var id) && map.Elements?.Get(id) is { } e)
            p = new Point(e.Rect.X + e.Rect.Width / 2.0, e.Rect.Y + e.Rect.Height / 2.0);
        else if (!double.IsNaN(x) && !double.IsNaN(y)) p = map.ToScreen(x, y, a.Image);
        else return null;
        var pt = new System.Drawing.Point((int)p.X, (int)p.Y);
        var root = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
        if (root == IntPtr.Zero) return null;
        Native.GetWindowThreadProcessId(root, out var pid);
        // Computah's bubble or a card may cover the spot now; it is hidden while acting, so look at what is under it
        if (pid == (uint)Environment.ProcessId)
        {
            var below = Monitors.Windows(60).FirstOrDefault(w => w.Rect.Contains(pt));
            if (below == null) return null;
            Native.GetWindowThreadProcessId(below.Handle, out pid);
        }
        try { return System.Diagnostics.Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); }
        catch { return null; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr WindowFromPoint(System.Drawing.Point p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);

    /// A click (or typing into an element) that lands in a terminal window: what is typed next runs as commands.
    static bool ClickLandsOnTerminal(HintTag a, ScreenMap? map) =>
        ProcessAt(a, map) is { } proc && ContextCapture.Terminals.Contains(proc);

    /// The name of the element an action aims at: by element number, or the element under its x/y.
    internal const int NameLookupBudgetMs = 400;

    /// A name that sends, pays, deletes, publishes… (the words that give a click its card).
    public static bool IsOutward(string name) => Outward.IsMatch(name);


    static string? TargetName(HintTag a, ScreenMap? map, ref int budgetMs, out bool unknown)
    {
        unknown = false;
        var els = map?.Elements;
        // aimed by name: that's what it clicks ("Send", "Supprimer" get their card like a listed one)
        if (ActionRunner.Named(a) is { } named) return named;
        if (int.TryParse((a.Get("element") ?? "").Trim().TrimStart('#').Trim('[', ']'), out var id)) return els?.Get(id)?.Name;
        double x = a.Num("x"), y = a.Num("y");
        if (map == null || double.IsNaN(x) || double.IsNaN(y)) return null;
        var p = map.ToScreen(x, y, a.Image);
        // the element list covers the focused window only and may not be ready (a slow scan): a click anywhere else
        // asks Windows what's there, or "Send"/"Delete" by x/y would run without its card
        if (els?.Items.Where(e => e.Rect.Contains((int)p.X, (int)p.Y)).OrderBy(e => e.Rect.Width * e.Rect.Height).FirstOrDefault()?.Name is { } listed)
            return listed;
        // the budget spent (Electron and Office answer slowly): the rest go without a name, as before the lookup,
        // not each with a card
        if (budgetMs <= 0) return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var name = NameAt(p, budgetMs, out unknown);
        budgetMs -= (int)sw.ElapsedMilliseconds;
        return name;
    }

    /// The name of the clickable thing at a screen point (a button, link or menu item there or just around it, else
    /// the innermost thing's own name), asked of Windows within `ms`: a hung app costs that, not the UI. `unknown`:
    /// an outside app didn't answer in time (Computah's own windows are never asked: no name, no card).
    /// The taskbar button at p is the one of this window alone (its name is the window's title, or the app's name and
    /// "1 running window"): a button for several windows of the app isn't (its click picks among them).
    internal static bool TaskbarButtonIsFor(IntPtr window, Point p)
    {
        try
        {
            if (NameAt(p, 300, out _) is not { Length: > 0 } name) return false;
            // "App - 3 running windows" (its count after the last " - ", in any language)
            var tail = name.Contains(" - ") ? name[(name.LastIndexOf(" - ", StringComparison.Ordinal) + 3)..] : "";
            if (System.Text.RegularExpressions.Regex.Matches(tail, @"\d+").Any(m => int.TryParse(m.Value, out var n) && n > 1)) return false;
            Native.GetWindowThreadProcessId(window, out var pid);
            var names = new List<string> { Native.WindowTitle(window) };
            try { names.Add(System.Diagnostics.Process.GetProcessById((int)pid).ProcessName); } catch { }
            try { if (Native.ProcessPath(pid) is { } path) names.Add(System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription ?? ""); } catch { }
            return ButtonNameMatches(name, names);
        }
        catch { return false; }
    }

    internal static bool ButtonNameMatches(string button, IEnumerable<string> names) =>
        names.Select(n => n.Trim()).Where(n => n.Length >= 3)
             .Any(n => button.Equals(n, StringComparison.OrdinalIgnoreCase) || button.StartsWith(n + " ", StringComparison.OrdinalIgnoreCase)
                       || button.StartsWith(n + " -", StringComparison.OrdinalIgnoreCase) || (n.Length >= 8 && button.Contains(n, StringComparison.OrdinalIgnoreCase)));

    internal static string? NameAt(Point p, int ms, out bool unknown)
    {
        unknown = false;
        try
        {
            var root = GetAncestor(WindowFromPoint(new System.Drawing.Point((int)p.X, (int)p.Y)), 2 /* GA_ROOT */);
            if (root != IntPtr.Zero)
            {
                Native.GetWindowThreadProcessId(root, out var pid);
                // Computah's own window at the spot: its chat or a card (hidden while the steps run, so the click
                // lands on what's under it), a canvas or the browser. Asking UI Automation would wait on this very
                // thread, so no name, and no card for it (the browser tool's own clicks on Send have theirs)
                if (pid == (uint)Environment.ProcessId) return null;
            }
            var look = Task.Run(() => ActionRunner.HitTest(p));
            if (!look.Wait(ms)) { unknown = true; return null; }
            var hits = look.Result;
            // the element and two levels around it: a page's or window's title further up isn't what's clicked
            var near = hits.Take(3).Where(h => !string.IsNullOrWhiteSpace(h.Name)).ToList();
            return near.FirstOrDefault(h => h.Type == ControlType.Button || h.Type == ControlType.Hyperlink || h.Type == ControlType.MenuItem
                                            || h.Type == ControlType.SplitButton).Name
                ?? (hits.Count > 0 && !string.IsNullOrWhiteSpace(hits[0].Name) ? hits[0].Name : null);
        }
        catch { return null; }
    }
}
