using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Assist;

/// One hook from settings.json ("hooks"): a PowerShell command run when something happens in a session.
public sealed class HookSpec
{
    /// session_start, user_message, before_command, after_command, after_edit, turn_end (Hooks).
    public string Event { get; set; } = "";
    public string Command { get; set; } = "";
    /// Optional regex: the hook runs only when it matches the message, command or file path.
    public string? Match { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
}

/// The person's hooks (settings.json "hooks", like Claude Code's): their commands, run by Computah when something
/// happens. Each gets the event as JSON on stdin and as COMPUTAH_* environment variables.
/// Exit code 2 blocks: a before_command hook stops the command (its stderr is the reason the agent gets), a
/// user_message hook stops the message. On user_message and session_start, what a hook prints (exit 0) goes to the
/// agent with the message; after_command / after_edit hooks that exit 2 add their stderr to the tool result.
/// Commands before/after and edits are the built-in agent's own tools (other agents run theirs themselves).
/// settings.json is one of Computah's own files: agents can't change it.
public static class Hooks
{
    public const string SessionStart = "session_start", UserMessage = "user_message", BeforeCommand = "before_command",
                        AfterCommand = "after_command", AfterEdit = "after_edit", TurnEnd = "turn_end";

    public sealed record Result(HookSpec Hook, int ExitCode, string Stdout, string Stderr)
    {
        public bool Blocks => ExitCode == 2;
    }

    static List<HookSpec> For(string ev, string? subject)
    {
        List<HookSpec> all;
        try { all = Settings.Load().Hooks; } catch { return new(); }
        return all.Where(h => string.Equals(h.Event?.Trim(), ev, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(h.Command))
                  .Where(h => string.IsNullOrWhiteSpace(h.Match) || Matches(h.Match!, subject ?? ""))
                  .ToList();
    }

    static bool Matches(string pattern, string subject)
    {
        try { return Regex.IsMatch(subject, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (Exception ex) { Paths.Log($"hook match \"{pattern}\": {ex.Message}"); return false; }
    }

    public static bool Any(string ev)
    {
        try { return Settings.Load().Hooks.Any(h => string.Equals(h.Event?.Trim(), ev, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(h.Command)); }
        catch { return false; }
    }

    /// Runs this event's hooks one after another (stops at the first that blocks). data: COMPUTAH_<KEY> variables.
    public static async Task<List<Result>> RunAsync(string ev, Dictionary<string, string?> data, string? subject = null, string? cwd = null)
    {
        var results = new List<Result>();
        foreach (var h in For(ev, subject))
        {
            var r = await RunOne(h, ev, data, cwd);
            results.Add(r);
            Paths.Log($"hook {ev}: \"{Short(h.Command)}\" → exit {r.ExitCode}" + (r.Stderr.Length > 0 ? ": " + Short(r.Stderr) : ""));
            if (r.Blocks) break;
        }
        return results;
    }

    static string Short(string s) { s = s.Replace('\n', ' ').Trim(); return s.Length > 160 ? s[..160] + "…" : s; }

    static async Task<Result> RunOne(HookSpec h, string ev, Dictionary<string, string?> data, string? cwd)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = cwd is { Length: > 0 } && System.IO.Directory.Exists(cwd) ? cwd : Paths.Workspace,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                                  "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + h.Command })
            psi.ArgumentList.Add(a);
        psi.Environment["COMPUTAH_EVENT"] = ev;
        foreach (var (k, v) in data)
            psi.Environment["COMPUTAH_" + k.ToUpperInvariant()] = v is { Length: > 30000 } ? v[..30000] : v ?? "";
        using var p = new Process { StartInfo = psi };
        var outBuf = new StringBuilder();
        var errBuf = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (outBuf) if (outBuf.Length < 100_000) outBuf.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errBuf) if (errBuf.Length < 100_000) errBuf.AppendLine(e.Data); };
        try
        {
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var json = new Dictionary<string, string?>(data) { ["event"] = ev };
            // written in the background: a hook that never reads a long message must not hold the clock
            var input = JsonSerializer.Serialize(json);
            _ = Task.Run(async () => { try { await p.StandardInput.WriteAsync(input); p.StandardInput.Close(); } catch { } });
            var wait = p.WaitForExitAsync();
            int secs = Math.Clamp(h.TimeoutSeconds, 1, 600);
            if (await Task.WhenAny(wait, Task.Delay(secs * 1000)) != wait)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return new Result(h, -1, "", $"the hook timed out after {secs} s");
            }
            await wait;
            await Task.Delay(50);   // the last output lines
            string o, e2;
            lock (outBuf) o = outBuf.ToString().Trim();
            lock (errBuf) e2 = errBuf.ToString().Trim();
            return new Result(h, p.ExitCode, o, e2);
        }
        catch (Exception ex) { return new Result(h, -1, "", "the hook couldn't run: " + ex.Message); }
    }

    /// What hooks printed for the agent (exit 0, some output): one text, or null.
    public static string? Context(string ev, IEnumerable<Result> results)
    {
        var said = results.Where(r => r.ExitCode == 0 && r.Stdout.Length > 0).Select(r => r.Stdout).ToList();
        return said.Count == 0 ? null : $"[Computah] The user's {ev} hook added:\n" + string.Join("\n\n", said);
    }

    /// Why a hook blocked (its stderr, else its output), or null when none did.
    public static string? Blocked(IEnumerable<Result> results) =>
        results.FirstOrDefault(r => r.Blocks) is { } b ? (b.Stderr.Length > 0 ? b.Stderr : b.Stdout.Length > 0 ? b.Stdout : "no reason given") : null;
}
