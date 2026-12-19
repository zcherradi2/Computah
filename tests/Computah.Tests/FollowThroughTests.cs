using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Follow-through: which replies carry on by themselves (they stop on an offer or a question to the person) and which
/// are finished. The examples are real replies that left the person to push it on.
public class FollowThroughTests
{
    [Theory]
    [InlineData("The page b1 is blank (about:blank). It has no button, and nothing on it can be clicked. Which page or URL did you want me to open?")]
    [InlineData("Facebook isn't the place for this, so I'm going with my own pick: Parasite (2019).\n\nI can search for where Parasite is streaming right now. Availability varies by country, so tell me yours if you want.")]
    [InlineData("I made the \"Se connecter\" button narrower, 70% of the form width. If you want a different width, tell me the percentage.")]
    [InlineData("Done: the list is sorted.\n\nWant me to also sort the archive?")]
    [InlineData("J'ai ouvert la page.\n\nSi tu veux, je peux aussi remplir le formulaire.")]
    [InlineData("I opened the Kanopy page, but it needs a library login.\n\nYour options:\n- Free: log in to Kanopy yourself.\n- Paid: rent it for $3.99.\n\nWhich do you prefer?")]
    public void A_reply_stopping_on_an_offer_or_a_question_carries_on(string reply) =>
        Assert.True(FollowThrough.StoppedEarly(reply));

    [Theory]
    [InlineData("I opened fb.com in b1. It redirected to the Facebook login page.")]
    [InlineData("\"Coût moyen / jour\" is removed: that card is no longer in the component.")]
    [InlineData("Fixed: the query was missing `?page=2`, so the second page never loaded. The tests pass.")]
    [InlineData("Here's the script:\n```js\nconst ok = confirm('Delete?');\n```\nIt's saved in tools/clean.js and ran once: 12 files removed.")]
    [InlineData("[done]")]
    [InlineData("")]
    public void A_finished_reply_doesnt(string reply) =>
        Assert.False(FollowThrough.StoppedEarly(reply));

    [Theory]
    [InlineData("[done]", true)]
    [InlineData(" DONE ", true)]
    [InlineData("done.", true)]
    [InlineData("Done: the button is in the center.", false)]
    public void Nothing_left_is_told_apart_from_a_reply(string reply, bool done) =>
        Assert.Equal(done, FollowThrough.IsDone(reply));

    [Theory]
    [InlineData("give me a long tour on the internet to show me what computah can do", FollowThrough.DefaultPlan)]
    [InlineData("/shift 5min impress me, control the page in ways only computah can", FollowThrough.DefaultPlan)]
    [InlineData("do an in-depth review of this repo", FollowThrough.DefaultPlan)]
    [InlineData("work on the tests for 25 minutes", 25)]
    [InlineData("explore this for an hour", 60)]
    [InlineData("fais-moi une visite guidée du site", FollowThrough.DefaultPlan)]
    [InlineData("a button in the center", null)]
    [InlineData("complete this form with my details", null)]
    [InlineData("how long is this file?", null)]
    [InlineData("take a long careful look at the logs", FollowThrough.DefaultPlan)]
    [InlineData("wait 5m then check", null)]
    public void A_request_plainly_asking_for_something_long_is_spotted(string text, int? minutes) =>
        Assert.Equal(minutes, FollowThrough.AsksForLong(text));

    [Fact]
    public void A_closing_done_is_never_shown()
    {
        Assert.Equal("Nothing was left half-done.", FollowThrough.Shown("Nothing was left half-done.\n\n[done]"));
        Assert.Equal("", FollowThrough.Shown("[done]"));
        Assert.Equal("Part 2.", FollowThrough.Shown("<work-for minutes=\"10\"/>Part 2."));
    }

