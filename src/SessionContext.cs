using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// A session's trunk and its context folder (develop.md "Branches"). The folder
/// (%LOCALAPPDATA%\Computah\sessions\<session id>\) holds INDEX.md (the standing rules, one line per merged branch) and
/// each branch's summary.md and exact transcript.md; agents recall by reading it. The trunk is a Claude Code
/// conversation holding only the instructions, the standing rules and the merged summaries: branches fork it.
public sealed class SessionContext
{
    public string Id { get; }
    public string Title { get; private set; }
    public string Dir { get; }
    public string IndexPath => Path.Combine(Dir, "INDEX.md");
    string TrunkFile => Path.Combine(Dir, "trunk.json");
    readonly SemaphoreSlim gate = new(1, 1);   // the trunk: one call at a time (a creation, a merge)

    /// What merged (the session's chat is told with its next message).
    public static event Action<string, string>? Merged;   // session id, a line about it

    /// A branch said something before it merged (the browser's chat, a canvas's): session id, where ("the Computah
    /// browser"), the user's message (null for a reply that carries on), the reply, its transcript (or null). The
    /// session's chat shows it as it happens, so the session reads as one conversation.
    public static event Action<string, string, string?, string, string?>? BranchSaid;
    public static void Said(string? sessionId, string where, string? user, string reply, string? transcript)
    {
        if (sessionId != null) BranchSaid?.Invoke(sessionId, where, user, reply, transcript);
    }

    static readonly Dictionary<string, SessionContext> all = new();
    internal static string Root => Path.Combine(Db.DataDir, "sessions");

    SessionContext(string id, string title)
    {
        Id = id; Title = title;
        Dir = Path.Combine(Root, id);
        Directory.CreateDirectory(Path.Combine(Dir, "branches"));
        if (!File.Exists(IndexPath)) File.WriteAllText(IndexPath, NewIndex(title), new UTF8Encoding(false));
    }

    public static SessionContext For(string sessionId, string title)
    {
        lock (all)
        {
            if (!all.TryGetValue(sessionId, out var c)) all[sessionId] = c = new SessionContext(sessionId, title);
            if (title.Length > 0) c.Title = title;
            return c;
        }
    }

    internal static string NewIndex(string title) =>
        $"# Session \"{title}\": its context\n\n" +
        "This folder is the session's memory. Each branch of the session (a piece of work in its own conversation) leaves " +
        "here, when it merges, its summary (summary.md) and its exact conversation (transcript.md). The summaries are " +
        "enough most of the time; read a transcript (Read, Grep) when you need exactly what was said or done.\n\n" +
        "## Standing rules\n\n(The user's rules for every branch of this session, word for word. Edit them here.)\n\n" +
        RunningHead + "\n\n" + RunningNote + "\n\n" +
        "## Branches merged (oldest first)\n\n";

    const string RunningHead = "## Running now";
    const string RunningNote = "(Branches still working: their transcript.md is rewritten after each of their turns. Read one " +
                               "to know what a sibling is doing right now, e.g. what the session's chat is discussing.)";

    /// A running branch's line in INDEX.md (null: it's gone, merged). Written under "Running now" (the section added to
    /// an older INDEX.md before the merged list).
    internal void SetRunning(string rel, string? line)
    {
        lock (all)
        {
            var t = File.Exists(IndexPath) ? File.ReadAllText(IndexPath) : NewIndex(Title);
            if (!t.Contains(RunningHead))
            {
                var at = t.IndexOf("## Branches merged", StringComparison.Ordinal);
                var section = RunningHead + "\n\n" + RunningNote + "\n\n";
                t = at >= 0 ? t[..at] + section + t[at..] : t.TrimEnd() + "\n\n" + section;
            }
            var lines = t.Split('\n').ToList();
            var head = lines.FindIndex(l => l.TrimEnd() == RunningHead);
            var end = lines.FindIndex(head + 1, l => l.StartsWith("## "));
            if (end < 0) end = lines.Count;
            for (var i = end - 1; i > head; i--)
                if (lines[i].StartsWith("- ") && lines[i].EndsWith(" · " + rel + "/")) { lines.RemoveAt(i); end--; }
            if (line != null)
            {
                // after the note and the other running lines, before the blank line that ends the section
                var at = end;
                while (at - 1 > head && lines[at - 1].Trim().Length == 0) at--;
                lines.Insert(at, line);
            }
            File.WriteAllText(IndexPath, string.Join("\n", lines), new UTF8Encoding(false));
        }
    }

