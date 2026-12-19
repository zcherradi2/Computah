using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Words said while Claude Code works reach it between its steps, inside the same turn: Steer refuses before a tool
/// runs, takes them while one runs, and the turn ends once (no extra TurnDone). Uses the installed Claude Code and its
/// account (a short Haiku turn). COMPUTAH_LIVE=1 only.
public class SteerLive
{
    [Fact]
    public async Task Claude_Code_takes_words_between_its_steps_in_the_same_turn()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var agent = Agents.ById("claude");
        Assert.NotNull(agent);
        var s = new Settings();
        s.Models["claude"] = "haiku";
        using var session = new AgentSession(s, agent!, null, false, Array.Empty<string>());
        int turns = 0, tools = 0;
        var text = new System.Text.StringBuilder();
        var done = new TaskCompletionSource();
        session.Text += t => { lock (text) text.Append(t); };
        session.ToolUsed += (_, _) => Interlocked.Increment(ref tools);
        DateTime lastText = DateTime.MinValue, ended = DateTime.MinValue;
        session.Text += _ => lastText = DateTime.Now;
        session.TurnDone += (_, _) => { ended = DateTime.Now; Interlocked.Increment(ref turns); done.TrySetResult(); };
        session.Send(new List<object> { new { type = "text", text =
            "Run these three Bash commands one at a time, each as its own tool call: `sleep 5 && echo one`, then " +
            "`sleep 5 && echo two`, then `sleep 5 && echo three`. Say one short line after each." } });
        bool refusedBefore = session.Steer("too early");   // nothing running yet: it waits for a tool
        for (int i = 0; i < 300 && Volatile.Read(ref tools) == 0; i++) await Task.Delay(100);
        Assert.True(tools > 0, "no tool started");
        await Task.Delay(1500);   // the first command is running
        bool took = session.Steer(BubbleWindow.SteerHeader + "\nStop after the command that's running now, and say the word PINEAPPLE.");
        Assert.True(await Task.WhenAny(done.Task, Task.Delay(120_000)) == done.Task, "the turn didn't finish");
        await Task.Delay(3000);   // a second TurnDone would come here
        string all; lock (text) all = text.ToString();
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "cz_steer_last.txt"), $"refused {refusedBefore} took {took} turns {turns} tools {tools}\n{all}");
        Assert.False(refusedBefore);
        Assert.True(took);
        Assert.Equal(1, turns);
        Assert.Contains("PINEAPPLE", all, StringComparison.OrdinalIgnoreCase);
        Assert.True(tools < 3, $"it ran {tools} commands: it didn't stop when told");
        // the steer was taken in (its echo came before the end): the turn ends at once, no hold
        Assert.True((ended - lastText).TotalSeconds < 2, $"the turn ended {(ended - lastText).TotalSeconds:0.0} s after its last words");
    }

    [Fact]
    public async Task Two_steers_in_one_step_are_both_taken_in_one_turn()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var s = new Settings();
        s.Models["claude"] = "haiku";
        using var session = new AgentSession(s, Agents.ById("claude")!, null, false, Array.Empty<string>());
        int turns = 0, tools = 0;
        var text = new System.Text.StringBuilder();
        DateTime lastText = DateTime.MinValue, ended = DateTime.MinValue;
        session.Text += t => { lock (text) text.Append(t); lastText = DateTime.Now; };
        session.ToolUsed += (_, _) => Interlocked.Increment(ref tools);
        session.TurnDone += (_, _) => { ended = DateTime.Now; Interlocked.Increment(ref turns); };
        session.Send(new List<object> { new { type = "text", text = "Run `sleep 6 && echo one` with Bash. One short line after it." } });
        for (int i = 0; i < 300 && Volatile.Read(ref tools) == 0; i++) await Task.Delay(100);
        await Task.Delay(1500);
        Assert.True(session.Steer(BubbleWindow.SteerHeader + "\nAlso say the word APPLE."));
        Assert.True(session.Steer(BubbleWindow.SteerHeader + "\nAnd say the word BANANA too."));
        for (int i = 0; i < 400 && Volatile.Read(ref turns) == 0; i++) await Task.Delay(100);
        await Task.Delay(3000);
        string all; lock (text) all = text.ToString();
        Assert.Equal(1, turns);
        Assert.Contains("APPLE", all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BANANA", all, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(session.TakeUntaken());
        Assert.True((ended - lastText).TotalSeconds < 2, $"held {(ended - lastText).TotalSeconds:0.0} s");
    }

    [Fact]
    public async Task A_soft_cancel_while_it_only_writes_ends_the_turn_cleanly()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var s = new Settings();
        s.Models["claude"] = "haiku";
        using var session = new AgentSession(s, Agents.ById("claude")!, null, false, Array.Empty<string>());
        var ends = new List<(bool err, string? msg)>();
        int chars = 0;
        session.Text += t => Interlocked.Add(ref chars, t.Length);
        session.TurnDone += (e, m) => { lock (ends) ends.Add((e, m)); };
        session.Send(new List<object> { new { type = "text", text = "Without using any tools, write a 1500-word story about a lighthouse keeper." } });
        for (int i = 0; i < 300 && Volatile.Read(ref chars) < 200; i++) await Task.Delay(100);
        Assert.True(session.Cancel());
        for (int i = 0; i < 100; i++) { lock (ends) if (ends.Count > 0) break; await Task.Delay(100); }
        lock (ends) { Assert.Single(ends); Assert.False(ends[0].err, ends[0].msg); }
        Assert.True(chars < 6000, $"it wrote {chars} characters: it didn't stop");
    }

    [Fact]
    public async Task A_soft_cancel_stops_the_turn_and_the_agent_stays_ready()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var s = new Settings();
        s.Models["claude"] = "haiku";
        using var session = new AgentSession(s, Agents.ById("claude")!, null, false, Array.Empty<string>());
        var ends = new List<(bool err, string? msg)>();
        var text = new System.Text.StringBuilder();
        int tools = 0;
        session.Text += t => { lock (text) text.Append(t); };
        session.ToolUsed += (_, _) => Interlocked.Increment(ref tools);
        session.TurnDone += (e, m) => { lock (ends) ends.Add((e, m)); };
        session.Send(new List<object> { new { type = "text", text = "Run `sleep 30 && echo late` with Bash, then say done." } });
        for (int i = 0; i < 300 && Volatile.Read(ref tools) == 0; i++) await Task.Delay(100);
        await Task.Delay(1500);
        var asked = DateTime.Now;
        Assert.True(session.Cancel());
        for (int i = 0; i < 100; i++) { lock (ends) if (ends.Count > 0) break; await Task.Delay(100); }
        var took = DateTime.Now - asked;
        lock (ends) { Assert.Single(ends); Assert.False(ends[0].err, ends[0].msg); }   // ended, and not as an error
        Assert.True(took.TotalSeconds < 5, $"it took {took.TotalSeconds:0.0} s to stop");
        Assert.True(session.IsAlive);
        session.Send(new List<object> { new { type = "text", text = "Say the word KIWI and nothing else." } });
        for (int i = 0; i < 300; i++) { lock (ends) if (ends.Count > 1) break; await Task.Delay(100); }
        string all; lock (text) all = text.ToString();
        Assert.Contains("KIWI", all);
        Assert.DoesNotContain("late", all);
    }
}
