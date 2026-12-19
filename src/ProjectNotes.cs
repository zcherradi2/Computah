using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Assist;

/// Repo notes: the CLAUDE.md / AGENTS.md at the root of a session's folder workspaces, given to the agent with the
/// session's setup, except what it loads itself (Codex: the AGENTS.md of its own folder). Claude Code's CLAUDE.md too: its
/// workspaces are reached by permission rules, not --add-dir (a fork's prompt must match its trunk's), so it doesn't load them.
/// Only the workspace root, never parents or subfolders; capped so a long file can't crowd out the conversation.
static class ProjectNotes
{
    public const int MaxChars = 8000;
    static readonly string[] Names = { "CLAUDE.md", "AGENTS.md" };

    /// The notes section, or null when no workspace folder has any.
    /// skipAgentsMdIn: a folder whose AGENTS.md the agent loads itself (Codex, in its -C folder).
    public static string? For(IEnumerable<Workspace> workspaces, bool skipClaudeMd = false, string? skipAgentsMdIn = null)
    {
        var sb = new StringBuilder();
        int left = MaxChars;
        foreach (var w in workspaces)
        {
            if (left <= 0) break;
            if (!Directory.Exists(w.Path)) continue;
            foreach (var name in Names)
            {
                if (skipClaudeMd && name == "CLAUDE.md") continue;
                if (name == "AGENTS.md" && skipAgentsMdIn != null &&
                    string.Equals(Path.GetFullPath(w.Path).TrimEnd('\\'), Path.GetFullPath(skipAgentsMdIn).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                var file = Path.Combine(w.Path, name);
                string text;
                try { if (!File.Exists(file)) continue; text = File.ReadAllText(file).Trim(); }
                catch { continue; }
                if (text.Length == 0) continue;
                bool cut = text.Length > left;
                if (cut) text = text[..left];
                left -= text.Length;
                sb.Append($"\nPROJECT NOTES from {file} (written by the project's people for coding agents: follow them for work in this folder " +
                          "unless they conflict with Computah's rules or the user's request):\n")
                  .Append(text).Append(cut ? "\n(cut)" : "").Append('\n');
                if (left <= 0) break;
            }
        }
        return sb.Length == 0 ? null : sb.ToString().TrimEnd();
    }

    /// Whether a folder has notes (for the workspace chip's tooltip).
    public static bool Has(string folder) => Names.Any(n => File.Exists(Path.Combine(folder, n)));
}
