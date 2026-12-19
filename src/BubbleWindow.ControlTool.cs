using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// The computah_control tool (built-in agent): the same action tags as in a reply, run through the same pipeline
/// (confirmation cards, Esc, checks, second mouse, changes-only screenshots), but the result comes back as the tool's
/// result inside the agent's turn, so it goes on at once, like after any other tool. Action tags written in the reply
/// still work as before (they run after the reply, and their screenshot starts a new turn).
public partial class BubbleWindow
{
    /// Set while RunActions runs for the tool: where its result goes instead of a new message to the agent.
    TaskCompletionSource<BuiltinSession.ControlResult>? toolReply;

    // Claude Code's calls come through Computah's MCP server, addressed by this session's record id
    string? controlKey, procKey;
    /// Its Claude Code's own MCP key (what that process's tool calls are addressed by).
    internal string? McpProcKey => procKey;
    Func<string, CancellationToken, Task<BuiltinSession.ControlResult>>? controlRunField;
    Func<string, CancellationToken, Task<BuiltinSession.ControlResult>> controlRun =>
        controlRunField ??= (text, ct) => Dispatcher.InvokeAsync(() => ControlFromTool(text, ct)).Task.Unwrap();
    // a branch of this session (canvas, browser) reaches this chat by the session's id: its screen state is its own
    Func<string, CancellationToken, Task<BuiltinSession.ControlResult>>? branchRunField;
    Func<string, CancellationToken, Task<BuiltinSession.ControlResult>> branchRun =>
        branchRunField ??= (text, ct) => Dispatcher.InvokeAsync(() => ControlFromTool(text, ct, "branch")).Task.Unwrap();

    /// The real time with each tool result (and, on a plan, how long it has run and what's left): a long turn whose
    /// context was summarized loses track of time ("~35 min elapsed" ten minutes in) and stops early "for time".
    internal string Clock() => ClockLine(DateTime.Now, OnShift ? shiftStarted : null, shiftEnd, selfPlanned);

    internal static string ClockLine(DateTime now, DateTime? started, DateTime? end, bool ownPlan) =>
        $"\n[Computah] It's {now:HH:mm}." + (started is { } st && end is { } e
            ? $" {(ownPlan ? "Your plan" : "The shift")} started at {st:HH:mm} ({(int)(now - st).TotalMinutes} min ago), " +
              (ownPlan ? $"estimate until {e:HH:mm} (an estimate, not a deadline)." : $"runs until {e:HH:mm}.")
            : "");

    /// This chat runs the computah_control calls of its own Claude Code (its process's key), and of its session's
    /// Claude Code runs that have no chat of their own (the session's id: browser and canvas branches).
    void RegisterControl()
    {
        var proc = (session as AgentSession)?.McpKey;
        if (proc != procKey)
        {
            if (procKey != null) { McpServer.UnregisterControl(procKey, controlRun); McpServer.UnregisterCanvas(procKey, canvasRun); }
            procKey = proc;
            if (proc != null && !closed) { McpServer.RegisterControl(proc, controlRun); McpServer.RegisterCanvas(proc, canvasRun); }
        }
        var key = Record?.Id;
        if (key == controlKey) { if (key != null) { McpServer.RegisterControl(key, branchRun); McpServer.RegisterCanvas(key, canvasRun); } return; }
        if (controlKey != null) { McpServer.UnregisterControl(controlKey, branchRun); McpServer.UnregisterCanvas(controlKey, canvasRun); }
        controlKey = key;
        if (key != null && !closed) { McpServer.RegisterControl(key, branchRun); McpServer.RegisterCanvas(key, canvasRun); }
    }

    // ---------- computah_canvas: the canvas tags as a tool, checked and answered inside the agent's turn ----------

    Func<string, Task<(string Text, bool Failed)>>? canvasRunField;
    Func<string, Task<(string Text, bool Failed)>> canvasRun =>
        canvasRunField ??= text => Dispatcher.InvokeAsync(() => CanvasFromTool(text)).Task.Unwrap();

    internal async Task<(string Text, bool Failed)> CanvasFromTool(string text)
    {
        if (closed || Record is not { } rec) return ("[Computah] Nothing done: the chat was closed.", true);
        var (said, failed, opened, done) = await CanvasBoard.For(rec).RunTool(text);
        NoteDid(done);
        foreach (var c in opened) AddCanvasChip(c);
        return (said, failed);
    }

    /// The branch isn't judged or merged while work is being carried on (a shift, the agent's own plan, follow-through)
    /// or on a call (no judge's wait before a spoken answer): its requests are still recorded word for word.
    bool HoldsBranch() => OnShift || selfPlanned || followingThrough || OnCall;

    // a tool call's card waiting for the person: a message of theirs meanwhile answers it (they wrote instead of clicking)
    TaskCompletionSource<bool>? toolCard;
    bool toolCardAnswered;

    static BuiltinSession.ControlResult ToolFailed(string text) => new("[Computah] " + text, new(), true, Ran: false);

    // Whose steps the screen state is for: this chat's own agent ("own") or a branch of its session (a canvas's or the
    // browser's Claude Code run, "branch"). Their screenshots and element numbers aren't each other's: when the caller
    // changes, they're forgotten, so a click aims from a screenshot of its own.
    string screenCaller = "own";
    internal void ScreenFor(string caller)
    {
        if (caller == screenCaller) return;
        screenCaller = caller;
        ForgetScreen();
        Record?.Screen.ForgetBases();   // element lists sent as changes from the other one's
    }
    /// Set while a tool call's steps run: the caller stopped waiting (waiting for another session's turn ends then).
    CancellationToken toolGone;

