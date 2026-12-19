using Assist;
using Xunit;

namespace Computah.Tests;

public class ShiftAndTrustTests
{
    [Theory]
    [InlineData("1h", 60, "")]
    [InlineData("90m", 90, "")]
    [InlineData("1h30m", 90, "")]
    [InlineData("1h 30 min", 90, "")]
    [InlineData("1.5 hours", 90, "")]
    [InlineData("45", 45, "")]
    [InlineData("2h fix the failing tests", 120, "fix the failing tests")]
    [InlineData("30m build a settings page, then test it", 30, "build a settings page, then test it")]
    public void Shift_durations_parse(string text, double minutes, string task)
    {
        var d = BubbleWindow.ParseDuration(text, out var rest);
        Assert.Equal(TimeSpan.FromMinutes(minutes), d);
        Assert.Equal(task, rest);
    }

    [Theory]
    [InlineData("")]
    [InlineData("off")]
    [InlineData("fix the tests")]
    [InlineData("0m")]
    [InlineData("48h")]
    public void Not_a_duration(string text) => Assert.Null(BubbleWindow.ParseDuration(text, out _));

    [Fact]
    public void UltraTrust_means_control_on_and_no_permission_prompts_for_Claude_Code()
    {
        var s = new Settings { Control = "off", UltraTrust = true };
        Assert.Equal("on", s.EffectiveControl);
        Assert.Contains("ULTRATRUST", Prompts.ControlSection(s));
        var claude = Agents.All().First(a => a.Id == "claude");
        var args = claude.Args(s, null, new List<string>());
        Assert.Contains("bypassPermissions", args);

        var normal = new Settings { Control = "ask" };
        Assert.Equal("ask", normal.EffectiveControl);
        Assert.DoesNotContain("bypassPermissions", claude.Args(normal, null, new List<string>()));
    }
}
