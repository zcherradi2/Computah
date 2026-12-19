using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Helpers;
using Anthropic.Models.Messages;

namespace Assist;

/// Computah's own agent harness: talks to Claude through the Anthropic API (the user's API key) and runs the tools
/// itself, inside Computah's permissions. No external console. Same events as the console sessions, so the bubble,
/// cards, change cards, ghosts and command log work unchanged.
sealed class BuiltinSession : IAgentSession, ICommandGate
{
    public const string DefaultModel = "claude-opus-5-5";
    public const int MaxSteps = 40;    // model calls per user message (tool loop)
    /// The last turn ended because it used all its steps, not because the agent was done (the bubble offers Keep going).
    public bool LastTurnCapped { get; private set; }
    const int MaxOutputChars = 24000;  // per tool result
    const int HeadChars = 8000;        // of which its start (the rest is its end)

    public string? SessionId { get; private set; }
    public event Action<string>? Text;
    public event Action<string>? Status;
    public event Action<bool, string?>? TurnDone;
    public event Action<string, string>? ToolUsed;
    public event Action<FileChange>? FileChanged;
    public event Action<long>? ContextTokens;
    public Func<string>? LogName { get; set; }
    public Func<string, string, Task<bool>>? Approve { get; set; }
    /// Set from a command card ("Run, and don't ask again this session"): this session's shell mode, over Settings.Commands.
    public string? CommandModeOverride { get; set; }   // ICommandGate
    /// Set during a shift: a command that would need approval isn't asked about; this returns what to tell the agent.
    public Func<string, string?>? Away { get; set; }

