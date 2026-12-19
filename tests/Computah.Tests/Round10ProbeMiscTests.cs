using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 10 probe: settings under a locked file and concurrency, Settings.Copy, transient-error classification,
/// Telegram message parts, /schedule and /shift times, closing tags in the hint filter.
[Collection("settings file")]
public class Round10ProbeSettingsTests
{
    static void WithSettingsFile(Action body)
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        var lastGood = typeof(Settings).GetField("lastGood", BindingFlags.NonPublic | BindingFlags.Static)!;
        var keep = lastGood.GetValue(null);
        try { Directory.CreateDirectory(Path.GetDirectoryName(f)!); body(); }
        finally
        {
            lastGood.SetValue(null, keep);
            if (before == null) { if (File.Exists(f)) File.Delete(f); } else File.WriteAllText(f, before);
            foreach (var t in Directory.GetFiles(Path.GetDirectoryName(f)!, "settings.json.*.tmp")) try { File.Delete(t); } catch { }
            try { File.Delete(f + ".unreadable"); } catch { }
        }
    }

    [Fact]
    public void Copy_keeps_every_settable_property()
    {
        var s = new Settings();
        foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.SetMethod!.IsPublic))
        {
            object? v = p.PropertyType switch
            {
                var t when t == typeof(string) => "v-" + p.Name,
                var t when t == typeof(bool) => !(bool)p.GetValue(s)!,
                var t when t == typeof(int) => 4242,
                var t when t == typeof(double?) => 321.5,
                var t when t == typeof(long?) => 777L,
                var t when t == typeof(List<long>) => new List<long> { 5, 6 },
                var t when t == typeof(List<string>) => new List<string> { "keepass", "notes" },
                var t when t == typeof(Dictionary<string, string>) => new Dictionary<string, string> { ["a"] = "b" },
                var t when t == typeof(Dictionary<string, int>) => new Dictionary<string, int> { ["steer"] = 2 },
                var t when t == typeof(List<HookSpec>) => new List<HookSpec> { new() },
                _ => null,
            };
            Assert.True(v != null, "untested property type: " + p.Name + " " + p.PropertyType);
            p.SetValue(s, v);
        }
        var c = s.Copy();
        foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.SetMethod!.IsPublic))
            Assert.True(JsonSerializer.Serialize(p.GetValue(s)) == JsonSerializer.Serialize(p.GetValue(c)), "lost in Copy: " + p.Name);
    }

    // defaults handed out because the file couldn't be read must stay unsaveable when copied (a session's
    // Effective() settings are copies)
    [Fact]
    public void A_copy_of_read_failed_defaults_is_still_read_failed()
    {
        WithSettingsFile(() =>
        {
            typeof(Settings).GetField("lastGood", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
            File.WriteAllText(Paths.SettingsFile, "{ \"agent\": \"codex\" }");
            Settings s;
            using (new FileStream(Paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None)) s = Settings.Load();
            Assert.True(s.ReadFailed);
            Assert.True(s.Copy().ReadFailed);
        });
    }

    [Fact]
    public void Locked_with_nothing_read_before_gives_unsaveable_defaults()
    {
        WithSettingsFile(() =>
        {
            typeof(Settings).GetField("lastGood", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
            File.WriteAllText(Paths.SettingsFile, "{ \"agent\": \"codex\" }");
            Settings s;
            using (new FileStream(Paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None)) s = Settings.Load();
            Assert.True(s.ReadFailed);
            Assert.Equal("", s.Agent);
            s.Control = "on";
            s.Save();
            Assert.Contains("codex", File.ReadAllText(Paths.SettingsFile));
            Assert.Equal("codex", Settings.Load().Agent);
        });
    }

    // a reader (antivirus, sync, another Computah thread in File.ReadAllText) holds the file open without delete
    // sharing for a moment: File.Move then fails with UnauthorizedAccessException, which the save doesn't retry
    [Fact]
    public void A_save_while_the_file_is_briefly_open_for_reading_still_lands()
    {
        WithSettingsFile(() =>
        {
            File.WriteAllText(Paths.SettingsFile, "{ \"agent\": \"codex\" }");
            var s = Settings.Load();
            s.Agent = "claude";
            var holder = new FileStream(Paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () => { await Task.Delay(120); holder.Dispose(); });
            s.Save();
            release.Wait();
            Assert.Contains("claude", File.ReadAllText(Paths.SettingsFile));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Paths.SettingsFile)!, "settings.json.*.tmp"));
        });
    }

    [Fact]
    public void Concurrent_loads_and_saves_never_hand_out_defaults_or_leave_temp_files()
    {
        WithSettingsFile(() =>
        {
            File.WriteAllText(Paths.SettingsFile, "{ \"agent\": \"codex\" }");
            Settings.Load();
            int wrong = 0;
            Parallel.For(0, 8, i =>
            {
                for (int k = 0; k < 20; k++)
                {
                    var s = Settings.Load();
                    if (s.Agent != "codex" || s.ReadFailed) Interlocked.Increment(ref wrong);
                    s.ScreenGrid = i;
                    s.Save();
                }
            });
            Assert.Equal(0, wrong);
            using var doc = JsonDocument.Parse(File.ReadAllText(Paths.SettingsFile));
            Assert.Equal("codex", doc.RootElement.GetProperty("agent").GetString());
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Paths.SettingsFile)!, "settings.json.*.tmp"));
        });
    }

    [Fact]
    public void A_broken_file_is_backed_up_before_defaults_are_used()
    {
        WithSettingsFile(() =>
        {
            File.WriteAllText(Paths.SettingsFile, "{ \"agent\": \"codex\", ");
            var s = Settings.Load();
            Assert.Equal("", s.Agent);
            Assert.True(File.Exists(Paths.SettingsFile + ".unreadable"));
            Assert.Contains("codex", File.ReadAllText(Paths.SettingsFile + ".unreadable"));
        });
    }
}

