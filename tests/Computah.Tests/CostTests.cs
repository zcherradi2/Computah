using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assist;
using Xunit;

namespace Computah.Tests;

/// What keeps a conversation from costing more than it needs to.
public class CostTests
{
    static readonly TimeSpan Hour = TimeSpan.FromMinutes(61), Minutes = TimeSpan.FromMinutes(20);

    [Fact]
    public void A_canvas_message_to_a_big_cold_conversation_starts_it_over()
    {
        Assert.True(BubbleWindow.CanvasColdRestart(300_000, Hour, true, false, "claude"));
        Assert.True(BubbleWindow.CanvasColdRestart(60_000, Hour, true, false, "claude"));
    }

    [Theory]
    [InlineData(300_000, 20, true, false, "claude")]    // its cache is still there: reading it is cheap
    [InlineData(40_000, 61, true, false, "claude")]     // small: written again for little
    [InlineData(0, 61, true, false, "claude")]          // size unknown
    [InlineData(300_000, 61, false, false, "claude")]   // nothing to start over from
    [InlineData(300_000, 61, true, true, "claude")]     // a turn or a shift is running
    [InlineData(300_000, 61, true, false, "codex")]     // Codex keeps its own context (never compacted here)
    public void Otherwise_it_goes_on(long tokens, int idleMinutes, bool has, bool busy, string agent) =>
        Assert.False(BubbleWindow.CanvasColdRestart(tokens, TimeSpan.FromMinutes(idleMinutes), has, busy, agent));