    /// The computah_control tool's result: what to tell the agent, and the screen after the steps (image and text
    /// blocks in the bubble's wire form), sent right after the tool results in the same message.
    /// Ran: some step was done on the screen (false: nothing ran, whatever the reason: refused, stopped before its
    /// first step, cancelled, an app with more rights). Only calls that ran something give their step back.
    public sealed record ControlResult(string Text, List<object> Blocks, bool Failed, bool Ran = true);
    public const string ControlToolName = "computah_control";
    /// Runs action tags on the real screen (the bubble's action pipeline: cards, Esc, checks) and gives back the
    /// result. Null: no computah_control tool (a control block's worker, tests).
    public Func<string, Task<ControlResult>>? Control { get; set; }
    List<Block>? controlExtra;   // the screen after a computah_control call, sent after this step's tool results
    public const string CanvasToolName = "computah_canvas";
    /// The session whose chat this is (its record id): a recording of the computer's sound is shown as theirs.
    public Func<string?>? ListenOwner { get; set; }
    /// Applies canvas tags (the chat's canvases) and says what happened. Null: no computah_canvas tool.
    public Func<string, Task<(string Text, bool Failed)>>? Canvas { get; set; }
    bool HasCanvasTool => Canvas != null && !NoTools && SystemOverride == null;
    internal const string CanvasDescription =
        "Open and change canvases, and get the result back right away. Input: the canvas tags described in your " +
        "instructions (canvas-open, canvas-style, canvas-add, canvas-edit, canvas-remove, canvas-icon), one or more, in " +
        "order. Each is checked: a canvas or element that isn't there, or CSS selectors that match nothing on the page, " +
        "are said in the result, so you can fix it at once. Canvas files themselves you still edit with your file tools.";
    const string CanvasHelp = "The canvas tags, e.g. <canvas-open path=\"C:\\full\\path\\page.html\" title=\"Page\"/> or <canvas-style canvas=\"page\">.title { color: red; }</canvas-style>";
    internal static readonly string CanvasSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new { tags = new { type = "string", description = CanvasHelp } },
        required = new[] { "tags" },
    });
    bool controlRanNothing;      // a computah_control call of this step ran nothing (it then counts toward the cap)

    readonly Settings settings;
    readonly AgentInfo agent;
    string model;
    readonly BuiltinProvider provider;
    readonly List<string> readable = new(), editable = new();
    readonly string shellDir;
    readonly List<Turn> history;
    readonly CancellationTokenSource cts = new();
    readonly SemaphoreSlim busy = new(1, 1);
    /// What its shell commands start, background ones included (ShellJob). The bubble passes one that outlives agent
    /// restarts (settings changes); a session that made its own ends it on Dispose.
    public ShellJob Job { get => job; init { jobField = value; ownsJob = false; } }
    ShellJob? jobField;
    ShellJob job => jobField ??= new ShellJob();
    readonly bool ownsJob = true;
    bool disposed;

    string Who => LogName?.Invoke() ?? SessionId ?? "new session";

    public BuiltinSession(Settings s, AgentInfo agent, string? resumeId, IReadOnlyList<string> sharedPaths)
    {
        settings = s;
        this.agent = agent;
        provider = agent.Provider;
        model = s.ModelFor(agent.Id) is { Length: > 0 } m ? m : provider.DefaultModel;

        var (read, edit) = SharedAccess.Split(sharedPaths);
        readable.AddRange(read.Concat(edit).Select(Full));
        readable.Add(Full(Paths.Workspace));
        editable.AddRange(edit.Select(Full));
        editable.Add(Full(Paths.Workspace)); // its own scratch folder
        shellDir = edit.Concat(read).FirstOrDefault(Directory.Exists) ?? Paths.Workspace;

        history = resumeId != null ? Threads.Load(resumeId) ?? new() : new();
        if (RepairDangling(history) > 0 && resumeId != null) Threads.Rewrite(resumeId, history); // an older cut left a call without a result
        SessionId = resumeId != null && history.Count > 0 ? resumeId : Guid.NewGuid().ToString("N");
    }

    // ---------- the loop ----------

    // Cancel(): the reply being streamed stops; the step is dropped whole (history changes only after a whole step)
    CancellationTokenSource? stepCts;
    volatile bool cancelAsked;

    /// Steered words not given to the model yet (its tools are still running): taken out before it's replaced.
    public List<string> TakePending()
    {
        lock (steerGate) { var l = steered.ToList(); steered.Clear(); return l; }
    }

    readonly System.Text.StringBuilder streamed = new();   // the text of the step being streamed (kept if it's cancelled)

    public bool Cancel()
    {
        var c = stepCts;
        if (c == null || disposed) return false;
        cancelAsked = true;
        try { c.Cancel(); } catch { return false; }
        Paths.Log("builtin: turn cancelled (soft)");
        return true;
    }

    readonly object steerGate = new();
    readonly List<string> steered = new();
    bool runningTools;

    /// While its tools run: the words go with their results, so the next model step reads them.
    public bool Steer(string text)
    {
        lock (steerGate)
        {
            if (!runningTools || disposed) return false;
            steered.Add(text);
        }
        Paths.Log($"builtin: steered mid-turn ({text.Length} chars)");
        return true;
    }

    public void Send(List<object> content)
    {
        var user = new Turn { Role = "user", Blocks = FromWire(content) };
        if (job.Background.FinishedNotes() is { } bgDone) user.Blocks.Insert(0, new Block { Type = "text", Text = bgDone });
        var request = NextRequest; NextRequest = null;
        _ = Task.Run(() => RunTurn(user, request));
    }

    /// The person's words when the next Send is their request (branchingContext); null for Computah's own messages.
    public string? NextRequest { get; set; }
    public Func<bool>? HoldBranch { get; set; }

    // ---------- branchingContext (BranchContext.cs) ----------

    bool Branching => settings.ContextBranches && SystemOverride == null && !NoTools;
    BranchContext? ctxField;
    internal BranchContext? Ctx => Branching && SessionId != null ? ctxField ??= new BranchContext(Path.Combine(Db.DataDir, "context", SessionId)) : null;
    /// The judge's one-shot call: the chosen agent's helpers model (null: no agent, no judge).
    internal Func<string, Task<string?>>? Judge { get; set; } =
        async p => AgentCall.Chosen() is { } a ? await AgentCall.AskAsync(a, p, Roles.Helpers, 200, "context judge") : null;

    /// A request of the person's: merge the open branch first if it doesn't depend on it, then open or extend one.
    /// The judge runs alongside the request (no wait before it); its verdict applies once the turn is over.
    (BranchContext.TurnRec? rec, int from, Task<(bool merge, string why)>? verdict) BeginRequest(string? request)
    {
        if (Ctx is not { } c) return (null, history.Count, null);
        if (request == null) return (c.Last, history.Count, null);   // Computah's own message: part of the request it follows
        var verdict = c.Open ? c.Decide(request, Judge, HoldBranch?.Invoke() == true) : null;   // (reads the branch before this request joins it)
        return (c.Begin(request, history.Count), history.Count, verdict);
    }

    /// The open branch becomes one entry: its first request (pictures left out) and the merged summary after it.
    /// keep/keepAt: the request that starts the next branch (at that index in the history) stays whole after it.
    internal void MergeBranch(BranchContext c, string why, BranchContext.TurnRec? keep = null, int keepAt = -1)
    {
        if (disposed) return;
        lock (history)
        {
            int i = c.S.StartIndex;
            int end = keep != null ? keepAt : history.Count;
            if (keep != null && !c.S.Turns.Any(t => t.N < keep.N)) return;   // nothing before it to merge
            if (i < 0 || i >= end || end > history.Count || history[i].Role != "user" || history[i].Blocks.Any(b => b.Type == "tool_result")
                || keep != null && (history[end].Role != "user" || history[end].Blocks.Any(b => b.Type == "tool_result")))
            {
                Paths.Log($"builtin: {Who}: branch lost its place in the conversation: not merged");
                c.Merged("not merged (lost its place): " + why);
                return;
            }
            var first = new Turn
            {
                Role = "user",
                Blocks = history[i].Blocks.Select(b => b.Type == "image"
                    ? new Block { Type = "text", Text = "[a screenshot was here: left out when this work merged]" } : b).ToList(),
            };
            var text = c.MergeText(n => $"recall(id=\"turn {n}\")", keep?.N);
            // the kept turns' thinking was signed with everything before it, which this merge rewrites: left out
            // (a turn with nothing else keeps a short note, so it isn't empty)
            var tail = history.Skip(end).Select(t => t.Role != "assistant" || !t.Blocks.Any(b => b.Type is "thinking" or "redacted_thinking") ? t
                : new Turn
                {
                    Role = t.Role,
                    Blocks = t.Blocks.Where(b => b.Type is not ("thinking" or "redacted_thinking")).DefaultIfEmpty(new Block { Type = "text", Text = "(thinking)" }).ToList(),
                }).ToList();
            int removed = end - (i + 2);   // turns gone from before the kept ones
            history.RemoveRange(i, history.Count - i);
            history.Add(first);
            history.Add(new Turn { Role = "assistant", Blocks = { new Block { Type = "text", Text = text } } });
            history.AddRange(tail);
            // what was trimmed stays trimmed: points in the kept turns move with them
            int Shift(int x) => x <= i ? x : x >= end ? x - removed : i + 2;
            shotsFrom = Shift(shotsFrom); listsFrom = Shift(listsFrom); toolsFrom = Shift(toolsFrom);
            if (SessionId != null) Threads.Rewrite(SessionId, history);
            c.Merged(why, keep?.N, i + 2);
        }
    }

    /// After a step of a request: its summary and what it did into the branch's record, and its full record on disk.
    void RecordRequest(BranchContext.TurnRec? rec, int from)
    {
        if (rec == null || Ctx is not { } c) return;
        List<Turn> part;
        lock (history) part = history.Skip(from).ToList();
        var replies = string.Join("\n\n", part.Where(t => t.Role == "assistant").SelectMany(t => t.Blocks).Where(b => b.Type == "text" && b.Text != null).Select(b => b.Text!));
        var summary = BranchContext.SummaryOf(replies);
        if (summary.Count == 0 && rec.Summary.Count == 0) summary = BranchContext.Fallback(replies);
        var acts = part.SelectMany(t => t.Blocks).Where(b => b.Type == "tool_use")
            .Select(b => { try { return BranchContext.Activity(b.Name ?? "", JsonSerializer.Deserialize<JsonElement>(b.InputJson ?? "{}")); } catch { return null; } })
            .OfType<string>();
        c.Add(rec, summary, acts);
        var sb = new System.Text.StringBuilder();
        if (File.Exists(c.RecordFile(rec.N))) sb.Append(File.ReadAllText(c.RecordFile(rec.N))).Append("\n");
        else sb.Append($"# Turn {rec.N}\nREQUEST: {rec.User}\n\n");
        foreach (var t in part)
            foreach (var b in t.Blocks)
                sb.Append(b.Type switch
                {
                    "image" => "[screenshot]\n",
                    "text" when ScreenMemory.IsElementList(b.Text) => "[element list]\n",
                    "text" => (t.Role == "user" ? "COMPUTAH/USER: " : "YOU: ") + b.Text + "\n\n",
                    "tool_use" => $"→ {b.Name}: {Cut(b.InputJson, 4000)}\n",
                    "tool_result" => $"← {(b.IsError ? "error" : "result")}: {Cut(b.Text, 8000)}\n\n",
                    _ => "",
                });
        c.WriteRecord(rec.N, sb.ToString());
    }

    static string Cut(string? s, int n) => s == null ? "" : s.Length > n ? s[..n] + " …(cut)" : s;

    async Task RunTurn(Turn user, string? request = null)
    {
        await busy.WaitAsync();
        BranchContext.TurnRec? rec = null; int from = 0;
        Task<(bool merge, string why)>? verdict = null;
        try
        {
            try { (rec, from, verdict) = BeginRequest(request); }
            catch (Exception ex) { Paths.Log("branch context: " + ex.Message); }
            AddTurn(user);
            AnthropicClient? client = null;   // an OpenAI-compatible API goes through OpenAiChat instead
            try
            {
                if (!provider.OpenAi) client = BuiltinProviders.Client(provider);
                else if (!BuiltinProviders.HasKey(provider)) throw new InvalidOperationException($"No {provider.Name} API key ({provider.KeyEnv}).");
            }
            catch (Exception ex) { Done(true, NoKey(ex)); return; }

            bool nudgedSilent = false;   // a silent step (only thinking) was asked to go on, once per turn
            bool nudgedLeak = false;     // a tool call written out as text was asked for again, once per turn
            LastTurnCapped = false;
            for (int step = 0; step < MaxSteps && !disposed; step++)
            {
                Status?.Invoke(step == 0 ? "Thinking…" : "Working…");
                StepOut msg;
                int attempt = 0;
                while (true)
                {
                    try { msg = await Stream(client, step > 0); break; }
                    catch (Exception) when (cancelAsked && !disposed)
                    {
                        // a soft cancel (however the SDK reports it): the turn ends where it is, not as an error; what it
                        // had written is kept as its reply, so it knows what the person saw
                        cancelAsked = false;
                        var said = streamed.ToString().Trim();
                        if (said.Length > 0)
                        {
                            AddTurn(new Turn { Role = "assistant", Blocks = { new Block { Type = "text", Text = said + " […stopped: the user talked over it]" } } });
                            if (SessionId != null) Threads.Save(SessionId, history);
                        }
                        Done(false, null);
                        return;
                    }
                    catch (Exception ex) when (!disposed && !IsAuth(ex) && Transient(ex) && attempt < 2 && !streamedThisStep)
                    {
                        // overloaded, a server error or a dropped connection: the step is tried again (history only
                        // changes after a whole step, so nothing is half-kept)
                        attempt++;
                        Paths.Log($"builtin: retrying a step after {ex.GetType().Name}: {ex.Message}");
                        Status?.Invoke("Trying again…");
                        await Task.Delay(attempt == 1 ? 2000 : 8000);
                        if (disposed) return;
                    }
                    catch (Exception ex) when (!disposed)
                    {
                        Done(true, IsAuth(ex) ? NoKey(ex) : $"{(provider == BuiltinProviders.Anthropic ? "Claude API" : provider.Name)} error: " + ex.Message);
                        return;
                    }
                }
                if (disposed) return;
                if (msg.Context is { } used) ContextTokens?.Invoke(used);

                var assistant = msg.Turn;
                if (msg.StopReason == "refusal")
                {
                    // the declined input would be sent again with every later message and declined again: take it out
                    lock (history)
                    {
                        DropDeclined(history);
                        // its words would come back word for word in the branch's merged entry
                        if (rec != null && Ctx is { } dc) { dc.Drop(rec); rec = null; }
                        // saved as it is now: the database appends by count, so without this a restart would load the
                        // declined message again and every later request would be declined too
                        if (SessionId != null) Threads.Rewrite(SessionId, history);
                    }
                    Done(true, $"{(provider == BuiltinProviders.Anthropic ? "Claude" : provider.Name)} declined this request" + (msg.Declined is { Length: > 0 } e ? ": " + e : ".") +
                               "\n\nComputah took that message (and its screenshot) out of the conversation, so you can go on: send it again in other words, or with a different screen.");
                    return;
                }
                AddTurn(assistant);
                var calls = assistant.Blocks.Where(b => b.Type == "tool_use").ToList();
                if (calls.Count == 0 || msg.StopReason != "tool_use")
                {
                    // Tool calls in a reply that was cut off (max_tokens, ...) were never run. Every tool_use needs a
                    // tool_result in the next message, or all later requests in this conversation are rejected.
                    if (calls.Count > 0)
                        AddTurn(new Turn
                        {
                            Role = "user",
                            Blocks = calls.Select(c => new Block { Type = "tool_result", ToolUseId = c.Id, IsError = true,
                                Text = "Not run: your reply was cut off before this call was complete. Try again with a smaller step." }).ToList(),
                        });
                    if (msg.StopReason == "max_tokens") Text?.Invoke("\n\n(The answer was cut off: it hit the length limit.)");
                    // a step that only thought (no words, no tags, no tools) ends the turn with nothing on screen: the
                    // person sees it "stop randomly". Once per turn, it's asked to go on with what it planned.
                    // its tool call came out as text (markup in the reply): asked once to make the call properly
                    if (calls.Count == 0 && !nudgedLeak && assistant.Blocks.Any(b => b.Type == "text" && b.Text is { } bt && LeakedCallMarkup.IsMatch(bt)))
                    {
                        nudgedLeak = true;
                        Paths.Log($"builtin: {Who}: a tool call came out as text; asked to call it properly");
                        AddTurn(new Turn { Role = "user", Blocks = { new Block { Type = "text", Text =
                            "[Computah] Your last tool call came out as plain text (call markup in your reply), so it didn't run. " +
                            "Make that call again as a real tool call, or write your reply." } } });
                        continue;
                    }
                    if (calls.Count == 0 && msg.StopReason != "max_tokens" && !nudgedSilent &&
                        !assistant.Blocks.Any(b => b.Type == "text" && !string.IsNullOrWhiteSpace(b.Text)))
                    {
                        nudgedSilent = true;
                        Paths.Log($"builtin: {Who}: a step ended with no reply; asked to continue");
                        AddTurn(new Turn { Role = "user", Blocks = { new Block { Type = "text", Text =
                            "[Computah] Your last step ended with no reply and no action, so nothing happened and the user saw nothing. " +
                            "Do what you planned now: write your reply, with its tags (actions, look, mockup…) in the text." } } });
                        continue;
                    }
                    Done(false, null);
                    return;
                }

                // Run the tools; one result per call, all in a single user message.
                var results = new Turn { Role = "user" };
                lock (steerGate) runningTools = true;
                try
                {
                    foreach (var call in calls)
                    {
                        if (disposed) return;
                        var (output, failed) = await RunTool(call);
                        results.Blocks.Add(new Block { Type = "tool_result", ToolUseId = call.Id, Text = output, IsError = failed });
                    }
                }
                finally
                {
                    // the screen after on-screen steps: images and text may follow the tool results in the same message
                    if (controlExtra != null) { results.Blocks.AddRange(controlExtra); controlExtra = null; }
                    // what the person said meanwhile goes with the results: the model reads it before its next step
                    lock (steerGate)
                    {
                        runningTools = false;
                        foreach (var t in steered) results.Blocks.Add(new Block { Type = "text", Text = t });
                        steered.Clear();
                    }
                }
                AddTurn(results);
                // steps on the screen don't count toward the step cap: as tags each look started a new message, and
                // the look loop has no cap (Esc and Stop end it)
                // (not a call that ran nothing: a model retrying a refused or blocked call still meets the cap)
                if (calls.All(c => c.Name == ControlToolName) && !controlRanNothing) step--;
                controlRanNothing = false;
                if (disposed) return;            // replaced: the new session owns the saved thread now
                Threads.Save(SessionId!, history);
            }
            Text?.Invoke("\n\n(Stopped after many steps. Ask me to continue if needed.)");
            LastTurnCapped = true;
            Done(false, null);
        }
        catch (Exception ex) { Paths.Log("builtin turn: " + ex); Done(true, ex.Message); }
        finally
        {
            try { if (!disposed) RecordRequest(rec, from); } catch (Exception ex) { Paths.Log("branch record: " + ex.Message); }
            var serial = ++turnSerial;
            busy.Release();
            // the judge's verdict on this request: the turns before it merge now that its turn is over. Nothing waits
            // for it: a verdict that comes after the next request started is dropped (that request is judged itself)
            if (verdict != null && rec != null && !disposed && Ctx is { } vc && vc.S.Turns.Any(t => t.N == rec.N))
                _ = ApplyLateVerdict(verdict, vc, rec, from, serial);
        }
    }

    int turnSerial;

    async Task ApplyLateVerdict(Task<(bool merge, string why)> verdict, BranchContext vc, BranchContext.TurnRec rec, int from, int serial)
    {
        try
        {
            var (merge, why) = await verdict;
            if (!merge || disposed) { Paths.Log($"builtin: {Who}: branch goes on ({why})"); return; }
            if (!await busy.WaitAsync(0)) { Paths.Log($"builtin: {Who}: merge dropped, the next request came first ({why})"); return; }
            try
            {
                if (serial != turnSerial || disposed) { Paths.Log($"builtin: {Who}: merge dropped, the next request came first ({why})"); return; }
                Paths.Log($"builtin: {Who}: branch merges ({why})");
                MergeBranch(vc, why, rec, from);
            }
            finally { busy.Release(); }
        }
        catch (Exception ex) { Paths.Log("branch merge: " + ex.Message); }
    }

    void Done(bool error, string? message)
    {
        // A replaced session (Stop, interrupt, watchdog) must neither save (the new one already loaded the thread and
        // saves by count: a late save here would shift its turns) nor end the turn of the one that took over.
        if (disposed) return;
        if (SessionId != null && history.Count > 0) Threads.Save(SessionId, history);
        Status?.Invoke("");
        TurnDone?.Invoke(error, message);
    }

    /// The person is chatting (not a shift): keep the prompt cache for an hour, not 5 minutes, so a pause before their
    /// next message doesn't mean paying to re-send the whole conversation. An hour-long cache write costs 2x the input
    /// price instead of 1.25x, so shifts (steps seconds apart) keep the 5-minute one. Anthropic only: other endpoints
    /// cache on their own and may not accept the field.
    public bool LongCache { get; set; }

    CacheControlEphemeral Cache(bool hour) =>
        hour && provider.Id == "anthropic" ? new CacheControlEphemeral { Ttl = Ttl.Ttl1h } : new CacheControlEphemeral();

    /// One model call, streamed: text goes to the bubble as it arrives; the aggregator gives the full message.
    // whether this step has shown anything (text, so maybe tags and actions): such a step isn't retried after a
    // dropped connection, since the retry would show (and do) it all again
    bool streamedThisStep;

    // DeepSeek's internal function-call markup (<｜DSML｜invoke…>, <｜tool▁calls▁begin｜>) leaking into its text
    internal static readonly Regex LeakedCallMarkup = new(@"</?\s*[｜|]+\s*(DSML|tool[▁_ ]?call\w*|tool[▁_ ]?sep|tool[▁_ ]?output\w*)[^>]*>", RegexOptions.IgnoreCase);

    // models sometimes call the reply tags as if they were tools
    internal static bool IsTagName(string name) => name is "action" or "hint" or "actions" or "click" or "type" or "key" or "look" or "mockup"
        or "mockups" or "imagine" or "imagination" or "imagination-history" or "draw" or "canvas" or "canvas-open" or "canvas-add"
        or "canvas-edit" or "canvas-remove" or "canvas-icon" or "canvas-style" or "check" or "wait" or "scroll" or "drag" or "wait-for-more";

    // after such a call, the next request allows no tools: the model can only write its reply (with the tags in it)
    bool textOnlyNext;

    (string, bool) TagAsTool(string name)
    {
        if (HasControlTool && name is "action" or "actions" or "click" or "type" or "key" or "look" or "check" or "wait" or "scroll" or "drag")
            return ($"\"{name}\" is not a tool. Call {ControlToolName} with the action tags as its input, e.g. " +
                    "actions=\"<action type=\\\"click\\\" element=\\\"12\\\"/><action type=\\\"look\\\"/>\".", true);
        if (HasCanvasTool && name.StartsWith("canvas"))
            return ($"\"{name}\" is not a tool. Call {CanvasToolName} with the canvas tags as its input, e.g. " +
                    "tags=\"<canvas-open path=\\\"C:\\\\…\\\\page.html\\\" title=\\\"Page\\\"/>\".", true);
        textOnlyNext = !HasControlTool;   // (with the screen tool, a text-only step would end the turn mid-task)
        return ($"\"{name}\" is not a tool. Actions, hints, look, mockups and canvases are tags you WRITE in your reply text, " +
                "e.g. <action type=\"click\" element=\"12\"/> or <mockup id=\"x\" …>HTML</mockup>; Computah runs them after your reply. " +
                "Your next step can't call tools: write the reply now, with the tags in it.", true);
    }

    /// One step's answer, whichever API it came from.
    sealed record StepOut(Turn Turn, string? StopReason, long? Context, string? Declined);

    async Task<StepOut> Stream(AnthropicClient? client, bool continuing)
    {
        streamedThisStep = false;
        cancelAsked = false;   // a cancel that came after the last step's stream ended doesn't carry into this one
        streamed.Clear();
        bool textOnly = textOnlyNext;
        textOnlyNext = false;
        var p = new MessageCreateParams
        {
            Model = model,
            MaxTokens = 32000,
            System = new List<TextBlockParam> { new() { Text = SystemPrompt(), CacheControl = Cache(LongCache) } },
            Tools = NoTools ? null : Tools(),
            ToolChoice = textOnly && !NoTools ? new ToolChoice(new ToolChoiceNone()) : null,
            Messages = BuildMessages(),
            CacheControl = Cache(LongCache), // cache the conversation so far, too
            OutputConfig = ThinkingLevel() is { } level ? new OutputConfig { Effort = level } : null,
        };
        bool textBefore = continuing, inText = false;
        using var step = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        stepCts = step;
        if (client == null)
        {
            try
            {
                bool first = true;
                var o = await OpenAiChat.StreamAsync(provider, model, SystemPrompt(),
                    JsonSerializer.SerializeToNode(p.Messages)!.AsArray(),
                    p.Tools == null ? null : JsonSerializer.SerializeToNode(p.Tools)!.AsArray(),
                    textOnly && !NoTools, ThinkingLevel() is { } lv ? (lv == Effort.Low ? "low" : lv == Effort.High ? "high" : "medium") : null,
                    8192,
                    text: piece =>
                    {
                        if (first && textBefore) { Text?.Invoke("\n\n"); streamed.Append("\n\n"); }
                        first = false;
                        Status?.Invoke("");
                        streamedThisStep = true;
                        var shown = LeakedCallMarkup.Replace(piece, "");
                        if (shown.Length > 0) { Text?.Invoke(shown); streamed.Append(shown); }
                    },
                    toolStart: name => Status?.Invoke(Label(name)),
                    thinking: null, step.Token);
                return new StepOut(o.Turn, o.StopReason, o.InputTokens, null);
            }
            finally { stepCts = null; }
        }
        var agg = new MessageContentAggregator();
        try
        {
        await foreach (var ev in client.Messages.CreateStreaming(p, step.Token).CollectAsync(agg))
        {
            if (ev.TryPickContentBlockStart(out var start))
            {
                if (start.ContentBlock.TryPickText(out _))
                {
                    if (textBefore) { Text?.Invoke("\n\n"); streamed.Append("\n\n"); }
                    inText = true;
                }
                else if (start.ContentBlock.TryPickToolUse(out var tu)) Status?.Invoke(Label(tu.Name));
            }
            else if (ev.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var t) && t.Text.Length > 0)
            {
                Status?.Invoke("");
                streamedThisStep = true;
                var shown = LeakedCallMarkup.Replace(t.Text, "");
                if (shown.Length > 0) { Text?.Invoke(shown); streamed.Append(shown); }
                textBefore = true;
            }
            else if (ev.TryPickContentBlockStop(out _)) inText = false;
        }
        _ = inText;
        }
        finally { stepCts = null; }
        var msg = agg.Message();
        return new StepOut(ToTurn(msg), msg.StopReason, msg.Usage is { } use ? use.InputTokens + (use.CacheCreationInputTokens ?? 0) + (use.CacheReadInputTokens ?? 0) : null,
                           msg.StopDetails?.Explanation);
    }

    /// settings.thinking for this agent → the effort sent with each request (null = don't send it).
    /// Claude's thinking can't be switched off on current models, so "off" there means the lowest effort.
    /// On DeepSeek, sending any effort switches on its reasoning mode; not sending it keeps the fast mode.
    Effort? ThinkingLevel() => settings.ThinkingFor(agent.Id) switch
    {
        "off" or "none" or "fast" => provider.Effort ? Effort.Low : null,
        "low" => Effort.Low,
        "on" or "medium" => Effort.Medium,
        "high" or "xhigh" or "max" => Effort.High,
        _ => provider.Effort ? Effort.Medium : null, // default
    };

    // the profile as this session started: it stays the same for the whole conversation (prompt cache)
    readonly string profileAtStart = Profile.CurrentForPrompt();
    /// A control block's worker (BubbleWindow.Block.cs): its own instructions, and no file or shell tools.
    public string? SystemOverride { get; init; }
    /// A role's model instead of the tasks model (control blocks).
    public string? ModelOverride { init { if (!string.IsNullOrWhiteSpace(value)) model = value; } }
    public bool NoTools { get; init; }

    string SystemPrompt()
    {
        if (SystemOverride != null) return SystemOverride;
        var prompt = Prompts.Build(settings, profileAtStart) + "\n\n" + Prompts.BuiltinTools(shellDir, readable, editable);
        if (Branching) prompt += "\n\n" + BranchContext.Rules("the full record of a merged turn N (your replies, tool calls and results) comes back with recall(id=\"turn N\").");
        if (HasCanvasTool) prompt = Prompts.WithCanvasTool(prompt);
        return HasControlTool ? Prompts.WithControlTool(prompt) : prompt;
    }

    bool HasControlTool => Control != null && settings.EffectiveControl != "off" && !NoTools;

    static string Label(string? name) => name switch
    {
        "str_replace_based_edit_tool" => "Working with files…",
        "powershell" => "Running a command…",
        ControlToolName => "Working on the screen…",
        CanvasToolName => "Working on a canvas…",
        ListenTool.Name => "Listening…",
        "glob" or "grep" => "Searching files…",
        _ => "Working…",
    };

    /// An error worth one more try: overloaded, rate-limited, a server error, a dropped or timed-out connection.
    internal static bool Transient(Exception ex)
    {
        var text = ex.GetType().Name + " " + ex.Message + " " + ex.InnerException?.GetType().Name + " " + ex.InnerException?.Message;
        return Regex.IsMatch(text, @"overloaded|(?<![\w.])(429|500|502|503|504|529)(?![\w.])|InternalServer|ServiceUnavailable|RateLimit|HttpRequestException|IOException|SocketException|connection|reset|timed? ?out|unexpected end|EOF", RegexOptions.IgnoreCase)
               && ex is not OperationCanceledException { CancellationToken.IsCancellationRequested: true };
    }

    static bool IsAuth(Exception ex) => ex.GetType().Name.Contains("Authentication") || ex.Message.Contains("api key", StringComparison.OrdinalIgnoreCase)
                                        || ex.Message.Contains("x-api-key") || Regex.IsMatch(ex.Message, @"(?<![\w.])401(?![\w.])");

    string NoKey(Exception ex) =>
        $"{agent.Name} needs a working {provider.Name} API key (create one at {provider.KeySite}). Open the tray menu > Choose agent... " +
        "and paste it on this agent's card, or choose another agent. (" + ex.Message + ")";

    // ---------- tools ----------

    static readonly string[] SkipDirs = { ".git", "node_modules", "bin", "obj", ".vs", "dist", "build", ".next", "__pycache__" };

    /// Anthropic's text editor tool where supported; elsewhere the same tool (same name and commands) defined by hand.
    ToolUnion EditorTool() => provider.NativeEditor
        ? new ToolUnion(new ToolTextEditor20250728())
        : new Tool
        {
            Name = "str_replace_based_edit_tool",
            Description = "View, create and edit files. Commands: view (a file with line numbers, or a folder listing; optional view_range [start, end]), " +
                          "create (path + file_text), str_replace (path + old_str + new_str; old_str must match exactly once), " +
                          "insert (path + insert_line + insert_text; inserts after that line, 0 = top).",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["command"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "view", "create", "str_replace", "insert" } }),
                    ["path"] = JsonSerializer.SerializeToElement(new { type = "string", description = "Absolute path." }),
                    ["view_range"] = JsonSerializer.SerializeToElement(new { type = "array", items = new { type = "integer" } }),
                    ["file_text"] = JsonSerializer.SerializeToElement(new { type = "string" }),
                    ["old_str"] = JsonSerializer.SerializeToElement(new { type = "string" }),
                    ["new_str"] = JsonSerializer.SerializeToElement(new { type = "string" }),
                    ["insert_line"] = JsonSerializer.SerializeToElement(new { type = "integer" }),
                    ["insert_text"] = JsonSerializer.SerializeToElement(new { type = "string" }),
                },
                Required = ["command", "path"],
            },
        };

    List<ToolUnion> Tools()
    {
        var all = BaseTools();
        if (HasControlTool) all.Add(ControlToolDef());
        if (HasCanvasTool) all.Add(new Tool
        {
            Name = CanvasToolName, Description = CanvasDescription,
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement> { ["tags"] = JsonSerializer.SerializeToElement(new { type = "string", description = CanvasHelp }) },
                Required = ["tags"],
            },
        });
        return all;
    }

    /// The computah_control tool, the same for the built-in agent and (through Computah's MCP server) Claude Code.
    internal const string ControlDescription =
        "Operate the user's computer with the mouse and keyboard, and get the result back right away. Input: the " +
        "<action .../> tags described in your instructions (click, type, key, scroll, drag, wait, focus, check, look), " +
        "one batch, in order. Plan ahead: put every step you can predict in one call, also past a click that opens a page " +
        "or dialog (aim at what it shows with name=\"…\", prove steps with checks), rather than one click per call. End " +
        "with <action type=\"look\"/> to get the screen after the steps in this tool's result (with deterministic checks " +
        "on and all holding: a text report and the element list, no screenshot; a screenshot when a check fails, or with " +
        "force=\"true\" when you must see how something looks); without it you get only what ran. The user may be asked " +
        "first for risky steps, and can stop you with Esc.";
    const string ActionsHelp = "The action tags, e.g. <action type=\"click\" element=\"12\"/><action type=\"look\"/>";
    internal static readonly string ControlSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new { actions = new { type = "string", description = ActionsHelp } },
        required = new[] { "actions" },
    });

    static Tool ControlToolDef() => new()
    {
        Name = ControlToolName,
        Description = ControlDescription,
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                ["actions"] = JsonSerializer.SerializeToElement(new { type = "string", description = ActionsHelp }),
            },
            Required = ["actions"],
        },
    };

    async Task<(string, bool)> ControlTool(string actions)
    {
        if (Control == null) return ("Mouse and keyboard control isn't available here: write the action tags in your reply.", true);
        var r = await Control(actions);
        if (!r.Ran) controlRanNothing = true;
        if (r.Blocks.Count > 0) (controlExtra ??= new()).AddRange(FromWire(r.Blocks));
        return (r.Text, r.Failed);
    }

    List<ToolUnion> BaseTools() =>
    [
        EditorTool(),
        new Tool
        {
            Name = "recall",
            Description = "Get back the full text of an earlier tool call's input or output that Computah shortened in this " +
                          "conversation to save space (it says so where it did, with the id), or the full record of a merged " +
                          "turn (id \"turn N\": its replies, tool calls and results). Usually re-reading the file or " +
                          "re-running the command is better: that gives the current state.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["id"] = JsonSerializer.SerializeToElement(new { type = "string", description = "The tool call id given in the note." }),
                },
                Required = ["id"],
            },
        },
        new Tool
        {
            Name = "powershell",
            Description = "Run a Windows PowerShell 5.1 command and get its output. Simple reads inside the shared folders " +
                          "(Get-ChildItem, Get-Content, Select-String, Sort-Object... with plain arguments) always run directly. Other " +
                          "commands run or ask the user first depending on their setting (in auto mode only risky ones ask); the " +
                          "user may refuse. Prefer the glob, grep and file editor tools for finding, reading and editing files.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["command"] = JsonSerializer.SerializeToElement(new { type = "string", description = "The PowerShell command." }),
                    ["timeout_seconds"] = JsonSerializer.SerializeToElement(new { type = "integer", description = "Default 120, max 600." }),
                    ["run_in_background"] = JsonSerializer.SerializeToElement(new { type = "boolean", description =
                        "Start it and return at once with an id (dev servers, watchers, long builds or tests). It keeps running until it ends, " +
                        "you stop it, or this session closes. Read its output with the background tool; you're told when it finishes." }),
                },
                Required = ["command"],
            },
        },
        new Tool
        {
            Name = "background",
            Description = "Your background commands (powershell with run_in_background): list them, read what one printed since the last read, or stop one.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["action"] = JsonSerializer.SerializeToElement(new { type = "string", @enum = new[] { "list", "output", "stop" } }),
                    ["id"] = JsonSerializer.SerializeToElement(new { type = "string", description = "The id it was started with (b1, b2...); not needed for list." }),
                },
                Required = ["action"],
            },
        },
        new Tool
        {
            Name = BrowserTool.Name,
            Description = BrowserTool.Description,
            InputSchema = new()
            {
                Properties = BrowserTool.Schema.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
                Required = ["action"],
            },
        },
        new Tool
        {
            Name = ListenTool.Name,
            Description = ListenTool.Description,
            InputSchema = new()
            {
                Properties = ListenTool.Schema.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
                Required = ["action"],
            },
        },
        new Tool
        {
            Name = "glob",
            Description = "Find files by name pattern (e.g. **/*.cs, src/**/Program.*) under a folder. Newest first, at most 300.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["pattern"] = JsonSerializer.SerializeToElement(new { type = "string" }),
                    ["path"] = JsonSerializer.SerializeToElement(new { type = "string", description = "Folder to search (absolute). Default: the first workspace." }),
                },
                Required = ["pattern"],
            },
        },
        new Tool
        {
            Name = "grep",
            Description = "Search file contents with a regular expression. Returns path:line: text, at most 200 matches.",
            InputSchema = new()
            {
                Properties = new Dictionary<string, JsonElement>
                {
                    ["pattern"] = JsonSerializer.SerializeToElement(new { type = "string", description = ".NET regular expression." }),
                    ["path"] = JsonSerializer.SerializeToElement(new { type = "string", description = "File or folder (absolute). Default: the first workspace." }),
                    ["glob"] = JsonSerializer.SerializeToElement(new { type = "string", description = "Only files whose name matches, e.g. *.ts" }),
                    ["ignore_case"] = JsonSerializer.SerializeToElement(new { type = "boolean" }),
                },
                Required = ["pattern"],
            },
        },
    ];

    /// Computah's browser and the canvases' pages (a screenshot: kept as a file the editor tool can open).
    /// The browser tool's card (a click on "Send", starting a program): the session's own. Starting a program is a
    /// command and follows the command setting ("auto": only what CommandRisk flags asks; "all" or UltraTrust: never).
    /// Null when allowed, else what to tell the agent (a shift's own reason when nobody is there).
    async Task<string?> BrowserApprove(string title, string detail, bool isLaunch)
    {
        var now = Settings.Load();
        var mode = now.UltraTrust ? "all" : CommandModeOverride ?? now.CommandMode;
        if (isLaunch)
        {
            if (mode == "all") return null;
            if (mode == "auto" && CommandRisk.Reasons("& " + detail, shellDir, editable, OwnFiles(), readable) is { Count: 0 }) return null;
        }
        if (Away?.Invoke(detail) is { } away) return "Not done: " + away;
        return Approve != null && await Approve(title, detail) ? null : "The user did not allow it. Don't do it again; find another way or ask them.";
    }

    async Task<(string, bool)> Browser(Dictionary<string, JsonElement> input)
    {
        var (text, png, failed) = await BrowserTool.Run(JsonSerializer.SerializeToElement(input), BrowserApprove);
        if (png != null) text += "\nThe screenshot: " + BrowserTool.SavePng(png);
        return (text, failed);
    }

    /// The full input and output of an earlier tool call (forgetful mode shortens them in requests, never in history).
    (string, bool) Recall(string id)
    {
        // a merged turn's full record (branchingContext)
        if (System.Text.RegularExpressions.Regex.Match(id, @"^\s*turn\s*(\d+)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } tm)
        {
            var f = Ctx?.RecordFile(int.Parse(tm.Groups[1].Value));
            if (f == null || !File.Exists(f)) return ($"No record of turn {tm.Groups[1].Value}.", true);
            var all = File.ReadAllText(f);
            return (all.Length > 60_000 ? all[..60_000] + "\n… (cut: the record goes on)" : all, false);
        }
        // a control block's whole log
        if (id.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
        {
            var log = Threads.Load(id[6..].Trim());
            if (log == null || log.Count == 0) return ($"No control block log \"{id}\".", true);
            var sb = new System.Text.StringBuilder();
            foreach (var t in log)
                foreach (var b in t.Blocks)
                    sb.Append(b.Type switch
                    {
                        "image" => "[screenshot]\n",
                        "text" when ScreenMemory.IsElementList(b.Text) => "[element list]\n",
                        "text" => (t.Role == "user" ? "COMPUTAH/TASK: " : "BLOCK: ") + b.Text + "\n\n",
                        _ => "",
                    });
            var all = sb.ToString();
            return (all.Length > 40_000 ? all[..40_000] + "\n… (cut)" : all, false);
        }
        List<Turn> h;
        lock (history) h = history.ToList();
        var use = h.SelectMany(t => t.Blocks).FirstOrDefault(b => b.Type == "tool_use" && b.Id == id);
        var res = h.SelectMany(t => t.Blocks).FirstOrDefault(b => b.Type == "tool_result" && b.ToolUseId == id);
        if (use == null && res == null) return ($"No tool call with id \"{id}\" in this conversation.", true);
        var text = (use != null ? $"CALL {use.Name}: {use.InputJson}\n\n" : "") + (res != null ? "OUTPUT:\n" + res.Text : "");
        return (text.Length > 40_000 ? text[..40_000] + "\n… (cut)" : text, false);
    }

    /// A computah_control call in words for the chat ("Click 8 · Type "hello" · Key ctrl+s · Look"), not its tags.
    internal static string ControlSummary(string actions)
    {
        var steps = new List<string>();
        foreach (Match m in Regex.Matches(actions ?? "", @"<action\b([^>]*?)/?>", RegexOptions.IgnoreCase))
        {
            var at = Regex.Matches(m.Groups[1].Value, @"([\w-]+)\s*=\s*""([^""]*)""").ToDictionary(x => x.Groups[1].Value.ToLowerInvariant(), x => x.Groups[2].Value);
            string A(string k) => at.TryGetValue(k, out var v) ? v : "";
            string Short(string s) => s.Length > 28 ? s[..28] + "…" : s;
            string Where() => A("element") is { Length: > 0 } e ? (int.TryParse(e, out _) ? e : $"\"{Short(e)}\"") : A("x").Length > 0 ? $"{A("x")},{A("y")}"
                            : A("name") is { Length: > 0 } nm ? $"\"{Short(nm)}\"" : "";
            steps.Add(A("type").ToLowerInvariant() switch
            {
                "click" => ((A("button") == "right" ? "Right-click" : A("double") == "true" || A("clicks") == "2" ? "Double-click" : "Click") + " " + Where()).Trim(),
                "type" => $"Type \"{Short(A("text"))}\"" + (Where() is { Length: > 0 } w ? " in " + w : ""),
                "key" => "Key " + A("keys"),
                "scroll" => "Scroll" + (A("amount") is { Length: > 0 } n ? " " + n : ""),
                "drag" => "Drag",
                "wait" => "Wait",
                "focus" => ("Focus " + Short(A("window") + A("app") + A("title") + A("process"))).Trim(),
                "check" => "Check",
                "look" => "Look",
                "" => "Step",
                var t => char.ToUpperInvariant(t[0]) + t[1..],
            });
        }
        return steps.Count == 0 ? actions ?? "" : string.Join(" · ", steps);
    }

    async Task<(string, bool)> RunTool(Block call)
    {
        Dictionary<string, JsonElement> input;
        try { input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.InputJson ?? "{}") ?? new(); }
        catch { return ("Invalid tool input (not JSON).", true); }
        string S(string k) => input.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int? I(string k) => input.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

        var name = call.Name ?? "";
        var detail = name switch
        {
            "powershell" => S("command"),
            "glob" => S("pattern") + (S("path") is { Length: > 0 } gp ? "  in  " + gp : ""),
            "grep" => S("pattern") + (S("path") is { Length: > 0 } rp ? "  in  " + rp : ""),
            ControlToolName => ControlSummary(S("actions")),
            CanvasToolName => S("tags"),
            ListenTool.Name => ListenTool.Summary(S("action"), S("path"), S("url"), S("job")),
            _ => $"{S("command")} {S("path")}".Trim(),
        };
        ToolUsed?.Invoke(name == "str_replace_based_edit_tool" ? (S("command") == "view" ? "Read" : "Edit") : name, detail);
        CommandLog.ToolCall(Who, agent.Name, Permissions(), name, call.InputJson ?? "", call.Id);

        string output; bool failed;
        try
        {
            (output, failed) = name switch
            {
                "recall" => Recall(S("id")),
                "str_replace_based_edit_tool" => Editor(S("command"), S("path"), input),
                "powershell" => await PowerShell(S("command"), I("timeout_seconds"), input.TryGetValue("run_in_background", out var bgv) && bgv.ValueKind == JsonValueKind.True),
                "background" => S("action") switch
                {
                    "list" => (job.Background.List(), false),
                    "output" => job.Background.Output(S("id")),
                    "stop" => job.Background.Stop(S("id")),
                    _ => ("action must be list, output or stop.", true),
                },
                "glob" => Glob(S("pattern"), S("path")),
                BrowserTool.Name => await Browser(input),
                ListenTool.Name => await ListenTool.Run(JsonSerializer.SerializeToElement(input), default, ListenOwner?.Invoke()),
                ControlToolName => await ControlTool(S("actions")),
                CanvasToolName => Canvas == null ? ("Canvases aren't available here: write the canvas tags in your reply.", true) : await Canvas(S("tags")),
                "grep" => Grep(S("pattern"), S("path"), S("glob"), input.TryGetValue("ignore_case", out var ic) && ic.ValueKind == JsonValueKind.True),
                // models sometimes call the on-screen tags as if they were tools: say how they really work
                _ when IsTagName(name) => TagAsTool(name),
                _ => ($"Unknown tool \"{name}\".", true),
            };
        }
        catch (Exception ex) { (output, failed) = ("Error: " + ex.Message, true); }
        // the person's hooks after a command or an edit: one that exits 2 has something to tell the agent
        string? hookEvent = name == "powershell" ? Hooks.AfterCommand
                          : name == "str_replace_based_edit_tool" && S("command") is "create" or "str_replace" or "insert" && !failed ? Hooks.AfterEdit : null;
        if (hookEvent != null && Hooks.Any(hookEvent))
        {
            var subject = hookEvent == Hooks.AfterEdit ? S("path") : S("command");
            var hr = await Hooks.RunAsync(hookEvent, new() { ["session"] = Who, ["command"] = name == "powershell" ? S("command") : null,
                                                             ["file"] = hookEvent == Hooks.AfterEdit ? S("path") : null,
                                                             ["output"] = output.Length > 10_000 ? output[..10_000] : output, ["failed"] = failed ? "1" : "0" },
                                          subject, shellDir);
            if (Hooks.Blocked(hr) is { } said) output += $"\n[Computah] The user's {hookEvent} hook says: {said}";
        }
        if (job.Background.FinishedNotes() is { } bgDone) output += "\n" + bgDone;
        // long output: its start and its end (a build's or a test run's errors and summary come last)
        if (output.Length > MaxOutputChars)
            output = output[..HeadChars] + $"\n… ({output.Length - HeadChars - (MaxOutputChars - HeadChars)} characters cut, {output.Length} in all) …\n" +
                     output[^(MaxOutputChars - HeadChars)..];
        CommandLog.ToolResult(Who, call.Id, failed, output);
        return (output, failed);
    }

    string Permissions() =>
        $"built-in agent ({model}); mouse/keyboard control: {settings.EffectiveControl}{(settings.UltraTrust ? " (UltraTrust)" : "")}\n" +
        "read: " + string.Join(", ", readable) + "\nedit: " + string.Join(", ", editable) +
        "\nshell: " + (Settings.Load().UltraTrust ? "all" : CommandModeOverride ?? Settings.Load().CommandMode) switch
        {
            "all" => "every command runs without asking",
            "auto" => "auto mode: commands run unless they look risky (those need the user's approval)",
            _ => "read-only commands run, others need the user's approval",
        };

    // ----- access -----

    internal static IEnumerable<string> OwnFiles() => new[] { Paths.SettingsFile, Paths.LogFile, CommandLog.File, Db.FilePath, Db.ImagesDir, Voice.ModelsDir, Paths.Screenshots, KeyStore.FilePath };

    internal static string Full(string p) { try { return Path.GetFullPath(p).TrimEnd('\\'); } catch { return p; } }

    internal static bool Under(string path, IEnumerable<string> roots) =>
        roots.Any(r => path.Equals(r, StringComparison.OrdinalIgnoreCase) || path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));

    /// Device paths (\\?\, \\.\) and NTFS streams (x::$DATA, .git::$INDEX_ALLOCATION\config) would get around the
    /// folder and protection checks: any colon after the drive letter, or those prefixes, is refused.
    internal static bool BadPathForm(string p) => p.StartsWith(@"\\?\") || p.StartsWith(@"\\.\") || p.IndexOf(':', 2) >= 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "GetLongPathNameW")]
    static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);

    /// Expands 8.3 short names (GIT~1 → .git) in the part of the path that exists, so folder and protection checks
    /// see the real names.
    internal static string LongPath(string full)
    {
        var existing = full;
        var rest = "";
        while (existing.Length > 3 && !File.Exists(existing) && !Directory.Exists(existing))
        {
            rest = Path.Combine(Path.GetFileName(existing), rest);
            existing = Path.GetDirectoryName(existing) ?? "";
        }
        if (existing.Length == 0) return full;
        var sb = new StringBuilder(1024);
        uint n = GetLongPathName(existing, sb, (uint)sb.Capacity);
        var head = n > 0 && n < sb.Capacity ? sb.ToString() : existing;
        return (rest.Length > 0 ? Path.Combine(head, rest) : head).TrimEnd('\\');
    }

    /// A segment that still looks like an 8.3 short name after LongPath (e.g. a file to be created under GIT~1).
    internal static bool HasShortName(string full) => full.Split('\\').Any(s => Regex.IsMatch(s, @"~\d"));

    string? Resolve(string raw, bool forEdit, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(raw)) return "A path is required.";
        var p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')).Replace('/', '\\');
        if (!Path.IsPathRooted(p)) p = Path.Combine(shellDir, p);
        if (BadPathForm(p)) return "That path form (device path or stream) is not supported. Use a plain path like C:\\folder\\file.txt.";
        full = LongPath(Full(p));
        if (BadPathForm(full)) return "That path form (device path or stream) is not supported.";
        if (HasShortName(full)) return "Short (8.3) names like GIT~1 are not supported: use the full folder and file names.";
        if (Under(full, new[] { Full(Paths.Screenshots) })) return "Computah's screenshots folder is off limits.";
        if (forEdit && Protected(full)) return $"{full} is protected: git's internal files and Computah's own settings and data can't be changed by the agent.";
        if (forEdit && !Under(full, editable))
            return $"No edit access to {full}. Ask the user with <request-access path=\"...\" mode=\"edit\" reason=\"...\"/>.";
        if (!forEdit && !Under(full, readable))
            return $"No access to {full}. Ask the user with <request-access path=\"...\" reason=\"...\"/>.";
        return null;
    }

    // ----- file editor (Anthropic's text editor tool) -----

    (string, bool) Editor(string command, string rawPath, Dictionary<string, JsonElement> input)
    {
        string S(string k) => input.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool edit = command is "create" or "str_replace" or "insert";
        if (Resolve(rawPath, edit, out var path) is { } denied) return (denied, true);

        if (command == "view")
        {
            if (Directory.Exists(path))
            {
                var sb = new StringBuilder();
                foreach (var e in Directory.EnumerateFileSystemEntries(path).OrderBy(x => x).Take(400))
                {
                    var n = Path.GetFileName(e);
                    if (Directory.Exists(e)) { sb.AppendLine(n + "\\"); if (!SkipDirs.Contains(n)) foreach (var c in Directory.EnumerateFileSystemEntries(e).OrderBy(x => x).Take(40)) sb.AppendLine("  " + Path.GetFileName(c) + (Directory.Exists(c) ? "\\" : "")); }
                    else sb.AppendLine(n);
                }
                return (sb.Length > 0 ? sb.ToString() : "(empty folder)", false);
            }
            if (!File.Exists(path)) return ($"{path} does not exist.", true);
            // a binary file (an image, an exe, a zip) shown as text is thousands of useless tokens
            if (LooksBinary(path))
                return ($"{path} is a binary file ({new FileInfo(path).Length:N0} bytes), not shown. Use it by its path " +
                        "(for an image in a mockup: <img src=\"" + path + "\">), or inspect it with PowerShell.", true);
            var (text, _, _) = ReadText(path);
            var lines = text.Replace("\r\n", "\n").Split('\n');
            int from = 1, to = lines.Length;
            if (input.TryGetValue("view_range", out var vr) && vr.ValueKind == JsonValueKind.Array && vr.GetArrayLength() == 2)
            {
                from = Math.Max(1, vr[0].GetInt32());
                int end = vr[1].GetInt32();
                to = end < 0 ? lines.Length : Math.Min(lines.Length, end);
            }
            var outp = new StringBuilder();
            for (int i = from; i <= to; i++) outp.Append(i).Append('\t').Append(lines[i - 1]).Append('\n');
            return (outp.ToString(), false);
        }

        if (command == "create")
        {
            var before = File.Exists(path) ? ReadText(path) : (null, null, null);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var newText = S("file_text");
            WriteText(path, newText, before.Item2);
            Changed(path, before.Item1, before.Item3, "Write", null, newText);
            return (before.Item1 == null ? $"Created {path}." : $"Overwrote {path}.", false);
        }

        if (!File.Exists(path)) return ($"{path} does not exist.", true);
        var (old, enc, oldBytes) = ReadText(path);
        bool crlf = old.Contains("\r\n");
        string Eol(string s) => crlf ? s.Replace("\r\n", "\n").Replace("\n", "\r\n") : s;

        if (command == "str_replace")
        {
            var find = Eol(S("old_str"));
            var repl = Eol(S("new_str"));
            if (find.Length == 0) return ("old_str is empty.", true);
            int first = old.IndexOf(find, StringComparison.Ordinal);
            if (first < 0) return ("old_str was not found in the file. View the file again and copy the text exactly.", true);
            if (old.IndexOf(find, first + 1, StringComparison.Ordinal) >= 0) return ("old_str matches more than once. Include more surrounding lines so it is unique.", true);
            var updated = old[..first] + repl + old[(first + find.Length)..];
            WriteText(path, updated, enc);
            Changed(path, old, oldBytes, "Edit", find, repl);
            return ($"Edited {path}.", false);
        }

        if (command == "insert")
        {
            int at = input.TryGetValue("insert_line", out var il) && il.TryGetInt32(out var n) ? n : 0;
            var text = Eol(S("insert_text").Length > 0 ? S("insert_text") : S("new_str"));
            var nl = crlf ? "\r\n" : "\n";
            var lines = old.Split(nl).ToList();
            at = Math.Clamp(at, 0, lines.Count);
            lines.InsertRange(at, text.Split(nl));
            var updated = string.Join(nl, lines);
            WriteText(path, updated, enc);
            Changed(path, old, oldBytes, "Edit", null, text);
            return ($"Inserted after line {at} of {path}.", false);
        }
        return ($"Unknown editor command \"{command}\".", true);
    }

    void Changed(string path, string? before, byte[]? beforeBytes, string tool, string? oldText, string? newText)
    {
        try
        {
            var afterBytes = File.ReadAllBytes(path);
            var (after, _, _) = ReadText(path);
            if (before == after) return;
            FileChanged?.Invoke(new FileChange(path, before, after, tool, oldText, newText, agent.Name, beforeBytes, afterBytes));
        }
        catch (Exception ex) { Paths.Log("builtin change: " + ex.Message); }
    }

    /// Binary: a NUL byte in its first 8 KB (UTF-16 text starts with a byte-order mark, which is fine).
    internal static bool LooksBinary(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var buf = new byte[8192];
            int n = f.Read(buf, 0, buf.Length);
            if (n >= 2 && (buf[0] == 0xFF && buf[1] == 0xFE || buf[0] == 0xFE && buf[1] == 0xFF)) return false;
            return Array.IndexOf(buf, (byte)0, 0, n) >= 0;
        }
        catch { return false; }
    }

    static (string Text, Encoding Enc, byte[] Bytes) ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > 8_000_000) throw new IOException("File too large (over 8 MB).");
        using var sr = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = sr.ReadToEnd();
        return (text, sr.CurrentEncoding, bytes);
    }

    static void WriteText(string path, string text, Encoding? enc) => File.WriteAllText(path, text, enc ?? new UTF8Encoding(false));

    // ----- PowerShell -----

    /// PowerShell cmdlets that only read (no native programs: their switches can't be vetted, e.g. ipconfig -release).
    static readonly HashSet<string> ReadOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "get-childitem", "gci", "ls", "dir", "get-content", "gc", "cat", "type", "select-string", "sls", "test-path",
        "get-item", "gi", "resolve-path", "rvpa", "get-location", "pwd", "get-date", "get-process", "gps", "ps",
        "get-filehash", "select-object", "select", "sort-object", "sort", "measure-object", "measure",
        "format-table", "ft", "format-list", "fl", "group-object", "group", "get-unique", "split-path",
    };

    /// The only switches that may appear (exact names: PowerShell accepts abbreviations, so "-Wa" would mean -Wait).
    static readonly HashSet<string> SafeSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "-recurse", "-force", "-name", "-file", "-directory", "-depth", "-filter", "-include", "-exclude", "-path",
        "-literalpath", "-tail", "-totalcount", "-head", "-first", "-last", "-skip", "-raw", "-encoding", "-pattern",
        "-simplematch", "-casesensitive", "-context", "-list", "-notmatch", "-allmatches", "-property", "-expandproperty",
        "-unique", "-descending", "-line", "-word", "-character", "-autosize", "-wrap", "-algorithm", "-leaf", "-parent",
        "-extension", "-hidden", "-attributes", "-id", "-format",
    };

    /// Plain words only: no newlines (a second statement), parentheses or brackets (sub-commands, type literals),
    /// $ (variables, sub-expressions), braces (script blocks), @, &, redirection, backticks or commas (arrays of
    /// paths that would be checked as one). Only space and tab as whitespace (\s would let a newline through).
    static readonly Regex SafeChars = new(@"^[\w \t\-\.\\/:\*\?""'|;+#~%=^!]*\z", RegexOptions.Compiled); // \z: $ would accept a trailing newline

    /// True when the command can run without asking. Strict allow-list: a pipeline (or ;-separated pipelines) of
    /// known read-only commands whose arguments are plain words, and every path they name is readable by this session
    /// (shared folders, never the screenshots). Anything else, however harmless it may look, gets a Run / Don't run card.
    internal static bool IsReadOnly(string command, string shellDir, IReadOnlyList<string> readable)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > 400 || !SafeChars.IsMatch(command)) return false;
        foreach (var seg in command.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var words = Regex.Matches(seg.Trim(), "\"[^\"]*\"|'[^']*'|\\S+").Select(m => m.Value).ToArray();
            if (words.Length == 0) continue;
            if (words.Any(w => w.Count(c => c == '"') % 2 == 1 || w.Count(c => c == '\'') % 2 == 1)) return false; // unbalanced quotes
            words = words.Select(w => w.Trim('"', '\'')).ToArray();
            var cmd = words[0];
            var args = words.Skip(1).ToArray();
            // git is never auto-run: a repository's own config (diff drivers, fsmonitor, filters, gpg...) can make
            // even `git status` or `git diff` start programs, and no list of config keys is complete
            if (cmd.Equals("git", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var w in args)
            {
                if (w.StartsWith('-'))
                {
                    if (w.Contains(':') || w.Contains('=')) return false;           // -Path:C:\x, --output=file
                    if (!SafeSwitches.Contains(w)) return false;                   // -Wait, abbreviations, unknown switches
                    continue;
                }
                bool pathLike = w.Contains('\\') || w.Contains('/') || w.Contains(':') || w.StartsWith('~') || w.StartsWith('.');
                if (pathLike && !PathReadable(w, shellDir, readable)) return false;
            }
            if (!ReadOnly.Contains(cmd)) return false;
        }
        return true;
    }

    /// Paths the agent must never change, even inside folders it may edit: git's internals (a hand-written .git can
    /// make later git commands run programs) and Computah's own settings, database and log.
    internal static bool Protected(string full) =>
        full.Split('\\').Any(seg => seg.Equals(".git", StringComparison.OrdinalIgnoreCase)) ||
        new[] { Paths.SettingsFile, Paths.LogFile, Db.FilePath, Db.FilePath + "-wal", Db.FilePath + "-shm" }
            .Any(f => full.Equals(Full(f), StringComparison.OrdinalIgnoreCase)) ||
        Under(full, new[] { Full(Db.ImagesDir), Full(Voice.ModelsDir), Full(Paths.Screenshots) });

    /// A path named in a shell command: an absolute drive path (C:\…) or a relative one (resolved from the shell's
    /// folder), inside the readable folders and not the screenshots. Drives like env:, HKCU:, \\server shares and
    /// URLs don't qualify.
    internal static bool PathReadable(string raw, string shellDir, IReadOnlyList<string> readable)
    {
        try
        {
            var p = raw.Replace('/', '\\');
            if (p.StartsWith('~')) p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..];
            if (p.StartsWith(@"\\") || p.StartsWith(@"\?")) return false;
            if (p.Contains(':') && !Regex.IsMatch(p, @"^[A-Za-z]:\\")) return false;   // env:, HKCU:\, http://, C:relative
            if (p.IndexOf(':', 2) >= 0) return false;                                   // a second colon (alternate data streams…)
            var full = Full(Path.IsPathRooted(p) ? p : Path.Combine(shellDir, p));
            return !Under(full, new[] { Full(Paths.Screenshots) }) && Under(full, readable);
        }
        catch { return false; }
    }

    internal static readonly Regex SecretEnv = new(@"KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL|^ANTHROPIC_|^DEEPSEEK_|^OPENAI_|^AWS_|^AZURE_|^GH_|^GITHUB_",
                                                   RegexOptions.IgnoreCase);

    async Task<(string, bool)> PowerShell(string command, int? timeout, bool background = false)
    {
        if (string.IsNullOrWhiteSpace(command)) return ("No command given.", true);
        bool readOnly = IsReadOnly(command, shellDir, readable);
        // "ask": everything that isn't read-only asks; "auto": only commands CommandRisk flags; "all": never
        var now = Settings.Load();
        var mode = now.UltraTrust ? "all" : CommandModeOverride ?? now.CommandMode;
        if (!readOnly)
        {
            var risks = mode == "auto" ? CommandRisk.Reasons(command, shellDir, editable, OwnFiles(), readable) : new List<string>();
            // what decides the agent's own permissions is never changed by it, whatever a card would say (owner's choice)
            if (risks.Contains(CommandRisk.OwnText)) return (HostPermissions.ProtectedText, true);
            if (mode == "ask" || risks.Count > 0)
            {
                // nobody is there to answer (a shift): don't wait, tell the agent
                if (Away?.Invoke(command) is { } away) return ("Not run: " + away, true);
                var title = risks.Count > 0 ? "Check this command first: it " + string.Join("; ", risks) + "." : "Run this command?";
                var ok = Approve != null && await Approve(title, command);
                if (!ok) return ("The user did not allow this command. Don't run it again; find another way or ask them.", true);
            }
        }
        if (disposed) return ("Not run: this session was closed or restarted.", true);
        // the person's before_command hooks: one that exits 2 stops it
        if (Hooks.Any(Hooks.BeforeCommand))
        {
            var hr = await Hooks.RunAsync(Hooks.BeforeCommand, new() { ["session"] = Who, ["command"] = command }, command, shellDir);
            if (Hooks.Blocked(hr) is { } why) return ($"Not run: the user's before_command hook blocked it: {why}", true);
        }

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = shellDir,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // the agent's shell never sees keys or tokens (they would end up in the model's context)
        foreach (var k in psi.Environment.Keys.Where(k => SecretEnv.IsMatch(k)).ToList()) psi.Environment.Remove(k);
        // and approved git commands start fewer programs of the repository's choosing (not all: diff drivers, filters...)
        var gitSafe = new[] { ("core.fsmonitor", "false"), ("core.hooksPath", "NUL"), ("core.pager", "cat"), ("core.sshCommand", "exit 1"),
                              ("log.showSignature", "false"), ("gpg.program", "false"), ("diff.external", "") };
        psi.Environment["GIT_CONFIG_COUNT"] = gitSafe.Length.ToString();
        for (int i = 0; i < gitSafe.Length; i++) { psi.Environment[$"GIT_CONFIG_KEY_{i}"] = gitSafe[i].Item1; psi.Environment[$"GIT_CONFIG_VALUE_{i}"] = gitSafe[i].Item2; }
        psi.Environment.Remove("GIT_EXTERNAL_DIFF");
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                                  "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; " + command })
            psi.ArgumentList.Add(a);

        if (background)
        {
            var id = job.Background.Start(psi, job, command);
            return ($"Started in the background as {id}. It keeps running until it ends, you stop it (background tool, action \"stop\"), " +
                    $"or this session closes. Read what it prints with the background tool (action \"output\", id \"{id}\").", false);
        }

        using var p = new Process { StartInfo = psi };
        // read by events: a background process that inherited the output (start /b) must not hang the call
        var outBuf = new StringBuilder();
        var errBuf = new StringBuilder();
        var outDone = new TaskCompletionSource();
        var errDone = new TaskCompletionSource();
        // at most 1 MB of each kept (a runaway listing mustn't fill memory; the agent sees the first 30,000 characters)
        const int MaxKept = 1_000_000;
        void Keep(StringBuilder sb, string line) { lock (sb) { if (sb.Length < MaxKept) sb.AppendLine(line); else if (sb.Length < MaxKept + 64) sb.AppendLine("… (more output not kept)"); } }
        p.OutputDataReceived += (_, e) => { if (e.Data == null) outDone.TrySetResult(); else Keep(outBuf, e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data == null) errDone.TrySetResult(); else Keep(errBuf, e.Data); };
        var before = job.Pids().ToHashSet();   // what earlier commands left running: a timeout of this one doesn't touch it
        p.Start();
        job.Add(p);   // everything it starts, even detached, is tracked (ShellJob)
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        var wait = p.WaitForExitAsync(cts.Token);
        // in "ask" mode nothing approved by nobody runs long; auto mode is the user's go-ahead for builds, tests, installs
        int secs = Math.Clamp(timeout ?? 120, 1, readOnly && mode == "ask" ? 20 : 600);
        async Task<bool> Drained() { await Task.WhenAny(Task.WhenAll(outDone.Task, errDone.Task), Task.Delay(3000)); return outDone.Task.IsCompleted && errDone.Task.IsCompleted; }
        string Out() { lock (outBuf) return outBuf.ToString(); }
        string Err() { lock (errBuf) return errBuf.ToString(); }
        try
        {
            if (await Task.WhenAny(wait, Task.Delay(secs * 1000, cts.Token)) != wait)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                job.EndBackground(before);
                await Drained();
                var errText = Err();
                return ($"Timed out after {secs} s (it and the background processes it started were ended).\n" + Out() +
                        (errText.Length > 0 ? "\n[stderr]\n" + errText : ""), true);
            }
            await wait;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { } // the session ended: nothing keeps running unobserved
            job.EndBackground(before);
            throw;
        }
        bool complete = await Drained();
        var stdout = Out(); var stderr = Err();
        var text = (stdout + (stderr.Length > 0 ? "\n[stderr]\n" + stderr : "")).Trim();
        if (!complete) text += "\n(output cut: a background process it started still holds it)";
        if (job.Describe(p.Id) is { } left)
            text += $"\n[Computah] Background processes still running from your commands: {left}. They end when this session closes; stop them yourself when you no longer need them.";
        return ((p.ExitCode != 0 ? $"exit code {p.ExitCode}\n" : "") + (text.Length > 0 ? text : "(no output)"), p.ExitCode != 0);
    }

    // ----- glob / grep -----

    static Regex GlobRegex(string glob)
    {
        var g = glob.Replace('/', '\\');
        var sb = new StringBuilder("^");
        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c == '*' && i + 1 < g.Length && g[i + 1] == '*') { sb.Append(".*"); i++; if (i + 1 < g.Length && g[i + 1] == '\\') i++; }
            else if (c == '*') sb.Append(@"[^\\]*");
            else if (c == '?') sb.Append(@"[^\\]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase);
    }

    IEnumerable<string> Files(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> files = Array.Empty<string>(), dirs = Array.Empty<string>();
            try { files = Directory.EnumerateFiles(dir); dirs = Directory.EnumerateDirectories(dir); } catch { }
            foreach (var f in files) yield return f;
            foreach (var d in dirs) if (!SkipDirs.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) stack.Push(d);
        }
    }

    (string, bool) Glob(string pattern, string rawPath)
    {
        if (Resolve(rawPath.Length > 0 ? rawPath : shellDir, false, out var root) is { } denied) return (denied, true);
        if (!Directory.Exists(root)) return ($"{root} is not a folder.", true);
        var rx = GlobRegex(pattern.Contains('\\') || pattern.Contains('/') || pattern.StartsWith("**") ? pattern : "**/" + pattern);
        var hits = Files(root).Where(f => rx.IsMatch(Path.GetRelativePath(root, f))).Take(5000)
                              .OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } })
                              .Take(300).ToList();
        return (hits.Count == 0 ? "No files match." : string.Join("\n", hits), false);
    }

    (string, bool) Grep(string pattern, string rawPath, string glob, bool ignoreCase)
    {
        if (Resolve(rawPath.Length > 0 ? rawPath : shellDir, false, out var root) is { } denied) return (denied, true);
        Regex rx;
        try { rx = new Regex(pattern, (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.Compiled, TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { return ("Bad regular expression: " + ex.Message, true); }
        var nameRx = glob.Length > 0 ? GlobRegex(glob) : null;
        var files = File.Exists(root) ? new[] { root } : Directory.Exists(root) ? Files(root) : Array.Empty<string>();
        var sb = new StringBuilder(); int count = 0;
        foreach (var f in files)
        {
            if (nameRx != null && !nameRx.IsMatch(Path.GetFileName(f))) continue;
            try
            {
                var fi = new FileInfo(f);
                if (fi.Length > 2_000_000) continue;
                var bytes = File.ReadAllBytes(f);
                if (bytes.Take(4000).Contains((byte)0)) continue; // binary
                var lines = Encoding.UTF8.GetString(bytes).Split('\n');
                for (int i = 0; i < lines.Length; i++)
                    if (rx.IsMatch(lines[i]))
                    {
                        var line = lines[i].TrimEnd('\r');
                        sb.Append(f).Append(':').Append(i + 1).Append(": ").Append(line.Length > 300 ? line[..300] + "…" : line).Append('\n');
                        if (++count >= 200) return (sb + "… (stopped at 200 matches)", false);
                    }
            }
            catch { }
        }
        return (count == 0 ? "No matches." : sb.ToString(), false);
    }

    // ---------- conversation storage ----------

    /// The conversation in a plain, storable form (turned into SDK types for each request).
    public sealed class Turn
    {
        public string Role { get; set; } = "user";
        public List<Block> Blocks { get; set; } = new();
    }

    public sealed class Block
    {
        public string Type { get; set; } = "text";      // text | image | thinking | redacted_thinking | tool_use | tool_result
        public string? Text { get; set; }
        public string? Signature { get; set; }          // thinking
        public string? Data { get; set; }               // redacted thinking, or image base64 (until saved to a file)
        public string? MediaType { get; set; }          // image
        public string? ImagePath { get; set; }          // image, once saved (Threads.InsertTurn)
        public string? Id { get; set; }                 // tool_use
        public string? Name { get; set; }
        public string? InputJson { get; set; }
        public string? ToolUseId { get; set; }          // tool_result
        public bool IsError { get; set; }
    }

    /// The bubble's content blocks ({type:"text"} / {type:"image", source:{...}}) as stored blocks.
    static List<Block> FromWire(List<object> content)
    {
        var list = new List<Block>();
        foreach (var o in content)
        {
            var e = JsonSerializer.SerializeToElement(o);
            var type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "text") list.Add(new Block { Type = "text", Text = e.GetProperty("text").GetString() ?? "" });
            else if (type == "image" && e.TryGetProperty("source", out var src))
                list.Add(new Block { Type = "image", Data = src.GetProperty("data").GetString(), MediaType = src.TryGetProperty("media_type", out var mt) ? mt.GetString() : "image/jpeg" });
        }
        return list;
    }

    static Turn ToTurn(Message msg)
    {
        var turn = new Turn { Role = "assistant" };
        foreach (var b in msg.Content)
        {
            if (b.TryPickText(out var text)) turn.Blocks.Add(new Block { Type = "text", Text = text.Text });
            else if (b.TryPickThinking(out var th)) turn.Blocks.Add(new Block { Type = "thinking", Text = th.Thinking, Signature = th.Signature });
            else if (b.TryPickRedactedThinking(out var rt)) turn.Blocks.Add(new Block { Type = "redacted_thinking", Data = rt.Data });
            else if (b.TryPickToolUse(out var tu))
                turn.Blocks.Add(new Block { Type = "tool_use", Id = tu.ID, Name = tu.Name, InputJson = JsonSerializer.Serialize(tu.Input) });
        }
        return turn;
    }

    // ---------- what the model is sent ----------

    /// Old screenshots and element lists are left out of requests: only the latest few are useful, and every one
    /// re-sent costs tokens and attention. But leaving something out rewrites an early message, and the prompt cache
    /// only covers an unchanged prefix: everything after it is written to the cache again (1.25x the input price
    /// instead of 0.1x for a cached read). So trimming is rare and big: it happens when the old screenshots and lists
    /// add up to about 190*sqrt(N) tokens (N = the request size; the point where the rewrite and the re-sent old
    /// screens cost the least per request), or when the request gets near the context or image limits. Screenshots
    /// and lists are trimmed in the same step (one rewrite), and between steps the prefix stays exactly the same.
    /// The last KeepScreenshots screenshots and the last ScreenMemory.KeepElementLists lists always stay: ScreenMemory
    /// sends a change-only list only while the full list it refers to is among those.
    public const int KeepScreenshots = 3;
    internal const int ImageTokens = 1600, MaxRequestTokens = 100_000, MaxImages = 80;
    /// Forgetful mode for tool calls: inputs and outputs longer than this, older than the last KeepToolTurns turns, are
    /// shortened to a note with their id (the recall tool gives them back). Mostly file contents that are on disk anyway.
    internal const int BigToolChars = 1500, KeepToolTurns = 10;

    // turns before these indexes have their screenshots / element lists / big tool texts left out (only move forward)
    int shotsFrom, listsFrom, toolsFrom;

    List<MessageParam> BuildMessages()
    {
        (shotsFrom, listsFrom, toolsFrom) = TrimPoints(history, shotsFrom, listsFrom, toolsFrom);
        var dropShots = Enumerable.Range(0, Math.Min(shotsFrom, history.Count)).ToHashSet();
        var dropLists = Enumerable.Range(0, Math.Min(listsFrom, history.Count)).ToHashSet();
        var dropTools = Enumerable.Range(0, Math.Min(toolsFrom, history.Count)).ToHashSet();
        // consecutive turns of the same role (e.g. the results of a cut-off reply, then the user's next message) are
        // merged into one message: not every Anthropic-compatible endpoint accepts two user messages in a row
        var merged = new List<Turn>();
        var keep = new List<(bool shots, bool lists, bool tools)>();
        for (int i = 0; i < history.Count; i++)
        {
            if (merged.Count > 0 && merged[^1].Role == history[i].Role)
            {
                merged[^1] = new Turn { Role = history[i].Role, Blocks = merged[^1].Blocks.Concat(history[i].Blocks).ToList() };
                keep[^1] = (keep[^1].shots && dropShots.Contains(i), keep[^1].lists && dropLists.Contains(i), keep[^1].tools && dropTools.Contains(i));
            }
            else
            {
                merged.Add(history[i]);
                keep.Add((dropShots.Contains(i), dropLists.Contains(i), dropTools.Contains(i)));
            }
        }
        // A thinking block is signed together with everything before it: once an earlier message is rewritten (an
        // old screenshot or element list left out), the API rejects every later thinking block ("Invalid `signature`
        // in `thinking` block … bound to a different conversation"). Those blocks are left out instead.
        var result = new List<MessageParam>();
        bool rewritten = false;
        for (int i = 0; i < merged.Count; i++)
        {
            result.Add(ToParam(merged[i], keep[i].shots, keep[i].lists, rewritten, out var changed, keep[i].tools));
            rewritten |= changed;
        }
        return result;
    }

    /// Where trimming stands for this conversation: the turn index before which screenshots, element lists and big tool
    /// texts are left out. Unchanged unless a trim is due (see BuildMessages); then everything but the kept latest goes.
    internal static (int shotsFrom, int listsFrom, int toolsFrom) TrimPoints(IReadOnlyList<Turn> h, int shotsFrom, int listsFrom, int toolsFrom = 0)
    {
        shotsFrom = Math.Min(shotsFrom, h.Count);
        listsFrom = Math.Min(listsFrom, h.Count);
        toolsFrom = Math.Min(toolsFrom, h.Count);
        var shots = new List<int>();
        var lists = new List<int>();
        long total = 0, prunable = 0;
        int images = 0;
        int keepTools = Math.Max(0, h.Count - KeepToolTurns);
        for (int i = 0; i < h.Count; i++)
        {
            bool user = h[i].Role == "user";
            foreach (var b in h[i].Blocks)
            {
                if (b.Type == "image")
                {
                    if (user && i < shotsFrom) continue;
                    total += ImageTokens;
                    images++;
                }
                else if (b.Type == "text" && ScreenMemory.IsElementList(b.Text))
                {
                    if (user && i < listsFrom) continue;
                    total += (b.Text?.Length ?? 0) / 4;
                }
                else if (ToolText(b) is { } tt && tt.Length > BigToolChars)
                {
                    if (i < toolsFrom) { total += 100; continue; }
                    total += tt.Length / 4;
                    if (i < keepTools) prunable += (tt.Length - 300) / 4;
                }
                else total += ((b.Text?.Length ?? 0) + (b.InputJson?.Length ?? 0)) / 4;
            }
            if (!user) continue;
            if (h[i].Blocks.Any(b => b.Type == "image")) shots.Add(i);
            if (h[i].Blocks.Any(b => b.Type == "text" && ScreenMemory.IsElementList(b.Text))) lists.Add(i);
        }
        int keepShots = shots.Count > KeepScreenshots ? shots[^KeepScreenshots] : 0;
        int keepLists = lists.Count > ScreenMemory.KeepElementLists ? lists[^ScreenMemory.KeepElementLists] : 0;
        foreach (var i in shots) if (i >= shotsFrom && i < keepShots) prunable += h[i].Blocks.Count(b => b.Type == "image") * ImageTokens;
        foreach (var i in lists) if (i >= listsFrom && i < keepLists)
            prunable += h[i].Blocks.Where(b => b.Type == "text" && ScreenMemory.IsElementList(b.Text)).Sum(b => (b.Text?.Length ?? 0) / 4);
        bool due = prunable > 0 && (prunable >= 190 * Math.Sqrt(total) || total > MaxRequestTokens || images > MaxImages);
        return due ? (Math.Max(shotsFrom, keepShots), Math.Max(listsFrom, keepLists), Math.Max(toolsFrom, keepTools))
                   : (shotsFrom, listsFrom, toolsFrom);
    }

    /// The text forgetful mode may shorten: a tool call's input, or a tool's output.
    static string? ToolText(Block b) => b.Type switch { "tool_use" => b.InputJson, "tool_result" => b.Text, _ => null };

    /// What stays of a forgotten tool text: its start and a note on how to get the rest.
    internal static string Forgotten(string text, string id, string what) =>
        text[..300] + $" […] [Computah: this {what} ({text.Length:N0} characters) was shortened to save space. " +
        $"recall(id=\"{id}\") gives it back; re-reading the file or re-running the command gives the current state.]";

    static string? ImageData(Block b)
    {
        if (b.Data != null) return b.Data;
        try { return b.ImagePath != null && File.Exists(b.ImagePath) ? Convert.ToBase64String(File.ReadAllBytes(b.ImagePath)) : null; }
        catch (Exception ex) { Paths.Log("image read: " + ex.Message); return null; }
    }

    /// rewritten: set when this message differs from what the model was first sent (an image or list left out).
    /// dropThinking: an earlier message was rewritten, so this one's thinking signatures no longer verify.
    internal static MessageParam ToParam(Turn t, bool dropImages, bool dropElementList, bool dropThinking, out bool rewritten, bool dropToolTexts = false)
    {
        var blocks = new List<ContentBlockParam>();
        bool imageNoted = false;
        rewritten = false;
        foreach (var b in t.Blocks)
        {
            switch (b.Type)
            {
                case "text" when dropElementList && ScreenMemory.IsElementList(b.Text):
                    rewritten = true;
                    blocks.Add(new TextBlockParam { Text = "[Computah: an older UI element list was removed here to save space. Element numbers stay the same; use the latest list.]" });
                    break;
                case "text": if (!string.IsNullOrEmpty(b.Text)) blocks.Add(new TextBlockParam { Text = b.Text }); break;
                case "image":
                    var data = dropImages ? null : ImageData(b);
                    if (data != null)
                        blocks.Add(new ImageBlockParam { Source = new Base64ImageSource { Data = data, MediaType = b.MediaType == "image/png" ? MediaType.ImagePng : MediaType.ImageJpeg } });
                    else
                    {
                        rewritten = true;
                        if (imageNoted) break;
                        blocks.Add(new TextBlockParam { Text = dropImages
                            ? "[Computah: older image(s) removed here to save space; rely on the latest screenshot.]"
                            : "[Computah: image no longer available.]" });
                        imageNoted = true;
                    }
                    break;
                case "thinking" when dropThinking:
                case "redacted_thinking" when dropThinking:
                    break;
                case "thinking": blocks.Add(new ThinkingBlockParam { Thinking = b.Text ?? "", Signature = b.Signature ?? "" }); break;
                case "redacted_thinking": blocks.Add(new RedactedThinkingBlockParam { Data = b.Data ?? "" }); break;
                case "tool_use" when dropToolTexts && (b.InputJson?.Length ?? 0) > BigToolChars:
                    rewritten = true;
                    blocks.Add(new ToolUseBlockParam
                    {
                        ID = b.Id ?? "", Name = b.Name ?? "",
                        Input = new Dictionary<string, JsonElement> { ["_shortened"] = JsonSerializer.SerializeToElement(Forgotten(b.InputJson!, b.Id ?? "", "call's input")) },
                    });
                    break;
                case "tool_result" when dropToolTexts && (b.Text?.Length ?? 0) > BigToolChars:
                    rewritten = true;
                    blocks.Add(new ToolResultBlockParam { ToolUseID = b.ToolUseId ?? "", Content = Forgotten(b.Text!, b.ToolUseId ?? "", "output"), IsError = b.IsError });
                    break;
                case "tool_use":
                    blocks.Add(new ToolUseBlockParam
                    {
                        ID = b.Id ?? "", Name = b.Name ?? "",
                        Input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(b.InputJson ?? "{}") ?? new(),
                    });
                    break;
                case "tool_result":
                    blocks.Add(new ToolResultBlockParam { ToolUseID = b.ToolUseId ?? "", Content = b.Text ?? "", IsError = b.IsError });
                    break;
            }
        }
        if (blocks.Count == 0) blocks.Add(new TextBlockParam { Text = "(empty)" });
        return t.Role == "assistant" ? new AssistantMessageParam { Content = blocks } : new UserMessageParam { Content = blocks };
    }

    /// Every tool_use must be answered by a tool_result in the next (user) turn, or the API rejects this request and
    /// all later ones. Adds "Not run: interrupted" results for any call that has none (a cut, a crash mid-tool).
    /// Returns how many were added.
    void AddTurn(Turn t) { lock (history) history.Add(t); }

    /// After a refusal: the turns since the last real reply (the declined input: messages, screenshots, element lists,
    /// tool results, and empty replies left by earlier refusals) are replaced by one short note. Their tool_result
    /// blocks stay, emptied, so every earlier tool_use keeps its answer. Returns how many turns were cleaned.
    internal static int DropDeclined(List<Turn> turns)
    {
        static bool Empty(Turn t) => t.Role == "assistant" && t.Blocks.All(b => b.Type is "thinking" or "redacted_thinking" || b.Type == "text" && string.IsNullOrWhiteSpace(b.Text));
        int start = turns.Count;
        while (start > 0 && (turns[start - 1].Role == "user" || Empty(turns[start - 1]))) start--;
        var tail = turns.Skip(start).ToList();
        if (tail.Count == 0) return 0;
        var results = tail.Where(t => t.Role == "user").SelectMany(t => t.Blocks).Where(b => b.Type == "tool_result")
            .Select(b => new Block { Type = "tool_result", ToolUseId = b.ToolUseId, IsError = true, Text = "[Computah: removed, the request was declined.]" })
            .ToList();
        turns.RemoveRange(start, tail.Count);
        results.Add(new Block { Type = "text", Text = "[Computah: the user's last message(s) and screen capture were removed here because the model declined the request. Wait for the user's next message.]" });
        turns.Add(new Turn { Role = "user", Blocks = results });
        return tail.Count;
    }

    internal static int RepairDangling(List<Turn> turns)
    {
        int added = 0;
        for (int i = 0; i < turns.Count; i++)
        {
            var t = turns[i];
            if (t.Role != "assistant") continue;
            var calls = t.Blocks.Where(b => b.Type == "tool_use" && b.Id != null).Select(b => b.Id!).ToList();
            if (calls.Count == 0) continue;
            var next = i + 1 < turns.Count ? turns[i + 1] : null;
            var answered = next is { Role: "user" }
                ? next.Blocks.Where(b => b.Type == "tool_result").Select(b => b.ToolUseId).ToHashSet()
                : new HashSet<string?>();
            var missing = calls.Where(c => !answered.Contains(c)).ToList();
            if (missing.Count == 0) continue;
            var results = missing.Select(c => new Block { Type = "tool_result", ToolUseId = c, IsError = true,
                Text = "Not run: you were interrupted before this finished. Check its effect before repeating it." }).ToList();
            if (next is { Role: "user" }) next.Blocks.InsertRange(0, results);   // results must come first in that turn
            else turns.Insert(i + 1, new Turn { Role = "user", Blocks = results });
            added += missing.Count;
        }
        return added;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts.Cancel(); } catch { }
        if (ownsJob) try { jobField?.Dispose(); } catch { }   // ends the windowless processes its commands left running
        // Stop / interrupt / watchdog: keep the request it was working on and the steps that already ran; a tool call
        // still running (or awaiting approval) gets an error result, or the API would reject the conversation from now
        // on. This runs before the bubble starts the next session, which then loads it; this session saves nothing more.
        try
        {
            if (SessionId != null)
            {
                List<Turn> snapshot;
                lock (history) snapshot = history.Where(t => t != null).Select(t => new Turn { Role = t.Role, Blocks = t.Blocks.ToList() }).ToList();
                // a tool still running or awaiting approval gets an error result; if that changed a saved turn, rewrite
                if (RepairDangling(snapshot) > 0) Threads.Rewrite(SessionId, snapshot);
                else if (snapshot.Count > 0) Threads.Save(SessionId, snapshot);
            }
        }
        catch (Exception ex) { Paths.Log("builtin dispose save: " + ex.Message); }
    }
}

