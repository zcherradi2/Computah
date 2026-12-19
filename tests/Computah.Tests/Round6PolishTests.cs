using System.Drawing;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Dream loop round 6: tips that name a power when it's useful, tripwires showing what they watch, and the fixes.
public class Round6PolishTests
{
    static Tips.State S(bool replying = false, bool voice = true, bool numbers = false, bool marks = false, bool files = false,
                        bool onboarding = false, bool shift = false, bool remote = false) =>
        new(replying, voice, numbers, marks, files, onboarding, shift, remote);

    static readonly Dictionary<string, int> None = new();

    [Fact]
    public void A_tip_names_what_is_on_screen_first_and_each_shows_twice_at_most()
    {
        Assert.Equal("approval-marks", Tips.Next(S(replying: true, numbers: true, marks: true), None, new HashSet<string>())!.Value.Id);
        Assert.Equal("numbers", Tips.Next(S(replying: true, numbers: true), None, new HashSet<string>())!.Value.Id);
        Assert.Equal("steer", Tips.Next(S(replying: true), None, new HashSet<string>())!.Value.Id);
        Assert.Null(Tips.Next(S(replying: true, voice: false), None, new HashSet<string>()));
        var seen = new Dictionary<string, int> { ["steer"] = Tips.MaxShows };
        Assert.Null(Tips.Next(S(replying: true), seen, new HashSet<string>()));
        Assert.NotNull(Tips.Next(S(replying: true), seen, new HashSet<string> { "steer" }));   // already up in this bubble: stays
        Assert.Equal("undo-turn", Tips.Next(S(replying: true, files: true), seen, new HashSet<string>())!.Value.Id);
    }

    [Fact]
    public void No_tips_while_onboarding_on_a_shift_or_from_the_phone()
    {
        Assert.Null(Tips.Next(S(replying: true, onboarding: true), None, new HashSet<string>()));
        Assert.Null(Tips.Next(S(replying: true, shift: true), None, new HashSet<string>()));
        Assert.Null(Tips.Next(S(replying: true, remote: true), None, new HashSet<string>()));
        Assert.All(new[] { "steer", "numbers", "approval-marks", "undo-turn" }, id =>
            Assert.True((Tips.Next(S(true, true, id == "numbers", id == "approval-marks", id == "undo-turn"), None, new HashSet<string>())!.Value.Text).Length <= 42));
    }

    [Fact]
    public void A_watched_area_goes_back_on_the_screen_where_its_window_is()
    {
        Assert.Equal(new Rectangle(1130, 250, 200, 40), Tripwires.ScreenArea(new Point(1000, 200), new Rectangle(130, 50, 200, 40)));
        Assert.Null(Tripwires.ScreenAreaOf(987654));
        Assert.Contains("arm a tripwire with then= and end your turn", System.Text.RegularExpressions.Regex.Replace(Prompts.Computah, @"\s+", " "));
    }

    [Fact]
    public void Stop_reasons_told_to_the_agent_are_about_the_user()
    {
        Assert.Equal("the user pressed Esc", BubbleWindow.ToAgent("you pressed Esc"));
        Assert.Equal("the user moved the mouse and chose Stop", BubbleWindow.ToAgent("you moved the mouse and chose Stop"));
        Assert.Equal("a check failed", BubbleWindow.ToAgent("a check failed"));
        Assert.StartsWith("something other than the user keeps", BubbleWindow.ToAgent("something other than you keeps moving the pointer"));
    }

    [Fact]
    public void A_monitor_hint_written_with_n_keeps_its_monitor()
    {
        var f = new HintFilter { NumberHints = true };
        var tags = new List<HintTag>();
        f.Feed("There <hint type=\"monitor\" n=\"2\"/>", tags);
        Assert.Equal("2", tags[0].Get("monitor"));
        Assert.Equal("1", tags[0].Get("n"));
    }

    [Fact]
    public void Claude_Code_gets_only_the_notes_it_does_not_load_itself()
    {
        var d = Path.Combine(Path.GetTempPath(), "cz-notes6-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "CLAUDE.md"), "Use tabs.");
        File.WriteAllText(Path.Combine(d, "AGENTS.md"), "Run make test.");
        try
        {
            var ws = new[] { new Workspace { Path = d } };
            var forClaude = ProjectNotes.For(ws, skipClaudeMd: true)!;
            Assert.DoesNotContain("Use tabs.", forClaude);
            Assert.Contains("Run make test.", forClaude);
            Assert.Contains("Use tabs.", ProjectNotes.For(ws)!);
            var forCodex = ProjectNotes.For(ws, skipAgentsMdIn: d + "\\")!;   // Codex runs there and reads AGENTS.md itself
            Assert.DoesNotContain("Run make test.", forCodex);
            Assert.Contains("Use tabs.", forCodex);
        }
        finally { Directory.Delete(d, true); }
    }
}
