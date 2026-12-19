using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace Assist;

/// Sessions keep working with their bubble closed. Closing a busy bubble (X or Esc) only hides it: the agent carries
/// on, and the session shows as a ghost Computah icon next to the floating button (see BackgroundStrip) until it's
/// opened again. Stopping is explicit: the Stop button in the header or on the ghost's hover card.
public partial class BubbleWindow
{
    /// Dismissed while working (or finished since, and not looked at yet).
    public bool InBackground { get; private set; }
    public event Action? BackgroundChanged;

    /// Anything still going on: a reply, on-screen actions, a shift, a queued message, a command waiting for approval.
    public bool IsWorking => !closed && (streaming || acting || OnShift || shiftReportDue || HasQueued || nudgeTimer != null ||
                                         pendingApprovals.Count > 0 || turnDonePending || ResponsibleThinking);

    /// A background session showed a card (a question, an approval): the ghost says so and the tray pops a note.
    public bool NeedsYou { get; private set; }
    public event Action? NeedsAttention;

    string? lastPausedWhy;
    DateTime lastPausedAt;

    /// The session stopped and waits for the person (a card to approve, access to grant, its AI unreachable): when
    /// they aren't at the bubble (driven from Telegram, on a shift, or the bubble is hidden), their phone is told why.
    void TellPaused(string why)
    {
        if (closed || !(RemoteDriven || Away || !IsVisible)) return;
        if (why == lastPausedWhy && DateTime.Now - lastPausedAt < TimeSpan.FromMinutes(10)) return;   // no repeats
        lastPausedWhy = why;
        lastPausedAt = DateTime.Now;
        Notify?.Invoke(PausedText(why));
    }

    internal static string PausedText(string why) =>
        $"⏸ Paused, waiting for you: {why}. Open the session on the PC to continue.";

    void FlagNeedsYou()
    {
        if (NeedsYou) return;
        NeedsYou = true;
        NeedsAttention?.Invoke();
        BackgroundChanged?.Invoke();
    }

    public string WorkState =>
        NeedsYou ? "Needs you: click to see"
        : OnCall ? (streaming || acting ? "On a call · working: talk any time" : "On a call: just talk")
        : ResponsibleThinking ? "Responsible is deciding for you"
        : OnShift && selfPlanned ? $"Working on its plan · {MinutesLeft} min left"
        : OnShift && shiftWaiting != null ? $"On shift · {MinutesLeft} min left · {shiftWaiting}"
        : OnShift ? $"On shift · {MinutesLeft} min left"
        : pendingApprovals.Count > 0 ? "Waiting for your OK"
        : acting ? "Working on screen"
        : streaming ? (StatusText.Text is { Length: > 0 } s ? s : "Working…")
        : IsWorking ? "Working…" : "Done: click to see";

    DispatcherTimer? stateClock;