/// Built-in conversations: one database row per turn (Db.cs, table thread_turns), appended as the conversation grows.
/// Images are written once to %LOCALAPPDATA%\Computah\images\{thread}\ and referenced by path.
static class Threads
{
    static readonly Dictionary<string, int> saved = new(); // turns already in the database, per thread

    public static List<BuiltinSession.Turn>? Load(string id)
    {
        try
        {
            return Db.With(c =>
            {
                var list = new List<BuiltinSession.Turn>();
                using var cmd = Db.Cmd(c, "SELECT role, blocks FROM thread_turns WHERE thread_id=$t ORDER BY seq", ("$t", id));
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    // a row that can't be read is skipped (RepairDangling fixes what that leaves): the rest of the
                    // conversation is kept
                    try
                    {
                        list.Add(new BuiltinSession.Turn
                        {
                            Role = r.GetString(0),
                            Blocks = JsonSerializer.Deserialize<List<BuiltinSession.Block>>(r.GetString(1)) ?? new(),
                        });
                    }
                    catch (Exception ex) { Paths.Log($"thread load: skipped an unreadable turn of {id}: {ex.Message}"); }
                }
                saved[id] = list.Count;
                return list.Count > 0 ? list : null;
            });
        }
        catch (Exception ex) { Paths.Log("thread load: " + ex.Message); return null; }
    }

    /// Appends the turns that are new since the last save.
    public static void Save(string id, List<BuiltinSession.Turn> turns)
    {
        try
        {
            Db.With(c =>
            {
                if (!saved.TryGetValue(id, out var n))
                {
                    using var cmd = Db.Cmd(c, "SELECT COUNT(*) FROM thread_turns WHERE thread_id=$t", ("$t", id));
                    n = Convert.ToInt32(cmd.ExecuteScalar());
                }
                if (n >= turns.Count) { saved[id] = n; return; }
                Db.Tx(c, () => { for (int i = n; i < turns.Count; i++) InsertTurn(c, id, i, turns[i]); });
                saved[id] = turns.Count;
            });
        }
        catch (Exception ex) { Paths.Log("thread save: " + ex.Message); }
    }

    /// Writes the whole thread again (a repair inserted a turn in the middle: Save only appends, by count).
    /// Images already on disk keep their paths; inserted turns are results only, so new image files can't collide.
    public static void Rewrite(string id, List<BuiltinSession.Turn> turns)
    {
        try
        {
            Db.With(c => Db.Tx(c, () =>
            {
                Db.Exec(c, "DELETE FROM thread_turns WHERE thread_id=$t", ("$t", id));
                for (int i = 0; i < turns.Count; i++) InsertTurn(c, id, i, turns[i]);
            }));
            saved[id] = turns.Count;
        }
        catch (Exception ex) { Paths.Log("thread rewrite: " + ex.Message); }
    }

    /// Writes the turn's images to files (the block keeps only the path) and the turn as a row.
    internal static void InsertTurn(Microsoft.Data.Sqlite.SqliteConnection c, string id, int seq, BuiltinSession.Turn t)
    {
        for (int i = 0; i < t.Blocks.Count; i++)
        {
            var b = t.Blocks[i];
            if (b.Type != "image" || b.Data == null) continue;
            var dir = Path.Combine(Db.ImagesDir, id);
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"{seq:D5}_{i}{(b.MediaType == "image/png" ? ".png" : ".jpg")}");
            try
            {
                File.WriteAllBytes(file, Convert.FromBase64String(b.Data));
                b.ImagePath = file;
                b.Data = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // e.g. security software blocking the write: keep the image inside the row instead of losing the turn
                Paths.Log($"thread image kept inline ({Path.GetFileName(file)}): {ex.Message}");
            }
        }
        Db.Exec(c, "INSERT OR REPLACE INTO thread_turns(thread_id, seq, role, blocks) VALUES($t, $q, $r, $b)",
            ("$t", id), ("$q", seq), ("$r", t.Role), ("$b", JsonSerializer.Serialize(t.Blocks)));
    }

    internal static void Delete(Microsoft.Data.Sqlite.SqliteConnection c, string id)
    {
        Db.Exec(c, "DELETE FROM thread_turns WHERE thread_id=$t", ("$t", id));
        saved.Remove(id);
        try { var dir = Path.Combine(Db.ImagesDir, id); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (Exception ex) { Paths.Log("thread images delete: " + ex.Message); }
    }
}
