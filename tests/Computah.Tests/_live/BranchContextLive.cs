using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// branchingContext with the installed Claude Code (a few short Haiku turns; COMPUTAH_LIVE=1 only): a request that
/// doesn't depend on the open branch merges it before it goes. Claude Code is stopped, its transcript's branch becomes
/// one merged entry, and it's resumed on the same conversation: it answers, the old reply is gone from the transcript,
/// and what the branch's first request said is still known.
public class BranchContextLive
{
    [Fact]
    public async Task Claude_Code_merges_a_finished_branch_and_goes_on_in_the_same_conversation()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var s = new Settings { ContextBranches = true };
        s.Models["claude"] = "haiku";
        using var session = new AgentSession(s, Agents.ById("claude")!, null, false, Array.Empty<string>());
        var judged = 0;
        session.Judge = _ => { Interlocked.Increment(ref judged); return Task.FromResult<string?>("{\"cd\": 0, \"why\": \"new subtask\"}"); };
        var text = new System.Text.StringBuilder();
        var turnDone = new SemaphoreSlim(0);
        string? error = null;
        session.Text += t => { lock (text) text.Append(t); };
        session.TurnDone += (err, msg) => { if (err) error = msg; turnDone.Release(); };
        async Task<string> Ask(string words)
        {
            lock (text) text.Clear();
            session.NextRequest = words;
            session.Send(new List<object> { new { type = "text", text = words } });
            Assert.True(await turnDone.WaitAsync(TimeSpan.FromSeconds(180)), "no answer to: " + words);
            Assert.Null(error);
            lock (text) return text.ToString();
        }

        var first = await Ask("The code word is PLUM-417. Reply with just OK.");
        Assert.Contains("OK", first, StringComparison.OrdinalIgnoreCase);
        var sid = session.SessionId!;
        var transcript = SessionContext.TranscriptFile(sid)!;
        Assert.Contains("<turn-summary>", File.ReadAllText(transcript));   // it ended its reply with a summary

        var second = await Ask("Unrelated: what is 12 times 12? Just the number.");
        Assert.Equal(1, judged);
        Assert.Contains("144", second);
        // the merge happens after that turn (the request went at once): the turns before it, Claude Code restarted
        string after = "";
        for (int i = 0; i < 300 && !(after = File.ReadAllText(transcript)).Contains("[merged branch"); i++) await Task.Delay(100);
        Assert.Equal(sid, session.SessionId);   // the same conversation, resumed
        Assert.Contains("[merged branch: turns 1-1]", after);
        Assert.DoesNotContain("T1: (no summary)", after);   // the first reply's summary made it into the merge
        var merged = after.Split('\n').First(l => l.Contains("[merged branch"));
        Assert.Contains("PLUM-417", merged);   // the summary's highlight carries the fact

        var third = await Ask("What was the code word I gave you? Answer from memory, no tools.");
        Assert.Contains("PLUM-417", third);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "cz_branch_live.txt"), $"{first}\n---\n{second}\n---\n{third}\n---\n{after}");
    }
}
