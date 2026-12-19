using System.Globalization;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 probes: /schedule and /shift times, usage-limit messages, Telegram arguments, canvas ids and colours,
/// imagination history look-ups, effort levels and small helpers.
public class Round4ProbeParsingTests
{
    static readonly DateTime Now = new(2026, 12, 1, 18, 30, 0);

    // ---------- /schedule and /shift ----------

    [Theory]
    [InlineData("12am x", "2026-12-02 00:00", "x")]
    [InlineData("12pm x", "2026-12-02 12:00", "x")]
    [InlineData("0:00 x", "2026-12-02 00:00", "x")]
    [InlineData("23:59 x", "2026-12-01 23:59", "x")]
    [InlineData("8 PM x", "2026-12-01 20:00", "x")]
    [InlineData("1.5 hours x", "2026-12-01 20:00", "x")]
    public void Schedule_times(string input, string at, string rest)
    {
        var when = BubbleWindow.ParseWhen(input, Now, out var message);
        Assert.Equal(DateTime.Parse(at, CultureInfo.InvariantCulture), when);
        Assert.Equal(rest, message);
    }

    /// "1h30" joins the bare minutes to the hours, but a number after a space starts the message.
    [Theory]
    [InlineData("1h 2 tests are failing, look", 60, "2 tests are failing, look")]
    [InlineData("30m 5 things to check", 30, "5 things to check")]
    public void A_number_starting_the_message_is_not_minutes(string input, int minutes, string rest)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BubbleWindow.ParseDuration(input, out var task));
        Assert.Equal(rest, task);
    }

    [Theory]
    [InlineData("1h30 task", 90, "task")]
    [InlineData("2 hours", 120, "")]
    [InlineData("1440", 1440, "")]
    public void Durations(string input, int minutes, string rest)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BubbleWindow.ParseDuration(input, out var task));
        Assert.Equal(rest, task);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1441")]
    [InlineData("25h")]
    [InlineData("1d")]
    [InlineData("")]
    public void Not_durations(string input) => Assert.Null(BubbleWindow.ParseDuration(input, out _));

    // ---------- usage limits ----------

    /// OpenAI-style "try again in 1m30s" / "6m0s": the parts are glued together.
    [Theory]
    [InlineData("Rate limit reached for gpt-5. Please try again in 1m30s.", 90)]
    [InlineData("Rate limit reached. Please try again in 6m0s.", 360)]
    [InlineData("rate limit exceeded, try again in 1h2m", 62 * 60)]
    public void Glued_durations_are_read(string error, int seconds) =>
        Assert.Equal(Now.AddSeconds(seconds), UsageLimit.ResumeAt(error, Now));

    [Theory]
    [InlineData("Rate limit exceeded. Try again in 20s.", 20)]
    [InlineData("You've hit your usage limit. Try again in 2 hours.", 7200)]
    [InlineData("429 Too Many Requests: retry in 1 hour 30 minutes", 5400)]
    public void Spaced_durations_are_read(string error, int seconds) =>
        Assert.Equal(Now.AddSeconds(seconds), UsageLimit.ResumeAt(error, Now));

    [Fact]
    public void Epoch_in_the_past_waits_a_minute() =>
        Assert.Equal(Now.AddMinutes(1), UsageLimit.ResumeAt("Claude AI usage limit reached|1000000000", Now));

    [Fact]
    public void Ordinary_errors_are_not_limits() => Assert.Null(UsageLimit.ResumeAt("file not found", Now));

    // ---------- Telegram ----------

    [Theory]
    [InlineData("ok, thanks")]
    [InlineData("Ok, thanks!")]
    [InlineData("Sounds good, thanks")]
    public void Keep_with_a_comma(string text) => Assert.True(TelegramControl.IsKeep(text));

    [Theory]
    [InlineData("no")]
    [InlineData("not ok")]
    [InlineData("ok but use blue")]
    [InlineData("yes, but in French")]
    public void Not_keep(string text) => Assert.False(TelegramControl.IsKeep(text));

    /// A huge decision number from a Telegram message must not throw (the whole command would fail silently).
    [Theory]
    [InlineData("D99999999999")]
    [InlineData("1-99999999999")]
    [InlineData("D1..D99999999999")]
    public void Huge_decision_numbers_do_not_throw(string args)
    {
        var ex = Record.Exception(() => TelegramControl.ParseKeepArgs(args));
        Assert.Null(ex);
    }

    [Fact]
    public void Decision_number_at_int_max_is_just_that_one()
    {
        var (ids, _) = TelegramControl.ParseKeepArgs("D2147483647");
        Assert.Equal(new[] { int.MaxValue }, ids);
    }

    [Fact]
    public void Keep_args_split_numbers_and_selector()
    {
        var (ids, sel) = TelegramControl.ParseKeepArgs("a3f9 D3..D1, 7");
        Assert.Equal(new[] { 1, 2, 3, 7 }, ids);
        Assert.Equal("a3f9", sel);
    }

    // ---------- canvases ----------

    /// Each canvas id gets its own file (rec.Id[..8]-SafeId(id).html): two different ids must not share one.
    [Theory]
    [InlineData("خطة", "ملاحظات")]
    [InlineData("日本", "한국")]
    [InlineData("canvas 1", "canvas-1")]
    public void Different_canvas_ids_get_different_files(string a, string b)
    {
        // the file name is the cleaned id; two ids that clean up the same still get two files in one session
        var rec = new SessionRecord { AgentId = "codex" };
        var board = CanvasBoard.For(rec);
        try
        {
            var ca = board.Ensure(a, null);
            var cb = board.Ensure(b, null);
            Assert.NotEqual(ca.Path, cb.Path, StringComparer.OrdinalIgnoreCase);
            try { File.Delete(ca.Path); File.Delete(cb.Path); } catch { }
        }
        finally { CanvasBoard.Drop(rec.Id); }
    }

    [Fact]
    public void Safe_ids_are_short_and_clean()
    {
        Assert.Equal("my-notes", CanvasBoard.SafeId("  My Notes!! "));
        Assert.Equal(40, CanvasBoard.SafeId(new string('a', 100)).Length);
        Assert.Equal("canvas", CanvasBoard.SafeId("../.."));
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>x</body></html>", true)]
    [InlineData("  <html><body>x</body></html>", true)]
    [InlineData("<div>x</div>", false)]
    public void Documents_and_fragments(string html, bool whole)
    {
        var doc = CanvasBoard.AsDocument(html, "T <&>");
        Assert.Equal(whole, !doc.Contains("<title>T &lt;&amp;&gt;</title>"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(doc, "<html", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    [Theory]
    [InlineData("#fff", "#FFFFFF")]
    [InlineData(" Blue ", "#0000FF")]
    [InlineData("12345", null)]
    [InlineData("", null)]
    public void More_colours(string input, string? expected) => Assert.Equal(expected, CanvasBoard.NormalColor(input));

    [Fact]
    public void Icon_with_a_hex_colour_and_many_words()
    {
        Assert.Equal(("My App", (string?)"#123456"), CanvasBoard.ParseIcon("My App 123456"));
        Assert.Equal(("", (string?)null), CanvasBoard.ParseIcon("   "));
    }

    // ---------- imagination history ----------

    static (MockupBoard Board, SessionRecord Rec) Board()
    {
        var rec = new SessionRecord { AgentId = "codex" };
        var m = new MockupState { Id = "card", Label = "Card", Html = "<b>3</b>" };
        m.Versions.Add(new ImaginationVersion { Html = "<b>1</b>" });
        m.Versions.Add(new ImaginationVersion { Html = "<b>2</b>", By = "own chat" });
        m.Versions.Add(new ImaginationVersion { Html = "<b>3</b>" });
        for (int i = 0; i < 5; i++) m.Chat.Add(new ImaginationTurn { User = i % 2 == 0, Text = "t" + (i + 1) });
        rec.Mockups.Add(m);
        return (MockupBoard.For(rec), rec);
    }

    [Theory]
    [InlineData("turns:99999999999")]
    [InlineData("version:99999999999")]
    [InlineData("recent:99999999999")]
    public void Huge_numbers_in_a_look_up_do_not_throw(string show)
    {
        var (b, rec) = Board();
        try
        {
            var ex = Record.Exception(() => b.Lookup("card", show));
            Assert.Null(ex);
        }
        finally { MockupBoard.Drop(rec.Id); }
    }

    [Fact]
    public void Look_ups_answer()
    {
        var (b, rec) = Board();
        try
        {
            Assert.Contains("5 chat turns, 3 versions", b.Lookup("CARD", null));
            Assert.Contains("version 2 of 3", b.Lookup("card", " Version:2 "));
            Assert.Contains("<b>2</b>", b.Lookup("card", "version:2"));
            Assert.Contains("has 3 versions", b.Lookup("card", "version:0"));
            var turns = b.Lookup("card", "turns:4-2");     // reversed: just turn 4
            Assert.Contains("chat turns 4-4", turns);
            var recent = b.Lookup("card", "recent:2");
            Assert.Contains("4. ", recent);
            Assert.Contains("5. ", recent);
            Assert.DoesNotContain("3. ", recent);
            Assert.Contains("no imagination \"nope\"", b.Lookup("nope", "count"));
            Assert.Contains("show must be", b.Lookup("card", "everything"));
        }
        finally { MockupBoard.Drop(rec.Id); }
    }

    // ---------- small helpers ----------

    [Fact]
    public void Compact_note_says_turns_were_left_out_only_when_they_were()
    {
        var history = new List<Turn> { new(true, "hi", null), new(false, "", null), new(false, "hello", null) };
        var note = BubbleWindow.CompactNote(history);
        Assert.DoesNotContain("earlier turns left out", note);
        Assert.Contains("USER: hi\n\nYOU: hello", note);
    }

    [Fact]
    public void Compact_note_keeps_the_last_40_and_cuts_long_turns()
    {
        var history = Enumerable.Range(1, 50).Select(i => new Turn(i % 2 == 1, "turn " + i + (i == 50 ? new string('z', 2000) : ""), null)).ToList();
        var note = BubbleWindow.CompactNote(history);
        Assert.Contains("earlier turns left out", note);
        Assert.DoesNotContain("turn 10\n", note);
        Assert.Contains("turn 11", note);
        Assert.Contains(" […]", note);
    }

    [Fact]
    public void Text_of_blocks_keeps_only_text()
    {
        var blocks = new List<object>
        {
            new { type = "text", text = "one" },
            new { type = "image", source = new { data = "x" } },
            new { type = "text", text = "two" },
            new { type = "text" },
        };
        Assert.Equal("one\n\ntwo", BubbleWindow.TextOf(blocks));
    }

    [Theory]
    [InlineData(100, 100, 200, 50, 100, 100)]          // fits: unchanged
    [InlineData(1900, 100, 200, 50, 1720, 100)]        // off the right edge: pulled in
    [InlineData(-500, -500, 50000, 50000, 0, 0)]       // huge: the whole monitor
    public void Fit_mockup_keeps_it_on_the_monitor(int x, int y, int w, int h, int ex, int ey)
    {
        var mon = new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var r = BubbleWindow.FitMockup(new(x, y, w, h), new(x, y, w, h), mon);
        Assert.Equal(ex, r.X);
        Assert.Equal(ey, r.Y);
        Assert.True(mon.Contains(r), r.ToString());
    }

    [Fact]
    public void Fit_mockup_on_a_left_monitor_with_negative_coordinates()
    {
        var mon = new System.Drawing.Rectangle(-1920, 0, 1920, 1080);
        var mapped = new System.Drawing.Rectangle(100, 100, 300, 100);      // its centre is on the other monitor
        var raw = new System.Drawing.Rectangle(-1800, 100, 300, 100);
        var r = BubbleWindow.FitMockup(mapped, raw, mon);
        Assert.Equal(raw, r);
    }

    [Theory]
    [InlineData("off", "low")]
    [InlineData(" XHigh ", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("on", "medium")]
    [InlineData("minimal", null)]
    [InlineData("", null)]
    public void Effort_levels(string thinking, string? expected)
    {
        var s = new Settings();
        s.Thinking["claude"] = thinking;
        Assert.Equal(expected, EffortLevels.For(s, "claude"));
        Assert.Null(EffortLevels.For(s, "qwen"));
    }
}