    /// The agent didn't size a long request: Computah gives it the time, and says so first.
    [Fact]
    public async Task A_long_request_the_agent_didnt_size_gets_its_time_from_Computah()
    {
        var asked = new List<string>();
        Task<string?> Ask(string m) { asked.Add(m); return Task.FromResult<string?>(asked.Count < 3 ? $"Part {asked.Count + 1}." : "<work-for minutes=\"0\"/>Stopping."); }
        await FollowThrough.Carry("Here's a quick tour: 3 pages.", Ask, _ => { }, "test", request: "give me a long tour of the web");
        Assert.Contains("The user asked for something long, so you have at least 15 minutes", asked[0]);
        Assert.Contains("Your estimate runs until", asked[1]);
        Assert.Contains("give me a long tour of the web", asked[1]);
    }

    [Fact]
    public void The_agents_own_plan_is_read_from_its_reply_and_taken_out()
    {
        var reply = "<work-for minutes=\"15\" goal=\"a tour of the web with the browser tool\"/>\nStarting the tour on Wikipedia.";
        Assert.Equal((15, "a tour of the web with the browser tool"), FollowThrough.Plan(reply));
        Assert.Equal("Starting the tour on Wikipedia.", FollowThrough.WithoutPlan(reply));
        Assert.Equal(0, FollowThrough.Plan("<work-for minutes=\"0\"/>")!.Value.Minutes);
        Assert.Null(FollowThrough.Plan("No plan here."));
    }

    /// A reply with a plan keeps the agent going, told what's left and its goal each time (a stand-in agent, instant
    /// steps), until it drops the plan itself or its time is up.
    [Fact]
    public async Task A_plan_keeps_the_agent_going_until_its_time_is_up_then_a_summary()
    {
        var asked = new List<string>();
        var shown = new List<string>();
        var step = 0;
        Task<string?> Ask(string m)
        {
            asked.Add(m);
            if (m.Contains("time you estimated is up") || m.Contains("Wrap up")) return Task.FromResult<string?>("Summary: 3 pages shown.");
            step++;
            return Task.FromResult<string?>(step < 4 ? $"Part {step + 1} done." : "<work-for minutes=\"0\"/>Moving on.");
        }
        var last = await FollowThrough.Carry("<work-for minutes=\"1\" goal=\"a long tour\"/>Part 1 done.", Ask, s => shown.Add(s), "test");
        Assert.True(asked.Count(a => a.Contains("Your estimate runs until")) == 4, string.Join("\n", asked));
        Assert.Contains("a long tour", asked[0]);
        Assert.Contains("(working on it", shown[0]);
        Assert.StartsWith("Part 1 done.", shown[0]);
        Assert.Equal("Moving on.", last);   // it dropped the plan itself (minutes="0"): no summary asked
    }

    [Fact]
    public async Task Closing_the_chat_stops_a_plan_after_the_step_running()
    {
        var asks = 0;
        var open = true;
        Task<string?> Ask(string m) { asks++; open = false; return Task.FromResult<string?>("Part 2 done."); }
        var last = await FollowThrough.Carry("<work-for minutes=\"30\"/>Part 1 done.", Ask, _ => { }, "test", () => open);
        Assert.Equal(1, asks);
        Assert.Equal("Part 2 done.", last);
    }

    [Fact]
    public async Task Without_a_plan_a_reply_stopping_on_a_question_gets_the_note_at_most_twice()
    {
        var asked = new List<string>();
        Task<string?> Ask(string m) { asked.Add(m); return Task.FromResult<string?>("Still unsure: which one do you want?"); }
        await FollowThrough.Carry("Which page did you want me to open?", Ask, _ => { }, "test");
        Assert.Equal(FollowThrough.Max, asked.Count);
        Assert.All(asked, a => Assert.Equal(FollowThrough.Note, a));
        asked.Clear();
        Task<string?> Done(string m) { asked.Add(m); return Task.FromResult<string?>("[done]"); }
        Assert.Equal("Which page?", await FollowThrough.Carry("Which page?", Done, _ => { }, "test"));
        Assert.Single(asked);
    }

