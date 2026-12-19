using System.Reflection;
using Assist;
using Xunit;

namespace Computah.Tests;

/// branchingContext with the built-in agent on the Anthropic API (short Haiku turns; COMPUTAH_LIVE=1 and a key only):
/// its replies end with a summary, a request that doesn't depend on the branch merges it before it goes, and what the
/// branch knew is still there afterwards.
public class BranchContextBuiltinLive
{
    [Fact]
    public async Task The_built_in_agent_merges_a_finished_branch_and_still_knows_what_it_said()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var agent = Agents.All().First(a => a.BuiltIn && a.ProviderId == "anthropic");
        if (BuiltinProviders.Key(agent.Provider) == null) return;
        var s = new Settings { ContextBranches = true };
        s.Models[agent.Id] = "claude-haiku-5-5";
        using var session = new BuiltinSession(s, agent, null, new List<string>());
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
            Assert.True(await turnDone.WaitAsync(TimeSpan.FromSeconds(120)), "no answer to: " + words);
            Assert.Null(error);
            lock (text) return text.ToString();
        }
        var history = (List<BuiltinSession.Turn>)typeof(BuiltinSession).GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

        // a key that doesn't work: nothing to measure here
        lock (text) text.Clear();
        session.NextRequest = "The code word is PLUM-417. Reply with just OK.";
        session.Send(new List<object> { new { type = "text", text = "The code word is PLUM-417. Reply with just OK." } });
        Assert.True(await turnDone.WaitAsync(TimeSpan.FromSeconds(120)));
        if (error?.Contains("needs a working") == true) return;
        Assert.Null(error);
        string first; lock (text) first = text.ToString();
        Assert.Contains("<turn-summary>", first);   // (the chat hides it: the session's raw text has it)
        var second = await Ask("Unrelated: what is 12 times 12? Just the number.");
        Assert.Equal(1, judged);
        Assert.Contains("144", second);
        var merged = history.SelectMany(t => t.Blocks).FirstOrDefault(b => b.Text?.StartsWith("[merged branch: turns 1-1]") == true)?.Text;
        Assert.NotNull(merged);
        Assert.DoesNotContain(history.SelectMany(t => t.Blocks), b => b.Text?.StartsWith("OK") == true);   // the old reply itself is gone
        var third = await Ask("What was the code word I gave you? Answer from memory.");
        Assert.Contains("PLUM-417", third);
    }
}
