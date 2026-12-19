using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Assist;

/// Shifts: "/shift 1h [task]" in the bubble. For that long the agent keeps working on its own: every time it stops
/// (a reply with nothing left to run), Computah tells it the responsible person is away and it must carry on. Things
/// that need the person (a command or action needing approval, an access request) aren't waited for: the agent is told
/// to work around them, and they're listed for the person's return. The person can step in at any time by typing
/// (delivered at the agent's next step) and the shift continues; "/shift off" ends it early. At the end the agent
/// writes a hand-over report.
public partial class BubbleWindow
{
    DateTime? shiftEnd;
    DateTime shiftStarted;          // decisions made since then belong to this shift (Responsible's memory)
    DateTime? shiftPausedUntil;     // usage limit: the shift waits (its remaining time kept) until the agent can work again
    string? lastTurnError;          // the error the last turn ended with (a usage limit pauses the shift)

    /// A note for the person (Telegram) about this session, e.g. the shift pausing on a usage limit.
    public event Action<string>? Notify;
    TimeSpan shiftLength;
    bool shiftReportDue;           // the shift ended while the agent was busy: ask for the report at the next stop
    int shiftIdle, shiftErrors;    // stops in a row with no tool use / errors: wait longer before the next nudge
    int turnTools;                 // tool calls in the current turn
    bool lastTurnProductive;
    bool startingShift;            // the shift's own first message is not the person "stepping in"
    readonly List<string> heldForReturn = new();  // what waits for the person: shown in the report
    readonly List<string> stepIns = new();        // the person's messages typed while the agent was busy
    DispatcherTimer? nudgeTimer, shiftClock;
    string shiftGoal = "";
    readonly List<ResponsibleDecision> responsibleLog = new();  // Responsible's decisions this shift, reported to the person
    System.Threading.CancellationTokenSource? responsibleCts;  // Responsible is deciding (cancelled when the person steps in)
    bool ResponsibleThinking => responsibleCts != null;

    public bool OnShift => shiftEnd != null && !closed;
    /// On a shift the person started: they're away (nobody clicks a card; things wait for their return). Not during the
    /// agent's own plan, which runs while they're here.
    bool Away => OnShift && !selfPlanned;
    /// The running shift is the agent's own plan (<work-for minutes="N"/>: it sized the request itself), not the person's
    /// /shift: they're here, so nobody answers in their place, and it ends with a short summary, not a hand-over report.
    bool selfPlanned;
    string Until => shiftEnd?.ToString("HH:mm") ?? "";
    int MinutesLeft => shiftEnd is { } e ? Math.Max(0, (int)Math.Ceiling((e - DateTime.Now).TotalMinutes)) : 0;

    static readonly Regex ShiftRe = new(@"^\s*/shift\b\s*(?<rest>[\s\S]*)$", RegexOptions.IgnoreCase);
    // "1h", "1h 30m", "1h30" (the glued 30 is minutes); "1h 2 tests…": just 1h, the 2 starts the message
    static readonly Regex DurationRe = new(@"^(?<d>\d+(\.\d+)?\s*(hours?|hrs?|h|minutes?|mins?|m)(?![a-z])(\s*(and\s+|,\s*)?\d+(\.\d+)?\s*(hours?|hrs?|h|minutes?|mins?|m)(?![a-z]))*(\d{1,2}(?=\s|$))?|\d+$)\s*", RegexOptions.IgnoreCase);

