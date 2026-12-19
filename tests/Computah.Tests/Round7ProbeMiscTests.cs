using System.Drawing;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 7 probe: Telegram chunking, deterministic checks, shift / schedule parsing, imagination look-ups, the tag
/// filter with mixed chunks, changes-only screenshot costs.
public class Round7ProbeMiscTests
{
    // ---------- TelegramBridge.Chunks ----------

    [Fact]
    public void Chunks_never_send_an_empty_part()
    {
        // a long run of spaces (indented output, padding) at the cut: the part before it trims to nothing, and an
        // empty message fails at Telegram, which stops the rest of the reply
        var parts = TelegramBridge.Chunks(new string(' ', 4001) + "tail");
        Assert.DoesNotContain(parts, p => p.Trim().Length == 0);
        var blank = TelegramBridge.Chunks(new string('\n', 5000) + "tail");
        Assert.DoesNotContain(blank, p => p.Trim().Length == 0);
    }

    [Fact]
    public void Chunks_keep_every_visible_character_in_order_and_fit()
    {
        var rnd = new Random(7);
        string[] words = { "alpha", "β", "😀", "line\n", "para\n\n", "x", "\r\n", "👨‍👩‍👧", "toolongword" + new string('w', 50), "\t" };
        for (int round = 0; round < 40; round++)
        {
            var sb = new System.Text.StringBuilder();
            int len = rnd.Next(3000, 20000);
            while (sb.Length < len) sb.Append(words[rnd.Next(words.Length)]).Append(rnd.Next(3) == 0 ? "" : " ");
            var text = sb.ToString();
            var parts = TelegramBridge.Chunks(text);
            Assert.All(parts, p => Assert.InRange(p.Length, 1, 4000));
            Assert.All(parts, p => Assert.False(char.IsHighSurrogate(p[^1]), "a part ends in half an emoji"));
            Assert.All(parts, p => Assert.False(char.IsLowSurrogate(p[0]), "a part starts with half an emoji"));
            static string Visible(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
            Assert.Equal(Visible(text), string.Concat(parts.Select(Visible)));
        }
    }

    [Fact]
    public void Chunks_with_no_break_at_all_cut_at_the_limit()
    {
        var parts = TelegramBridge.Chunks(new string('a', 9000));
        Assert.Equal(new[] { 4000, 4000, 1000 }, parts.Select(p => p.Length));
    }

    // ---------- Checks.Evaluate ----------

    static HintTag Check(params (string K, string V)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        t.Attr["type"] = "check";
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static Checks.State State(string title = "", string process = "", string focusedName = "", string focusedValue = "",
                              (string, string)[]? elements = null, string? clipboard = null, bool read = true) =>
        new(title, process, focusedName, focusedValue, elements ?? Array.Empty<(string, string)>(), _ => false, clipboard, read);

    [Fact]
    public void Edge_window_title_with_its_zero_width_space_matches_Microsoft_Edge()
    {
        // Edge writes "Microsoft​ Edge" with a zero-width space (U+200B) in its window titles
        var s = State(title: "New tab - Personal - Microsoft​ Edge", process: "msedge");
        var (ok, why) = Checks.Evaluate(Check(("window", "Microsoft Edge")), s);
        Assert.True(ok, why);
    }

    [Fact]
    public void Gone_with_a_role_only_looks_at_that_role()
    {
        // the Save button went away; a "Save" menu item (and the title "Save changes?") isn't the button
        var s = State(title: "Notes - Editor", elements: new[] { ("Save", "menu item"), ("Cancel", "button") });
        var (ok, why) = Checks.Evaluate(Check(("gone", "Save"), ("role", "button")), s);
        Assert.True(ok, why);
    }

    [Fact]
    public void Checks_that_hold_pass_and_those_that_do_not_say_why()
    {
        var s = State(title: "Untitled - Notepad", process: "notepad", focusedName: "Text editor", focusedValue: "hello world",
                      elements: new[] { ("File", "menu item"), ("Edit", "menu item") }, clipboard: "copied");
        Assert.True(Checks.Evaluate(Check(("process", "NOTEPAD.EXE"), ("window", " notepad ")), s).Ok);
        Assert.True(Checks.Evaluate(Check(("element", "File"), ("role", "menu")), s).Ok);
        Assert.True(Checks.Evaluate(Check(("value", "hello")), s).Ok);
        Assert.True(Checks.Evaluate(Check(("clipboard", "copied")), s).Ok);
        var (ok, why) = Checks.Evaluate(Check(("gone", "Edit")), s);
        Assert.False(ok);
        Assert.Contains("still there", why);
        Assert.False(Checks.Evaluate(Check(("file", @"out\a.txt")), s).Ok);
        Assert.False(Checks.Evaluate(Check(("timeout", "500")), s).Ok);
        Assert.False(Checks.Evaluate(Check(("element", "File")), State(read: false)).Ok);
    }

    // ---------- shift durations, scheduled times, back-off ----------

    [Fact]
    public void An_hour_and_thirty_minutes_written_out_is_ninety_minutes()
    {
        var d = BubbleWindow.ParseDuration("1 hour and 30 minutes fix the tests", out var task);
        Assert.Equal(TimeSpan.FromMinutes(90), d);
        Assert.Equal("fix the tests", task);
    }

    static readonly DateTime Now = new(2026, 12, 2, 14, 0, 0);

    [Theory]
    [InlineData("12am x", 2026, 12, 3, 0, 0, "x")]
    [InlineData("12pm x", 2026, 12, 3, 12, 0, "x")]     // noon has passed at 14:00: tomorrow
    [InlineData("12:30 PM x", 2026, 12, 3, 12, 30, "x")]
    [InlineData("14:00 x", 2026, 12, 3, 14, 0, "x")]    // exactly now: tomorrow
    [InlineData("14:01 x", 2026, 12, 2, 14, 1, "x")]
    [InlineData("2 h x", 2026, 12, 2, 16, 0, "x")]
    [InlineData("23:59", 2026, 12, 2, 23, 59, "")]
    public void Schedule_times(string input, int y, int mo, int d, int h, int mi, string rest)
    {
        Assert.Equal(new DateTime(y, mo, d, h, mi, 0), BubbleWindow.ParseWhen(input, Now, out var r));
        Assert.Equal(rest, r);
    }

    [Theory]
    [InlineData("0am x")]
    [InlineData("13pm x")]
    [InlineData("24:00 x")]
    [InlineData("9:60 x")]
    [InlineData("25h x")]
    [InlineData("0m x")]
    public void Not_schedule_times(string input) => Assert.Null(BubbleWindow.ParseWhen(input, Now, out _));

    [Fact]
    public void Shift_delay_never_negative_or_zero_and_errors_cap()
    {
        foreach (var idle in new[] { int.MinValue, -1, 0, 1, 2, 7, 8, 11, 12, int.MaxValue })
            Assert.True(BubbleWindow.ShiftDelay(false, 0, idle) >= TimeSpan.FromSeconds(1));
        foreach (var e in new[] { int.MinValue, -5, 0, 1, 2, 3, 4, 63, 64, 1024, int.MaxValue })
            Assert.InRange(BubbleWindow.ShiftDelay(true, e, 0), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(120));
    }

    // ---------- imagination look-ups ----------

    [Theory]
    [InlineData("turns:0")]
    [InlineData("turns:-1")]
    [InlineData("recent:0")]
    [InlineData("versions:3")]
    [InlineData("version:")]
    [InlineData("turns:1-99999999999")]
    [InlineData("")]
    [InlineData("   ")]
    public void Odd_look_ups_answer_without_throwing(string show)
    {
        var rec = new SessionRecord { AgentId = "codex" };
        var m = new MockupState { Id = "card", Html = "<b>1</b>" };
        m.Chat.Add(new ImaginationTurn { User = true, Text = "hi" });
        rec.Mockups.Add(m);
        var b = MockupBoard.For(rec);
        try
        {
            var answer = b.Lookup("card", show);
            Assert.False(string.IsNullOrWhiteSpace(answer));
        }
        finally { MockupBoard.Drop(rec.Id); }
    }

    [Fact]
    public void Look_up_with_no_imaginations_names_none()
    {
        var rec = new SessionRecord { AgentId = "codex" };
        var b = MockupBoard.For(rec);
        try { Assert.Contains("no imagination", b.Lookup("x", "count")); }
        finally { MockupBoard.Drop(rec.Id); }
    }

    // ---------- HintFilter ----------

    static (string Shown, List<HintTag> Tags) Run(params string[] chunks)
    {
        var f = new HintFilter();
        var tags = new List<HintTag>();
        var shown = string.Concat(chunks.Select(c => f.Feed(c, tags))) + f.Flush();
        return (shown, tags);
    }

    [Fact]
    public void A_closing_tag_after_a_plain_tag_is_not_shown()
    {
        // models often close a tag that has no body: <action …></action>
        var (shown, tags) = Run("Clicking <action type=\"click\" x=\"1\" y=\"2\"></action> now.");
        Assert.Single(tags);
        Assert.Equal("Clicking  now.", shown);
    }

    public static IEnumerable<object[]> Mixed() => new[]
    {
        new object[] { "Line one\r\n```ps\r\n<action type=\"x\"/>\r\n```\r\nok <hint type=\"point\" x=\"3\" y=\"4\" label=\"&lt;b&gt; 😀\"/> done" },
        new object[] { "<mockup id=\"m\">a `tick` <hint type=\"p\"/> ``` </mockup>after `<hint type=\"q\"/>` <hint type=\"r\"/>" },
        new object[] { "a<b <hint\ttype=\"tab\"/> <hintx/> <hint/> <<<< <canvas-add canvas=\"c\" id=\"i\">x</ CANVAS-ADD > end" },
    };

    [Theory]
    [MemberData(nameof(Mixed))]
    public void Any_three_chunk_split_gives_the_same_result(string text)
    {
        var (shown, tags) = Run(text);
        string Sig(List<HintTag> t) => string.Join("|", t.Select(x => x.Name + ":" + string.Join(",", x.Attr.OrderBy(a => a.Key).Select(a => a.Key + "=" + a.Value))));
        for (int i = 1; i < text.Length; i += 3)
            for (int j = i + 1; j < text.Length; j += 5)
            {
                var (s2, t2) = Run(text[..i], text[i..j], text[j..]);
                Assert.True(shown == s2, $"split {i},{j}: \"{s2}\" vs \"{shown}\"");
                Assert.True(Sig(tags) == Sig(t2), $"split {i},{j}");
            }
    }

    [Fact]
    public void Mixed_stream_yields_what_was_meant()
    {
        var (shown, tags) = Run((string)Mixed().First()[0]);
        Assert.Contains("<action type=\"x\"/>", shown);              // inside a fence: shown, not run
        Assert.Equal(new[] { "hint" }, tags.Select(t => t.Name));
        Assert.Equal("<b> 😀", tags[0].Label);
        var (shown3, tags3) = Run((string)Mixed().Last()[0]);
        Assert.Equal(new[] { "hint", "hint", "canvas-add" }, tags3.Select(t => t.Name));
        Assert.Contains("<hintx/>", shown3);
        Assert.Contains("a<b", shown3);
        Assert.Equal("x", tags3[2].Get("html"));
    }

    // ---------- changes-only screenshot costs ----------

    [Fact]
    public void Region_and_full_costs_are_sane()
    {
        Assert.Equal(100, ScreenDiff.RegionTokens(Array.Empty<Rectangle>()));
        // a whole 1080p screen as one changed area never costs less than sending it whole... but it shouldn't cost
        // much more either: both are capped at the same image size
        var full = ScreenDiff.FullTokens(1920, 1080, blurry: false);
        var region = ScreenDiff.RegionTokens(new[] { new Rectangle(0, 0, 1920, 1080) });
        Assert.True(region <= full, $"{region} vs {full}");
        Assert.True(ScreenDiff.FullTokens(3840, 2160, false) == ScreenDiff.FullTokens(1920, 1080, false));   // both capped
        Assert.True(ScreenDiff.FullTokens(3840, 2160, true) < ScreenDiff.FullTokens(3840, 2160, false));
        Assert.True(ScreenDiff.RegionTokens(new[] { new Rectangle(0, 0, 60000, 60000) }) < 10_000);         // capped, no overflow
        Assert.True(ScreenDiff.RegionTokens(new[] { new Rectangle(0, 0, 10, 10), new Rectangle(5, 5, 10, 10) }) > 100);
    }
}

/// Keys: "forget all" leaves nothing of them behind.
[Collection("settings file")]
public class Round7ProbeKeyStoreTests
{
    [Fact]
    public void Forget_all_also_removes_the_kept_copy_of_unreadable_keys()
    {
        try
        {
            KeyStore.ForgetAll();
            Directory.CreateDirectory(Path.GetDirectoryName(KeyStore.FilePath)!);
            File.WriteAllBytes(KeyStore.FilePath, new byte[] { 1, 2, 3, 4, 5 });   // unreadable (not DPAPI)
            KeyStore.Save("R7_A", "sk-new");
            Assert.True(File.Exists(KeyStore.FilePath + ".unreadable"));            // the old keys are kept
            Assert.Equal("sk-new", KeyStore.Get("R7_A"));
            KeyStore.ForgetAll();
            Assert.False(File.Exists(KeyStore.FilePath));
            Assert.False(File.Exists(KeyStore.FilePath + ".unreadable"), "keys.dat.unreadable (old keys) survives \"forget all keys\"");
        }
        finally
        {
            KeyStore.ForgetAll();
            try { File.Delete(KeyStore.FilePath + ".unreadable"); } catch { }
        }
    }
}
