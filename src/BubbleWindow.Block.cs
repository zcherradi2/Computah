using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Assist;

/// Control blocks: the agent hands an on-screen task to a separate worker,
///   &lt;action type="block" task="Export the report as PDF to Downloads" context="It's open in Word; name it Q3.pdf"/&gt;
/// The worker is its own built-in session (Claude or DeepSeek, whichever has a key; the session's own model when it is
/// one): it knows only the task and the context it was given, never the conversation. It sees the screen and acts with
/// the same action tags, through the same pipeline (confirmation cards, Esc, second mouse, changes-only screenshots).
/// When it's done it writes &lt;report&gt;…&lt;/report&gt;, and only that report goes back to the agent's conversation. The
/// worker's whole log (every step and screenshot) stays in Computah's database: recall(id="block:…") returns it.
/// Cheaper (the agent's context never fills with screenshots) and cleaner (the agent thinks in tasks, not clicks).
public partial class BubbleWindow
{
    sealed class ControlBlock
    {
        public required string Id;
        public required string Task;
        public required string Context;
        public required BuiltinSession Session;
        public readonly StringBuilder Reply = new();
        public int Steps;
        public bool Nudged;
        public readonly List<string> Done = new();
    }

    ControlBlock? block;
    bool blockThinking;   // the worker is waiting for its model (not running actions)
    bool blockLooking;    // the block's first look is being taken (Esc ends it there too)
    int blockCount;
    int blocksThisRound, blockStepsThisRound;   // per request of the person (reset with autoTurns): BlockBudget
    public const int MaxBlockSteps = 40;
    static readonly Regex ReportRx = new(@"<report>(?<r>.*?)</report>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// The agent asked for a control block: start it (instead of running the actions). False when it didn't.
    bool TryStartBlock(List<HintTag> acts)
    {
        var b = acts.FirstOrDefault(a => (a.Get("type") ?? "").Equals("block", StringComparison.OrdinalIgnoreCase));
        if (b == null) return false;
        _ = StartBlock((b.Get("task") ?? "").Trim(), (b.Get("context") ?? "").Trim());
        return true;
    }

    /// The worker runs on this session's agent (the person's chosen one) and only when that's the built-in agent:
    /// a control block is Computah's own loop. Never another provider.
    AgentInfo? BlockAgent() => agent.BuiltIn && agent.HasKey ? agent : null;

    async Task StartBlock(string task, string context)
    {
        if (block != null || closed) return;
        if (BlockBudget.Check(blocksThisRound, blockStepsThisRound) is { } spent) { BlockUnavailable(spent); return; }
        if (task.Length == 0) { BlockUnavailable("the block had no task (write it in task=\"…\")"); return; }
        if (BlockAgent() is not { } who) { BlockUnavailable($"control blocks only run on Computah's built-in agent, and this session uses {agent.Name}"); return; }
        var s = Settings.Load();
        var session = new BuiltinSession(s, who, null, Array.Empty<string>())
        {
            SystemOverride = Prompts.Block(s), NoTools = true, ModelOverride = AgentCall.ModelFor(who, Roles.Blocks, s), LogName = () => $"control block of {LogName?.Invoke() ?? "a session"}",
        };
        var b = new ControlBlock { Id = $"B{++blockCount}", Task = task, Context = context, Session = session };
        block = b;
        blocksThisRound++;
        loopStop ??= new EscWatch();   // Esc while the worker thinks ends the block, at once
        var esc = loopStop;
        _ = esc.PressedTask.ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (block != b || !(blockThinking || blockLooking)) return;   // over, or its actions run (RunActions handles Esc there)
            CancelBlock();
            StopLoop();
            AddReport($"[Computah] The user pressed Esc: control block {b.Id} ({b.Task}) was stopped.");
        }));
        session.Text += t => { lock (b.Reply) b.Reply.Append(t); };
        session.TurnDone += (err, msg) => Dispatcher.BeginInvoke(() => BlockReplied(b, err, msg));
        AddNote($"▶ Control block {b.Id}: {task}");
        acting = true;
        StatusText.Text = $"Control block {b.Id} is working… Esc or Stop ends it";

        // the worker's first look
        CapturedContext? shot = null;
        try
        {
            bool second = s.SecondMouse;
            var work = second && lastScreen?.Foreground is { } lf && SecondMouse.Usable(lf) ? lf : IntPtr.Zero;
            var mon = Monitors.MonitorOf(work != IntPtr.Zero ? work : lastTarget != IntPtr.Zero ? lastTarget : Native.GetForegroundWindow());
            blockLooking = true;
            shot = await ContextCapture.CaptureAsync(s, null, mon, work);
            await shot.WaitForElements(1200);
        }
        catch (Exception ex) { Paths.Log("block look: " + ex.Message); }
        finally { blockLooking = false; }
        if (block != b)
        {
            // stopped during its first look (not thinking yet, so CancelBlock left "acting" alone): nothing runs now
            shot?.DropFrame();
            if (block == null) EndBlockWork();
            return;
        }
        var content = new List<object>();
        if (shot != null)
        {
            var elementList = ElementList(shot);
            lastScreen = new ScreenMap(shot);
            KeepShot(shot);
            // Computah's own window in front (the chat was focused): not where the worker's keys should go
            Native.GetWindowThreadProcessId(shot.ForegroundHwnd, out var fgPid);
            if (ActionRunner.TakesKeys(shot.ForegroundHwnd)) lastTarget = shot.ForegroundHwnd;
            content.AddRange(shot.ImageBlocks());
            if (elementList != null) content.Add(new { type = "text", text = elementList });
            content.Add(new { type = "text", text = shot.ContextText() });
        }
        content.Add(new { type = "text", text = $"YOUR TASK: {task}\n\nCONTEXT FROM THE AGENT THAT SENT YOU:\n{(context.Length > 0 ? context : "(none)")}\n\n" +
                                                "Work on the screen with action tags. When the task is done (or can't be done), reply with " +
                                                "<report>…</report> and no actions." });
        blockThinking = true;
        session.Send(content);
    }

    /// No block could start: the agent hears why and carries on itself.
    void BlockUnavailable(string why)
    {
        AddNote("Control block not started: " + why + ".");
        Dispatch(new List<object> { new { type = "text", text = $"[Computah] Your control block didn't start: {why}. Do the steps yourself with actions." } },
                 "", "Computah: control block not started");
    }

    /// The worker answered: run its actions (through the usual safety checks), or finish on its report.
    void BlockReplied(ControlBlock b, bool err, string? msg)
    {
        if (block != b || closed) return;
        acting = false;
        blockThinking = false;
        if (loopStop?.Pressed == true)
        {
            CancelBlock();
            StopLoop();
            AddReport($"[Computah] The user pressed Esc: control block {b.Id} ({b.Task}) was stopped before its next steps.");
            return;
        }
        blockStepsThisRound++;
        string text;
        lock (b.Reply) { text = b.Reply.ToString(); b.Reply.Clear(); }
        b.Steps++;
        if (err) { FinishBlock($"it failed: {msg}"); return; }
        if (ReportRx.Match(text) is { Success: true } rm) { FinishBlock(rm.Groups["r"].Value.Trim()); return; }
        var found = new List<HintTag>();
        var filter = new HintFilter();
        filter.Feed(text, found);
        var acts = found.Where(t => t.Name == "action" && !(t.Get("type") ?? "").Equals("block", StringComparison.OrdinalIgnoreCase)).ToList();
        if (acts.Count == 0)
        {
            if (b.Nudged) { FinishBlock("it stopped without a report. Its last words: " + ClipText(text, 600)); return; }
            b.Nudged = true;
            acting = true;
            blockThinking = true;
            b.Session.Send(new List<object> { new { type = "text", text = "[Computah] Reply with action tags for the next steps, or with <report>…</report> if the task is done or impossible." } });
            return;
        }
        if (b.Steps > MaxBlockSteps) { FinishBlock($"it reached {MaxBlockSteps} steps without finishing. Last: " + ClipText(text, 400)); return; }
        if (blockStepsThisRound >= BlockBudget.MaxSteps) { FinishBlock($"the block budget for this request is used up ({BlockBudget.MaxSteps} worker steps). Last: " + ClipText(text, 400)); return; }
        var now = Settings.Load();
        var mode = now.EffectiveControl;
        var risky = now.UltraTrust ? new List<string>() : ActionSafety.Reasons(acts, lastScreen, lastTarget, ref loopSawTab);
        if (mode == "on" && risky.Count == 0) _ = RunActions(acts, b);
        else if (Away) FinishBlock("it stopped before steps that need the person's OK (" + string.Join("; ", risky.DefaultIfEmpty("control is set to ask")) +
                                      "): " + string.Join("; ", acts.Select(a => ActionRunner.Describe(a))));
        else if (mode is "on" or "ask") AddApprovalCard(acts, risky, b);
        else FinishBlock("mouse and keyboard control is off in Computah");
    }

    /// After the block's actions: the screen goes to the worker, not to the agent.
    void BlockSee(List<object> content, string doneText)
    {
        if (block is not { } b) return;
        b.Done.Add(doneText);
        content.Add(new { type = "text", text = $"[Computah] Ran: {doneText}. This is the screen now. Next actions, or <report>…</report> when done." });
        acting = true;
        StatusText.Text = $"Control block {b.Id} is working… Esc or Stop ends it";
        blockThinking = true;
        b.Session.Send(content);
    }

    /// The block ends: its report (only that) goes to the agent's conversation.
    void FinishBlock(string report)
    {
        ClearApprovalMarks();   // a card of its steps may still be waiting
        if (block is not { } b) return;
        if (approvalOwner == b) approvalGen = -1;
        block = null;
        acting = false;
        blockThinking = false;
        StatusText.Text = "";
        var logId = b.Session.SessionId;
        b.Session.Dispose();
        ForgetScreen();   // the worker's screenshots and element numbers aren't the agent's
        AddNote($"✓ Control block {b.Id} finished.");
        Dispatch(new List<object> { new { type = "text", text =
            $"[Computah] Control block {b.Id} finished.\nTask: {b.Task}\nReport: {report}\n" +
            $"(Its full log, every step and screen, is kept by Computah" + (agent.BuiltIn ? $": recall(id=\"block:{logId}\") returns it as text" : "") + ".)\n" +
            "The screen has changed since your last screenshot: element numbers from before the block are void. To act on the screen " +
            "yourself, start with <action type=\"look\"/>." + TakeStepIns() } },
            "", $"Computah: control block {b.Id} report");
    }

    /// Stop / close: the block ends without reporting.
    void CancelBlock()
    {
        if (block is not { } b) return;
        if (approvalOwner == b) { approvalGen = -1; ClearApprovalMarks(); }
        block = null;
        // the worker was thinking, nothing runs: nobody else clears "acting" (its late reply is ignored), so without
        // this every later message would queue for good (while its actions run, RunActions clears it; during its
        // first look, StartBlock does)
        if (blockThinking) EndBlockWork();
        blockThinking = false;
        try { b.Session.Dispose(); } catch { }
        ForgetScreen();
        AddNote($"Control block {b.Id} stopped.");
    }

    /// A block ended with nothing of it running: the session is free again, and what waited for it goes out.
    void EndBlockWork()
    {
        acting = false;
        blockThinking = false;
        StatusText.Text = "";
        UpdateStopButton();
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed || acting || streaming) return;
            SendQueued();
            DeliverWaitingMessages();
        });
    }

    static string ClipText(string s, int n) { s = s.Trim(); return s.Length <= n ? s : s[..n] + "…"; }
}

/// How much control-block work one request of the person may cause (blocks don't count against the look-loop's 10
/// rounds, so without this a re-planning agent on a shift could chain blocks until the shift ends).
static class BlockBudget
{
    public const int MaxBlocks = 3, MaxSteps = 60;

    /// Null while there's budget left; else what to tell the agent.
    public static string? Check(int blocks, int steps) =>
        blocks >= MaxBlocks || steps >= MaxSteps
            ? $"the block budget for this request is used up ({MaxBlocks} blocks / {MaxSteps} worker steps); finish it yourself or ask the user"
            : null;
}