    /// gone: the caller stopped waiting (Claude Code cancelled the call, or it waited too long): a card still up
    /// expires, so a later Run can't move the mouse for nobody.
    internal async Task<BuiltinSession.ControlResult> ControlFromTool(string text, CancellationToken gone = default, string caller = "own")
    {
        var tags = new List<HintTag>();
        var filter = new HintFilter();
        filter.Feed(text, tags);
        filter.Flush();
        var acts = tags.Where(t => t.Name == "action").ToList();
        if (acts.Count == 0)
            return ToolFailed("Nothing ran: no <action .../> tags in actions. Write them as in your instructions, e.g. " +
                              "<action type=\"click\" element=\"12\"/><action type=\"look\"/>.");
        if (acts.Any(a => (a.Get("type") ?? "").ToLowerInvariant() is "block" or "tripwire"))
            return ToolFailed("Nothing ran: control blocks and tripwires are tags you write in your reply text, not steps for this tool.");
        if (closed) return ToolFailed("Nothing ran: the chat was closed.");
        // other steps on the screen (the chat's own, a branch's): these wait their turn instead of giving up
        int stopsBefore = stopCount; var sessionBefore = session;
        for (var waited = 0; acting && !closed && !gone.IsCancellationRequested && loopStop?.Pressed != true && stopCount == stopsBefore
                             && session == sessionBefore && waited < 600; waited++)
            await Task.Delay(200);
        // Stop pressed meanwhile, or the agent replaced: its turn is over, its steps aren't run
        if (stopCount != stopsBefore || session != sessionBefore) return ToolFailed("Nothing ran: the user pressed Stop (or the chat restarted) while these waited.");
        if (acting) return ToolFailed("Nothing ran: other actions kept the screen busy for two minutes.");
        if (block != null) return ToolFailed("Nothing ran: a control block is working on the screen. Wait for its report.");

        var now = Settings.Load();
        var mode = now.EffectiveControl;
        if (mode == "off")
        {
            if (!Away) AddPermissionCard();
            return ToolFailed("Nothing ran: mouse and keyboard control is off. The user was asked to allow it; say what you would do and stop here.");
        }
        if (loopStop?.Pressed == true)
        {
            // told here, in the result: no report left over for the person's next message
            EndLoop();
            ClearApprovalMarks();
            return ToolFailed("Nothing ran: the user pressed Esc to stop your actions. Don't continue them; ask what they want.");
        }
        var risky = now.UltraTrust ? new List<string>() : ActionSafety.Reasons(acts, lastScreen, lastTarget, ref loopSawTab);
        if (mode != "on" || risky.Count > 0)
        {
            if (Away)
                return ToolFailed("Nothing ran: these steps need the user's OK" + (risky.Count > 0 ? $" (they {string.Join("; ", risky)})" : "") +
                                  " and nobody is at the computer. Carry on with other work, or leave them for the user.");
            var decided = new TaskCompletionSource<bool>();
            int stops = stopCount;
            var mine = session;
            var card = AddApprovalCard(acts, risky, decided: decided);
            toolCard = decided; toolCardAnswered = false;
            // the card may also end without an answer: Stop, the chat closed, the session replaced, the caller gone
            while (!decided.Task.IsCompleted)
            {
                await Task.WhenAny(decided.Task, Task.Delay(250));
                if (decided.Task.IsCompleted) break;
                if (gone.IsCancellationRequested)
                {
                    remoteRun = null; ClearApprovalMarks(); approvalGen = -1;
                    Resolve(card, "Expired: the agent stopped waiting for your answer.");
                    return ToolFailed("Nothing ran: the user didn't answer the confirmation in time. Ask them whether to go ahead.");
                }
                if (closed || stopCount != stops || session != mine)
                    return ToolFailed("Nothing ran: the chat was stopped or closed while the confirmation waited.");
            }
            toolCard = null;
            if (!await decided.Task)
            {
                if (toolCardAnswered)
                {
                    remoteRun = null; ClearApprovalMarks(); approvalGen = -1;
                    Resolve(card, "Answered by your message.");
                    return ToolFailed("Nothing ran: instead of confirming, the user sent a message (it reaches you with this or right after). Follow it.");
                }
                return ToolFailed("The user cancelled these actions; nothing was done. Don't redo them: ask what they want instead.");
            }
            if (acting || closed) return ToolFailed("Nothing ran: other actions started meanwhile, or the chat closed.");
        }

        if (gone.IsCancellationRequested) return ToolFailed("Nothing ran: the call was cancelled.");
        var reply = new TaskCompletionSource<BuiltinSession.ControlResult>();
        ScreenFor(caller);
        toolReply = reply;
        toolGone = gone;
        try { await RunActions(acts); }
        catch (Exception ex) { reply.TrySetResult(ToolFailed("The actions failed: " + ex.Message)); }
        finally { if (toolReply == reply) { toolReply = null; toolGone = default; } }
        var result = reply.Task.IsCompleted ? await reply.Task : ToolFailed("Nothing ran: Computah was busy or the chat closed.");
        // the chat's own turn grew past the size and the wrap-up couldn't be steered in yet: it goes with this result
        result = result with { Text = result.Text + Clock() };
        return caller == "own" && WrapUpForTool() is { Length: > 0 } wrap ? result with { Text = result.Text + wrap } : result;
    }
}
