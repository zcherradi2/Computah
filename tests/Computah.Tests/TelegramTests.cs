using System.Text.Json;
using Assist;
using Xunit;

namespace Computah.Tests;

public class TelegramTests
{
    [Fact]
    public void Parses_a_group_reply()
    {
        using var doc = JsonDocument.Parse("""
            {"update_id": 5, "message": {"message_id": 77, "text": "use common words",
              "chat": {"id": -1001, "title": "Computah ops", "type": "supergroup"},
              "from": {"id": 42, "is_bot": false, "first_name": "Zak"},
              "reply_to_message": {"message_id": 70, "text": "D2 ..."}}}
            """);
        var m = TelegramBridge.Parse(doc.RootElement)!;
        Assert.Equal(-1001, m.ChatId);
        Assert.Equal("Computah ops", m.ChatTitle);
        Assert.Equal(42, m.FromId);
        Assert.Equal(70, m.ReplyTo);
        Assert.Equal("use common words", m.Text);
        Assert.False(m.FromBot);
    }

    [Fact]
    public void Ignores_updates_without_text()
    {
        using var doc = JsonDocument.Parse("""{"update_id": 6, "message": {"message_id": 1, "chat": {"id": 1}, "photo": []}}""");
        Assert.Null(TelegramBridge.Parse(doc.RootElement));
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("OK!", true)]
    [InlineData("keep", true)]
    [InlineData("👍", true)]
    [InlineData("no, use JSON", false)]
    [InlineData("okay but shorter", false)]
    public void Keep_words(string text, bool keep) => Assert.Equal(keep, TelegramControl.IsKeep(text));

    [Fact]
    public void A_reply_answers_the_decision_it_replies_to()
    {
        var rec = new SessionRecord { Name = "ladder" };
        rec.Decisions.Add(new Decision { Id = "D1", Answer = "pretty", TelegramMessageId = 70 });
        rec.Decisions.Add(new Decision { Id = "D2", Answer = "alphabetical", TelegramMessageId = 71, Delivered = true });
        var other = new SessionRecord();

        var hit = TelegramControl.Answer(new[] { other, rec }, 71, " common words ");
        Assert.NotNull(hit);
        Assert.Equal("D2", hit!.Value.D.Id);
        Assert.Equal("changed", rec.Decisions[1].Status);
        Assert.Equal("common words", rec.Decisions[1].NewAnswer);
        Assert.False(rec.Decisions[1].Delivered); // waits for the shift or /notifyAgent

        TelegramControl.Answer(new[] { rec }, 70, "ok");
        Assert.Equal("accepted", rec.Decisions[0].Status);

        Assert.Null(TelegramControl.Answer(new[] { rec }, 999, "hello")); // not a decision message
    }
}

public class TelegramSetupTests
{
    [Theory]
    [InlineData("123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw", "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw")]
    [InlineData("  123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw \n", "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw")]
    [InlineData("Done! Congratulations on your new bot. Use this token to access the HTTP API:\n123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw\nKeep your token secure", "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw")]
    [InlineData("https://api.telegram.org/bot123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw/getMe", "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw")]
    [InlineData("hello", null)]
    [InlineData("", null)]
    public void Finds_the_token_in_what_was_pasted(string pasted, string? token) => Assert.Equal(token, TelegramSetup.Extract(pasted));
}

public class TelegramRepostTests
{
    [Fact]
    public void A_reply_to_an_older_post_of_a_decision_still_counts()
    {
        var rec = new SessionRecord();
        rec.Decisions.Add(new Decision { Id = "D1", Answer = "pretty", TelegramMessageId = 90, OlderTelegramMessageIds = { 70 } });
        Assert.NotNull(TelegramControl.Answer(new[] { rec }, 70, "json please"));
        Assert.Equal("json please", rec.Decisions[0].NewAnswer);
    }
}

public class TelegramKeepTests
{
    static SessionRecord Rec(string id, string name, int n, params int[] kept)
    {
        var r = new SessionRecord { Id = id, Name = name };
        for (int i = 1; i <= n; i++) r.Decisions.Add(new Decision { Id = $"D{i}", Answer = "a" + i, Status = kept.Contains(i) ? "accepted" : "pending" });
        return r;
    }

    [Theory]
    [InlineData("D1..D3 D5", new[] { 1, 2, 3, 5 }, "")]
    [InlineData("a3f9 D1-D3, D8..10", new[] { 1, 2, 3, 8, 9, 10 }, "a3f9")]
    [InlineData("ladder 4", new[] { 4 }, "ladder")]
    [InlineData("D3..D1", new[] { 1, 2, 3 }, "")]
    [InlineData("4821 D2", new[] { 2 }, "4821")]
    [InlineData("word ladder", new int[0], "word ladder")]
    public void Parses_ranges_and_the_session(string args, int[] ids, string selector)
    {
        var (got, sel) = TelegramControl.ParseKeepArgs(args);
        Assert.Equal(ids, got);
        Assert.Equal(selector, sel);
    }

