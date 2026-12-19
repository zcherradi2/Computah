using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// OpenAI Codex (CLI, or the one inside the Codex app) driven through `codex exec --json`: one process per message,
/// the conversation continued with `codex exec … resume <thread id>`. Events are JSON lines: thread.started (the id),
/// item.started/item.completed (agent_message, command_execution, file_change, reasoning…), turn.completed/turn.failed.
/// Its own sandbox decides what it may change: workspace-write (the folders shared with edits, else Computah's
/// workspace), or no sandbox with UltraTrust. Screenshots go in as image files (-i).
sealed class CodexSession : IAgentSession
{
    readonly AgentInfo agent;
    readonly Settings settings;
    readonly IReadOnlyList<string> shared;
    readonly string permissions;
    string? instructions;          // Computah's instructions, sent with the first message (Codex has no system-prompt flag)
    bool instructionsInFlight;     // sent with the running message, not yet confirmed by thread.started
    Process? proc;
    volatile bool disposed;
    readonly object gate = new();

    public string? SessionId { get; private set; }
    public event Action<string>? Text;
    public event Action<string>? Status;
    public event Action<bool, string?>? TurnDone;
    public event Action<string, string>? ToolUsed;
    public event Action<FileChange>? FileChanged { add { } remove { } } // Codex edits files itself; no before/after to show
    public event Action<long>? ContextTokens;
    public Func<string>? LogName { get; set; }
    public Func<string, string, Task<bool>>? Approve { get; set; } // unused: Codex's sandbox decides
    string Who => LogName?.Invoke() ?? SessionId ?? "new session";

    public CodexSession(Settings s, AgentInfo agent, string? resumeId, bool refreshInstructions, IReadOnlyList<string> sharedPaths)
    {
        this.agent = agent;
        settings = s;
        shared = sharedPaths;
        SessionId = resumeId;
        if (resumeId == null) instructions = "Instructions for this whole conversation:\n" + Prompts.WithoutBlocks(Prompts.Build(s));
        else if (refreshInstructions)
            instructions = "[Computah update: these are the current Computah instructions; they replace any earlier ones]\n" + Prompts.WithoutBlocks(Prompts.Build(s));
        permissions = CommandLog.DescribePermissions(s, agent, agent.Args(s, resumeId, sharedPaths));
    }

    public void Send(List<object> content)
    {
        if (disposed) return;
        var texts = new List<string>();
        var images = new List<string>();
        foreach (var block in content)
        {
            var e = JsonSerializer.SerializeToElement(block);
            var type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "text" && e.TryGetProperty("text", out var tx)) texts.Add(tx.GetString() ?? "");
            else if (type == "image" && e.TryGetProperty("source", out var src) && src.TryGetProperty("data", out var data))
            {
                var dir = Path.Combine(Path.GetTempPath(), "computah-codex");
                Directory.CreateDirectory(dir);
                var f = Path.Combine(dir, Guid.NewGuid().ToString("N")[..10] + ".jpg");
                File.WriteAllBytes(f, Convert.FromBase64String(data.GetString() ?? ""));
                images.Add(f);
            }
        }
        var prompt = string.Join("\n\n", texts.Where(x => x.Length > 0));
        // long Codex conversations drift away from the first message's instructions: say how the screen is controlled
        if (settings.EffectiveControl != "off")
            prompt += "\n\n[Computah] Screen control: ONLY through Computah's <action .../> tags in your reply (mouse/keyboard " +
                      $"control is {settings.EffectiveControl}). Your own computer-use or browser tools aren't available here.";
        // the instructions go with this message; they count as sent only once Codex has really started (a failed
        // start retries with them)
        bool withInstructions = instructions != null;
        if (withInstructions) prompt = instructions + "\n\n" + prompt;

        var args = agent.Args(settings, SessionId, shared);
        if (SessionId != null) { args.Add("resume"); args.Add(SessionId); }
        foreach (var img in images) { args.Add("-i"); args.Add(img); }
        args.Add("-"); // the prompt comes on stdin (no length or quoting limits)