    void InitBackground()
    {
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && InBackground) { InBackground = false; NeedsYou = false; BackgroundChanged?.Invoke(); }
        };
        stateClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        stateClock.Tick += (_, _) => UpdateStopButton();
        stateClock.Start();
        Closed += (_, _) => stateClock?.Stop();
    }

    /// Started without being shown (Telegram's /notifyAgent): works as a background session with a ghost icon.
    public void RunInBackground()
    {
        if (InBackground) return;
        InBackground = true;
        BackgroundChanged?.Invoke();
    }

    /// X or Esc: hide a busy session (it keeps working), close an idle one. A call goes on with the chat hidden: its
    /// icon by the Computah button shows a phone (click it to come back, or hang up from it).
    public void Dismiss()
    {
        if (!IsWorking && !OnCall) { Close(); return; }
        InBackground = true;
        Hide();
        BackgroundChanged?.Invoke();
    }

    void UpdateStopButton()
    {
        if (StopBtn == null) return;
        StopBtn.Visibility = IsWorking ? Visibility.Visible : Visibility.Collapsed;
    }

    void Stop_Click(object sender, RoutedEventArgs e) => StopWork();

    /// Ends the reply being written: the request is cancelled (or the agent process ended); the text so far stays.
    /// The next message resumes the same conversation.
    void CutReply()
    {
        call?.Voice?.Stop();   // on a call: what it was saying of the cut reply stops too
        cancelPending = false;
        resumeId = SessionId ?? resumeId;
        var s = session;
        session = null;
        s?.Dispose();
        turnDonePending = false;
        lock (gate) { if (current != null && pending.Length > 0) current.AppendText(pending.ToString()); pending.Clear(); }
        StopDrain();
        SetStreaming(false);
        CommandsSettled();
        StatusText.Text = "";
        if (current != null && ReplyText.Length > 0) History.Add(new Turn(false, HintFilter.WithoutNumerals(ReplyText).Trim() + " [interrupted]", null));
        ResolveReply("Stopped before it finished.");
    }

    /// The text parts of a message's blocks.
    internal static string TextOf(List<object> blocks) =>
        string.Join("\n\n", blocks.Select(b => System.Text.Json.JsonSerializer.SerializeToElement(b))
                                   .Where(e => e.TryGetProperty("type", out var t) && t.GetString() == "text" && e.TryGetProperty("text", out _))
                                   .Select(e => e.GetProperty("text").GetString() ?? ""));

    /// The person's words of an interrupt waiting for the actions to stop (kept if Stop comes first).
    string? heldInterrupt;

    /// Set by Stop and Interrupt: the action loop running now ends without its next look (checked after the capture).
    bool stopRequested;

    /// Interrupt: stop what the agent is doing right now (the reply, on-screen actions, a decision Responsible is making)
    /// and give it this message at once. Unlike Stop, a shift keeps running. Messages already waiting go along.
    public void Interrupt(string text, bool fromTelegram, string? context = null)
    {
        if (closed || text.Trim().Length == 0) return;
        text = text.Trim();
        ReclaimSteered();
        var waiting = stepIns.ToList();
        waiting.AddRange(queue.Select(q => TextOf(q.Blocks)).Where(t => t.Length > 0));
        DropReplies(queue.Select(q => q.Blocks), "Interrupted by a new message before it was answered.");
        stepIns.Clear();
        queue.Clear();
        CancelNudge();
        if (acting) { loopStop?.Stop(); stopRequested = true; } // actions stop at their next step; the message goes once they have
        DenyPendingApprovals();
        bool cut = streaming || turnDonePending;
        if (cut) CutReply();
        Expand();
        AddNote(cut || acting ? "Interrupted." : "Sent.");
        if (fromTelegram) { RemoteDriven = true; if (!IsVisible) RunInBackground(); }
        var body = InterruptMessage(text, waiting, cut || acting, fromTelegram);
        if (context != null) body = context + "\n\n" + body;   // where they pointed while saying it
        AddUserBubble(text, fromTelegram ? "from Telegram · interrupted the agent" : "interrupted the agent");   // (it records the turn)
        if (acting) { stepIns.Add(body); heldInterrupt = text; return; } // delivered once the actions have stopped (ShiftNext / DeliverWaitingMessages)
        if (pendingReport != null) { body = pendingReport + "\n\n" + body; pendingReport = null; }
        autoTurns = 0; blocksThisRound = blockStepsThisRound = 0; turnNo++;
        Dispatch(new List<object> { new { type = "text", text = body } }, "", fromTelegram ? "Telegram: interrupt" : "Interrupt", text);
        Changed?.Invoke();
    }

    internal static string InterruptMessage(string text, List<string> waiting, bool stopped, bool fromTelegram) =>
        "[Computah] " + (stopped ? "The user INTERRUPTED you: what you were doing was stopped mid-step (tools that already ran did run; " +
                                   "your reply was cut off). " : "") +
        "Their message comes first; follow it, then carry on only if it still makes sense." +
        (fromTelegram ? " They're on their phone: answer in text." : "") + "\n\n" + text +
        (waiting.Count > 0 ? "\n\nEarlier messages that were waiting for you:\n" + string.Join("\n\n", waiting) : "");

    /// Stops everything this session is doing: the shift, on-screen actions, the reply being written, queued
    /// messages, commands waiting for approval. The conversation stays; the next message continues it.
    public void StopWork()
    {
        if (closed) return;
        bool any = IsWorking;
        if (OnShift || shiftReportDue)
        {
            shiftEnd = null;
            shiftReportDue = false;
            shiftPausedUntil = null;
            SaveShift();
            StopShiftTimers();
            UpdateShiftChip();
        }
        CancelNudge();
        CancelBlock();
        call?.Voice?.Stop();
        ReclaimSteered();   // words it was given at a step but may not have read: they go with the next message
        shellJob?.EndBackground();   // Stop: what its commands left running in the background ends too
        // corrections still waiting (queued, or held for the next step) weren't delivered after all: Apply or
        // /notifyAgent can send them again
        var waitingTexts = queue.Select(q => TextOf(q.Blocks)).Concat(stepIns).ToList();
        foreach (var d in Decisions.Where(d => d.Status == "changed" && d.Delivered && waitingTexts.Any(t => t.Contains($"- {d.Id} ("))))
            d.Delivered = false;
        // what the person said while it worked is still theirs: it goes with the next message, not lost
        var said = stepIns.Where(t => !t.StartsWith("[Computah]"))
                          .Concat(queue.Where(q => q.Text.Length > 0).Select(q => q.Text))
                          .Concat(heldInterrupt != null ? new[] { heldInterrupt } : Array.Empty<string>())
                          .Distinct().ToList();
        heldInterrupt = null;
        DropReplies(queue.Select(q => q.Blocks), "Stopped before it was answered.");
        stepIns.Clear();
        queue.Clear();
        pendingReport = null; // notes for the agent (shift started, actions ran…) no longer apply after Stop
        if (said.Count > 0) AddReport("[Computah] Before pressing Stop, the user also said:\n" + string.Join("\n\n", said));
        stopRequested = true; // an action loop finishing right now must not carry on (its watcher may already be gone)
        loopStop?.Stop();          // running actions stop at their next step
        EndLoop();
        DenyPendingApprovals();
        stopCount++;          // a waiting action card can't run any more,
        approvalGen = -1;     // nor hold tripwire wakes back,
        ClearApprovalMarks(); // and its marks leave the screen
        if (streaming || turnDonePending)
        {
            CutReply();
            AddReport("[Computah] The user pressed Stop while you were working: your last reply was cut off. Wait for their instructions.");
        }
        if (any) AddNote("Stopped.");
        UpdateStopButton();
        Changed?.Invoke();
        if (InBackground) BackgroundChanged?.Invoke();
    }
}