    /// "1h", "90m", "1h30m", "1.5 hours", "45" (minutes). Null if it isn't a duration.
    internal static TimeSpan? ParseDuration(string text, out string rest)
    {
        rest = text;
        var m = DurationRe.Match(text.Trim());
        if (!m.Success) return null;
        rest = text.Trim()[m.Length..].Trim();
        double minutes = 0;
        var parts = Regex.Matches(m.Groups["d"].Value, @"(\d+(?:\.\d+)?)\s*([a-z]*)", RegexOptions.IgnoreCase);
        string lastUnit = "";
        foreach (Match p in parts)
        {
            var n = double.Parse(p.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var unit = p.Groups[2].Value;
            if (unit.Length == 0 && lastUnit.StartsWith("m", StringComparison.OrdinalIgnoreCase)) n /= 60;   // "1m30": 30 seconds
            minutes += unit.StartsWith("h", StringComparison.OrdinalIgnoreCase) ? n * 60 : n;   // "1h30": the bare 30 is minutes
            lastUnit = unit;
        }
        return minutes is > 0 and <= 24 * 60 ? TimeSpan.FromMinutes(minutes) : null;
    }

    /// The bubble's "/shift" command. True if the text was one (handled here, not sent).
    bool ShiftCommand(string text)
    {
        var m = ShiftRe.Match(text);
        if (!m.Success) return false;
        var rest = m.Groups["rest"].Value.Trim();
        Expand();
        if (Regex.IsMatch(rest, @"^(off|end|stop|done)\b", RegexOptions.IgnoreCase))
        {
            if (OnShift) EndShift(byPerson: true); else AddNote("No shift is running.");
            return true;
        }
        if (ParseDuration(rest, out var task) is not { } length)
        {
            AddNote(OnShift ? $"On shift until {Until} ({MinutesLeft} min left). \"/shift off\" ends it."
                            : "Start a shift with \"/shift 1h\" (or 30m, 1h30m…), optionally followed by the task. " +
                              "The agent then keeps working on its own until the time is up.");
            return true;
        }
        StartShift(length, task);
        return true;
    }

    /// "/shift …" typed in another of Computah's chats (the browser's): the shift runs here, on what was pointed at there.
    /// Returns what that chat shows.
    internal string ShiftFrom(string where, string context, string text)
    {
        if (closed) return "That session is closed.";
        var m = ShiftRe.Match(text);
        var rest = m.Success ? m.Groups["rest"].Value.Trim() : "";
        if (Regex.IsMatch(rest, @"^(off|end|stop|done)\b", RegexOptions.IgnoreCase))
        {
            if (!OnShift) return "No shift is running.";
            EndShift(byPerson: true);
            return "Shift ended: the session's chat writes its hand-over report.";
        }
        if (ParseDuration(rest, out var task) is not { } length)
            return OnShift ? $"On shift until {Until} ({MinutesLeft} min left). \"/shift off\" ends it." : "Give a length: /shift 30m [task] (1h, 1h30m…).";
        if (!IsVisible) RunInBackground();
        StartShift(length, $"{context}\n\nThe user, in {where}: " + (task.Length > 0 ? task : "carry on with what this is about."));
        return $"Shift started in the session's chat: it works on its own until {Until}. \"/shift off\" ends it.";
    }

    /// /shift from Telegram: "1h [task]", "off", or "" (status). Returns what the bot answers.
    public string ShiftFromTelegram(string args)
    {
        if (closed) return "That session is closed.";
        args = args.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(args, @"^(off|end|stop|done)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (!OnShift) return "No shift is running there.";
            EndShift(byPerson: true);
            return "Shift ended: it's writing its hand-over report (it comes here).";
        }
        if (ParseDuration(args, out var task) is not { } length)
            return OnShift ? $"On shift until {Until} ({MinutesLeft} min left). /shift off ends it." : "Give a length: /shift 1h [task] (30m, 1h30m…).";
        RemoteDriven = true;          // its replies and report come back to Telegram
        if (!IsVisible) RunInBackground();
        StartShift(length, task);
        SaveShift();                  // with the Telegram flag
        return $"Shift {(task.Length > 0 ? "started on that task" : "started")}: it works on its own until {Until}. " +
               "Responsible's decisions and its replies come here; /shift off ends it early.";
    }

    /// Windows was locked or unlocked while this session is on a shift: screen steps can't work while locked.
    public void ScreenLocked(bool locked)
    {
        if (!OnShift || closed) return;
        AddNote(locked ? "Windows is locked: the agent sticks to non-screen work." : "Windows is unlocked: on-screen actions work again.");
        AddReport(locked
            ? "[Computah] Windows is now LOCKED (the person left the computer): clicks, typing on screen and screenshots won't work " +
              "until it's unlocked. Keep working with files, commands and your tools; leave on-screen steps for later and note them."
            : "[Computah] Windows was unlocked: on-screen actions and screenshots work again.");
    }

    /// The agent hit its usage limit: pause the shift until it resets, keeping the time it had left (the end moves
    /// later by the pause). No nudges, no Responsible calls meanwhile. Resumed by the shift clock (ShiftTick).
    void PauseShift(DateTime until)
    {
        if (shiftEnd is not { } end) return;
        var now = DateTime.Now;
        var already = shiftPausedUntil;
        shiftPausedUntil = until;
        shiftEnd = end + (until - (already ?? now)); // only the newly added pause time is added to the end
        CancelNudge();
        shiftWaiting = $"paused: {agent.Name} usage limit until {until:MMM d HH:mm}";
        StatusText.Text = "Shift " + shiftWaiting;
        AddNote($"Shift paused: {agent.Name} hit its usage limit. It carries on at {until:ddd MMM d, HH:mm} with the time it had left (now ends {shiftEnd:MMM d HH:mm}).");
        Notify?.Invoke($"⏸ Shift paused: {agent.Name} hit its usage limit. It resumes on its own at {until:ddd MMM d, HH:mm} with its remaining time (ends {shiftEnd:MMM d HH:mm}).");
        UpdateShiftChip();
        SaveShift();
    }

    void UnpauseShift()
    {
        shiftPausedUntil = null;
        shiftWaiting = null;
        shiftErrors = 0;
        lastShiftStepFailed = false;
        AddNote($"Usage limit over: the shift carries on until {Until}.");
        Notify?.Invoke($"▶ Shift resumed: it runs until {shiftEnd:MMM d HH:mm}.");
        AddReport($"[Computah] Your usage limit has reset and the shift carries on until {Until}. Check where you were, then continue.");
        SaveShift();
        UpdateShiftChip();
        ShiftNext(false);
    }

    /// Saves the running shift with the session (or clears it), so a restart can resume it.
    void SaveShift()
    {
        if (Record is not { } rec) return;
        rec.Shift = shiftEnd is { } end
            ? new ShiftState { End = end, Started = shiftStarted, Minutes = shiftLength.TotalMinutes, Goal = shiftGoal, Remote = RemoteDriven,
                               Held = heldForReturn.ToList(), PausedUntil = shiftPausedUntil, Self = selfPlanned }
            : null;
        Changed?.Invoke();
    }

    /// At start-up: a shift that was running when Computah stopped. Still running: carry on (the agent checks where
    /// it was first). Over while Computah was off: ask for the hand-over report.
    public void ResumeShift(ShiftState st)
    {
        if (closed) return;
        RemoteDriven = st.Remote;
        if (!IsVisible) RunInBackground();
        shiftGoal = st.Goal;
        selfPlanned = st.Self;
        shiftLength = TimeSpan.FromMinutes(st.Minutes);
        heldForReturn.Clear();
        heldForReturn.AddRange(st.Held);
        // what Responsible already decided (or the person changed) stays decided after the restart
        responsibleLog.Clear();
        shiftStarted = st.Started == default ? st.End - TimeSpan.FromMinutes(st.Minutes) : st.Started;
        responsibleLog.AddRange(Decisions.Where(d => d.At >= shiftStarted)
            .Select(d => new ResponsibleDecision(d.Question, d.NewAnswer ?? d.Answer, d.Why, d.Confidence, d.At)));
        shiftEnd = st.End;
        shiftIdle = shiftErrors = 0;
        if (st.End <= DateTime.Now)
        {
            AddNote("Computah restarted after this shift ended: asking for the hand-over report.");
            EndShift(byPerson: false);
            return;
        }
        shiftClock ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        shiftClock.Tick -= ShiftTick;
        shiftClock.Tick += ShiftTick;
        shiftClock.Start();
        if (st.PausedUntil is { } pu && pu > DateTime.Now)
        {
            shiftPausedUntil = pu;
            shiftWaiting = $"paused: {agent.Name} usage limit until {pu:MMM d HH:mm}";
            UpdateShiftChip();
            AddNote($"Computah restarted: the shift stays paused (usage limit) until {pu:ddd MMM d, HH:mm}.");
            return;
        }
        UpdateShiftChip();
        AddNote($"Computah restarted: the shift carries on until {Until}.");
        SendShiftNote($"[Computah] Computah (or the computer) restarted at {DateTime.Now:HH:mm} and your shift resumes: it runs until {Until} " +
                      $"({MinutesLeft} min left). The goal: {st.Goal}\nFirst check the state of your work (what's saved, what's running, " +
                      "what's on screen), then carry on. Same rules as before: ask decisions plainly; Responsible answers.", "Computah: shift resumed after a restart");
    }

    /// <work-for minutes="N" goal="…"/> in a reply: the agent planned N minutes for the request (at most 60), and Computah
    /// keeps it going that long; each stop gets "N min left, do the next part". minutes="0" drops its plan (the person
    /// moved on). Never over the person's own /shift.
    void WorkFor(HintTag tag)
    {
        if (OnShift && !selfPlanned) return;
        var minutes = int.TryParse(tag.Get("minutes"), out var m) ? m : 0;
        var goal = (tag.Get("goal") ?? "").Trim();
        if (minutes <= 0)
        {
            if (!selfPlanned) return;
            EndPlanQuietly("The agent ended its plan.");
            return;
        }
        sizedThisMessage = true;
        // the user plainly asked for something long: never less than Computah would have given it
        if (!OnShift && FollowThrough.AsksForLong(lastAsked) is { } asked && minutes < asked)
        {
            Paths.Log($"work-for: {minutes} min raised to {asked} (asked for something long)");
            minutes = asked;
        }
        StartPlan(minutes, goal, given: false);
    }

    /// Its own plan over without a summary (it ended it, or it has had nothing to do for a while).
    void EndPlanQuietly(string note)
    {
        shiftEnd = null; selfPlanned = false;
        SaveShift(); StopShiftTimers(); UpdateShiftChip();
        AddNote(note);
    }

    bool planGiven;   // Computah gave the time (the agent didn't size a long request): the first nudge says so

    void StartPlan(int minutes, string goal, bool given)
    {
        minutes = Math.Min(minutes, MaxPlanMinutes);
        bool again = OnShift;
        selfPlanned = true;
        planGiven = given;
        shiftEnd = DateTime.Now + TimeSpan.FromMinutes(minutes);
        shiftLength = TimeSpan.FromMinutes(minutes);
        shiftIdle = shiftErrors = 0;
        shiftReportDue = false;
        if (!again) { heldForReturn.Clear(); responsibleLog.Clear(); shiftStarted = DateTime.Now; }
        shiftGoal = goal.Length > 0 ? goal : History.LastOrDefault(t => t.User && t.Text.Trim().Length > 0)?.Text ?? "the user's request";
        shiftClock ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        shiftClock.Tick -= ShiftTick;
        shiftClock.Tick += ShiftTick;
        shiftClock.Start();
        UpdateShiftChip();
        SaveShift();
        Paths.Log($"work-for: {minutes} min ({shiftGoal})");
        AddNote((given ? $"You asked for something long: the agent gets {minutes} min for it" : $"The agent planned {minutes} min for this") +
                $": it keeps going until {Until}. Type any time to steer it; \"/shift off\" stops it.");
    }

    internal const int MaxPlanMinutes = 60;

    void StartShift(TimeSpan length, string task)
    {
        bool extend = OnShift;
        selfPlanned = false;
        shiftEnd = DateTime.Now + length;
        shiftLength = length;
        shiftIdle = shiftErrors = 0;
        shiftReportDue = false;
        if (!extend) { heldForReturn.Clear(); responsibleLog.Clear(); shiftStarted = DateTime.Now; }
        if (task.Length > 0) shiftGoal = task;
        else if (!extend) shiftGoal = History.LastOrDefault(t => t.User && t.Text.Trim().Length > 0)?.Text ?? "Continue the work of this conversation.";
        shiftClock ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        shiftClock.Tick -= ShiftTick;
        shiftClock.Tick += ShiftTick;
        shiftClock.Start();
        UpdateShiftChip();
        SaveShift();
        AddNote($"Shift {(extend ? "changed" : "started")}: the agent works on its own until {Until}. " +
                "Type any time to step in; \"/shift off\" ends it.");

        var trust = Settings.Load().UltraTrust
            ? "UltraTrust is on: nothing needs their approval."
            : "Anything that needs their approval (some commands, on-screen actions, file access) won't be answered until they're back: " +
              "you'll be told when that happens; work around it.";
        var intro = $"[Computah] SHIFT {(extend ? "CHANGED" : "STARTED")}: you are on a {Describe(length)} shift, until {Until}. " +
                    "The responsible person is away and won't answer until then. Work on your own toward the goal" +
                    (task.Length > 0 ? " below" : " of this conversation") + " and aim for good, verified results: plan, do, test, improve. " +
                    "When you need a decision, ask it plainly at the end of your reply and stop: RESPONSIBLE, a stand-in that knows what " +
                    "the person asked for, answers in their place. Then carry on with that answer. Don't build several versions to avoid " +
                    "deciding: one good version, decided. " +
                    $"{trust} The person may still drop in with a message; it overrides Responsible. When the shift ends you'll be asked for a hand-over report.";
        if (streaming || acting) { AddReport(intro); if (task.Length > 0) stepIns.Add(task); return; }
        pendingReport = pendingReport != null ? pendingReport + "\n\n" + intro : intro;
        CancelNudge();
        startingShift = true;
        try { if (task.Length > 0) Send(task); }
        finally { startingShift = false; }
        if (task.Length == 0) SendShiftNote("", "Computah: shift started");
    }

    static string Describe(TimeSpan t) =>
        t.TotalMinutes < 60 ? $"{t.TotalMinutes:0}-minute" : t.TotalMinutes % 60 == 0 ? $"{t.TotalHours:0}-hour" : $"{t.TotalHours:0.#}-hour";

    /// Last sign of life from the agent (text, status, a tool): the shift's watchdog cuts off a reply silent for 15 min.
    DateTime lastAgentActivity = DateTime.Now;
    internal static readonly TimeSpan HungAfter = TimeSpan.FromMinutes(15);

    void ShiftTick(object? sender, EventArgs e)
    {
        if (closed) { StopShiftTimers(); return; }
        if (shiftPausedUntil is { } pu)
        {
            if (DateTime.Now >= pu) UnpauseShift();
            else UpdateShiftChip();
            return;
        }
        if (OnShift && streaming && DateTime.Now - lastAgentActivity > HungAfter)
        {
            Paths.Log("shift watchdog: no activity for 15 min, cutting the reply off");
            CutReply();
            AddNote("The agent showed no activity for 15 minutes: cut off, the shift carries on.");
            AddReport("[Computah] Your last reply showed no activity for 15 minutes and was cut off (it seemed stuck). Carry on.");
            lastAgentActivity = DateTime.Now;
            ShiftNext(error: true);
            return;
        }
        if (shiftEnd is { } end && DateTime.Now >= end) EndShift(byPerson: false);
        else UpdateShiftChip();
    }

    void EndShift(bool byPerson)
    {
        if (shiftEnd == null) return;
        shiftEnd = null;
        shiftPausedUntil = null;
        if (selfPlanned)
        {
            // its own plan's time is up (or the person stopped it): a short summary, nothing for anyone to review
            selfPlanned = false;
            SaveShift(); StopShiftTimers(); UpdateShiftChip();
            AddNote(byPerson ? "Stopped." : "The estimated time is up: the agent carries on if the goal isn't reached, or wraps up.");
            var wrap = byPerson
                ? "[Computah] The user stopped your plan. Stop where you are, and in a few lines say what you did and what's unfinished."
                : TimeUpAt(DateTime.Now);
            shiftReportDue = true;
            if (streaming || acting) AddReport(wrap);
            else { SendShiftNote(wrap, "Computah: time's up"); shiftReportDue = streaming ? false : shiftReportDue; }
            return;
        }
        SaveShift();
        StopShiftTimers();
        UpdateShiftChip();
        AddNote(byPerson ? "Shift ended." : "Shift over: the agent is writing its hand-over report.");
        var held = heldForReturn.Count > 0
            ? "\nThese waited for them during the shift (mention each and what you need):\n" + string.Join("\n", heldForReturn.Select(h => "- " + h))
            : "";
        var decided = Decisions.Any(d => d.Status == "pending")
            ? "\nResponsible decided these in their place (say where each one shows in the work, so they can change it):\n" +
              string.Join("\n", Decisions.Where(d => d.Status == "pending").Select(d => $"- {d.Id}: {d.Question} -> {d.Answer}"))
            : "";
        var note = $"[Computah] YOUR SHIFT IS OVER{(byPerson ? " (the responsible person ended it)" : "")}. Don't start anything new. " +
                   "Write the hand-over report: what you did; what is finished and checked; what is unfinished; the decisions taken in " +
                   "their place and how to change each; and what still needs their opinion." + held + decided;
        ShowResponsibleSummary();
        heldForReturn.Clear();
        shiftReportDue = true; // until it has gone out: a failed send keeps retrying it
        if (streaming || acting) AddReport(note);
        else { SendShiftNote(note, "Computah: shift over, report please"); shiftReportDue = streaming ? false : shiftReportDue; }
        if (!byPerson) { if (InBackground) FlagNeedsYou(); else ShowBubble(activate: false); }
    }

    void StopShiftTimers()
    {
        shiftClock?.Stop();
        CancelNudge();
    }

    void CancelNudge()
    {
        nudgeTimer?.Stop(); nudgeTimer = null;
        responsibleCts?.Cancel(); responsibleCts = null; // a decision still being made is dropped: the person spoke, or it stopped
    }

    /// After every stop of the agent (a reply with nothing left to run): keep the shift going.
    void ShiftNext(bool error)
    {
        if (closed || streaming || acting) return;
        if (shiftPausedUntil != null) return;   // usage limit: nothing until it resets (ShiftTick resumes)
        // a usage limit ("try again at …"): pause the shift until then instead of retrying against it
        if (error && OnShift && UsageLimit.ResumeAt(lastTurnError, DateTime.Now) is { } until) { PauseShift(until); return; }
        if (HasQueued)
        {
            // something waits: a retry is already scheduled (only its timer resends it), else send it now, or after the
            // error back-off (e.g. right after the watchdog cut a reply)
            if (nudgeTimer != null) return;
            if (!error) { SendQueued(); return; }
            shiftErrors++;
            RetryQueueLater(ShiftDelay(true, shiftErrors, 0));
            return;
        }
        if (shiftReportDue)
        {
            if (pendingReport == null) shiftReportDue = false;           // nothing left to ask for
            else
            {
                SendShiftNote("", "Computah: shift over, report please");
                if (streaming) shiftReportDue = false;                     // it went out; a failure keeps it due (retried)
                return;
            }
        }
        if (!OnShift) return;
        if (stepIns.Count > 0) { DeliverStepIns(); return; }

        // The shift must keep the agent working. It replied without doing anything: the first time it probably stopped to
        // ask, so it's answered at once; after that it's waiting or "done", and Responsible gives it new work after a short
        // pause (30 s, 1 min, 2 min, then at most 5 min) so empty back-to-back turns don't burn usage. Errors retry within 2 min.
        if (error) shiftErrors++; else shiftErrors = 0;
        lastShiftStepFailed = error;
        if (!error) shiftIdle = lastTurnProductive ? 0 : shiftIdle + 1;
        // its own plan, and three stops in a row with nothing done: it has nothing left; end it, no summary to repeat
        if (selfPlanned && shiftIdle >= 3) { Paths.Log("work-for: ended, nothing done in 3 stops"); EndPlanQuietly("Nothing more to do: the agent's plan ended."); return; }
        var delay = ShiftDelay(error, shiftErrors, shiftIdle);
        if (shiftEnd is { } end && DateTime.Now + delay > end) delay = end - DateTime.Now + TimeSpan.FromSeconds(1); // the end comes first
        CancelNudge();
        nudgeTimer = new DispatcherTimer { Interval = delay < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : delay };
        nudgeTimer.Tick += (_, _) => { CancelNudge(); Nudge(); };
        nudgeTimer.Start();
        shiftWaiting = delay > TimeSpan.FromSeconds(5)
            ? (error ? "the agent hit an error; retrying" : selfPlanned ? "the agent stopped without doing anything; it's told to go on" : "the agent stopped without doing anything; Responsible gives it new work") +
              $" at {DateTime.Now + delay:HH:mm:ss}"
            : null;
        if (shiftWaiting != null) StatusText.Text = "Shift: " + shiftWaiting;
    }

    bool lastShiftStepFailed;

    /// Why a shift is between steps right now (shown in the bubble and on the ghost icon), or null.
    string? shiftWaiting;

    /// How long to wait before the next nudge: answer a question at once, else 30 s, 1 min, 2 min, then 4.5 min (under
    /// the prompt cache's 5 minutes). Idle for a long stretch (8+ nudges in a row produced nothing): 15 min, then 30 min
    /// after 12, because each idle cycle costs a stand-in answer and a full turn, more than re-sending the cache once.
    /// Real work resets the count. Errors retry after 15 s, 30 s, 1 min, then every 2 min.
    internal static TimeSpan ShiftDelay(bool error, int errors, int idle) =>
        error ? TimeSpan.FromSeconds(Math.Min(120, 15 * Math.Pow(2, Math.Max(0, errors - 1))))
        : idle <= 1 ? TimeSpan.FromSeconds(1)
        : idle == 2 ? TimeSpan.FromSeconds(30)
        : idle == 3 ? TimeSpan.FromMinutes(1)
        : idle == 4 ? TimeSpan.FromMinutes(2)
        : idle < 8 ? TimeSpan.FromSeconds(270)
        : idle < 12 ? TimeSpan.FromMinutes(15)
        : TimeSpan.FromMinutes(30);

    /// The agent couldn't be started or reached: on a shift, try again after the error back-off.
    void ShiftRetryLater() { if (OnShift || shiftReportDue) Dispatcher.BeginInvoke(() => ShiftNext(true)); }

    async void Nudge()
    {
        if (!OnShift || closed || shiftPausedUntil != null) return;
        if (streaming || acting || ResponsibleThinking) return; // ShiftNext comes again when the step ends
        if (HasQueued) { SendQueued(); return; }
        shiftWaiting = null;
        if (stepIns.Count > 0) { DeliverStepIns(); return; }
        var left = shiftEnd is { } e && (e - DateTime.Now).TotalSeconds < 60 ? "less than a minute" : MinutesLeft == 1 ? "1 more minute" : $"{MinutesLeft} more minutes";
        if (selfPlanned)
        {
            // its own plan: no stand-in (the person is here); keep it doing, not describing
            var note = planGiven ? FollowThrough.GivenTime((int)shiftLength.TotalMinutes) : PlanNote(left, Until, shiftGoal, shiftIdle, shiftStarted);
            planGiven = false;
            SendShiftNote(note, $"Computah: keep going ({MinutesLeft} min left)");
            return;
        }
        var head = $"[Computah] The responsible person won't be back for {left} (until {Until}).";

        // Responsible answers for the person: one decision per question, and the next step if the agent says it's done
        var worker = History.LastOrDefault(t => !t.User)?.Text ?? "";
        // after an error there's no new reply: asking Responsible about the old one again would repeat its decisions
        if (!lastShiftStepFailed && worker.Trim().Length > 0)
        {
            var cts = responsibleCts = new System.Threading.CancellationTokenSource();
            StatusText.Text = "Responsible is deciding…";
            var said = History.Where(t => t.User && t.Text.Trim().Length > 0).Select(t => t.Text).ToList();
            var answer = await Responsible.AskAsync(agent, shiftGoal, said, responsibleLog, worker, Until, MinutesLeft, cts.Token, shiftIdle);
            if (responsibleCts != cts) return;            // the person stepped in, or the shift was stopped meanwhile
            responsibleCts = null;
            if (StatusText.Text == "Responsible is deciding…") StatusText.Text = "";
            if (!OnShift || closed || streaming || acting) { ShiftNext(false); return; }
            if (answer != null)
            {
                responsibleLog.AddRange(answer.Decisions);
                var added = AddDecisions(answer.Decisions);
                ShowDecisions(added);
                SendShiftNote(head + " Their stand-in RESPONSIBLE answers for them:\n" + answer.Reply + DecisionInstructions(added) +
                              "\nCarry on with this. (If the person writes, their word wins.)",
                              answer.Decisions.Count > 0 ? $"Responsible: {answer.Decisions.Count} decision(s) for you" : "Responsible: keep going");
                return;
            }
        }
        // no stand-in available (no key) or it failed: the plain nudge
        var text = head + " Keep working toward good results until then; don't stop or wait. Where you need a decision, take the one " +
                   "they would most likely want, note it for the report, and carry on.";
        if (shiftIdle >= 1)
            text += " If the main task really is done, pick the next most valuable work toward their goal yourself: check it end to end, " +
                    "test edge cases, fix what you find, extend it with what they'd likely want next, harden it, document it. Say which you're doing.";
        SendShiftNote(text, $"Computah: keep working ({MinutesLeft} min left)");
    }

    /// Responsible's decisions, shown to the person as they're made, with a way to review them.
    void ShowDecisions(List<Decision> ds)
    {
        if (ds.Count == 0) return;
        var body = string.Join("\n\n", ds.Select(d => $"{d.Id}  {d.Question}\n→ {d.Answer}" + (d.Why.Length > 0 ? $"  ({d.Why})" : "") +
                                                     (d.Confidence == "low" ? "  · unsure: check this" : "")));
        var card = Card("Responsible decided for you", body);
        ((StackPanel)((StackPanel)card.Child).Children[2]).Children.Add(CardButton("Review / change", false, ShowDecisionReview));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
    }

    /// End of the shift: the decisions taken in the person's place that still wait for their review, in one card.
    void ShowResponsibleSummary()
    {
        var pending = Decisions.Where(d => d.Status == "pending").ToList();
        if (pending.Count == 0) return;
        var body = string.Join("\n", pending.Select(d => $"• {d.Id}  {d.Question} → {d.Answer}" + (d.Confidence == "low" ? "  (unsure)" : "")));
        var card = Card($"While you were away, Responsible decided {pending.Count} thing{(pending.Count == 1 ? "" : "s")} for you", body);
        ((StackPanel)((StackPanel)card.Child).Children[2]).Children.Add(CardButton("Review / change", true, ShowDecisionReview));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
    }

    /// A Computah message to the agent during a shift (with any pending report in front).
    void SendShiftNote(string text, string label, string? request = null)
    {
        if (pendingReport != null) { text = pendingReport + (text.Length > 0 ? "\n\n" + text : ""); pendingReport = null; }
        if (text.Length == 0) return;
        autoTurns = 0; blocksThisRound = blockStepsThisRound = 0; turnNo++; // a fresh look-loop budget for each step of the shift
        Dispatch(new List<object> { new { type = "text", text } }, "", label, request);
    }

    /// The person typed while the agent was busy: show it now, deliver it at the next step. The shift continues.
    void StepIn(string text)
    {
        if (Steer(StepInHeader() + "\n" + text, text, "taken in at the agent's next step")) return;
        stepIns.Add(text);
        Expand();
        AddUserBubble(text, "delivered at the agent's next step");   // (it records the turn in History)
        Changed?.Invoke();
    }

    /// The turn is being cancelled (Cancel asked): nothing is steered into it any more.
    bool cancelPending;

    /// Words handed back by the agent, without the notes they were sent with (they go as a message now, with its own).
    internal static string StripSteerHeader(string t)
    {
        if (t.StartsWith(SteerHeader)) t = t[SteerHeader.Length..].TrimStart('\n');
        if (t.StartsWith(CallSaidNote)) t = t[CallSaidNote.Length..].TrimStart('\n');
        if (t.EndsWith(RemoteNote)) t = t[..^RemoteNote.Length].TrimEnd('\n');
        return t;
    }

    /// The session is about to be replaced (Interrupt, Stop): what was steered into it but may not have been read is
    /// taken back, first in line, so nothing the person said is lost.
    void ReclaimSteered()
    {
        if (session?.TakePending() is { Count: > 0 } back) stepIns.InsertRange(0, back.Select(StripSteerHeader));
    }

    internal const string SteerHeader =
        "[Computah] The user said this while you were working (it reached you between your steps): take it in now, and " +
        "carry on only if what you were doing still makes sense.";

    /// Words that waited (no tool was running when they came): when the agent starts a tool, they go in at that step
    /// instead of waiting for the end of what may be a long turn.
    void RetrySteer()
    {
        if (closed || session == null || !streaming || acting || OnShift || stepIns.Count == 0) return;
        if (heldInterrupt != null || cancelPending) return;   // an interrupt has its own path; a cancelled turn takes nothing more
        if (!session.Steer(SteerHeader + "\n" + string.Join("\n\n", stepIns) + (RemoteDriven ? "\n\n" + RemoteNote : ""))) return;
        stepIns.Clear();
        heldInterrupt = null;
        AddNote("Your words went in at the agent's next step.");
    }

    /// The person's words while the agent works, into its turn at its next step (Claude Code, the built-in agent).
    /// False: this agent can't take them now (no tool running, or another agent): they wait for the turn's end.
    bool Steer(string message, string shown, string where)
    {
        if (closed || session == null || !streaming || acting || cancelPending) return false;   // actions: the loop's own next look takes them; a cancelled turn takes nothing
        if (!session.Steer(message)) return false;
        Expand();
        AddUserBubble(shown, where);
        Changed?.Invoke();
        return true;
    }

    void DeliverStepIns()
    {
        var words = PersonWords();   // the person's own words: a request
        heldInterrupt = null;
        // the message carries everything that waited (an interrupt's notes and context too); only the request is the person's words
        var text = StepInHeader() + "\n" + string.Join("\n\n", stepIns) + (RemoteDriven ? "\n\n" + RemoteNote : "");
        stepIns.Clear();
        shiftIdle = 0;
        SendShiftNote(text, "Computah: your message, delivered", words);
    }

    /// What of the waiting step-ins the person said themselves (Computah's own notes and an interrupt's wrapping left
    /// out; an interrupt's words from heldInterrupt): the request branchingContext records word for word.
    string? PersonWords()
    {
        var w = stepIns.Where(s => !s.TrimStart().StartsWith("[Computah]")).ToList();
        if (heldInterrupt is { Length: > 0 } said && !w.Contains(said)) w.Insert(0, said);
        return w.Count > 0 ? string.Join("\n\n", w) : null;
    }

    /// Messages that came in while the agent was busy, appended to whatever goes to it next (and cleared).
    string TakeStepIns()
    {
        if (stepIns.Count == 0) return "";
        heldInterrupt = null;
        var t = "\n\n[Computah] Messages from the user that came in meanwhile (they come first):\n" + string.Join("\n\n", stepIns) +
                (RemoteDriven ? "\n" + RemoteNote : "");
        stepIns.Clear();
        return t;
    }

    /// What the agent hears at each stop of its own plan.
    internal static string PlanNote(string left, string until, string goal, int idle, DateTime? started = null) =>
        $"[Computah] It's {DateTime.Now:HH:mm}" + (started is { } st ? $"; you started at {st:HH:mm} ({(int)(DateTime.Now - st).TotalMinutes} min ago)" : "") +
        $". Your estimate runs until {until} ({left} left; an estimate, not a deadline): {goal}\nGiven your current knowledge (what you've " +
        "learned so far may change it), how long should the rest take, what are the remaining steps, and what is the best " +
        "next move? If the time needed changed, write a new <work-for minutes=\"N\"/>. Then carry on with that move now, for real: " +
        "act (open, click, run, build, show), don't describe what you could do, and don't stop to ask what the user can decide " +
        "later; take the choice they'd most likely want. Make each part a minute or more of real work (several steps in a row), " +
        "not one small step or a check. Never rush or skip parts because of time. No summary until the goal is reached: you're not ending, so start this reply with one line " +
        "on what you're doing next, and don't repeat what you did before." +
        (idle >= 1 ? " Your last reply did nothing: if the main thing is done, go further on it (deeper, more of it, check it " +
                     "end to end, show the best of it) and say which." : "") +
        (idle >= 2 ? " If it's truly all done and nothing worth doing is left, end your plan: reply with <work-for minutes=\"0\"/> " +
                     "and one line, nothing more." : "") +
        " The user may write to you meanwhile; their word wins.";

    /// When its estimated time is up: not a deadline. The goal not reached: a new plan and it carries on. Reached: one
    /// summary of the whole thing, not a repeat of each part.
    internal static string TimeUpAt(DateTime now) =>
        $"[Computah] It's {now:HH:mm}: the time you estimated is up. That's not a deadline. Is the goal fully reached? If not, " +
        "don't stop for time: start your reply with <work-for minutes=\"N\" goal=\"…\"/> for what's left and carry on with it now. " +
        "If it is, end with one short summary of the whole thing (a few lines: what you did, what to look at, what's left), " +
        "not a list of every part.";

    string StepInHeader() => OnShift && selfPlanned
        ? $"[Computah] The user wrote this while you work on your plan (until {Until}). Follow it. If it's a different request, " +
          "write <work-for minutes=\"0\"/> to drop your plan (and a new one if this request deserves time)."
        : OnShift
        ? $"[Computah] The responsible person stepped in during your shift with the message below. Follow it; the shift continues until {Until} " +
          "unless they say otherwise."
        : "[Computah] The user sent this. Follow it.";

    /// A command that would need approval, during a shift without UltraTrust: don't wait for a card nobody will click.
    string? AwayNote(string command)
    {
        if (!Away) return null;
        heldForReturn.Add("command: " + (command.Length > 300 ? command[..300] + "…" : command));
        SaveShift();
        AddNote("Held for your return: a command that needs your OK.");
        return $"the responsible person is away until {Until} (shift), so nobody can approve this command now. Do something else, " +
               "or prepare it so they can run it when they're back (it's listed for them).";
    }

    /// Actions (or a control request) that need the person's OK, during a shift.
    void HoldForReturn(List<HintTag> acts, List<string> risky, string mode)
    {
        var what = acts.Count > 0 ? string.Join("; ", acts.Select(a => ActionRunner.Describe(a))) : "mouse and keyboard control";
        heldForReturn.Add("on-screen actions: " + what + (risky.Count > 0 ? " (" + string.Join("; ", risky) + ")" : ""));
        SaveShift();
        AddNote("Held for your return: on-screen actions that need your OK.");
        var why = mode == "off" ? "mouse and keyboard control isn't allowed" : risky.Count > 0 ? "they " + string.Join("; ", risky) : "each step needs approval";
        AddReport($"[Computah] Not done: {what}. They need the responsible person's OK ({why}) and they're away until {Until}. " +
                  "Work on something else, or leave it ready for them; it's listed for their return.");
        EndLoop();
    }

    string WaitingNote(string what)
    {
        heldForReturn.Add(what);
        SaveShift();
        AddNote("Waiting for you: " + what + ".");
        return $"[Computah] {char.ToUpper(what[0]) + what[1..]} is waiting for the responsible person, who is away until {Until}. " +
               "Carry on with what you can meanwhile.";
    }

    void AddReport(string text) => pendingReport = pendingReport != null ? pendingReport + "\n" + text : text;

    void UpdateShiftChip()
    {
        if (ShiftChip == null) return;
        var ultra = Settings.Load().UltraTrust;
        ShiftChip.Visibility = OnShift || ultra ? Visibility.Visible : Visibility.Collapsed;
        ShiftChip.Text = OnShift && shiftPausedUntil is { } pu ? $"Shift paused · until {pu:MMM d HH:mm}"
                       : OnShift && selfPlanned ? $"Working · {MinutesLeft} min left{(ultra ? " · UltraTrust" : "")}"
                       : OnShift ? $"Shift · {MinutesLeft} min{(ultra ? " · UltraTrust" : "")}" : ultra ? "UltraTrust" : "";
        ShiftChip.ToolTip = OnShift ? $"Working on its own until {Until}. Type to step in; \"/shift off\" ends it." :
                            "UltraTrust: no confirmations (tray menu to turn off)";
    }
}
