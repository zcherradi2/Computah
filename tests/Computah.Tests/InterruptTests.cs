using Assist;
using Xunit;

namespace Computah.Tests;

public class InterruptTests
{
    [Fact]
    public void The_agent_is_told_it_was_interrupted_and_what_comes_first()
    {
        var m = BubbleWindow.InterruptMessage("use port 8080 instead", new List<string> { "also add a README" }, stopped: true, fromTelegram: true);
        Assert.Contains("INTERRUPTED", m);
        Assert.Contains("tools that already ran did run", m);
        Assert.Contains("use port 8080 instead", m);
        Assert.Contains("also add a README", m);           // what was waiting goes along
        Assert.Contains("phone", m);
        Assert.True(m.IndexOf("use port 8080") < m.IndexOf("also add a README")); // the interrupt first
    }

    [Fact]
    public void Not_busy_means_no_interrupted_wording()
    {
        var m = BubbleWindow.InterruptMessage("hello", new List<string>(), stopped: false, fromTelegram: false);
        Assert.DoesNotContain("INTERRUPTED", m);
        Assert.DoesNotContain("phone", m);
    }

    [Theory]
    [InlineData("Excuse me Computah, use port 8080 instead.", true, "use port 8080 instead")]
    [InlineData("excuse me computer stop the build", true, "stop the build")]
    [InlineData("Excuse me, Computa. Wait.", true, "Wait")]
    [InlineData("execuse me computah", true, "")]
    [InlineData("OK, and excuse me Computah, the tests are in /tests", true, "OK, and  the tests are in /tests")]
    [InlineData("excuse me, could you add a README", false, "excuse me, could you add a README")]
    [InlineData("my computer is slow", false, "my computer is slow")]
    public void Excuse_me_Computah_is_an_interrupt(string said, bool interrupt, string rest)
    {
        Assert.Equal(interrupt, TelegramVoice.IsInterrupt(said, out var r));
        Assert.Equal(rest, r);
    }
}
