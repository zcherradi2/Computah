using Assist;
using Xunit;

namespace Computah.Tests;

public class ShiftKeepsWorkingTests
{
    [Theory]
    [InlineData(1, 1)]        // it stopped to ask: answered at once
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 120)]
    [InlineData(5, 270)]
    [InlineData(7, 270)]      // under the prompt cache's 5 minutes while it may still find work
    [InlineData(8, 900)]      // a long idle stretch: slower, cheaper than nudging every 4.5 minutes
    [InlineData(40, 1800)]
    public void Idle_waits_grow_then_slow_down_when_long_idle(int idle, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), BubbleWindow.ShiftDelay(false, 0, idle));

    [Fact]
    public void Errors_retry_within_two_minutes() =>
        Assert.Equal(TimeSpan.FromMinutes(2), BubbleWindow.ShiftDelay(true, 30, 0));

    [Fact]
    public void Responsible_never_lets_the_shift_stop_and_names_new_work_when_idle()
    {
        var p = Responsible.BuildPrompt("make a mix", new List<string>(), new List<ResponsibleDecision>(), "Shift goal met.", "21:00", 30, idleTurns: 3);
        Assert.Contains("NEVER tell it to stop", p);
        Assert.Contains("CONCRETE next task", p);
        Assert.Contains("3 times in a row without doing any work", p);
        Assert.DoesNotContain("tell it to stop starting new work", p);
    }
}

[Collection("session store")]
public class ShiftPersistenceTests
{
    [Fact]
    public void A_running_shift_survives_a_save_and_reload()
    {
        var store = SessionStore.Load();
        var rec = store.Create("computah-deepseek");
        rec.History.Add(new Turn(true, "hi", null));
        var end = DateTime.Now.AddHours(7).AddMinutes(13);
        rec.Shift = new ShiftState { End = end, Minutes = 480, Goal = "mix the album", Remote = true, Held = { "command: git push" } };
        store.Save();

        var back = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).Shift!;
        Assert.Equal(end, back.End, TimeSpan.FromSeconds(1));
        Assert.Equal(480, back.Minutes);
        Assert.Equal("mix the album", back.Goal);
        Assert.True(back.Remote);
        Assert.Equal(new[] { "command: git push" }, back.Held);

        rec.Shift = null;
        store.Save();
        Assert.Null(SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).Shift);
    }
}

public class ResponsibleIsDecisiveTests
{
    [Fact]
    public void Responsible_says_yes_to_what_the_person_asked_for()
    {
        var p = Responsible.BuildPrompt("create a YouTube channel", new List<string> { "do everything in my name" },
                                        new List<ResponsibleDecision>(), "Should I accept the terms and continue?", "21:00", 60);
        Assert.Contains("the answer is YES", p);
        Assert.Contains("full authority", p);
        Assert.DoesNotContain("You can't grant permissions", p);
        Assert.Contains("never to idle", p);
    }
}
