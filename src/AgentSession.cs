using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// What a chat bubble needs from an agent, whichever backend runs it: an external console (AgentSession)
/// or Computah's own agent loop (BuiltinSession). Events fire on background threads.
interface IAgentSession : IDisposable
{
    string? SessionId { get; }
    event Action<string>? Text;
    event Action<string>? Status;
    event Action<bool, string?>? TurnDone;
    event Action<string, string>? ToolUsed;
    event Action<FileChange>? FileChanged;
    /// After each model request: how many tokens it read (the conversation's current size, cache included).
    /// Codex reports it per turn: the turn's input tokens.
    event Action<long>? ContextTokens;
    Func<string>? LogName { get; set; }
    /// Asks the user before running something not covered by the permissions (null = refuse). Only some backends use it.
    Func<string, string, Task<bool>>? Approve { get; set; }
    void Send(List<object> content);
    /// The person's words while it works: taken in at its next step, inside the turn that's running (no turn of
    /// their own, no extra TurnDone). False when this agent can't take them now (then they wait for the turn's end).
    bool Steer(string text) => false;
    /// Ends the turn that's running now, softly: the agent stops where it is and stays ready (its TurnDone comes,
    /// not as an error). False when it can't (then the caller waits, or interrupts the hard way).
    bool Cancel() => false;
    /// Steered words the agent never took in (its turn ended first and it didn't start on them): the caller sends
    /// them on as an ordinary message, so they're never lost.
    List<string> TakeUntaken() => new();
    /// Words steered in and not known to be taken in yet (and any handed back): taken out, for a session that's
    /// about to be replaced (Interrupt, Stop), so they go with the next message.
    List<string> TakePending() => TakeUntaken();
    /// False once it can't take another message (its process exited): the bubble starts a new one (same conversation).
    bool IsAlive => true;
    /// The person's words, when the next Send is a request of theirs (branchingContext: the judge decides before it
    /// whether the open branch merges); null for Computah's own messages (screens after actions, notes).
    string? NextRequest { get => null; set { } }
    /// While it says so, the open branch goes on without a judge (work being carried on, a call).
    Func<bool>? HoldBranch { get => null; set { } }
}

/// One long-lived agent process (Claude Code, Qwen Code, …) in stream-json mode = one conversation.
/// Follow-up messages are written to the same process, so context is kept and replies start fast.
sealed class AgentSession : IAgentSession, ICommandGate
{
    Process proc = null!;
    readonly Func<string?>? ownSession;   // the Computah session it belongs to (null: none)
    internal const string OtherSessionRefused = "That's another Computah session's folder (or Claude Code's transcripts of them): " +
                                                "sessions don't read each other's. Ask the person to share what you need.";   // set by Launch: at once, or (a branch) once its trunk is there
    readonly StringBuilder stderr = new();
    string? instructions; // sent with the first message when the agent has no system-prompt flag; a branch's note
    // a branch of the session: started with the first message, forked from the trunk the func gives (null: a
    // conversation of its own); what's sent meanwhile waits
    Func<Task<string?>>? forkFrom;
    Task? launching;
    readonly List<string> waiting = new();
    readonly Settings startSettings = null!;
    readonly AgentInfo startAgent = null!;
    readonly IReadOnlyList<string> startShared = Array.Empty<string>();
    /// Whether it was forked from its session's trunk (false until it started).
    public bool Forked { get; private set; }
    volatile bool inTurn, turnHasText, disposed;
    int toolsOpen;   // tools the agent called whose results haven't come back: it's between steps, and will read its input
    // words steered into this turn not yet taken in (Claude Code echoes each user message as it takes it in, with
    // --replay-user-messages): if the turn ends before they are, they start a turn of their own right away
    readonly Dictionary<string, string> steered = new();   // uuid → words
    readonly List<string> untaken = new();
    int heldEnd;     // a turn's end held for that (its token; 0: none)
    DateTime lastLineAt;   // the last line Claude Code wrote (a held end waits while it's busy)
    bool cancelling; // Cancel() asked: the turn's end that comes is an ordinary one
    bool sentInstructions;

    public string? SessionId { get; private set; }
    /// An edit tool is about to change this file at this old text (any session; the canvas outlines the part).
    public static event Action<string, string>? Aiming;
    public event Action<string>? Text;          // background thread
    public event Action<string>? Status;        // background thread
    public event Action<bool, string?>? TurnDone; // (isError, message) background thread
    /// A tool call the agent made: (tool name, the command / path / query it ran with). Background thread.
    public event Action<string, string>? ToolUsed;

    /// The agent changed a file (its edit succeeded). Background thread.
    public event Action<FileChange>? FileChanged;
    public event Action<long>? ContextTokens;

    // file edits in flight: stream index → (tool id, name, input JSON so far); tool id → the file before the edit
    readonly Dictionary<int, (string Id, string Name, StringBuilder Json)> streamingTools = new();
    readonly Dictionary<string, FileChange> edits = new();