    [Fact]
    public void The_chat_the_trunk_and_its_branches_share_one_command_line_but_the_resume_and_the_rules()
    {
        var s = new Settings();
        var dir = Path.Combine(Path.GetTempPath(), "cz-shared-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        try
        {
            var claude = Agents.All().First(a => a.Id == "claude");
            var chat = claude.Args(s, null, new[] { dir });                                       // the person's chat, a folder shared
            var trunk = Agents.ClaudeArgs(s, null, Array.Empty<string>(), new[] { @"C:\s" });
            var fork = Agents.ClaudeArgs(s, "trunk-id", Array.Empty<string>(), new[] { @"C:\img", @"C:\s" }, fork: true);
            var follow = Agents.ClaudeArgs(s, "branch-id", Array.Empty<string>(), new[] { @"C:\img", @"C:\s" });
            // what's in the prompt (the model, the instructions, the tools, the environment note: the cached prefix)
            // is the same for all: only the resume and the permission rules differ
            static List<string> Prompt(List<string> a)
            {
                var r = new List<string>(); var skip = false;
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] == "--resume") { i++; continue; }
                    if (a[i] == "--fork-session") continue;
                    if (a[i] == "--settings") { i++; continue; }   // its deny rules: per session, not in the prompt
                    if (a[i].StartsWith("--")) skip = a[i] is "--allowedTools" or "--disallowedTools";
                    if (!skip || a[i].StartsWith("--")) r.Add(a[i]);
                }
                return r;
            }
            Assert.Equal(Prompt(trunk), Prompt(chat));
            Assert.Equal(Prompt(trunk), Prompt(fork));
            Assert.Equal(Prompt(trunk), Prompt(follow));
            // the instructions in a file (on the command line they took ~24k of Windows' 32,767 characters: a session's
            // rules on top and Claude Code couldn't start), the same file for the same text
            var promptAt = trunk.IndexOf("--append-system-prompt-file");
            Assert.True(promptAt >= 0);
            Assert.Equal(Agents.ClaudePrompt(s), File.ReadAllText(trunk[promptAt + 1]));
            Assert.Equal(trunk[promptAt + 1], chat[chat.IndexOf("--append-system-prompt-file") + 1]);
            Assert.True(string.Join(" ", chat).Length < 8000, $"the command line stays short ({string.Join(" ", chat).Length})");
            Assert.Contains("--permission-prompt-tool", trunk);   // the chat's: Computah decides (a branch on its own refuses)
            Assert.Equal(new[] { "--resume", "trunk-id", "--fork-session" }, fork.Skip(fork.IndexOf("--resume")).Take(3));
            Assert.DoesNotContain("--fork-session", follow);
            Assert.DoesNotContain("--resume", trunk);
            // a shared folder is reached by rule, never --add-dir (it would be written in the prompt's environment note)
            Assert.DoesNotContain("--add-dir", chat);
            Assert.Contains($"Read({dir.Replace(Path.DirectorySeparatorChar, '/')}/**)", chat);
            // edits only where it's allowed: the branch's folder and the session's
            Assert.Contains("Edit(C:/img/**)", fork); Assert.Contains("Write(C:/s/**)", fork);
            Assert.DoesNotContain("Edit(C:/img/**)", trunk);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(37_000, 5, false)]     // it starts at ~35k (the trunk): the follow-up continues the branch
    [InlineData(66_000, 5, true)]      // grown by 30k+: it merges, a new one forks
    [InlineData(37_000, 56, true)]     // its cache gone: it merges, a new one forks
    public void A_canvas_branch_merges_when_grown_or_cold(long context, int idleMinutes, bool merge) =>
        Assert.Equal(merge, CanvasBranch.MergeDue(34_000, context, TimeSpan.FromMinutes(idleMinutes)));

    [Fact]
    public void A_canvas_branchs_looks_are_found_and_taken_out_of_its_reply()
    {
        var r = "<canvas-style canvas=\"app-x\">[data-cz-src=\"a.html:3\"]{color:red}</canvas-style>Made the title red.";
        Assert.Equal(new[] { "[data-cz-src=\"a.html:3\"]{color:red}" }, CanvasBranch.Styles(r));
        Assert.Equal("Made the title red.", CanvasBranch.Untagged(r));
        Assert.Equal(new[] { "" }, CanvasBranch.Styles("<canvas-style canvas=\"app-x\"></canvas-style>Taken back."));
        Assert.Equal(new[] { "" }, CanvasBranch.Styles("<canvas-style canvas=\"app-x\"/>Taken back."));
    }

    [Fact]
    public void A_sessions_context_folder()
    {
        var c = SessionContext.For("t" + Guid.NewGuid().ToString("N")[..8], "Volta");
        Assert.True(File.Exists(c.IndexPath));
        Assert.Equal("", c.Rules());   // the placeholder isn't a rule
        Assert.DoesNotContain("standing rules", c.TrunkStart());
        File.WriteAllText(c.IndexPath, File.ReadAllText(c.IndexPath).Replace("(The user's rules for every branch of this session, word for word. Edit them here.)", "- Never push without asking."));
        Assert.Equal("- Never push without asking.", c.Rules());
        Assert.Contains("- Never push without asking.", c.TrunkStart());
        var d1 = c.NewBranchDir("canvas Volta ERP!"); var d2 = c.NewBranchDir("canvas Volta ERP!");
        Assert.NotEqual(d1, d2);
        Assert.Matches(@"\d{4}-\d\d-\d\d-\d{4}-canvas-volta-erp(-2)?$", Path.GetFileName(d2));
        Assert.Equal("Added the line under the title", SessionContext.FirstLine("# Added the line under the title\n\nGoal: …"));
    }

    [Fact]
    public void A_branchs_transcript_starts_at_its_own_first_message()
    {
        var f = Path.Combine(Path.GetTempPath(), "cz-tr-" + Guid.NewGuid().ToString("N")[..6] + ".jsonl");
        string L(string type, object content, string uuid) => System.Text.Json.JsonSerializer.Serialize(new { type, uuid, message = new { role = type, content } });
        File.WriteAllLines(f, new[]
        {
            L("user", "[Computah] This is the trunk… Reply only: ready.", "1"),
            L("assistant", new object[] { new { type = "text", text = "ready" } }, "2"),
            L("user", new object[] { new { type = "text", text = "[Computah branch: the app canvas \"V\" (c1)] Make the title red." } }, "3"),
            L("assistant", new object[] { new { type = "tool_use", id = "t1", name = "Edit", input = new { file_path = "a.html" } } }, "4"),
            L("user", new object[] { new { type = "tool_result", tool_use_id = "t1", content = "The file a.html has been updated." } }, "5"),
            L("assistant", new object[] { new { type = "text", text = "Made it red." } }, "6"),
            L("assistant", new object[] { new { type = "text", text = "Made it red." } }, "6"),   // (a repeated line)
        });
        var md = SessionContext.Transcript(f, "canvas \"V\"");
        File.Delete(f);
        Assert.DoesNotContain("trunk", md);
        Assert.Contains("## 1. Request", md);
        Assert.Contains("→ Edit {\"file_path\":\"a.html\"}", md);
        Assert.Contains("## 3. Tool results", md);
        Assert.Contains("## 4. Agent\n\nMade it red.", md);
        Assert.DoesNotContain("## 5.", md);
    }

    [Fact]
    public void Claude_Code_isnt_sent_the_instructions_again_on_resume()
    {
        // the instructions are restated as a message only for an agent without a system-prompt flag
        var src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "src", "AgentSession.cs"));
        var at = src.IndexOf("public AgentSession(", StringComparison.Ordinal);
        var ctor = src[at..src.IndexOf("Agents.Launcher(", at, StringComparison.Ordinal)];
        Assert.Contains("!agent.SupportsSystemPromptFlag &&", ctor);
        Assert.DoesNotContain("else if (resumeId != null)", ctor);
    }
    [Fact]
    public void A_session_never_reaches_another_sessions_folder()
    {
        var mine = SessionContext.For("own" + Guid.NewGuid().ToString("N")[..6], "Mine");
        var other = SessionContext.For("other" + Guid.NewGuid().ToString("N")[..6], "Other");
        string Json(string path) => System.Text.Json.JsonSerializer.Serialize(new { file_path = path });
        // its own folder: yes; another's, the folder of all of them, Claude Code's transcripts of them: no
        Assert.False(SessionContext.OtherSession(Json(Path.Combine(mine.Dir, "branches", "x", "transcript.md")), mine.Id));
        Assert.True(SessionContext.OtherSession(Json(Path.Combine(other.Dir, "INDEX.md")), mine.Id));
        Assert.True(SessionContext.OtherSession(Json(SessionContext.Root), mine.Id));
        Assert.True(SessionContext.OtherSession(Json(Path.Combine(SessionContext.Root, "*", "INDEX.md")), mine.Id));
        Assert.True(SessionContext.OtherSession(Json(Path.Combine(SessionContext.ClaudeProjectDir(), "abc.jsonl")), mine.Id));
        // a command, Windows or Git Bash paths, any case
        var r = SessionContext.Root.Replace(Path.DirectorySeparatorChar, '/');
        Assert.True(SessionContext.OtherSession($"cat \"{other.Dir.ToUpperInvariant()}{Path.DirectorySeparatorChar}INDEX.md\"", mine.Id));
        Assert.True(SessionContext.OtherSession($"grep -r x /{char.ToLowerInvariant(r[0])}{r[2..]}/{other.Id}/", mine.Id));
        Assert.True(SessionContext.OtherSession($"ls {r}", mine.Id));
        // no session: none of them
        Assert.True(SessionContext.OtherSession(Json(Path.Combine(mine.Dir, "INDEX.md")), null));
        // anything else is left to the usual rules
        Assert.False(SessionContext.OtherSession(Json(Path.Combine("C:" + Path.DirectorySeparatorChar, "work", "app", "src", "main.ts")), mine.Id));
        Assert.False(SessionContext.OtherSession("npm run build", mine.Id));
    }

    [Fact]
    public void Claude_Codes_own_deny_rules_cover_the_other_sessions_even_at_full_trust()
    {
        var mine = SessionContext.For("own" + Guid.NewGuid().ToString("N")[..6], "Mine");
        var other = SessionContext.For("other" + Guid.NewGuid().ToString("N")[..6], "Other");
        var deny = File.ReadAllText(SessionContext.DenyFile(mine.Id));
        string G(string d) => d.Replace(Path.DirectorySeparatorChar, '/') + "/**";
        Assert.Contains($"Read({G(other.Dir)})", deny);
        Assert.Contains($"Edit({G(other.Dir)})", deny);
        Assert.DoesNotContain($"({G(mine.Dir)})", deny);
        Assert.Contains($"Read({G(SessionContext.ClaudeProjectDir())})", deny);
        // on every Claude Code start, in a file (the list grows with the sessions)
        var a = Agents.ClaudeArgs(new Settings { UltraTrust = true }, null, Array.Empty<string>(), session: mine.Id);
        Assert.Equal(SessionContext.DenyFile(mine.Id), a[a.IndexOf("--settings") + 1]);
    }

    [Fact]
    public void Running_branches_are_listed_in_the_index_until_they_merge()
    {
        var ctx = SessionContext.For("run" + Guid.NewGuid().ToString("N")[..6], "Running");
        ctx.SetRunning("branches/a-chat", "- the session's chat · last turn 10:00 · branches/a-chat/");
        ctx.SetRunning("branches/b-canvas", "- canvas \"X\" · last turn 10:01 · branches/b-canvas/");
        ctx.SetRunning("branches/a-chat", "- the session's chat · last turn 10:05 · branches/a-chat/");   // a later turn: one line, updated
        var t = File.ReadAllText(ctx.IndexPath);
        var running = t[t.IndexOf("## Running now")..t.IndexOf("## Branches merged")];
        Assert.Single(running.Split('\n'), l => l.Contains("branches/a-chat/"));
        Assert.Contains("last turn 10:05", running);
        Assert.Contains("branches/b-canvas/", running);
        ctx.SetRunning("branches/a-chat", null);   // merged
        t = File.ReadAllText(ctx.IndexPath);
        Assert.DoesNotContain("branches/a-chat/", t);
        Assert.Contains("branches/b-canvas/", t);
        Assert.True(t.IndexOf("## Running now") < t.IndexOf("## Branches merged"));
        // an INDEX.md from before gets the section, before the merged list
        File.WriteAllText(ctx.IndexPath, "# Session\n\n## Standing rules\n\nx\n\n## Branches merged (oldest first)\n\n- old · branches/old/\n");
        ctx.SetRunning("branches/c", "- canvas \"Y\" · last turn 11:00 · branches/c/");
        t = File.ReadAllText(ctx.IndexPath);
        Assert.True(t.IndexOf("branches/c/") < t.IndexOf("## Branches merged") && t.IndexOf("branches/c/") > t.IndexOf("## Running now"));
        Assert.EndsWith("- old · branches/old/\n", t);
    }

    [Fact]
    public void Sessions_share_a_root_only_when_what_they_start_with_is_the_same()
    {
        var s = new Settings();
        Assert.Equal(SessionContext.RootKey(s), SessionContext.RootKey(new Settings()));
        var other = new Settings(); other.Models["claude"] = "opus";
        Assert.NotEqual(SessionContext.RootKey(s), SessionContext.RootKey(other));
    }
}