        var (launchFile, launchPrefix) = Agents.Launcher(agent.Path ?? throw new FileNotFoundException("Codex is not installed"));
            var psi = new ProcessStartInfo(launchFile)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Paths.Workspace,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var a in launchPrefix.Concat(args)) psi.ArgumentList.Add(a); // node + script first for npm shims
        Agents.HideComputahKeys(psi.Environment);
        Process p;
        instructionsInFlight = withInstructions;
        try { p = Process.Start(psi)!; }
        catch
        {
            foreach (var f in images) try { File.Delete(f); } catch { }
            throw;   // the bubble reports it (and retries on a shift)
        }
        lock (gate) proc = p;
        _ = Task.Run(async () =>
        {
            try
            {
                await p.StandardInput.WriteAsync(prompt);
                p.StandardInput.Close();
            }
            catch { }
        });
        var err = new StringBuilder();
        _ = Task.Run(async () => { try { while (await p.StandardError.ReadLineAsync() is { } l) lock (err) if (err.Length < 8000) err.AppendLine(l); } catch { } });
        _ = Task.Run(() => ReadEvents(p, err, images));
    }

    async Task ReadEvents(Process p, StringBuilder err, List<string> images)
    {
        bool done = false, wroteText = false;
        string? error = null;
        try
        {
            while (await p.StandardOutput.ReadLineAsync() is { } line)
            {
                if (disposed) return;
                if (!line.StartsWith('{')) continue;
                JsonElement ev;
                try { ev = JsonDocument.Parse(line).RootElement; } catch { continue; }
                switch (Str(ev, "type"))
                {
                    case "thread.started":
                        SessionId = Str(ev, "thread_id") ?? SessionId;
                        if (instructionsInFlight) { instructions = null; instructionsInFlight = false; }   // Codex has them now
                        break;
                    case "turn.started":
                        Status?.Invoke("Thinking…");
                        break;
                    case "item.started" when ev.TryGetProperty("item", out var it):
                        switch (Str(it, "type"))
                        {
                            case "command_execution":
                                var cmd = Str(it, "command") ?? "";
                                Status?.Invoke("Running " + Short(cmd, 60));
                                ToolUsed?.Invoke("Bash", cmd);
                                CommandLog.ToolCall(Who, agent.Name, permissions, "shell", cmd, Str(it, "id"));
                                break;
                            case "file_change": Status?.Invoke("Editing files…"); break;
                            case "web_search": Status?.Invoke("Searching the web…"); break;
                            case "mcp_tool_call": Status?.Invoke("Using " + (Str(it, "tool") ?? "a tool") + "…"); break;
                            case "reasoning": Status?.Invoke("Thinking…"); break;
                        }
                        break;
                    case "item.completed" when ev.TryGetProperty("item", out var it):
                        switch (Str(it, "type"))
                        {
                            case "agent_message":
                                var text = Str(it, "text") ?? "";
                                if (text.Length == 0) break;
                                Text?.Invoke((wroteText ? "\n\n" : "") + text);
                                wroteText = true;
                                break;
                            case "command_execution":
                                CommandLog.ToolResult(Who, Str(it, "id"), Str(it, "status") == "failed" || (it.TryGetProperty("exit_code", out var x) && x.ValueKind == JsonValueKind.Number && x.GetInt32() != 0),
                                                      Str(it, "aggregated_output") ?? "");
                                break;
                            case "file_change" when it.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Array:
                                var paths = ch.EnumerateArray().Select(c => $"{Str(c, "kind")} {Str(c, "path")}").ToList();
                                ToolUsed?.Invoke("Edit", string.Join(", ", paths));
                                CommandLog.ToolCall(Who, agent.Name, permissions, "file change", string.Join("\n", paths), Str(it, "id"));
                                break;
                            case "error":
                                error = Str(it, "message") ?? error;
                                break;
                        }
                        break;
                    case "turn.completed":
                        done = true;
                        if (ev.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object && AgentSession.Num(u, "input_tokens") is > 0 and var n)
                            ContextTokens?.Invoke(n);
                        break;
                    case "turn.failed":
                        error = ev.TryGetProperty("error", out var fe) ? Str(fe, "message") : "Codex couldn't finish.";
                        break;
                    case "error":
                        error = Str(ev, "message") ?? error;
                        break;
                }
            }
            await p.WaitForExitAsync();
        }
        catch (Exception ex) { error ??= ex.Message; }
        finally
        {
            foreach (var f in images) try { File.Delete(f); } catch { }
            lock (gate) if (proc == p) proc = null;
            try { p.Dispose(); } catch { }   // one process per message: release its handle
        }
        if (disposed) return;
        // turn.completed wins: errors reported on the way (e.g. "Reconnecting… 1/5") were recovered from
        if (done) { if (error != null) Paths.Log("codex (recovered): " + error); TurnDone?.Invoke(false, null); return; }
        string tail;
        lock (err) tail = err.ToString().Trim();
        if (error == null && tail.Length > 0) error = Short(tail.Split('\n').Last(l => l.Trim().Length > 0).Trim(), 300);
        if (error != null && (error.Contains("login", StringComparison.OrdinalIgnoreCase) || error.Contains("401")))
            error += " (sign in to Codex: open the Codex app, or run \"codex login\")";
        TurnDone?.Invoke(true, error ?? "Codex stopped without finishing.");
    }

    static string? Str(JsonElement e, string k) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Short(string s, int n) { s = s.Replace('\n', ' ').Trim(); return s.Length <= n ? s : s[..n] + "…"; }

    public void Dispose()
    {
        disposed = true;
        Process? p;
        lock (gate) { p = proc; proc = null; }
        try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
    }
}
