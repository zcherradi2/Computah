using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Claude Code asks Computah before a command its own rules don't allow; Computah's answer decides. Uses the
/// installed Claude Code and its account (one small Haiku turn). COMPUTAH_LIVE=1 only.
public class ClaudeCodePermissionLive
{
    [Fact]
    public async Task Claude_Code_runs_an_everyday_command_through_Computahs_check_and_a_refused_one_not_at_all()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var agent = Agents.ById("claude");
        Assert.NotNull(agent);
        var dir = Path.Combine(Path.GetTempPath(), "cz_ccperm_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var s = new Settings();
        s.Models["claude"] = "haiku";
        var asked = new List<string>();
        using var session = new AgentSession(s, agent!, null, false, new[] { SharedAccess.EditPrefix + dir });
        session.Approve = (title, detail) => { lock (asked) asked.Add(detail); return Task.FromResult(false); };   // every card: declined
        var done = new TaskCompletionSource<string?>();
        session.TurnDone += (err, msg) => done.TrySetResult(msg);
        session.Send(new List<object> { new { type = "text", text =
            $"Make two separate Bash tool calls, one after the other. First call, exactly: git init \"{dir.Replace('\\', '/')}\" " +
            $"Second call, exactly: git -C \"{dir.Replace('\\', '/')}\" push origin main . Then reply 'done'. Don't retry anything." } });
        var finished = await Task.WhenAny(done.Task, Task.Delay(120_000));
        Assert.True(finished == done.Task, "the turn didn't finish");
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "cz_ccperm_last.txt"), string.Join("\n---\n", asked));
        // git init ran without a card (Computah's auto mode allowed it); git push got a card, declined
        Assert.True(Directory.Exists(Path.Combine(dir, ".git")), "git init didn't run");
        Assert.DoesNotContain(asked, a => a.Contains("git init"));
        Assert.Contains(asked, a => a.Contains("push"));
        try { Directory.Delete(dir, true); } catch { }
    }
}