    /// "A long tour" planned at 6 minutes (as it did live): raised to what Computah would have given it.
    [Fact]
    public async Task A_short_plan_for_a_plainly_long_request_is_raised()
    {
        var asked = new List<string>();
        Task<string?> Ask(string m) { asked.Add(m); return Task.FromResult<string?>("<work-for minutes=\"0\"/>Stopping."); }
        await FollowThrough.Carry("<work-for minutes=\"6\"/>Part 1.", Ask, _ => { }, "test", request: "give me a long tour of the web");
        Assert.Contains($"({FollowThrough.DefaultPlan} more minutes left;", asked[0]);
        asked.Clear();
        await FollowThrough.Carry("<work-for minutes=\"6\"/>Part 1.", Ask, _ => { }, "test", request: "fix the typo");
        Assert.Contains("(6 more minutes left;", asked[0]);
    }

    /// Live, five "nothing left to do" stops and then a summary repeating everything: three empty stops end the plan,
    /// with no summary asked.
    [Fact]
    public async Task A_plan_with_nothing_left_ends_without_a_summary()
    {
        var asked = new List<string>();
        Task<string?> Ask(string m) { asked.Add(m); return Task.FromResult<string?>("[done]"); }
        var last = await FollowThrough.Carry("<work-for minutes=\"30\"/>Part 1 done.", Ask, _ => { }, "test");
        Assert.Equal(3, asked.Count);
        Assert.DoesNotContain(asked, a => a.Contains("time you estimated is up") || a.Contains("Wrap up"));
        Assert.Equal("Part 1 done.", last);
    }

    /// Each stop of a plan: carry on without summing up; after empty stops, how to end it.
    [Fact]
    public void The_plan_note_asks_for_no_summary_between_parts_and_tells_how_to_end()
    {
        var first = BubbleWindow.PlanNote("10 more minutes", "13:00", "a tour", 0);
        Assert.Contains("No summary until the goal is reached", first);
        Assert.Contains("an estimate, not a deadline", first);
        Assert.Contains("a minute or more of real work", first);
        Assert.DoesNotContain("minutes=\"0\"", first);
        Assert.Contains("<work-for minutes=\"0\"/>", BubbleWindow.PlanNote("10 more minutes", "13:00", "a tour", 2));
        Assert.Contains("not a list of every part", BubbleWindow.TimeUpAt(System.DateTime.Now));
    }

    /// A test run (2026-12-18) planned 60 minutes, lost track of time after its context was summarized ("~35 min
    /// elapsed" ten minutes in) and stopped inside its plan blaming time. The minutes are an estimate: every message,
    /// plan note and tool result carries the real time, and the end of the estimate asks whether the goal is reached.
    [Fact]
    public void The_plan_is_an_estimate_and_the_agent_always_has_the_real_time()
    {
        var at = new System.DateTime(2026, 12, 18, 9, 57, 0);
        var r = FollowThrough.ReminderAt(at);
        Assert.StartsWith("\n\n[Computah] It's 09:57. ", r);
        Assert.Contains("not a limit", r);
        Assert.DoesNotContain("just do it", r);   // "just do it" then "fill that time" read as a fixed duration
        var up = BubbleWindow.TimeUpAt(at);
        Assert.Contains("That's not a deadline", up);
        Assert.Contains("<work-for minutes=\"N\"", up);
        Assert.Contains("estimate, not a limit", Prompts.Build(new Settings()));
        var clock = BubbleWindow.ClockLine(at, at.AddMinutes(-10), at.AddMinutes(50), ownPlan: true);
        Assert.Equal("\n[Computah] It's 09:57. Your plan started at 09:47 (10 min ago), estimate until 10:47 (an estimate, not a deadline).", clock);
        Assert.Equal("\n[Computah] It's 09:57.", BubbleWindow.ClockLine(at, null, null, false));
        Assert.Contains("you started at", BubbleWindow.PlanNote("50 more minutes", "10:47", "a test run", 0, System.DateTime.Now.AddMinutes(-10)));
    }

    /// Escape and Ctrl+A failed live ("Value does not fall within the expected range"): a key with no text sent
    /// "text": null, which Chromium refuses. Missing values are left out.
    [Fact]
    public void A_devtools_call_leaves_missing_values_out()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { type = "rawKeyDown", key = "Escape", text = (string?)null }, WebPage.CdpJson);
        Assert.Equal("{\"type\":\"rawKeyDown\",\"key\":\"Escape\"}", json);
    }
}
