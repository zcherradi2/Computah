using System;
using System.Collections.Generic;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The two cost leaks found in a test session that alone made 62% of all Computah cost (average context 501k per call):
/// every screenshot sent whole, and the whole conversation written to the cache again after each pause.
public class CostLeversTests
{
    static ActionRunner.Result R(bool force = false, bool asked = false, string? failed = null) =>
        new(true, null, new List<string>(), ForceLook: force, AskedForLook: asked, CheckFailed: failed);

    /// The agent wrote look force="true" in 215 of 216 calls: each sent a whole screenshot and its crop (~2.5k tokens)
    /// because force skipped the changes-only path. The agent's own force now gets the changes (every 4th whole);
    /// Computah's own stops (a dialog opened, the screen changed) and failed checks still get the whole screen.
    [Fact]
    public void The_agents_forced_look_gets_the_changes_only()
    {
        Assert.False(BubbleWindow.WholeShot(R(force: true, asked: true)));
        Assert.True(BubbleWindow.WholeShot(R(force: true, asked: false)));
        Assert.True(BubbleWindow.WholeShot(R(failed: "the dialog didn't open")));
        Assert.False(BubbleWindow.WholeShot(R()));
    }

    /// A message to a big conversation after its cache expired merges it first (summary from the text copy, no resume):
    /// 628k after 4.5 hours and 812k after a night were written to the cache again, each like 16 normal calls.
    [Fact]
    public void A_big_conversation_whose_cache_expired_merges_before_the_next_message()
    {
        var hour = TimeSpan.FromMinutes(60);
        Assert.True(BubbleWindow.ColdMergeDue(812_000, TimeSpan.FromHours(10), true, false, "claude"));
        Assert.True(BubbleWindow.ColdMergeDue(80_000, hour, true, false, "builtin"));
        Assert.False(BubbleWindow.ColdMergeDue(812_000, TimeSpan.FromMinutes(23), true, false, "claude"));   // still cached
        Assert.False(BubbleWindow.ColdMergeDue(20_000, hour, true, false, "claude"));                        // small: cheap to resume
        Assert.False(BubbleWindow.ColdMergeDue(812_000, hour, true, true, "claude"));                        // working
        Assert.False(BubbleWindow.ColdMergeDue(812_000, hour, true, false, "codex"));                        // compacts itself
        Assert.Equal("10 hours", BubbleWindow.Ago(TimeSpan.FromHours(10)));
        Assert.Equal("70 min", BubbleWindow.Ago(TimeSpan.FromMinutes(70)));
    }
}