public class Round10ProbeTransientTests
{
    [Fact]
    public void Timeouts_and_server_errors_are_transient_but_a_real_cancel_is_not()
    {
        Assert.True(BuiltinSession.Transient(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.")));
        Assert.True(BuiltinSession.Transient(new Exception("503 Service Unavailable")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(BuiltinSession.Transient(new OperationCanceledException("connection reset", cts.Token)));
    }

    // the numbers are matched anywhere: a bad request about message 503 (a long conversation) is "a 503"
    [Theory]
    [InlineData("400 invalid_request_error: messages.503.content.1: tool_use ids must be unique")]
    [InlineData("400 invalid_request_error: messages.429: text content blocks must be non-empty")]
    public void Bad_requests_that_mention_a_status_number_or_word_are_not_retried(string message) =>
        Assert.False(BuiltinSession.Transient(new Exception(message)));

    [Fact]
    public void A_bad_request_about_message_401_is_not_an_api_key_problem()
    {
        var isAuth = typeof(BuiltinSession).GetMethod("IsAuth", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.False((bool)isAuth.Invoke(null, new object[] { new Exception("400 invalid_request_error: messages.401.content.0: unexpected tool_result") })!);
    }
}

public class Round10ProbeChunksTests
{
    static void Invariants(string text, int max)
    {
        var parts = TelegramBridge.Chunks(text, max);
        Assert.NotEmpty(parts);
        foreach (var p in parts)
        {
            Assert.True(p.Length <= max, $"part of {p.Length} > {max}");
            if (p.Length > 0)
            {
                Assert.False(char.IsHighSurrogate(p[^1]), "part ends inside an emoji");
                Assert.False(char.IsLowSurrogate(p[0]), "part starts inside an emoji");
            }
        }
        if (text.Trim().Length > 0) Assert.All(parts, p => Assert.True(p.Trim().Length > 0));
        static string Squash(string s) => new(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        Assert.Equal(Squash(text), Squash(string.Concat(parts)));
    }

    [Fact]
    public void Random_texts_keep_their_content_and_limits()
    {
        var rnd = new Random(10);
        string[] pieces = { "word ", "longerword ", "\n", "\n\n", "😀", "\r\n", "  ", "x", "é", "\t" };
        for (int n = 0; n < 300; n++)
        {
            var sb = new StringBuilder();
            int len = rnd.Next(0, 9000);
            while (sb.Length < len) sb.Append(pieces[rnd.Next(pieces.Length)]);
            Invariants(sb.ToString(), 4000);
            Invariants(sb.ToString(), 50);
        }
    }

    [Theory]
    [InlineData(3999)]
    [InlineData(4000)]
    [InlineData(4001)]
    public void Emoji_runs_with_no_spaces_are_cut_between_characters(int prefix) =>
        Invariants(new string('a', prefix) + string.Concat(Enumerable.Repeat("😀", 3000)), 4000);

    [Fact]
    public void Only_whitespace_gives_one_part() => Assert.Single(TelegramBridge.Chunks(new string(' ', 9000)));
}

public class Round10ProbeTimesTests
{
    static readonly DateTime Now = new(2026, 12, 2, 15, 0, 0);

    [Theory]
    [InlineData("12am wake", 2026, 12, 3, 0, 0, "wake")]
    [InlineData("12pm lunch", 2026, 12, 3, 12, 0, "lunch")]
    [InlineData("8 pm call mom", 2026, 12, 2, 20, 0, "call mom")]
    [InlineData("7:30pm x", 2026, 12, 2, 19, 30, "x")]
    [InlineData("15:00 x", 2026, 12, 3, 15, 0, "x")]
    [InlineData("0:05 x", 2026, 12, 3, 0, 5, "x")]
    [InlineData("1h30 x", 2026, 12, 2, 16, 30, "x")]
    [InlineData("1 hour and 30 minutes x", 2026, 12, 2, 16, 30, "x")]
    [InlineData("1.5h x", 2026, 12, 2, 16, 30, "x")]
    [InlineData("1h30 minutes x", 2026, 12, 2, 16, 30, "x")]
    public void Schedule_times(string text, int y, int mo, int d, int h, int mi, string rest)
    {
        Assert.Equal(new DateTime(y, mo, d, h, mi, 0), BubbleWindow.ParseWhen(text, Now, out var r));
        Assert.Equal(rest, r);
    }

    [Theory]
    [InlineData("24:00 x")]
    [InlineData("13pm x")]
    [InlineData("0am x")]
    [InlineData("9:5 x")]
    [InlineData("2 months x")]
    [InlineData("25h x")]
    public void Not_times(string text) => Assert.Null(BubbleWindow.ParseWhen(text, Now, out _));

    [Theory]
    [InlineData("1h 2 tests", 60, "2 tests")]
    [InlineData("90", 90, "")]
    [InlineData("2 hrs", 120, "")]
    [InlineData("1h30m fix it", 90, "fix it")]
    public void Durations(string text, double minutes, string rest)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BubbleWindow.ParseDuration(text, out var r));
        Assert.Equal(rest, r);
    }

    // "1m30" reads as 31 minutes (the glued number is minutes after any unit, not only after hours)
    [Fact]
    public void A_number_glued_after_minutes_is_not_more_minutes() =>
        Assert.NotEqual(TimeSpan.FromMinutes(31), BubbleWindow.ParseDuration("1m30", out _));
}

public class Round10ProbeHintFilterTests
{
    static (string text, List<HintTag> tags) Run(params string[] chunks)
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var sb = new StringBuilder();
        foreach (var c in chunks) sb.Append(f.Feed(c, found));
        sb.Append(f.Flush());
        return (sb.ToString(), found);
    }

    [Fact]
    public void A_closing_tag_split_across_chunks_is_swallowed() =>
        Assert.Equal("a  b", Run("a </act", "ion> b").text);

    [Fact]
    public void Closing_tags_in_code_are_kept()
    {
        Assert.Equal("```\n</hint>\n```", Run("```\n</hi", "nt>\n```").text);
        Assert.Equal("Close it with `</action>`.", Run("Close it with `</action>`.").text);
    }

    [Theory]
    [InlineData("use </hints> here")]
    [InlineData("an <a href=x>link</a> here")]
    [InlineData("</actions> plural")]
    [InlineData("x </action-y> z")]
    [InlineData("a < b and c </ d")]
    [InlineData("i <3 u")]
    public void Lookalikes_pass_through(string text) => Assert.Equal(text, Run(text).text);

    [Fact]
    public void An_unclosed_closing_tag_comes_back_on_flush() => Assert.Equal("x </hint", Run("x </hi", "nt").text);

    [Fact]
    public void A_closing_tag_followed_by_a_new_paragraph_is_text() =>
        Assert.Equal("x </action\n\nnext", Run("x </action\n", "\nnext").text);

    // the model naming a body tag in prose ("ask me for a <mockup>") opens a body that never closes: everything after
    // it in the reply is swallowed and dropped on Flush
    [Fact]
    public void A_body_tag_named_in_prose_does_not_swallow_the_rest_of_the_reply() =>
        Assert.Contains("Thanks", Run("You can ask me for a <mockup> any time. ", "Thanks!").text);

    [Fact]
    public void A_real_mockup_split_mid_closing_tag_is_collected()
    {
        var (text, tags) = Run("before <mockup title=\"x\"><div>hi</div></mock", "up> after");
        Assert.Equal("before  after", text);
        Assert.Equal("<div>hi</div>", Assert.Single(tags).Get("html"));
    }

    [Fact]
    public void A_very_long_unfinished_tag_is_given_back_whole()
    {
        var body = "<hint label=\"" + new string('z', 2500);
        Assert.Equal(body, Run(body).text);
    }
}
