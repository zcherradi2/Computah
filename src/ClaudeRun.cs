using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// One non-interactive Claude Code request (a session's trunk or one of its branches): the message in (stream-json,
/// images included), its text as it comes, and what it cost.
public static class ClaudeRun
{
    public sealed record Result(string Text, string SessionId, int Calls, double Cost, long FirstContext, long LastContext, long FirstCacheRead);

    /// Null when it couldn't run or answered with an error (said in the log).
    public static async Task<Result?> Ask(AgentInfo agent, List<string> args, string cwd, List<object> content, Action<string>? text = null,
                                          Action<Process>? started = null, TimeSpan? timeout = null, string what = "claude run")
    {
        var (file, prefix) = Agents.Launcher(agent.Path!);
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (var x in prefix.Concat(args)) psi.ArgumentList.Add(x);
        Agents.ClaudeEnv(psi.Environment);
        var sw = Stopwatch.StartNew();
        try
        {
            using var p = Process.Start(psi)!;
            started?.Invoke(p);
            var err = p.StandardError.ReadToEndAsync();
            var stdin = new object();
            void Write(object o) { lock (stdin) { try { p.StandardInput.WriteLine(JsonSerializer.Serialize(o)); p.StandardInput.Flush(); } catch { } } }
            // its input stays open until the result: Claude Code asks there before a tool its rules don't allow
            Write(new Dictionary<string, object?>
            {
                ["type"] = "user", ["message"] = new Dictionary<string, object> { ["role"] = "user", ["content"] = content },
            });
            string? result = null, sid = null; long context = 0, first = 0, firstRead = -1; var calls = 0; var failed = false;
            // each call's usage once (a message comes in several lines); Claude Code's own total_cost_usd counts a
            // resumed or forked conversation's earlier calls too, so the cost is worked out from these
            var usage = new Dictionary<string, (string model, JsonElement u)>();
            var read = Task.Run(async () =>
            {
                string? line;
                while ((line = await p.StandardOutput.ReadLineAsync()) != null)
                {
                    JsonElement d;
                    try { d = JsonDocument.Parse(line).RootElement.Clone(); } catch { continue; }
                    var type = d.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (d.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } ss) sid = ss;
                    if (type == "control_request" && d.TryGetProperty("request_id", out var rid))
                    {
                        // no one to ask here: what its rules don't allow is refused (a branch works in its own folder)
                        var tool = d.TryGetProperty("request", out var rq) && rq.TryGetProperty("tool_name", out var tn) ? tn.GetString() : null;
                        var isAsk = d.TryGetProperty("request", out var rq2) && rq2.TryGetProperty("subtype", out var st) && st.GetString() == "can_use_tool";
                        Paths.Log($"{what}: {tool ?? "a request"} refused (no one to ask in a branch)");
                        Write(new Dictionary<string, object?>
                        {
                            ["type"] = "control_response",
                            ["response"] = isAsk
                                ? new Dictionary<string, object?> { ["subtype"] = "success", ["request_id"] = rid.GetString(), ["response"] = new Dictionary<string, object?> { ["behavior"] = "deny", ["message"] = Refused } }
                                : new Dictionary<string, object?> { ["subtype"] = "error", ["request_id"] = rid.GetString(), ["error"] = "Not supported by Computah." },
                        });
                        continue;
                    }
                    if (type == "assistant" && d.TryGetProperty("message", out var m))
                    {
                        // what this call read: the conversation as it stands (and how much of it came from the cache)
                        if (m.TryGetProperty("usage", out var u))
                        {
                            if (m.TryGetProperty("id", out var mid) && mid.GetString() is { } key)
                                usage[key] = (m.TryGetProperty("model", out var mm) ? mm.GetString() ?? "" : "", u);
                            context = AgentSession.Num(u, "input_tokens") + AgentSession.Num(u, "cache_creation_input_tokens") + AgentSession.Num(u, "cache_read_input_tokens");
                            if (first == 0) { first = context; firstRead = AgentSession.Num(u, "cache_read_input_tokens"); }
                        }
                        if (text != null && m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
                            foreach (var b in c.EnumerateArray())
                                if (b.TryGetProperty("type", out var bt) && bt.GetString() == "text" && b.TryGetProperty("text", out var tx))
                                    text(tx.GetString() ?? "");
                    }
                    if (type == "result")
                    {
                        result = d.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                        calls =d.TryGetProperty("num_turns", out var nt) && nt.ValueKind == JsonValueKind.Number ? nt.GetInt32() : 0;
                        failed = d.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                        lock (stdin) { try { p.StandardInput.Close(); } catch { } }
                    }
                }
            });
            if (await Task.WhenAny(read, Task.Delay(timeout ?? TimeSpan.FromMinutes(10))) != read) { try { p.Kill(true); } catch { } Paths.Log($"{what}: timed out"); return null; }
            await p.WaitForExitAsync();
            if (result == null || failed || sid == null)
            {
                var e = (await err).Trim();
                Paths.Log($"{what}: no answer (exit {p.ExitCode}){(result != null ? ": " + result : "")}{(e.Length > 0 ? ": " + (e.Length > 300 ? e[..300] : e) : "")}");
                return null;
            }
            var cost = usage.Values.Sum(x => Cost(x.model, x.u));
            calls = Math.Max(calls, usage.Count);
            Paths.Log($"{what}: {sw.Elapsed.TotalSeconds:0} s, {calls} calls, context {first / 1000}k → {context / 1000}k (first from cache {Math.Max(firstRead, 0) / 1000}k), ${cost:0.000}");
            return new Result(result, sid, calls, cost, first, context, Math.Max(firstRead, 0));
        }
        catch (Exception ex) { Paths.Log($"{what}: {ex.Message}"); return null; }
    }

    public static List<object> Text(string text) => new() { new { type = "text", text } };

    /// What a branch running on its own is told when its rules don't allow a tool.
    internal const string Refused = "Not allowed here: this branch runs on its own, with edits only in its own folder and no commands. " +
                                    "Do it with what you're allowed, or say in your reply what the session's chat should do.";

    /// One call's cost at Anthropic's list prices ($ per million tokens: input, output, cache read; a cache write is
    /// 1.25x input for 5 minutes, 2x for an hour). An estimate: a subscription is billed otherwise.
    internal static double Cost(string model, JsonElement u)
    {
        var (i, o, r) = model switch
        {
            var m when m.Contains("haiku-5") => (0.10, 0.50, 0.01),
            var m when m.Contains("haiku") => (1.0, 5.0, 0.10),
            var m when m.Contains("sonnet-5") => (2.0, 10.0, 0.10),
            var m when m.Contains("sonnet") => (3.0, 15.0, 0.30),
            var m when m.Contains("opus-5-5") => (4.0, 20.0, 0.20),
            var m when m.Contains("opus") => (5.0, 25.0, 0.50),
            var m when m.Contains("fable") => (8.0, 40.0, 0.20),
            _ => (3.0, 15.0, 0.30),
        };
        long hour = u.TryGetProperty("cache_creation", out var cc) && cc.ValueKind == JsonValueKind.Object ? AgentSession.Num(cc, "ephemeral_1h_input_tokens") : 0;
        long write = AgentSession.Num(u, "cache_creation_input_tokens");
        return (AgentSession.Num(u, "input_tokens") * i + AgentSession.Num(u, "output_tokens") * o + AgentSession.Num(u, "cache_read_input_tokens") * r
                + (write - hour) * i * 1.25 + hour * i * 2) / 1e6;
    }
}
