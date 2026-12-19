using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("session store")]
public class RemoteAndMetaTests
{
    [Fact]
    public void Computah_command_targets_a_session_by_code_or_starts_a_new_one()
    {
        var a = new SessionRecord { Id = "a3f9aaaaaaaa", Name = "ladder" };
        var all = new[] { a, new SessionRecord { Id = "b7c2bbbb" } };
        var (rec, msg) = TelegramControl.ParseComputah(all, "a3f9 add a --json flag");
        Assert.Same(a, rec);
        Assert.Equal("add a --json flag", msg);

        (rec, msg) = TelegramControl.ParseComputah(all, "check my calendar for tomorrow");
        Assert.Null(rec);
        Assert.Equal("check my calendar for tomorrow", msg);

        (rec, msg) = TelegramControl.ParseComputah(all, "beef is a word, not a session");  // looks like hex, matches nothing
        Assert.Null(rec);
        Assert.Equal("beef is a word, not a session", msg);
    }

    [Fact]
    public void Meta_answers_parse_with_screenshots()
    {
        var a = Meta.Parse("{\"reply\": \"2 sessions are working.\", \"screenshots\": [1, 1, 2]}");
        Assert.Equal("2 sessions are working.", a.Reply);
        Assert.Equal(new[] { 1, 2 }, a.Screenshots);
        Assert.Equal("plain text", Meta.Parse("plain text").Reply);
    }

    [Fact]
    public void Snapshot_lists_monitors_sessions_and_codes()
    {
        var store = SessionStore.Load();
        var rec = store.Create("computah-deepseek");
        rec.Name = "Word ladder solver";
        rec.History.Add(new Turn(true, "hi", null));
        rec.Decisions.Add(new Decision { Id = "D1", Answer = "x" });
        var snap = Meta.Snapshot(store);
        Assert.Contains("MONITORS:", snap);
        Assert.Contains("monitor 1:", snap);
        Assert.Contains($"[{TelegramControl.Code(rec)}] \"Word ladder solver\"", snap);
        Assert.Contains("1 decisions waiting", snap);
        Assert.Contains("closed (not running)", snap);
        Assert.Contains(snap, Meta.BuildPrompt("how many sessions?", snap));
    }

    [Fact]
    public void Live_meta_question_when_asked()
    {
        if (Environment.GetEnvironmentVariable("META_LIVE") is not { } outFile) return;
        var store = SessionStore.Load();
        var rec = store.Create("computah-deepseek");
        rec.Name = "Word ladder solver";
        rec.History.Add(new Turn(true, "hi", null));
        var a = Meta.AskAsync("how many sessions are there, and send me a screen of the current monitor", store).GetAwaiter().GetResult();
        File.WriteAllText(outFile, a.Reply + "\nscreens: " + string.Join(",", a.Screenshots));
    }
}
