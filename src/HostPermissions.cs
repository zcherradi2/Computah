using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// A session whose commands Computah decides on (the built-in agent; Claude Code through its permission prompts).
interface ICommandGate
{
    /// "ask" / "auto" for this session only (the card's "Run, and stop asking"); null = the setting.
    string? CommandModeOverride { get; set; }
    /// Set during a shift: a command that would need approval isn't asked about; this returns what to tell the agent.
    Func<string, string?>? Away { get; set; }
}

/// Claude Code asks its host before using a tool its own rules don't already allow (--permission-prompt-tool stdio):
/// Computah answers with the same rules as its built-in agent. Read-only commands run; in auto mode a command runs
/// unless CommandRisk flags it; otherwise (and for files outside the shared folders, web requests and other tools)
/// the person gets a card. During a shift nobody answers, so it's refused with a note instead of waiting.
static class HostPermissions
{
    public sealed record Places(List<string> Readable, List<string> Editable, string Cwd);

    public static Places For(IReadOnlyList<string> sharedPaths, string cwd)
    {
        var (read, edit) = SharedAccess.Split(sharedPaths);
        var readable = read.Concat(edit).Select(BuiltinSession.Full).Append(BuiltinSession.Full(Paths.Workspace)).ToList();
        var editable = edit.Select(BuiltinSession.Full).Append(BuiltinSession.Full(Paths.Workspace)).ToList();
        return new Places(readable, editable, cwd);
    }

    public const string ProtectedText = "Not run: it touches Computah's own settings or data, which the agent can't change.";
    public const string Refused = "The user did not allow this. Don't try it again; find another way or ask them.";

    /// Allow (with the input unchanged) or deny with a message for the agent.
    public static async Task<(bool Allow, string? Message)> DecideAsync(string tool, JsonElement input, Places p, string? modeOverride,
                                                                     Func<string, string, Task<bool>>? approve, Func<string, string?>? away)
    {
        var now = Settings.Load();
        var mode = now.UltraTrust ? "all" : modeOverride ?? now.CommandMode;
        if (mode == "all") return (true, null);
        string? title;
        string detail;
        switch (tool)
        {
            case "Bash":
            case "PowerShell":
            {
                var command = Str(input, "command") ?? "";
                if (command.Trim().Length == 0) return (false, "No command given.");
                // Claude Code's Bash tool: Git Bash paths (/c/Users/…, /tmp) checked as the Windows places they are
                var judged = tool == "Bash" ? CommandRisk.BashToWindows(command) : command;
                if (BuiltinSession.IsReadOnly(judged, p.Cwd, p.Readable)) return (true, null);
                var risks = mode == "auto" ? CommandRisk.Reasons(judged, p.Cwd, p.Editable, BuiltinSession.OwnFiles(), p.Readable) : new List<string>();
                // what decides the agent's own permissions is never changed by it, whatever a card would say (owner's choice)
                if (risks.Contains(CommandRisk.OwnText)) return (false, ProtectedText);
                if (mode == "auto" && risks.Count == 0) return (true, null);
                title = risks.Count > 0 ? "Check this command first: it " + string.Join("; ", risks) + "." : "Run this command?";
                detail = command;
                break;
            }
            case "Edit":
            case "Write":
            case "MultiEdit":
            case "NotebookEdit":
            {
                var raw = Str(input, "file_path") ?? Str(input, "notebook_path") ?? "";
                var full = BuiltinSession.Full(Path.IsPathRooted(raw) ? raw : Path.Combine(p.Cwd, raw));
                if (BuiltinSession.Protected(full) || BuiltinSession.Under(full, BuiltinSession.OwnFiles().Select(BuiltinSession.Full)))
                    return (false, $"{full} is protected: git's internal files and Computah's own settings and data can't be changed by the agent.");
                if (BuiltinSession.Under(full, p.Editable)) return (true, null);
                title = "Change a file outside the folders you shared?";
                detail = full;
                break;
            }
            case "Read":
            case "Glob":
            case "Grep":
            case "LS":
            {
                var raw = Str(input, "file_path") ?? Str(input, "path") ?? "";
                if (raw.Length == 0) return (true, null);
                var full = BuiltinSession.Full(Path.IsPathRooted(raw) ? raw : Path.Combine(p.Cwd, raw));
                if (BuiltinSession.Under(full, p.Readable)) return (true, null);
                title = "Read outside the folders you shared?";
                detail = full;
                break;
            }
            case "WebFetch":
            case "WebSearch":
                // reading the web: in auto mode like a plain curl download (owner's choice); asks in ask mode
                if (mode == "auto") return (true, null);
                title = $"Let the agent use {tool}?";
                detail = input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();
                break;
            default:
            {
                // web requests, MCP tools and anything new: the person decides
                var text = input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText();
                title = $"Let the agent use {tool}?";
                detail = text.Length > 600 ? text[..600] + "…" : text;
                break;
            }
        }
        if (away?.Invoke(detail) is { } a) return (false, "Not run: " + a);
        var ok = approve != null && await approve(title, detail);
        return ok ? (true, null) : (false, Refused);
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