    /// A branch's turn ended: its transcript.md rewritten from Claude Code's (no model call) and its line under
    /// "Running now", so its siblings can read what it's doing before it merges.
    public void Running(string branchDir, string branchSessionId, string what)
    {
        try
        {
            // merging (its summary is there): the merge writes the final transcript and takes it off the list
            if (File.Exists(Path.Combine(branchDir, "summary.md")) || TranscriptFile(branchSessionId) is not { } jsonl) return;
            File.WriteAllText(Path.Combine(branchDir, "transcript.md"), Transcript(jsonl, what + " (running: rewritten after each turn)"), new UTF8Encoding(false));
            var rel = Path.GetRelativePath(Dir, branchDir).Replace('\\', '/');
            SetRunning(rel, $"- {what} · last turn {DateTime.Now:yyyy-MM-dd HH:mm} · {rel}/");
        }
        catch (Exception ex) { Paths.Log("running branch: " + ex.Message); }
    }

    /// The standing rules as INDEX.md has them (the part under its heading).
    internal string Rules()
    {
        var t = File.Exists(IndexPath) ? File.ReadAllText(IndexPath) : "";
        var m = Regex.Match(t, @"## Standing rules\s*\n([\s\S]*?)(?=\n## |\z)");
        var r = m.Success ? m.Groups[1].Value.Trim() : "";
        return r.StartsWith("(The user's rules") ? "" : r;
    }

    // ---------- the trunk ----------

    internal string? TrunkId
    {
        get { try { return JsonDocument.Parse(File.ReadAllText(TrunkFile)).RootElement.GetProperty("id").GetString(); } catch { return null; } }
        set { if (value == null) { try { File.Delete(TrunkFile); } catch { } } else File.WriteAllText(TrunkFile, JsonSerializer.Serialize(new { id = value, at = DateTime.Now })); }
    }

    internal string TrunkStart() =>
        $"[Computah] This is the trunk of the Computah session \"{Title}\". It does no work itself: each piece of the " +
        "session's work runs in a branch forked from here, which starts with this. The session's context folder is " +
        $"{Dir}: INDEX.md lists the branches merged so far, each with its summary.md and its exact transcript.md, and " +
        "the branches running now (their transcript.md rewritten after each turn: what a sibling, e.g. the session's " +
        "chat, is doing right now). What merged is summarised below as it happens; read the folder (Read, Grep) when " +
        "you need more than a summary.\n\n" +
        (Rules() is { Length: > 0 } rules ? "The user's standing rules for this session, word for word:\n" + rules + "\n\n" : "") +
        "Reply only: ready.";

    /// The trunk (made the first time). Null when it can't be made. `s`: the settings its branches start with (the
    /// model and the instructions are part of what they share). It forks Computah's root (one small call: the root's
    /// ~33k start read from the cache when any session used it within the hour); without a root, it starts on its own.
    public async Task<string?> Trunk(AgentInfo agent, Settings s)
    {
        if (TrunkId is { } id) return id;
        await gate.WaitAsync();
        try
        {
            if (TrunkId is { } again) return again;
            if (await RootTrunk(agent, s) is { } root &&
                await ClaudeRun.Ask(agent, Args(s, root, fork: true), Paths.Workspace, ClaudeRun.Text(TrunkStart()), what: "session trunk (from the root)") is { } forked)
            {
                TrunkId = forked.SessionId;
                return forked.SessionId;
            }
            var r = await ClaudeRun.Ask(agent, Args(s, null), Paths.Workspace, ClaudeRun.Text(TrunkStart()), what: "session trunk");
            if (r == null) return null;
            await WarmUp(agent, s, r.SessionId, "session trunk warm-up");
            TrunkId = r.SessionId;
            return r.SessionId;
        }
        finally { gate.Release(); }
    }

