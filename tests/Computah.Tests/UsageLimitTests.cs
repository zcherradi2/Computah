using Assist;
using Xunit;

namespace Computah.Tests;

public class UsageLimitTests
{
    static readonly DateTime Now = new(2026, 11, 22, 1, 40, 0);

    [Fact]
    public void Codex_usage_limit_message_gives_the_reset_time()
    {
        var at = UsageLimit.ResumeAt("You've hit your usage limit. Upgrade to Plus to continue using Codex (https://chatgpt.com/explore/plus), " +
                                     "or try again at Dec 21st, 2026 7:38 PM.", Now);
        Assert.Equal(new DateTime(2026, 12, 21, 19, 38, 0), at);
    }

    [Theory]
    [InlineData("Rate limit exceeded. Please try again in 3 hours.", 180)]
    [InlineData("429 Too Many Requests: retry in 45 seconds", 0.75)]
    [InlineData("quota exceeded, resets in 2 days", 2880)]
    public void Relative_reset_times(string msg, double minutes) =>
        Assert.Equal(Now.AddMinutes(minutes), UsageLimit.ResumeAt(msg, Now));

    [Fact]
    public void A_limit_without_a_time_waits_half_an_hour() =>
        Assert.Equal(Now.AddMinutes(30), UsageLimit.ResumeAt("usage limit reached", Now));

    [Fact]
    public void A_time_of_day_alone_is_the_next_one() =>
        Assert.Equal(new DateTime(2026, 11, 22, 19, 38, 0), UsageLimit.ResumeAt("You've hit your usage limit, try again at 7:38 PM.", Now));

    [Theory]
    [InlineData("Lost connection to Codex: pipe closed")]
    [InlineData("Claude API error: overloaded")]
    [InlineData(null)]
    public void Other_errors_are_not_limits(string? msg) => Assert.Null(UsageLimit.ResumeAt(msg, Now));
}

public class HandoverTests
{
    [Fact]
    public void The_new_agent_gets_the_conversation_so_far()
    {
        var h = new List<Turn> { new(true, "create a youtube channel", null), new(false, "Setup pack is ready in C:/x", null), new(true, "", "Computah: screen") };
        var note = BubbleWindow.HandoverNote("Codex", h);
        Assert.Contains("taking over this conversation from another agent (Codex)", note);
        Assert.Contains("USER: create a youtube channel", note);
        Assert.Contains("CODEX: Setup pack is ready", note);
        Assert.Contains("check the current state", note);
    }

    [Fact]
    public void Long_conversations_keep_the_last_turns_shortened()
    {
        var h = Enumerable.Range(0, 60).Select(i => new Turn(i % 2 == 0, $"turn {i} " + new string('x', 3000), null)).ToList();
        var note = BubbleWindow.HandoverNote("Codex", h);
        Assert.DoesNotContain("turn 0 ", note);
        Assert.Contains("turn 59 ", note);
        Assert.Contains("earlier turns left out", note);
        Assert.Contains("[…]", note);
    }
}
