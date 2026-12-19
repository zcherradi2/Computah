using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Assist;

/// branchingContext (ConciseAgent's branch mode, measured there: same quality, 5% cheaper than a normal session at 15
/// turns on Sonnet, 49% at 33 turns on Haiku): one conversation in which the subtask being worked on (the open branch)
/// stays in full (replies, tool calls, file contents, screenshots), and finished subtasks are only their summaries.
/// - The agent ends every reply with a short summary of that turn (a hidden &lt;turn-summary&gt; tag: no extra call);
///   Computah adds exact lines for what it read, wrote, ran and did on screen, from its tool calls.
/// - With each request of the person's, a small judge call (the chosen agent's helpers model) scores how much the
///   request depends on the open branch's full detail (context dependence, 0–1, CD-JUDGE). It runs alongside the
///   request (no wait before it goes). Above 0.5 the branch goes on; else (or after 8 requests) the turns before this
///   request MERGE once its turn is over: they become one entry (later requests word for word, the turn summaries,
///   the recorded lines, where the full record is) and this request, kept whole, starts the next branch. Only the end
///   of the conversation changes, so the cached prefix stays.
/// - Nothing is lost: each request's full record is kept on disk (the built-in agent: recall(id="turn N"); Claude Code:
///   its files in the session's folder).
/// One per conversation: its state and records in its own folder.
sealed class BranchContext
{
    public const int MaxBranch = 8;
    public const double Threshold = 0.5;
    /// How long a request waits for the judge at most.
    // only a cap for a judge that hangs: nothing waits on it (a verdict that comes after the next request is dropped)
    internal static TimeSpan JudgeWait = TimeSpan.FromSeconds(60);

    public sealed class TurnRec
    {
        public int N { get; set; }
        public string User { get; set; } = "";
        public List<string> Summary { get; set; } = new();
        public List<string> Activity { get; set; } = new();
    }

    public sealed class State
    {
        public int Turn { get; set; }
        /// The open branch's requests (empty: none open).
        public List<TurnRec> Turns { get; set; } = new();
        /// Where the branch's first request is in the conversation (built-in: its index in the history).
        public int StartIndex { get; set; } = -1;
        public List<string> Merges { get; set; } = new();
    }

    public string Dir { get; }
    public State S { get; private set; } = new();
    string StateFile => Path.Combine(Dir, "branch.json");

