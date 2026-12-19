using Assist;
using Xunit;
using R = Assist.BubbleWindow.VoiceRoute;

namespace Computah.Tests;

/// Steering by voice and honest endings: where a transcript goes, and how a stopped or capped loop is told.
public class SteerTests
{
    [Theory]
    [InlineData(true, true, false, true, false, false, R.Steer)]            // hold to talk with a capture while it writes: cut and send now
    [InlineData(true, false, false, false, false, false, R.SendWithCapture)]
    [InlineData(true, false, true, true, false, false, R.SendWithCapture)] // actions running: the hotkey stops them, it goes right after
    [InlineData(true, true, false, true, true, false, R.SendWithCapture)]  // on a shift: no cutting
    [InlineData(false, false, false, false, false, false, R.Send)]
    [InlineData(false, true, false, true, false, false, R.Park)]            // the mic button while it writes: waits in the box
    [InlineData(false, true, false, true, false, true, R.Interrupt)]        // "excuse me Computah"
    [InlineData(true, true, false, true, false, true, R.Steer)]          // "excuse me" with a fresh capture: the screen goes along
    [InlineData(false, false, false, false, false, true, R.Send)]            // not working: an ordinary message
    public void A_transcript_goes_where_it_should(bool capture, bool replying, bool acting, bool working, bool shift, bool excuse, R want) =>
        Assert.Equal(want, BubbleWindow.RouteVoice(capture, replying, acting, working, shift, excuse));

    [Fact]
    public void The_end_of_a_loop_says_done_or_the_failed_check_and_never_pauses_on_a_count()
    {
        Assert.Equal("Done.", BubbleWindow.EndNote(true, 10, null));   // no pause after 10 looks any more (owner, 2026-12-15)
        Assert.Equal("Done.", BubbleWindow.EndNote(true, 500, null));
        Assert.Equal("Done.", BubbleWindow.EndNote(true, 3, null));
        Assert.Equal("Done.", BubbleWindow.EndNote(false, 12, null));
        Assert.Equal("Check failed: the dialog is still open", BubbleWindow.EndNote(true, 10, "the dialog is still open"));
    }

    [Fact]
    public void Carry_on_is_offered_only_when_the_person_did_not_stop_it()
    {
        Assert.True(BubbleWindow.ContinueOffered(stopRequested: false, talkStop: false));
        Assert.False(BubbleWindow.ContinueOffered(stopRequested: true, talkStop: false));
        Assert.False(BubbleWindow.ContinueOffered(stopRequested: false, talkStop: true));
    }

    [Fact]
    public void A_process_that_refuses_queries_still_gets_its_name()
    {
        var old = PrivateApps.PathOf;
        try
        {
            PrivateApps.PathOf = _ => null;
            Assert.Equal(System.Diagnostics.Process.GetCurrentProcess().ProcessName, PrivateApps.NameOfForTest((uint)Environment.ProcessId));
        }
        finally { PrivateApps.PathOf = old; }
    }
}