    [Fact]
    public void Finds_the_session_by_code_title_reply_or_the_only_one_waiting()
    {
        var a = Rec("a3f9aaaa", "Word ladder solver", 3);
        var b = Rec("b7c2bbbb", "Telegram bot setup", 12);
        b.Decisions[0].TelegramMessageId = 500;
        var all = new[] { a, b };
        Assert.Same(a, TelegramControl.FindSession(all, "a3f9", null).Rec);
        Assert.Same(b, TelegramControl.FindSession(all, "telegram", null).Rec);
        Assert.Same(b, TelegramControl.FindSession(all, "", 500).Rec);
        var (none, problem) = TelegramControl.FindSession(all, "", null);
        Assert.Null(none);
        Assert.Contains("a3f9", problem);                      // asks which, listing the codes
        Assert.Same(a, TelegramControl.FindSession(new[] { a, Rec("c", "done", 1, 1) }, "", null).Rec); // the only one waiting
    }

    [Fact]
    public void Keeps_only_the_named_decisions_of_one_session()
    {
        var r = Rec("a3f9", "ladder", 12, 4);
        var (kept, skipped) = TelegramControl.Keep(r, new SortedSet<int> { 1, 2, 3, 4, 13 });
        Assert.Equal(new[] { "D1", "D2", "D3" }, kept.Select(d => d.Id));
        Assert.Contains("D4 (already kept)", skipped);
        Assert.Contains("D13 (no such decision)", skipped);
        Assert.Equal(8, r.Decisions.Count(d => d.Status == "pending"));
        var (all, _) = TelegramControl.Keep(r, null);
        Assert.Equal(8, all.Count);
    }
}

[Collection("session store")]
public class TelegramTopicTests
{
    [Fact]
    public void A_plain_message_in_a_topic_is_not_a_reply()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"update_id": 1, "message": {"message_id": 50, "text": "add a --json flag", "message_thread_id": 40, "is_topic_message": true,
              "chat": {"id": -100, "title": "ops", "is_forum": true}, "from": {"id": 42, "is_bot": false, "first_name": "Z"},
              "reply_to_message": {"message_id": 40}}}
            """);
        var m = TelegramBridge.Parse(doc.RootElement)!;
        Assert.Equal(40, m.ThreadId);
        Assert.True(m.IsForum);
        Assert.Null(m.ReplyTo);        // the topic's first message, not a real reply
    }

    [Fact]
    public void A_real_reply_inside_a_topic_keeps_its_target()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"update_id": 2, "message": {"message_id": 51, "text": "ok", "message_thread_id": 40, "is_topic_message": true,
              "chat": {"id": -100, "title": "ops", "is_forum": true}, "from": {"id": 42, "is_bot": false, "first_name": "Z"},
              "reply_to_message": {"message_id": 47}}}
            """);
        var m = TelegramBridge.Parse(doc.RootElement)!;
        Assert.Equal(47, m.ReplyTo);   // e.g. a decision message in that topic
    }

    [Fact]
    public void Topic_ids_survive_a_save_and_reload()
    {
        var store = SessionStore.Load();
        var rec = store.Create("computah-deepseek");
        rec.History.Add(new Turn(true, "hi", null));
        rec.TelegramTopicId = 1234;
        store.Save();
        Assert.Equal(1234, SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).TelegramTopicId);
        Assert.EndsWith($"[{TelegramControl.Code(rec)}]", TelegramControl.TopicTitle(rec));
    }
}

public class TelegramShiftTests
{
    [Fact]
    public void A_shift_with_a_task_parses_its_length_and_task()
    {
        Assert.Equal(TimeSpan.FromHours(1), BubbleWindow.ParseDuration("1h build the landing page", out var task));
        Assert.Equal("build the landing page", task);
        Assert.Null(BubbleWindow.ParseDuration("off", out _));
    }

    [Fact]
    public void A_code_before_the_length_picks_the_session()
    {
        var a = new SessionRecord { Id = "0c95aaaa", Name = "song" };
        var (rec, rest) = TelegramControl.ParseComputah(new[] { a }, "0c95 30m finish the mix notes");
        Assert.Same(a, rec);
        Assert.Equal("30m finish the mix notes", rest);
    }
}

public class TelegramPairingTests
{
    [Fact]
    public void A_pairing_code_works_once_and_only_when_right()
    {
        var t = new TelegramControl(new SessionStore(), _ => null, () => { });
        Assert.False(t.UsePairingCode("123456"));            // none issued yet
        var code = t.NewPairingCode();
        Assert.Equal(8, code.Length);
        Assert.False(t.UsePairingCode(code == "11111111" ? "22222222" : "11111111"));
        Assert.True(t.UsePairingCode(code));
        Assert.False(t.UsePairingCode(code));                // used up
    }
}

public class TelegramPairingLockTests
{
    [Fact]
    public void Five_wrong_codes_kill_the_code()
    {
        var t = new TelegramControl(new SessionStore(), _ => null, () => { });
        var code = t.NewPairingCode();
        Assert.Equal(8, code.Length);
        for (int i = 0; i < 5; i++) Assert.False(t.UsePairingCode("00000000"));
        Assert.False(t.UsePairingCode(code));   // dead now
    }

    [Fact]
    public void Loading_mcp_servers_needs_confirmation()
    {
        var (ok, _) = MetaSettings.Validate(new Dictionary<string, string> { ["loadMcpServers"] = "true" }, new Settings { LoadMcpServers = false });
        Assert.True(ok.Single().Risky);
    }
}
