using Assist;
using Xunit;

namespace Computah.Tests;

/// Tripwires with a plan (then="…"): only a real change wakes the agent, with what it planned; expiry, a closed window
/// and failures only tell the person. The wake is a ScheduledMessage of kind "tripwire" (kept with the session).
[Collection("tripwires")]
public class TripwireWakeTests
{
    static Tripwires.Wire Wire(bool changed, string then) => new() { Id = 7, Title = "Export", Order = "tell me when the export is done", Then = then, Changed = changed };

    [Fact]
    public void A_real_change_with_a_plan_wakes_the_agent_with_it()
    {
        var text = Tripwires.WakeText(Wire(true, "upload out.mp4 to the drive"));
        Assert.NotNull(text);
        Assert.StartsWith("[Computah] Your tripwire #7 fired", text);
        Assert.Contains("You planned: upload out.mp4 to the drive", text);
        Assert.Contains("confirm it really happened", text);
    }

    [Fact]
    public void No_plan_or_no_real_change_wakes_nobody()
    {
        Assert.Null(Tripwires.WakeText(Wire(true, "")));
        Assert.Null(Tripwires.WakeText(Wire(false, "upload it")));
    }

    [Fact]
    public async Task Only_the_change_branch_sets_Changed()
    {
        var old = Tripwires.GrabImpl;
        try
        {
            Tripwires.Reset();
            var frames = new Queue<System.Drawing.Bitmap>();
            System.Drawing.Bitmap F(bool dot)
            {
                var b = new System.Drawing.Bitmap(80, 80);
                using var g = System.Drawing.Graphics.FromImage(b);
                g.Clear(System.Drawing.Color.White);
                g.FillRectangle(System.Drawing.Brushes.SteelBlue, 0, 0, 80, 4);
                if (dot) g.FillRectangle(System.Drawing.Brushes.Black, 22, 12, 6, 6);
                return b;
            }
            Tripwires.GrabImpl = (_, _) => (F(true), null);
            var fired = new List<Tripwires.Wire>();
            var live = Tripwires.AddForTest(new Tripwires.Wire { Id = 9001, Window = Native.GetShellWindow(), Title = "A", Order = "o", Then = "go",
                Expires = DateTime.Now.AddHours(1), Baseline = F(false), Notify = (w, _) => fired.Add(w) });
            var old2 = Tripwires.AddForTest(new Tripwires.Wire { Id = 9002, Window = Native.GetShellWindow(), Title = "B", Order = "o", Then = "go",
                Expires = DateTime.Now.AddSeconds(-1), Baseline = F(false), Notify = (w, _) => fired.Add(w) });
            await Tripwires.TickAsync();
            await Tripwires.TickAsync();
            Assert.Equal(2, fired.Count);
            Assert.True(fired.Single(w => w.Id == 9001).Changed);
            Assert.False(fired.Single(w => w.Id == 9002).Changed);
            Assert.NotNull(Tripwires.WakeText(live));
            Assert.Null(Tripwires.WakeText(old2));
        }
        finally { Tripwires.GrabImpl = old; Tripwires.Reset(); }
    }

    [Fact]
    public void A_wake_message_keeps_its_kind_through_json()
    {
        var list = new List<ScheduledMessage> { new() { At = DateTime.Now, Text = "x", Kind = "tripwire" }, new() { Text = "typed" } };
        var back = System.Text.Json.JsonSerializer.Deserialize<List<ScheduledMessage>>(System.Text.Json.JsonSerializer.Serialize(list))!;
        Assert.Equal("tripwire", back[0].Kind);
        Assert.Null(back[1].Kind);
    }
}