    static bool IsEditTool(string? name) => name is "Edit" or "MultiEdit" or "Write" or "NotebookEdit" or "edit" or "write_file" or "replace";

    void Snapshot(string id, string tool, JsonElement input)
    {
        if (id.Length == 0 || edits.ContainsKey(id) || input.ValueKind != JsonValueKind.Object) return;
        var path = Str(input, "file_path") ?? Str(input, "notebook_path") ?? Str(input, "path") ?? Str(input, "absolute_path");
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!Path.IsPathRooted(path)) path = Path.Combine(Paths.Workspace, path);
        string? before = null;
        byte[]? bytes = null;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length < 20_000_000)
            {
                bytes = File.ReadAllBytes(path);
                using var sr = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true);
                before = sr.ReadToEnd();
            }
        }
        catch { }
        edits[id] = new FileChange(Path.GetFullPath(path), before, null, tool, Str(input, "old_string"), Str(input, "new_string"), agentName, bytes);
        if (Str(input, "old_string") is { Length: > 0 } old) Aiming?.Invoke(Path.GetFullPath(path), old);
    }

    void FinishChange(FileChange c)
    {
        string? after = null;
        byte[]? afterBytes = null;
        try
        {
            if (File.Exists(c.Path))
            {
                afterBytes = File.ReadAllBytes(c.Path);
                using var sr = new StreamReader(new MemoryStream(afterBytes), detectEncodingFromByteOrderMarks: true);
                after = sr.ReadToEnd();
            }
        }
        catch { }
        if (after == null) return;
        c = c with { AfterBytes = afterBytes };
        var before = c.Before;
        // Lost the race (the edit ran before we read the file): rebuild "before" from the edit itself when possible.
        if (before == after && c.OldText != null && c.NewText != null && c.NewText.Length > 0)
        {
            int i = after.IndexOf(c.NewText, StringComparison.Ordinal);
            if (i >= 0 && after.IndexOf(c.NewText, i + 1, StringComparison.Ordinal) < 0)
            {
                before = after[..i] + c.OldText + after[(i + c.NewText.Length)..];
                c = c with { BeforeBytes = null }; // the saved bytes are already the edited file
            }
        }
        if (before == after) return;
        FileChanged?.Invoke(c with { Before = before, After = after });
    }

    /// Which conversation this is, for the command log ("title (id)").
    public Func<string>? LogName { get; set; }
    public Func<string, string, Task<bool>>? Approve { get; set; }   // Claude Code's permission prompts (HostPermissions)
    public string? CommandModeOverride { get; set; }
    public Func<string, string?>? Away { get; set; }
    readonly HostPermissions.Places places;
    readonly object stdinLock = new();
    readonly string agentName = "";
    string permissions = "";
    string? reportedMode; // from the agent's own startup message
    string Permissions => reportedMode == null ? permissions : permissions + "\n" + reportedMode;
    string Who => LogName?.Invoke() ?? SessionId ?? "new session";

    /// `refreshInstructions`: resuming after the instructions changed (e.g. control was just allowed);
    /// agents without a system-prompt flag then get the new instructions with the next message.
    /// `forkFrom` (Claude Code, a new conversation): the session's trunk to fork, asked for when the first message is
    /// sent; `branchNote` goes first in that message (what this branch is).
    public AgentSession(Settings s, AgentInfo agent, string? resumeId, bool refreshInstructions, IReadOnlyList<string> sharedPaths,
                        Func<Task<string?>>? forkFrom = null, string? branchNote = null, Func<string?>? ownSession = null)
    {
        this.ownSession = ownSession;
        SessionId = resumeId;
        agentName = agent.Name;
        places = HostPermissions.For(sharedPaths, Paths.Workspace);
        startSettings = s; startAgent = agent; startShared = sharedPaths;   // (a merge restarts it with them)
        if (forkFrom != null && resumeId == null && agent.SupportsSystemPromptFlag)
        {
            this.forkFrom = forkFrom; instructions = branchNote;
            permissions = CommandLog.DescribePermissions(s, agent, agent.Args(s, null, sharedPaths));
            return;
        }
        Launch(s, agent, resumeId, refreshInstructions, sharedPaths, fork: false);
    }

    void Launch(Settings s, AgentInfo agent, string? resumeId, bool refreshInstructions, IReadOnlyList<string> sharedPaths, bool fork)
    {
        // An agent with a system-prompt flag (Claude Code) builds its system prompt anew at every start, a resumed
        // conversation too (its transcript keeps no system prompt): the current instructions are always in it. They
        // were also restated as a message on each resume: a ~9k-token copy kept in the conversation for good, every
        // later call paying for all of them. Only an agent without the flag gets them as a message.
        if (!agent.SupportsSystemPromptFlag && (resumeId == null || refreshInstructions))
            instructions = (resumeId == null ? "Instructions for this whole conversation:\n"
                                             : "[Computah update: these are the current Computah instructions; they replace any earlier ones]\n") + Prompts.Build(s);

        // a merge of this conversation still rewriting its transcript: the start waits for it (a moment)
        if (resumeId != null) lock (TranscriptLock(resumeId)) { }
        var (launchFile, launchPrefix) = Agents.Launcher(agent.Path ?? throw new FileNotFoundException($"{agent.Name} is not installed"));
            var psi = new ProcessStartInfo(launchFile)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Paths.Workspace,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // Claude Code: its session's folder is the only one of the sessions' it may read (and write: its summary)
        var own = ownSession?.Invoke();
        var args = agent.Id == "claude"
            ? Agents.ClaudeArgs(s, resumeId, sharedPaths, own != null ? new[] { SessionContext.For(own, "").Dir } : null, session: own, mcpKey: McpKey)
            : agent.Args(s, resumeId, sharedPaths);
        if (fork && resumeId != null) args.Add("--fork-session");
        if (agent.Id == "claude") args.Add("--replay-user-messages");   // each user message echoed as it's taken in (Steer)
        foreach (var a in launchPrefix.Concat(args)) psi.ArgumentList.Add(a); // node + script first for npm shims
        if (permissions.Length == 0) permissions = CommandLog.DescribePermissions(s, agent, args);

        if (agent.Id == "claude") Agents.ClaudeEnv(psi.Environment);
        else
        {
            // Don't let a parent Claude Code session's env leak in.
            psi.Environment.Remove("CLAUDECODE");
            psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
            Agents.HideComputahKeys(psi.Environment);
        }

        proc = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {agent.Name}");
        Task.Run(ReadLoop);
        Task.Run(async () =>
        {
            string? l;
            var ep = proc;
            while ((l = await ep.StandardError.ReadLineAsync()) != null)
                lock (stderr) { if (stderr.Length < 8000) stderr.AppendLine(l); }
        });
    }

    /// Claude Code reads its input during a turn: a user message written while a tool runs is taken in at the next
    /// tool boundary, in the same turn (one result for both). Only while a tool runs: then the turn surely goes on.
    public bool Steer(string text)
    {
        lock (stdinLock)
        {
            if (!inTurn || disposed || forkFrom != null || System.Threading.Volatile.Read(ref toolsOpen) <= 0 || proc.HasExited) return false;
            // each steer has its own id, echoed back when it's taken in (two steers in one step come back as two echoes)
            var id = Guid.NewGuid().ToString();
            var line = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["type"] = "user",
                ["uuid"] = id,
                ["message"] = new Dictionary<string, object> { ["role"] = "user", ["content"] = new List<object> { new { type = "text", text } } },
                ["parent_tool_use_id"] = null,
                ["session_id"] = SessionId ?? "",
            });
            proc.StandardInput.WriteLine(line);
            proc.StandardInput.Flush();
            lock (steered) steered[id] = text;
        }
        Paths.Log($"{Who}: steered mid-turn ({text.Length} chars)");
        return true;
    }

    public List<string> TakeUntaken()
    {
        lock (untaken) { var l = untaken.ToList(); untaken.Clear(); return l; }
    }

    public List<string> TakePending()
    {
        var l = TakeUntaken();
        lock (steered) { l.AddRange(steered.Values); steered.Clear(); }
        return l;
    }

    public bool Cancel()
    {
        lock (stdinLock)
        {
            // a message waiting for a merge's restart: it's simply not sent
            if (inTurn && waitingForMerge) { cancelWaiting = true; return true; }
            if (!inTurn || disposed || forkFrom != null || judging || proc.HasExited) return false;
            try
            {
                proc.StandardInput.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["type"] = "control_request", ["request_id"] = "cz-cancel-" + Environment.TickCount,
                    ["request"] = new Dictionary<string, object> { ["subtype"] = "interrupt" },
                }));
                proc.StandardInput.Flush();
            }
            catch (Exception ex) { Paths.Log($"{Who}: cancel not sent ({ex.Message})"); return false; }   // (restarting: its input closed)
            cancelling = true;
        }
        Paths.Log($"{Who}: turn cancelled (soft)");
        return true;
    }

    public void Send(List<object> content)
    {
        var request = NextRequest; NextRequest = null;
        // a merge restarting Claude Code after the last turn: this goes once it's back (a moment)
        // still waiting for the judge (no restart begun): the verdict is dropped, the request goes now
        lock (mergeGate) if (mergeTask is { IsCompleted: false } && !mergeStarted) { liveVerdict = null; mergeTask = null; }
        if (mergeTask is { IsCompleted: false } mt)
        {
            inTurn = true;
            waitingForMerge = true; cancelWaiting = false;
            Status?.Invoke("Thinking…");
            _ = Task.Run(async () =>
            {
                try { await mt; } catch { }
                waitingForMerge = false;
                if (disposed) return;
                if (cancelWaiting) { cancelWaiting = false; inTurn = false; TurnDone?.Invoke(false, null); return; }
                try { SendRequest(content, request); }
                catch (Exception ex) { inTurn = false; TurnDone?.Invoke(true, $"Lost connection to {agentName}: {ex.Message}"); }
            });
            return;
        }
        SendRequest(content, request);
    }

    /// The request goes at once; the judge (when a branch is open) runs alongside it, and its verdict is applied
    /// once the turn is over (ApplyVerdict).
    void SendRequest(List<object> content, string? request)
    {
        if (Branching && request != null && CtxNow() is { } c)
        {
            var verdict = c.Open && forkFrom == null && SessionId != null ? c.Decide(request, Judge, HoldBranch?.Invoke() == true) : null;
            var rec = c.Begin(request, 0);
            curRec = rec;
            pendingVerdict = verdict != null ? (verdict, rec) : null;
            try { SendNow(Tagged(content, rec)); }
            catch { c.Drop(rec); curRec = null; pendingVerdict = null; throw; }   // never sent: not in the branch
            return;
        }
        SendNow(content);
    }

    (Task<(bool merge, string why)> Verdict, BranchContext.TurnRec Rec)? pendingVerdict;
    Task? mergeTask;
    volatile bool waitingForMerge, cancelWaiting;
    readonly object mergeGate = new();
    object? liveVerdict;   // the verdict still wanted (null: the next request came first, it's dropped)
    bool mergeStarted;     // its restart began: the next request waits for it

    /// After the turn: the judge said the request started a new subtask → the turns before it merge (Claude Code is
    /// restarted on the shortened conversation; the next message waits for it).
    async Task ApplyVerdict(Task<(bool merge, string why)> verdict, BranchContext.TurnRec rec, object token)
    {
        try
        {
            var (merge, why) = await verdict.ConfigureAwait(false);
            lock (mergeGate)
            {
                if (liveVerdict != token) { Paths.Log($"{Who}: merge dropped, the next request came first ({why})"); return; }
                mergeStarted = merge;
            }
            Paths.Log($"{Who}: branch {(merge ? "merges" : "goes on")} ({why})");
            if (merge && !disposed && ctx is { } c && c.S.Turns.Any(t => t.N == rec.N) && c.S.Turns.Any(t => t.N < rec.N))
                MergeAndRestart(c, why, rec.N);
        }
        catch (Exception ex) { Paths.Log($"{Who}: branch merge: {ex.Message}"); }
    }

    // ---------- branchingContext (BranchContext.cs): Claude Code's conversation, merged in place ----------

    public string? NextRequest { get; set; }
    public Func<bool>? HoldBranch { get; set; }
    volatile bool judging;   // the judge (and maybe a merge) before a request: nothing to cancel in Claude Code yet
    /// Its computah_control address (Computah's MCP server): the chat that started it registers under it, so its
    /// mouse and keyboard steps reach that chat even with other chats of the same session open.
    public string McpKey { get; } = "p-" + Guid.NewGuid().ToString("N")[..16];
    bool Branching => startSettings?.ContextBranches == true && startAgent?.Id == "claude";
    /// The judge's one-shot call: the chosen agent's helpers model.
    internal Func<string, Task<string?>>? Judge { get; set; } =
        async p => AgentCall.Chosen() is { } a ? await AgentCall.AskAsync(a, p, Roles.Helpers, 200, "context judge") : null;
    BranchContext? ctx;
    string? ctxKey, pendingKey;
    BranchContext.TurnRec? curRec;
    readonly StringBuilder turnText = new(), turnRecord = new();
    readonly List<string> turnActs = new();
    volatile bool restarting;

    /// This conversation's branch state and records, in its session's folder (Claude Code may read them there).
    internal BranchContext? CtxNow()
    {
        if (!Branching) return null;
        var own = ownSession?.Invoke();
        var root = own != null ? Path.Combine(SessionContext.For(own, "").Dir, "context") : Path.Combine(Db.DataDir, "context");
        var key = SessionId ?? (pendingKey ??= "new-" + Guid.NewGuid().ToString("N")[..10]);
        var dir = Path.Combine(root, key);
        if (ctx != null && ctx.Dir == dir) return ctx;
        // (the session saved since: its records move into its folder, where Claude Code may read them)
        // the conversation got its id (a new one starts without): its records move along
        if (ctx != null && !Directory.Exists(dir)) try { Directory.Move(ctx.Dir, dir); } catch (Exception ex) { Paths.Log("branch context move: " + ex.Message); }
        ctx = new BranchContext(dir); ctxKey = key;
        // the request in progress is the reloaded state's
        if (curRec != null) curRec = ctx.S.Turns.FirstOrDefault(t => t.N == curRec.N) ?? curRec;
        return ctx;
    }

    /// The request marked with its turn number: how the merge finds where its branch starts in Claude Code's transcript.
    static List<object> Tagged(List<object> content, BranchContext.TurnRec t)
    {
        var l = new List<object>(content);
        l.Insert(0, new { type = "text", text = $"<user-message n=\"{t.N}\">" });
        l.Add(new { type = "text", text = "</user-message>" });
        return l;
    }

    /// Claude Code keeps its conversation in memory: it stops, its transcript's open branch becomes the merged entry,
    /// and it starts again on the same conversation (the cached prefix is unchanged). A transcript Computah can't read
    /// as expected isn't touched (the conversation goes on in full).
    /// One per conversation: a merge rewriting its transcript and a start resuming it never overlap.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> transcriptLocks = new();
    internal static object TranscriptLock(string id) => transcriptLocks.GetOrAdd(id, _ => new object());

    void MergeAndRestart(BranchContext c, string why, int? keepFrom = null)
    {
        var file = SessionId != null ? SessionContext.TranscriptFile(SessionId) : null;
        if (file == null) { c.Merged("not merged (no transcript): " + why); return; }
        restarting = true;
        try
        {
            Process old;
            lock (stdinLock)
            {
                if (disposed) return;
                old = proc;
                try { old.StandardInput.Close(); } catch { }
            }
            try { if (!old.WaitForExit(5000)) old.Kill(entireProcessTree: true); } catch { }
            try
            {
                int removed;
                lock (TranscriptLock(SessionId!))
                {
                    lock (stdinLock) if (disposed) return;   // stopped meanwhile: a new start may resume it now
                    removed = BranchContext.CompactTranscript(file, c.S.Turns[0].N, c.MergeText(n => c.RecordFile(n), keepFrom), keepFrom);
                }
                Paths.Log($"{Who}: branch from {c.S.Turns[0].N} merged ({removed} entries → 1)" + (keepFrom != null ? $", turn {keepFrom} starts the next" : ""));
                c.Merged(why, keepFrom);
            }
            catch (Exception ex)
            {
                Paths.Log($"{Who}: branch not merged: {ex.Message}");
                c.Merged("not merged (" + ex.Message + "): " + why, keepFrom);
            }
            lock (stdinLock)
            {
                if (disposed) return;   // stopped meanwhile (Stop, interrupt): nothing to start again
                Launch(startSettings, startAgent, SessionId, false, startShared, fork: false);
            }
        }
        finally { restarting = false; }
    }

    /// The turn's end: its summary and what it did into the branch's record, its full record on disk.
    void RecordTurn()
    {
        try
        {
            if (curRec == null || ctx == null) return;
            var reply = turnText.ToString();
            var summary = BranchContext.SummaryOf(reply);
            if (summary.Count == 0 && curRec.Summary.Count == 0) summary = BranchContext.Fallback(reply);
            ctx.Add(curRec, summary, turnActs);
            var f = ctx.RecordFile(curRec.N);
            var head = File.Exists(f) ? "" : $"# Turn {curRec.N}\nREQUEST: {curRec.User}\n\n";
            File.AppendAllText(f, head + turnRecord + "\n");
        }
        catch (Exception ex) { Paths.Log("branch record: " + ex.Message); }
        finally { turnText.Clear(); turnRecord.Clear(); turnActs.Clear(); }
    }

    void SendNow(List<object> content)
    {
        turnHasText = false;
        inTurn = true;
        System.Threading.Volatile.Write(ref toolsOpen, 0);
        lock (steered) steered.Clear();
        cancelling = false;   // a cancel whose turn ended before it landed doesn't carry over
        if (instructions != null && !sentInstructions)
        {
            content = new List<object>(content);
            content.Insert(0, new { type = "text", text = instructions });
            sentInstructions = true;
        }
        var msg = new Dictionary<string, object?>
        {
            ["type"] = "user",
            ["message"] = new Dictionary<string, object> { ["role"] = "user", ["content"] = content },
            ["parent_tool_use_id"] = null,
            ["session_id"] = SessionId ?? "",
        };
        var line = JsonSerializer.Serialize(msg);
        lock (stdinLock)
        {
            if (forkFrom != null)
            {
                // a branch not started yet: this waits for its trunk (made the first time: one short call)
                waiting.Add(line);
                if (launching == null) { Status?.Invoke("Starting this chat from the session…"); launching = Task.Run(LaunchBranch); }
                return;
            }
            proc.StandardInput.WriteLine(line);
            proc.StandardInput.Flush();
        }
    }

    async Task LaunchBranch()
    {
        string? trunk = null;
        try { trunk = await forkFrom!(); }
        catch (Exception ex) { Paths.Log($"{Who}: no trunk to fork ({ex.Message}): a conversation of its own"); }
        lock (stdinLock)
        {
            if (disposed) return;
            try
            {
                Launch(startSettings, startAgent, trunk, false, startShared, fork: trunk != null);
                Forked = trunk != null;
                Paths.Log($"{Who}: {(trunk != null ? "forked from the session's trunk " + trunk : "started (no trunk)")}");
            }
            catch (Exception ex)
            {
                forkFrom = null;
                Paths.Log($"{Who}: couldn't start: {ex.Message}");
                inTurn = false;
                TurnDone?.Invoke(true, $"Couldn't start {agentName}: {ex.Message}");
                return;
            }
            forkFrom = null;
            foreach (var l in waiting) proc.StandardInput.WriteLine(l);
            waiting.Clear();
            proc.StandardInput.Flush();
        }
    }

    /// The agent asks before using a tool (can_use_tool): Computah decides, the answer goes back on its input.
    void OnControlRequest(JsonElement r)
    {
        var id = Str(r, "request_id");
        if (id == null || !r.TryGetProperty("request", out var req)) return;
        if (Str(req, "subtype") != "can_use_tool")
        {
            WriteControl(new Dictionary<string, object?> { ["subtype"] = "error", ["request_id"] = id, ["error"] = "Not supported by Computah." });
            return;
        }
        var tool = Str(req, "tool_name") ?? "";
        var input = req.TryGetProperty("input", out var inp) ? inp.Clone() : default;
        // another session's folder: never, whatever the mode (sessions don't read each other's)
        if (input.ValueKind != JsonValueKind.Undefined && SessionContext.OtherSession(input.GetRawText(), ownSession?.Invoke()))
        {
            Paths.Log($"{Who}: {tool} refused: another session's folder");
            WriteControl(new Dictionary<string, object?> { ["subtype"] = "success", ["request_id"] = id, ["response"] = new Dictionary<string, object?> { ["behavior"] = "deny", ["message"] = OtherSessionRefused } });
            return;
        }
        _ = Task.Run(async () =>
        {
            (bool allow, string? message) d;
            try { d = await HostPermissions.DecideAsync(tool, input, places, CommandModeOverride, Approve, Away); }
            catch (Exception ex) { Paths.Log("permission prompt: " + ex.Message); d = (false, "Computah couldn't check this: " + ex.Message); }
            if (disposed) return;
            object answer = d.allow
                ? new Dictionary<string, object?> { ["behavior"] = "allow", ["updatedInput"] = input.ValueKind == JsonValueKind.Undefined ? new Dictionary<string, object?>() : input }
                : new Dictionary<string, object?> { ["behavior"] = "deny", ["message"] = d.message ?? HostPermissions.Refused };
            Paths.Log($"{Who}: {tool} {(d.allow ? "allowed" : "refused")} by Computah" + (d.allow ? "" : " (" + d.message + ")"));
            WriteControl(new Dictionary<string, object?> { ["subtype"] = "success", ["request_id"] = id, ["response"] = answer });
        });
    }

    void WriteControl(Dictionary<string, object?> response)
    {
        try
        {
            lock (stdinLock)
            {
                proc.StandardInput.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object?> { ["type"] = "control_response", ["response"] = response }));
                proc.StandardInput.Flush();
            }
        }
        catch (Exception ex) { Paths.Log("permission answer: " + ex.Message); }
    }

    async Task ReadLoop()
    {
        var p = proc;   // this process's: after a merge's restart, another loop reads the new one
        try
        {
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                try { Handle(line); } catch (Exception ex) { Paths.Log("parse: " + ex.Message); }
            }
        }
        catch (Exception ex) { Paths.Log("read loop: " + ex.Message); }

        if (p != proc || restarting) return;   // stopped on purpose (a merge restarted it)
        if (inTurn && !disposed)
        {
            inTurn = false;
            string err; lock (stderr) err = stderr.ToString().Trim();
            TurnDone?.Invoke(true, "The agent exited unexpectedly." +(err.Length > 0 ? "\n" + Tail(err, 600) : ""));
        }
    }

    void Handle(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement;
        var type = Str(r, "type");
        lastLineAt = DateTime.UtcNow;
        // the agent goes on after a turn's end we held (steered words arrived after its last step and started a turn
        // of their own): it's the same turn for the bubble, so that end is dropped and this turn's end counts
        if (heldEnd != 0 && type is "stream_event" or "assistant" or "user")
        {
            heldEnd = 0;
            inTurn = true;
            Paths.Log($"{Who}: steered words went on after the turn's end: one turn");
        }
        switch (type)
        {
            case "control_request":
                OnControlRequest(r);
                break;
            case "system":
                if (Str(r, "subtype") == "init")
                {
                    SessionId = Str(r, "session_id");
                    CtxNow();   // a new conversation's records go under its id
                    if (Str(r, "permissionMode") is { } pm) reportedMode = $"{agentName} permission mode: {CommandLog.ExplainMode(pm)}";
                }
                // it compacts its own conversation inside a long turn (CLAUDE_CODE_AUTO_COMPACT_WINDOW): say so meanwhile
                else if (Str(r, "subtype") == "status" && Str(r, "status") == "compacting") Status?.Invoke("Compacting the conversation…");
                else if (Str(r, "subtype") == "compact_boundary")
                {
                    Paths.Log($"{agentName} compacted itself: " + (r.TryGetProperty("compact_metadata", out var cm) ? $"{Num(cm, "pre_tokens")} → {Num(cm, "post_tokens")} tokens ({Str(cm, "trigger")})" : "?"));
                    ContextTokens?.Invoke(r.TryGetProperty("compact_metadata", out var cm2) && Num(cm2, "post_tokens") is > 0 and var post ? post : 1);
                }
                break;

            case "stream_event":
                if (!r.TryGetProperty("event", out var ev)) break;
                var et = Str(ev, "type");
                if (et == "content_block_start" && ev.TryGetProperty("content_block", out var cb))
                {
                    var ct = Str(cb, "type");
                    if (ct == "text") { if (turnHasText) { Text?.Invoke("\n\n"); turnText.Append("\n\n"); } }
                    else if (ct is "tool_use" or "server_tool_use")
                    {
                        Status?.Invoke(ToolLabel(Str(cb, "name")));
                        if (ev.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var bi) && IsEditTool(Str(cb, "name")))
                            streamingTools[bi] = (Str(cb, "id") ?? "", Str(cb, "name")!, new StringBuilder());
                    }
                    else if (ct is "thinking" or "redacted_thinking") Status?.Invoke("Thinking…");
                }
                else if (et == "content_block_delta" && ev.TryGetProperty("delta", out var jd) && Str(jd, "type") == "input_json_delta"
                         && ev.TryGetProperty("index", out var jx) && jx.TryGetInt32(out var ji) && streamingTools.TryGetValue(ji, out var st))
                    st.Json.Append(Str(jd, "partial_json"));
                else if (et == "content_block_stop" && ev.TryGetProperty("index", out var sx) && sx.TryGetInt32(out var si)
                         && streamingTools.Remove(si, out var done))
                {
                    // The edit's arguments are complete but it hasn't run yet: keep the file as it is now.
                    try
                    {
                        using var inputDoc = JsonDocument.Parse(done.Json.Length > 0 ? done.Json.ToString() : "{}");
                        Snapshot(done.Id, done.Name, inputDoc.RootElement);
                    }
                    catch (Exception ex) { Paths.Log("edit snapshot: " + ex.Message); }
                }
                else if (et == "content_block_delta" && ev.TryGetProperty("delta", out var d) && Str(d, "type") == "text_delta")
                {
                    var t = Str(d, "text");
                    if (!string.IsNullOrEmpty(t))
                    {
                        if (!turnHasText) { turnHasText = true; Status?.Invoke(""); }
                        Text?.Invoke(t);
                        turnText.Append(t); turnRecord.Append(t);
                    }
                }
                break;

            case "assistant":
                if (r.TryGetProperty("message", out var usageMsg) && usageMsg.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    long n = Num(usage, "input_tokens") + Num(usage, "cache_creation_input_tokens") + Num(usage, "cache_read_input_tokens");
                    if (n > 0) ContextTokens?.Invoke(n);
                }
                if (r.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var block in content.EnumerateArray())
                        if (Str(block, "type") is "tool_use" or "server_tool_use")
                        {
                            // (server tools never send their result back here: only our tools count)
                            if (Str(block, "type") == "tool_use") System.Threading.Interlocked.Increment(ref toolsOpen);
                            var name = Str(block, "name") ?? "tool";
                            var input = block.TryGetProperty("input", out var inp) ? inp : default;
                            var detail = ToolDetail(name, input);
                            CommandLog.ToolCall(Who, agentName, Permissions, name, FullDetail(name, input, detail), Str(block, "id"));
                            ToolUsed?.Invoke(name, detail);
                            if (BranchContext.Activity(name, input) is { } act && !turnActs.Contains(act)) turnActs.Add(act);
                            turnRecord.Append($"\n→ {name}: {(detail.Length > 4000 ? detail[..4000] + " …(cut)" : detail)}\n");
                            if (IsEditTool(name) && Str(block, "id") is { } eid && !edits.ContainsKey(eid)) Snapshot(eid, name, input); // fallback
                        }
                break;

            case "user": // tool results come back as a user message
                // a user message echoed as it's taken in (--replay-user-messages): a steer that's in this turn now
                if (r.TryGetProperty("isReplay", out var rp) && rp.ValueKind == JsonValueKind.True &&
                    r.TryGetProperty("message", out var rm) && rm.TryGetProperty("content", out var rc) && rc.ValueKind == JsonValueKind.Array)
                {
                    var said = string.Concat(rc.EnumerateArray().Where(b => Str(b, "type") == "text").Select(b => Str(b, "text")));
                    lock (steered)
                    {
                        if (Str(r, "uuid") is { } echoed && steered.Remove(echoed)) { }
                        else if (steered.FirstOrDefault(kv => kv.Value == said) is { Key: { } k }) steered.Remove(k);   // no id echoed: by its words
                    }
                    break;
                }
                if (r.TryGetProperty("message", out var um) && um.TryGetProperty("content", out var uc) && uc.ValueKind == JsonValueKind.Array)
                    foreach (var block in uc.EnumerateArray())
                        if (Str(block, "type") == "tool_result")
                        {
                            if (System.Threading.Interlocked.Decrement(ref toolsOpen) < 0) System.Threading.Volatile.Write(ref toolsOpen, 0);
                            bool failed = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                            var rid = Str(block, "tool_use_id");
                            var resText = ResultText(block);
                            CommandLog.ToolResult(Who, rid, failed, resText);
                            turnRecord.Append($"← {(failed ? "error" : "result")}: {(resText.Length > 8000 ? resText[..8000] + " …(cut)" : resText)}\n\n");
                            if (rid != null && edits.Remove(rid, out var change) && !failed) FinishChange(change);
                        }
                break;

            case "result":
                inTurn = false;
                System.Threading.Volatile.Write(ref toolsOpen, 0);
                bool isErr = r.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                string? errMsg = null;
                if (isErr)
                {
                    errMsg = Str(r, "result");
                    if (errMsg == null && r.TryGetProperty("error", out var er)) errMsg = Str(er, "message");
                    errMsg ??= Str(r, "subtype") ?? "Unknown error";
                }
                if (cancelling) { cancelling = false; isErr = false; errMsg = null; }   // our own soft cancel: not an error
                RecordTurn();
                List<string> left; lock (steered) { left = steered.Values.ToList(); steered.Clear(); }
                if (left.Count > 0 && !isErr)
                {
                    // steered words weren't taken in before the turn ended: Claude Code starts on them at once, and
                    // that's still this turn for the bubble (held until it starts; a safety limit if it never does)
                    int token = heldEnd = Environment.TickCount | 1;
                    lastLineAt = DateTime.UtcNow;
                    _ = Task.Run(async () =>
                    {
                        // held while Claude Code shows signs of life (system lines: retries), up to a minute
                        var start = DateTime.UtcNow;
                        while (heldEnd == token && !disposed && DateTime.UtcNow - start < TimeSpan.FromMinutes(1) &&
                               DateTime.UtcNow - lastLineAt < TimeSpan.FromMilliseconds(HoldAfterSteer))
                            await Task.Delay(250);
                        if (heldEnd != token || disposed) return;
                        heldEnd = 0;
                        // it never started on them: they go back to the caller, to be sent as a message of their own
                        lock (untaken) untaken.AddRange(left);
                        Paths.Log($"{Who}: {left.Count} steered message(s) not taken in: handed back");
                        TurnDone?.Invoke(false, null);
                    });
                    break;
                }
                // the judge's verdict on this turn's request: a merge before the next one goes (the next Send waits)
                if (pendingVerdict is { } pv) { pendingVerdict = null; if (!isErr) lock (mergeGate) { var tk = new object(); liveVerdict = tk; mergeStarted = false; mergeTask = Task.Run(() => ApplyVerdict(pv.Verdict, pv.Rec, tk)); } }
                TurnDone?.Invoke(isErr, errMsg);
                break;
        }
    }

    /// How long a turn's end is held at most for steered words it didn't take in (their turn starts within ~1 s).
    internal static int HoldAfterSteer = 8000;

    internal static long Num(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    static string ToolLabel(string? name) => name switch
    {
        "Read" => "Reading a file…",
        "WebSearch" or "web_search" => "Searching the web…",
        "WebFetch" or "web_fetch" => "Opening a page…",
        "Bash" or "PowerShell" => "Running a command…",
        "Grep" or "Glob" => "Searching files…",
        null => "Working…",
        _ => $"Using {name}…",
    };

    /// The interesting part of a tool call's input: the shell command, file path, search, URL…
    static string ToolDetail(string name, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return name;
        if (name.EndsWith(BuiltinSession.ControlToolName) && Str(input, "actions") is { Length: > 0 } acts) return BuiltinSession.ControlSummary(acts);
        if (name.EndsWith(ListenTool.Name)) return ListenTool.Summary(Str(input, "action"), Str(input, "path"), Str(input, "url"), Str(input, "job"));
        foreach (var key in new[] { "command", "file_path", "notebook_path", "url", "query", "pattern", "path", "description", "prompt" })
            if (Str(input, key) is { Length: > 0 } v)
                return key == "pattern" && Str(input, "path") is { Length: > 0 } where ? $"{v}  in  {where}" : v;
        var raw = input.GetRawText();
        return raw.Length > 2000 ? raw[..2000] + "…" : raw;
    }

    /// For the log: the whole input when there is more to it than the headline (e.g. an edit's old/new text).
    static string FullDetail(string name, JsonElement input, string headline)
    {
        if (input.ValueKind != JsonValueKind.Object) return headline;
        var extra = input.EnumerateObject()
            .Where(p => p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != headline)
            .Select(p => $"{p.Name} = {(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())}")
            .ToList();
        var all = extra.Count == 0 ? headline : headline + "\n" + string.Join("\n", extra);
        return all.Length > 6000 ? all[..6000] + "…" : all;
    }

    static string ResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
            return string.Join("\n", c.EnumerateArray().Select(x => Str(x, "text") ?? (Str(x, "type") == "image" ? "[image]" : "")).Where(x => x.Length > 0));
        return "";
    }

    static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Tail(string s, int n) => s.Length <= n ? s : "…" + s[^n..];

    public bool IsAlive { get { try { return !disposed && (forkFrom != null || !proc.HasExited); } catch { return false; } } }

    public void Dispose()
    {
        lock (stdinLock)
        {
            if (disposed) return;
            disposed = true;
        }
        if (proc == null) return;   // a branch that never started
        try { proc.StandardInput.Close(); } catch { }
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        proc.Dispose();
    }
}