    public BranchContext(string dir)
    {
        Dir = dir;
        try
        {
            Directory.CreateDirectory(dir);
            if (File.Exists(StateFile)) S = JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile)) ?? new();
        }
        catch (Exception ex) { Paths.Log("branch context: " + ex.Message); S = new(); }
    }

    public void Save()
    {
        try { File.WriteAllText(StateFile, JsonSerializer.Serialize(S, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { Paths.Log("branch context save: " + ex.Message); }
    }

    public bool Open => S.Turns.Count > 0;
    public TurnRec? Last => S.Turns.LastOrDefault();

    /// A new request starts: its number (and, when it opens a branch, where it is in the conversation).
    public TurnRec Begin(string request, int index)
    {
        var t = new TurnRec { N = ++S.Turn, User = request };
        if (S.Turns.Count == 0) S.StartIndex = index;
        S.Turns.Add(t);
        Save();
        return t;
    }

    /// What a reply of this request said in its summary, and what it did (merged into the request's record).
    public void Add(TurnRec t, IEnumerable<string> summary, IEnumerable<string> activity)
    {
        foreach (var l in summary) if (!t.Summary.Contains(l)) t.Summary.Add(l);
        foreach (var l in activity) if (!t.Activity.Contains(l)) t.Activity.Add(l);
        Save();
    }

    /// A request taken out of the conversation (declined by the model): out of the branch too.
    public void Drop(TurnRec t)
    {
        S.Turns.RemoveAll(x => x.N == t.N);
        if (S.Turns.Count == 0) S.StartIndex = -1;
        Save();
    }

    /// The request's full record on disk (what a merge leaves out of the conversation).
    public string RecordFile(int n) => Path.Combine(Dir, $"T-{n:D4}.md");
    public void WriteRecord(int n, string text)
    {
        try { File.WriteAllText(RecordFile(n), text); } catch (Exception ex) { Paths.Log("branch record: " + ex.Message); }
    }

    /// The entry that replaces a merged branch: its later requests word for word, the turn summaries, the lines
    /// Computah recorded, and where the full record is. `where`: how the agent reads a turn's record.
    /// before: only the turns before that one (the request that started the next branch stays whole).
    public string MergeText(Func<int, string> where, int? before = null)
    {
        var turns = S.Turns.Where(t => before == null || t.N < before).ToList();
        var a = turns[0].N; var b = turns[^1].N;
        var sb = new StringBuilder($"[merged branch: turns {a}-{b}]\n");
        foreach (var t in turns.Skip(1)) sb.Append($"Turn {t.N} request (verbatim): {t.User}\n");
        foreach (var t in turns) sb.Append($"T{t.N}: {(t.Summary.Count > 0 ? string.Join("\n", t.Summary) : "(no summary)")}\n");
        var acts = turns.SelectMany(t => t.Activity).Distinct().ToList();
        foreach (var l in acts.Take(60)) sb.Append(l).Append('\n');
        if (acts.Count > 60) sb.Append($"(+{acts.Count - 60} more lines in the records)\n");
        sb.Append($"(full records: {where(a)}{(b > a ? " … " + where(b) : "")})");
        return sb.ToString();
    }

    /// The branch merged: the next request opens a new one.
    /// keepFrom: that request and the ones after it stay (the next branch, starting at newStart).
    public void Merged(string why, int? keepFrom = null, int newStart = -1)
    {
        var gone = S.Turns.Where(t => keepFrom == null || t.N < keepFrom).ToList();
        if (gone.Count > 0) S.Merges.Add($"{gone[0].N}-{gone[^1].N}: {why}");
        S.Turns.RemoveAll(t => keepFrom == null || t.N < keepFrom);
        S.StartIndex = S.Turns.Count > 0 ? newStart : -1;
        Save();
    }

    // ---------- the decision ----------

    /// Merge before this request? After MaxBranch requests, or when the judge finds it doesn't depend on the branch.
    /// ask: a one-shot model call (null: no judge, the branch goes on). A judge that fails keeps the branch.
    /// hold: work is being carried on (a shift, the agent's plan, a call): the branch goes on, no judge.
    public async Task<(bool merge, string why)> Decide(string request, Func<string, Task<string?>>? ask, bool hold = false)
    {
        if (!Open) return (false, "no open branch");
        if (S.Turns.Count >= MaxBranch) return (true, $"{MaxBranch} requests in the branch");   // (a long call or shift too)
        if (hold) return (false, "held: work in progress");
        if (ask == null) return (false, "no judge");
        string? reply;
        try
        {
            // a slow judge doesn't hold the request up: the branch goes on
            var asked = ask(JudgePrompt + "\n\n" + JudgeInput(request));
            if (await Task.WhenAny(asked, Task.Delay(JudgeWait)) != asked) return (false, "judge too slow");
            reply = await asked;
        }
        catch (Exception ex) { return (false, "judge failed: " + ex.Message); }
        if (ParseCd(reply) is not { } v) return (false, "judge failed: " + (reply ?? "no answer").Trim().Replace('\n', ' ')[..Math.Min(100, (reply ?? "no answer").Trim().Length)]);
        // strictly above: 0.5 means "the summary and a re-read would do"
        return v.cd > Threshold ? (false, $"cd {v.cd:0.##}: {v.why}") : (true, $"cd {v.cd:0.##}: {v.why}");
    }

    internal string JudgeInput(string request)
    {
        var a = S.Turns[0].N; var b = S.Turns[^1].N;
        var files = S.Turns.SelectMany(t => t.Activity).Distinct().TakeLast(40);
        return $"<open-branch turns=\"{a}-{b}\">\n<requests>\n" +
               string.Join("\n", S.Turns.Select(t => "- " + Flat(t.User, 400))) + "\n</requests>\n<summary>\n" +
               string.Join("\n", S.Turns.Select(t => $"T{t.N}: " + string.Join(" ", t.Summary))) + "\n</summary>\n<touched>\n" +
               string.Join("\n", files) + "\n</touched>\n</open-branch>\n\n<new-request>\n" + request + "\n</new-request>";
    }

    static string Flat(string s, int max) { s = Regex.Replace(s, @"\s+", " ").Trim(); return s.Length > max ? s[..max] : s; }

    internal static (double cd, string why)? ParseCd(string? reply)
    {
        if (reply == null) return null;
        var m = Regex.Match(reply, @"\{[^{}]*\}");
        if (!m.Success) return null;
        try
        {
            using var d = JsonDocument.Parse(m.Value);
            if (!d.RootElement.TryGetProperty("cd", out var c) || c.ValueKind != JsonValueKind.Number) return null;
            var why = d.RootElement.TryGetProperty("why", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() ?? "" : "";
            return (Math.Clamp(c.GetDouble(), 0, 1), why);
        }
        catch { return null; }
    }

    /// The judge's instructions (ConciseAgent's CD-JUDGE.md, v3).
    internal const string JudgePrompt = """
        You estimate CONTEXT DEPENDENCE (CD): how much a NEW user request depends on the full working details of the
        agent's currently open work branch. Those details are the file contents it read, its edits, command and test
        output, what it saw on screen, and its plan and progress. If the branch were collapsed into its short summary,
        would the agent still handle the new request well?

        CD counts only information that exists in the branch's full detail. It ignores information that is in the
        summary, is general knowledge, or can be cheaply re-read from the project or the screen.

        Scale:
        - 1.0: continues the work in progress directly: "next step", "fix that", "the test you just wrote", the output
          just produced, a failing test, an unfinished plan step.
        - 0.75: modifies or extends the same files, functions or screen task the branch is working on, or is a follow-up
          to its result.
        - 0.5: related area. Recent reads would help, but the summary plus a quick re-read would do.
        - 0.25: same project, different module or concern. Only summary-level facts are needed.
        - 0.0: unrelated to the branch.

        Hard rules:
        - A request that introduces a new feature, new file, new requirement or new concern scores at most 0.25. This
          applies even if it uses what the branch made, unless it explicitly continues or fixes the branch's work in
          progress ("the X you just wrote", "that failing test").
        - A request that adds to, tests, fixes or adjusts what the branch just produced scores at least 0.75.
        - A question answered from memory about finished earlier work scores at most 0.25.
        - A short or vague request with no subject of its own ("go on", "yes", "do it", "why?", "what is this?") continues
          the branch: at least 0.75.

        Be precise. A request in the same project is not automatically dependent. A new feature, a new bug in other code,
        documentation, or a general question about earlier, finished work is usually low (0–0.25).

        Reply with ONLY one line of JSON: {"cd": <number 0..1>, "why": "<at most 15 words>"}
        """;

    // ---------- Claude Code's transcript (ConciseAgent's compactTurn) ----------

    /// Claude Code's conversation, merged in place: everything after request n's message (its replies, tool calls and
    /// results, Computah's later messages) becomes one assistant message with `text`. The request's message stays
    /// untouched, so the conversation up to it is the same and its cache holds. Throws when the transcript isn't laid
    /// out as expected (it's Claude Code's own, undocumented format): then nothing is written.
    /// keep: the request (its number) that starts the next branch: it and what follows stay as they are, now after
    /// the merged entry.
    internal static int CompactTranscript(string file, int n, string text, int? keep = null)
    {
        var lines = File.ReadAllLines(file).Where(l => l.Trim().Length > 0).ToList();
        var ev = lines.Select(l => { try { return System.Text.Json.Nodes.JsonNode.Parse(l) as System.Text.Json.Nodes.JsonObject; } catch { return null; } }).ToList();
        static string Type(System.Text.Json.Nodes.JsonObject? e) => e?["type"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var t) ? t : "";
        static string Text(System.Text.Json.Nodes.JsonObject? e)
        {
            var c = e?["message"]?["content"];
            if (c is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) return s;
            if (c is System.Text.Json.Nodes.JsonArray a)
                return string.Join("\n", a.OfType<System.Text.Json.Nodes.JsonObject>().Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"] ?? ""));
            return "";
        }
        var tag = $"<user-message n=\"{n}\">";
        int u = -1;
        for (int i = ev.Count - 1; i >= 0; i--) if (Type(ev[i]) == "user" && Text(ev[i]).Contains(tag)) { u = i; break; }
        if (u < 0) throw new InvalidDataException($"turn {n}'s message isn't in the transcript");
        int v = ev.Count;   // where what stays starts again (keep: that request's message)
        if (keep is { } keepN)
        {
            var keepTag = $"<user-message n=\"{keepN}\">";
            v = -1;
            for (int i = ev.Count - 1; i > u; i--) if (Type(ev[i]) == "user" && Text(ev[i]).Contains(keepTag)) { v = i; break; }
            if (v < 0) throw new InvalidDataException($"turn {keepN}'s message isn't after turn {n}'s");
        }
        // Claude Code compacted the conversation itself since then: its summary would be cut away and the full
        // history before it would come back. Left whole.
        for (int i = u + 1; i < v; i++)
            if ((string?)ev[i]?["subtype"] == "compact_boundary" || ev[i]?["isCompactSummary"] is System.Text.Json.Nodes.JsonValue cs && cs.TryGetValue<bool>(out var isc) && isc)
                throw new InvalidDataException("Claude Code compacted this conversation itself since the branch started");
        int cut = -1;
        for (int i = u + 1; i < ev.Count; i++) if (Type(ev[i]) == "assistant") { cut = i; break; }
        if (cut < 0 || cut >= v) throw new InvalidDataException($"no reply after turn {n}'s message");
        string? parent = null;
        for (int i = cut - 1; i >= u; i--) if ((string?)ev[i]?["uuid"] is { } id) { parent = id; break; }
        var tmpl = Enumerable.Range(0, ev.Count).Reverse().Select(i => ev[i])
            .FirstOrDefault(e => Type(e) == "assistant" && e!["message"]?["content"] is System.Text.Json.Nodes.JsonArray a &&
                                 a.OfType<System.Text.Json.Nodes.JsonObject>().Any(b => (string?)b["type"] == "text")) ?? ev[cut];
        if (tmpl?["message"] is not System.Text.Json.Nodes.JsonObject) throw new InvalidDataException("no reply to copy the layout of");
        var entry = (System.Text.Json.Nodes.JsonObject)tmpl.DeepClone();
        entry["uuid"] = Guid.NewGuid().ToString();
        entry["parentUuid"] = parent;
        entry["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var message = (System.Text.Json.Nodes.JsonObject)entry["message"]!.DeepClone();
        message["id"] = $"msg_computah_{n:D4}";
        message["content"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = text });
        message["stop_reason"] = "end_turn";
        entry["message"] = message;
        foreach (var k in new[] { "thinkingDurationMs", "thinkingDisplay", "apiBlockIndex" }) entry.Remove(k);
        if (keep != null)
        {
            // the kept request now follows the merged entry; everything after it is untouched
            var kept = (System.Text.Json.Nodes.JsonObject)ev[v]!.DeepClone();
            kept["parentUuid"] = (string?)entry["uuid"];
            // the kept part's thinking was signed with the history this merge rewrites: left out. An entry that was
            // only thinking goes; what pointed to it points to its parent.
            var tail = new List<string> { kept.ToJsonString() };
            var moved = new Dictionary<string, string?>();   // a dropped entry's uuid → its parent
            for (int i = v + 1; i < lines.Count; i++)
            {
                var e = ev[i];
                if (e == null) { tail.Add(lines[i]); continue; }
                bool changed = false;
                if ((string?)e["parentUuid"] is { } par && moved.TryGetValue(par, out var up)) { e = (System.Text.Json.Nodes.JsonObject)e.DeepClone(); e["parentUuid"] = up; changed = true; }
                if (Type(e) == "assistant" && e["message"]?["content"] is System.Text.Json.Nodes.JsonArray content &&
                    content.OfType<System.Text.Json.Nodes.JsonObject>().Any(b => (string?)b["type"] is "thinking" or "redacted_thinking"))
                {
                    var rest = content.OfType<System.Text.Json.Nodes.JsonObject>().Where(b => (string?)b["type"] is not ("thinking" or "redacted_thinking")).Select(b => b.DeepClone()).ToArray();
                    if (rest.Length == 0)
                    {
                        if ((string?)e["uuid"] is { } gone) moved[gone] = (string?)e["parentUuid"];
                        continue;
                    }
                    e = (System.Text.Json.Nodes.JsonObject)e.DeepClone();
                    e["message"]!["content"] = new System.Text.Json.Nodes.JsonArray(rest);
                    changed = true;
                }
                tail.Add(changed ? e.ToJsonString() : lines[i]);
            }
            File.WriteAllText(file, string.Join("\n", lines.Take(cut).Append(entry.ToJsonString()).Concat(tail)) + "\n");
            return v - cut;
        }
        var last = new System.Text.Json.Nodes.JsonObject { ["type"] = "last-prompt", ["leafUuid"] = (string?)entry["uuid"], ["sessionId"] = (string?)entry["sessionId"] };
        var output = lines.Take(cut).Append(entry.ToJsonString()).Append(last.ToJsonString());
        File.WriteAllText(file, string.Join("\n", output) + "\n");
        return lines.Count - cut;
    }

    // ---------- the agent's side ----------

    /// What the agent is told (ConciseAgent's RULES-branch.md): `recall`: how it reads a merged turn's full record.
    internal static string Rules(string recall) => $"""
        CONTEXT: BRANCHES
        Your context is managed in branches. Finished work stays in it only as merged summaries; the subtask you're on
        (the open branch) stays in full: your replies, tool calls, file contents, command output, screenshots. Before
        each new request of the user's, Computah checks whether it depends on the open branch's details. If it does,
        the branch goes on. If not (a new subtask), the branch is merged first: replaced by your turn summaries, the
        user's later messages in it word for word, and the lines Computah recorded (files read and written, commands,
        steps on screen).

        End every reply to the user with this turn's summary, in this tag (Computah hides it from the user). Replies of one
        or two sentences, and replies that are only a tag (wait-for-more, a control block), need none:
        <turn-summary>
        short summary: 1-2 lines, this turn only
        highlight : where
        highlight : where
        </turn-summary>
        - Short summary: what was done or concluded, and decisions with their reasons. Tersely: fragments and symbols
          (→, =, ✓). Don't restate the request (it stays word for word) and don't narrate ("I read…").
        - Highlights: one line each, pointing to where something important lives or giving a key value, e.g.
          `session refresh : renewToken() in src/auth.js:31-45`, `upload limit : 25 MB per file (docs/limits.md §2)`,
          `export button : top right of the Reports page`. One for anything later work might need to find or quote:
          functions, decisions, values, test status, open items, the user's wishes.
        - Don't list the files you read or wrote, the commands you ran or your steps on screen: Computah adds those.
        - Maximum information in minimum text, and this turn only: never repeat earlier summaries.
        Nothing is lost: {recall} Read it when a merged summary isn't enough, instead of guessing.
        Follow this silently: don't mention branches or summaries to the user unless they ask.
        """;

    static readonly Regex SummaryRx = new(@"<turn-summary>(.*?)</turn-summary>", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// The summary lines of a reply (its last turn-summary tag), empty when it has none.
    internal static List<string> SummaryOf(string reply)
    {
        var all = SummaryRx.Matches(reply);
        if (all.Count == 0) return new();
        return all[^1].Groups[1].Value.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    /// A reply without its turn-summary tags (what the person was shown).
    internal static string Without(string reply) => SummaryRx.Replace(reply, "").Trim();

    /// When a reply has no summary: its first words stand in.
    internal static List<string> Fallback(string reply)
    {
        var first = Without(reply).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.Length == 0 ? new() : new() { first.Length > 300 ? first[..300] + "…" : first };
    }

    /// One line for a tool call, Computah's record of what was done: read / wrote / ran / searched / browser / screen.
    internal static string? Activity(string tool, JsonElement input)
    {
        string? S(string k) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string Short(string? s, int n = 140) { s = Regex.Replace(s ?? "", @"\s+", " ").Trim(); return s.Length > n ? s[..n] + "…" : s; }
        switch (tool)
        {
            case "Read": case "NotebookRead": return S("file_path") is { } r ? "read " + r : null;
            case "Edit": case "MultiEdit": case "Write": case "NotebookEdit": return (S("file_path") ?? S("notebook_path")) is { } w ? "wrote " + w : null;
            case "str_replace_based_edit_tool":
                return S("path") is not { } p ? null : S("command") == "view" ? "read " + p : "wrote " + p;
            case "Bash": case "PowerShell": case "powershell": return S("command") is { } c ? "ran: " + Short(c) : null;
            case "Grep": case "Glob": case "grep": case "glob": return S("pattern") is { } g ? "searched: " + Short(g, 80) + (S("path") is { } gp ? " in " + gp : "") : null;
            case "WebFetch": case "WebSearch": return "web: " + Short(S("url") ?? S("query"), 120);
        }
        if (tool.EndsWith(BrowserTool.Name)) return "browser: " + Short(string.Join(" ", new[] { S("action"), S("page"), S("url"), S("selector"), S("element") is { } e ? "#" + e : null }.Where(x => x != null)), 120);
        if (tool.EndsWith(ListenTool.Name)) return "listened: " + ListenTool.Summary(S("action"), S("path"), S("url"), S("job"));
        if (tool.EndsWith(BuiltinSession.ControlToolName)) return "screen: " + Short(Regex.Replace(S("actions") ?? "", @"<action\s+|/>", " "), 160);
        return null;
    }
}