    /// Resumed once at once: Claude Code lays out a resumed conversation's first message differently from the one it
    /// sent (the notes it adds come in another order), so the first resume misses the cache from there (~8k tokens
    /// written again). Paid here once, not by each conversation forked from it.
    static Task WarmUp(AgentInfo agent, Settings s, string id, string what) =>
        ClaudeRun.Ask(agent, Agents.ClaudeArgs(s, id, Array.Empty<string>()), Paths.Workspace, ClaudeRun.Text("[Computah] Reply only: ok."), what: what);

    /// The trunk's command line (the session's folder writable: the merged branches are written there).
    internal List<string> Args(Settings s, string? resume, bool fork = false) =>
        Agents.ClaudeArgs(s, resume, Array.Empty<string>(), new[] { Dir }, fork, session: Id);

    // ---------- Computah's root: what every session's trunk starts with ----------

    static readonly SemaphoreSlim rootGate = new(1, 1);
    internal const string RootStart =
        "[Computah] This is the root of Computah's sessions. It does no work and holds nothing of any session: each " +
        "session's trunk forks from here and is told its own name, folder and rules next. Reply only: ready.";

    /// Which root a start uses: the same model, effort, instructions (the profile in them) and tools; and the day
    /// (Claude Code's first message says the date).
    internal static string RootKey(Settings s)
    {
        var what = string.Join("\n", s.ModelFor("claude"), EffortLevels.For(s, "claude") ?? "", s.UltraTrust, s.LoadMcpServers,
                                     DateTime.Now.ToString("yyyy-MM-dd"), Prompts.Build(s));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(what)))[..16].ToLowerInvariant();
    }

    /// Computah's root conversation for these settings today (made the first time: two small calls). It holds only
    /// Claude Code's own start and Computah's instructions, the same for every session: a session's trunk forks it, so
    /// a new session's start is read from the cache when another one is warm. Nothing of a session is ever in it.
    internal static async Task<string?> RootTrunk(AgentInfo agent, Settings s)
    {
        var file = Path.Combine(Root, "_root", RootKey(s) + ".json");
        string? Saved() { try { return JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("id").GetString(); } catch { return null; } }
        if (Saved() is { } id) return id;
        await rootGate.WaitAsync();
        try
        {
            if (Saved() is { } again) return again;
            var r = await ClaudeRun.Ask(agent, Agents.ClaudeArgs(s, null, Array.Empty<string>()), Paths.Workspace, ClaudeRun.Text(RootStart), what: "sessions root");
            if (r == null) return null;
            await WarmUp(agent, s, r.SessionId, "sessions root warm-up");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(new { id = r.SessionId, at = DateTime.Now }));
            return r.SessionId;
        }
        finally { rootGate.Release(); }
    }

    // ---------- sessions don't read each other's folders ----------

    static string Norm(string p) => p.Replace("\\\\", "/").Replace('\\', '/').ToLowerInvariant();

    /// Whether a path, a tool's input or a command reaches another session's folder (or lists them all), or Claude
    /// Code's own transcripts of Computah's conversations (every session's, word for word). `own`: this session's id.
    internal static bool OtherSession(string text, string? own)
    {
        var t = Norm(text);
        var root = Norm(Root).TrimEnd('/');
        var forms = new List<string> { root };
        if (root.Length > 2 && root[1] == ':') forms.Add("/" + root[0] + root[2..]);   // Git Bash: /c/users/…
        foreach (var r in forms)
            for (var i = t.IndexOf(r, StringComparison.Ordinal); i >= 0; i = t.IndexOf(r, i + r.Length, StringComparison.Ordinal))
            {
                var rest = t[(i + r.Length)..];
                if (rest.Length == 0 || rest[0] != '/') return true;   // the sessions folder itself
                var name = new string(rest.Skip(1).TakeWhile(c => c is not ('/' or '"' or '\'' or ' ' or '`' or ')')).ToArray());
                if (own == null || name != own.ToLowerInvariant()) return true;
            }
        return t.Contains(Norm(ClaudeProjectDir()).TrimEnd('/'));
    }

    /// Where Claude Code keeps the transcripts of conversations started in Computah's workspace.
    internal static string ClaudeProjectDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects",
                     Regex.Replace(Paths.Workspace, @"[^A-Za-z0-9]", "-"));

    static readonly object denyLock = new();
    /// Claude Code's own deny rules for a start (a settings file: the list grows with the sessions, past what a command
    /// line takes): every other session's folder and the transcripts, so they hold even when nothing asks Computah
    /// (full trust). Rules aren't part of the prompt.
    internal static string DenyFile(string? own)
    {
        var rules = new List<string>();
        void Deny(string dir) { var g = dir.Replace('\\', '/').TrimEnd('/') + "/**"; rules.Add($"Read({g})"); rules.Add($"Edit({g})"); }
        if (Directory.Exists(Root))
            foreach (var d in Directory.GetDirectories(Root).Where(d => !string.Equals(Path.GetFileName(d), own, StringComparison.OrdinalIgnoreCase)))
                Deny(d);
        Deny(ClaudeProjectDir());
        var json = JsonSerializer.Serialize(new { permissions = new { deny = rules } });
        var file = Path.Combine(Db.DataDir, "claude-settings", (own ?? "no-session") + ".json");
        lock (denyLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            for (var i = 0; ; i++)
            {
                try
                {
                    if (!File.Exists(file) || File.ReadAllText(file) != json) File.WriteAllText(file, json);
                    return file;
                }
                catch (IOException) when (i < 5) { Thread.Sleep(50); }
            }
        }
    }

    // ---------- a branch merging ----------

    /// A new branch's folder (its name: when and what).
    public string NewBranchDir(string name)
    {
        var slug = Regex.Replace(name.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        var d = Path.Combine(Dir, "branches", DateTime.Now.ToString("yyyy-MM-dd-HHmm") + "-" + slug);
        for (var n = 2; Directory.Exists(d); n++) d = Path.Combine(Dir, "branches", DateTime.Now.ToString("yyyy-MM-dd-HHmm") + "-" + slug + "-" + n);
        Directory.CreateDirectory(d);
        return d;
    }

    /// A branch merged: its exact transcript written, its line in INDEX.md, its summary appended to the trunk, the
    /// session's chat told. The summary.md is the branch's own (it wrote it); a missing one is Computah's short line.
    public async Task Merge(AgentInfo agent, string branchDir, string branchSessionId, string what, bool tell = true)
    {
        var summaryFile = Path.Combine(branchDir, "summary.md");
        var summary = File.Exists(summaryFile) ? File.ReadAllText(summaryFile).Trim() : "";
        if (summary.Length == 0) { summary = $"# {what}\n\n(No summary: see transcript.md.)"; File.WriteAllText(summaryFile, summary, new UTF8Encoding(false)); }
        try { if (TranscriptFile(branchSessionId) is { } jsonl) File.WriteAllText(Path.Combine(branchDir, "transcript.md"), Transcript(jsonl, what), new UTF8Encoding(false)); }
        catch (Exception ex) { Paths.Log("branch transcript: " + ex.Message); }
        var rel = Path.GetRelativePath(Dir, branchDir).Replace('\\', '/');
        var line = $"- {DateTime.Now:yyyy-MM-dd HH:mm} · {what} · {FirstLine(summary)} · {rel}/";
        SetRunning(rel, null);   // not running any more
        lock (all) File.AppendAllText(IndexPath, line + "\n", new UTF8Encoding(false));
        await gate.WaitAsync();
        try
        {
            if (TrunkId is { } trunk)
            {
                var r = await ClaudeRun.Ask(agent, Args(Settings.Load(), trunk), Paths.Workspace,
                                            ClaudeRun.Text($"[Computah] Merged: {what} ({rel}/). Its summary:\n\n{summary}\n\nReply only: ok."), what: "session trunk merge");
                if (r == null) Paths.Log("branch merge: the trunk didn't take it (the line is in INDEX.md)");
            }
        }
        finally { gate.Release(); }
        if (tell) Merged?.Invoke(Id, $"{what}: {FirstLine(summary)} (its summary: {summaryFile})");
    }

    /// What a branch is told to merge: its own summary, written while its conversation is still cached.
    internal static string SummaryRequest(string why, string file) =>
        $"[Computah] Merge ({why}): this branch is done for now. Write its summary to {file} " +
        "(Markdown, at most 25 lines): a first line saying what was done; then Goal; What changed (the files, " +
        "and what the user sees); Decisions and wishes the user stated, word for word where it matters; Open items. " +
        "Then reply only: merged.";

    /// The same summary from a text copy of the conversation (its cache gone: the helpers model writes it).
    internal static string SummaryFromCopy(string copy) =>
        "Below is a conversation between a person and their assistant. Write its summary in Markdown, at most 25 lines: " +
        "a first line saying what was done; then Goal; What changed (the files, and what the person sees); Decisions and " +
        "wishes the person stated, word for word where it matters; Open items. Answer with the summary only.\n\n" + copy;

    internal static string FirstLine(string summary)
    {
        foreach (var l in summary.Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ').Trim()))
            if (l.Length > 0 && !l.StartsWith("Goal", StringComparison.OrdinalIgnoreCase)) return l.Length > 140 ? l[..139] + "…" : l;
        return summary.Length > 140 ? summary[..139] + "…" : summary;
    }

    /// Claude Code's transcript of a conversation (its file under ~/.claude/projects), null when not found.
    internal static string? TranscriptFile(string sessionId)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        if (!Directory.Exists(root)) return null;
        foreach (var d in Directory.EnumerateDirectories(root))
            if (File.Exists(Path.Combine(d, sessionId + ".jsonl"))) return Path.Combine(d, sessionId + ".jsonl");
        return null;
    }

    /// A branch's conversation as readable Markdown: from its first message (a fork carries the trunk's before it),
    /// a heading per message, tool calls and results on a line each (long ones shortened), pictures as a note.
    internal static string Transcript(string jsonlFile, string what)
    {
        var sb = new StringBuilder($"# {what}: the exact conversation\n");
        // a conversation that wasn't forked from the trunk (an older chat) has no branch mark: all of it
        var started = !File.ReadLines(jsonlFile).Any(l => l.Contains("[Computah branch")); var n = 0; var seen = new HashSet<string>();
        foreach (var line in File.ReadLines(jsonlFile))
        {
            JsonElement d;
            try { d = JsonDocument.Parse(line).RootElement; } catch { continue; }
            var type = d.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is not ("user" or "assistant") || !d.TryGetProperty("message", out var m)) continue;
            if (d.TryGetProperty("uuid", out var u) && !seen.Add(u.GetString() ?? "")) continue;
            var parts = new List<string>();
            if (m.TryGetProperty("content", out var c))
            {
                if (c.ValueKind == JsonValueKind.String) parts.Add(c.GetString() ?? "");
                else if (c.ValueKind == JsonValueKind.Array)
                    foreach (var b in c.EnumerateArray())
                    {
                        var bt = b.TryGetProperty("type", out var x) ? x.GetString() : null;
                        if (bt == "text") parts.Add(b.GetProperty("text").GetString() ?? "");
                        else if (bt == "image") parts.Add("(a picture)");
                        else if (bt == "tool_use") parts.Add($"→ {b.GetProperty("name").GetString()} {Cut(b.GetProperty("input").GetRawText(), 400)}");
                        else if (bt == "tool_result")
                        {
                            var body = b.TryGetProperty("content", out var bc) ? (bc.ValueKind == JsonValueKind.String ? bc.GetString() : bc.GetRawText()) : "";
                            parts.Add("← " + Cut(body ?? "", 800));
                        }
                    }
            }
            var text = string.Join("\n", parts.Where(p => p.Trim().Length > 0)).Trim();
            if (text.Length == 0) continue;
            // a fork carries the trunk's messages first: the branch starts at its own first message
            // (its first message may start with the part's picture)
            if (!started) { if (type == "user" && text.Contains("[Computah branch")) started = true; else continue; }
            var role = type == "user" ? (text.StartsWith("←") ? "Tool results" : "Request") : "Agent";
            sb.Append($"\n## {++n}. {role}\n\n{text}\n");
        }
        return sb.ToString();
    }

    static string Cut(string s, int max) { s = s.Replace("\r", "").Replace("\n", " ⏎ "); return s.Length > max ? s[..max] + " […]" : s; }
}
