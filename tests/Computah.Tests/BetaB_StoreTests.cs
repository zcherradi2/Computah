using System.IO;
using System.Text.Json;
using Assist;
using Xunit;
using BTurn = Assist.BuiltinSession.Turn;
using BBlock = Assist.BuiltinSession.Block;

namespace Computah.Tests;

/// The session database: decisions, shift state and Telegram topics surviving a restart; unreadable rows.
[Collection("session store")]
public class BetaB_StoreTests
{
    [Fact]
    public void Shift_topic_and_decisions_survive_a_reload()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "hi", null));
        var end = new DateTime(2026, 11, 22, 18, 0, 0);
        rec.Shift = new ShiftState { End = end, Started = end.AddHours(-2), PausedUntil = end.AddHours(-1), Minutes = 120, Goal = "ship it", Remote = true, Held = { "push" } };
        rec.TelegramTopicId = 4242;
        rec.Decisions.Add(new Decision { Id = "D1", Category = "code", Reviewed = true, TelegramMessageId = 55, OlderTelegramMessageIds = { 11, 22 }, Status = "changed", NewAnswer = "tabs", Delivered = true });
        store.Save();

        var again = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        Assert.Equal(end, again.Shift!.End);
        Assert.Equal(end.AddHours(-1), again.Shift.PausedUntil);
        Assert.True(again.Shift.Remote);
        Assert.Equal(new[] { "push" }, again.Shift.Held);
        Assert.Equal(4242, again.TelegramTopicId);
        var d = again.Decisions.Single();
        Assert.Equal(new long[] { 11, 22 }, d.OlderTelegramMessageIds);
        Assert.Equal(55, d.TelegramMessageId);
        Assert.True(d.Reviewed && d.Delivered);
        Assert.Equal("code", d.Category);

        // the shift ends and the topic is forgotten: both cleared in the database too
        again.Shift = null;
        again.TelegramTopicId = null;
        var s2 = SessionStore.Load();
        var r2 = s2.Sessions.Single(s => s.Id == rec.Id);
        r2.Shift = null; r2.TelegramTopicId = null;
        s2.Save();
        var r3 = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        Assert.Null(r3.Shift);
        Assert.Null(r3.TelegramTopicId);
        Cleanup(rec.Id);
    }

    [Fact]
    public void Shorter_history_is_rewritten_and_later_turns_append()
    {
        var store = SessionStore.Load();
        var rec = store.Create("claude");
        for (int i = 0; i < 4; i++) rec.History.Add(new Turn(i % 2 == 0, "t" + i, null));
        store.Save();
        rec.History.RemoveRange(1, 3);
        rec.History.Add(new Turn(false, "new", "file.txt"));
        store.Save();
        var again = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        Assert.Equal(new[] { "t0", "new" }, again.History.Select(t => t.Text));
        Assert.Equal("file.txt", again.History[1].Attach);
        Assert.Equal(2, again.SavedTurns);
        Cleanup(rec.Id);
    }

    [Theory]
    [InlineData("decisions", "{not json")]
    [InlineData("shift", "[1,2]")]
    [InlineData("created", "yesterday-ish")]
    public void An_unreadable_row_is_skipped_kept_and_others_still_load(string column, string bad)
    {
        var store = SessionStore.Load();
        var good = store.Create("claude");
        good.History.Add(new Turn(true, "fine", null));
        var broken = store.Create("claude");
        broken.History.Add(new Turn(true, "broken", null));
        store.Save();
        Db.With(c => Db.Exec(c, $"UPDATE sessions SET {column}=$v WHERE id=$id", ("$v", bad), ("$id", broken.Id)));

        var loaded = SessionStore.Load();
        Assert.Contains(loaded.Sessions, s => s.Id == good.Id);
        Assert.DoesNotContain(loaded.Sessions, s => s.Id == broken.Id);
        loaded.Save();   // must not treat the unreadable one as deleted
        var rows = Db.With(c => { using var cmd = Db.Cmd(c, "SELECT COUNT(*) FROM session_turns WHERE session_id=$id", ("$id", broken.Id)); return Convert.ToInt32(cmd.ExecuteScalar()); });
        Assert.Equal(1, rows);
        Assert.Equal(bad, Db.With(c => { using var cmd = Db.Cmd(c, $"SELECT {column} FROM sessions WHERE id=$id", ("$id", broken.Id)); return cmd.ExecuteScalar() as string; }));
        Cleanup(good.Id);
        Cleanup(broken.Id);
    }

    [Fact]
    public void Deleting_a_session_removes_its_turns_and_agent_thread()
    {
        var store = SessionStore.Load();
        var rec = store.Create("computah");
        rec.History.Add(new Turn(true, "x", null));
        var thread = "betab" + Guid.NewGuid().ToString("N");
        rec.AgentSessionId = thread;
        Threads.Save(thread, new List<BTurn> { new() { Role = "user", Blocks = { new BBlock { Type = "text", Text = "hello" } } } });
        store.FocusedId = rec.Id;
        store.Save();
        Assert.NotNull(Threads.Load(thread));
        store.Remove(rec);
        Assert.NotEqual(rec.Id, store.FocusedId);
        store.Save();
        Assert.DoesNotContain(SessionStore.Load().Sessions, s => s.Id == rec.Id);
        Assert.Null(Threads.Load(thread));
    }

    [Fact]
    public void Thread_images_go_to_files_and_come_back()
    {
        var thread = "betab" + Guid.NewGuid().ToString("N");
        var data = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        var turns = new List<BTurn> { new() { Role = "user", Blocks = { new BBlock { Type = "image", Data = data, MediaType = "image/png" }, new BBlock { Type = "text", Text = "see" } } } };
        Threads.Save(thread, turns);
        var back = Threads.Load(thread)!;
        var img = back[0].Blocks[0];
        Assert.Null(img.Data);
        Assert.EndsWith(".png", img.ImagePath);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(img.ImagePath!));
        // Save only appends: saving the same list again adds nothing
        Threads.Save(thread, back);
        Assert.Single(Threads.Load(thread)!);
        Db.With(c => Threads.Delete(c, thread));
        Assert.False(Directory.Exists(Path.Combine(Db.ImagesDir, thread)));
    }

    [Fact]
    public void One_bad_thread_row_does_not_lose_the_conversation()
    {
        var thread = "betab" + Guid.NewGuid().ToString("N");
        var turns = new List<BTurn>
        {
            new() { Role = "user", Blocks = { new BBlock { Type = "text", Text = "one" } } },
            new() { Role = "assistant", Blocks = { new BBlock { Type = "text", Text = "two" } } },
            new() { Role = "user", Blocks = { new BBlock { Type = "text", Text = "three" } } },
        };
        Threads.Save(thread, turns);
        Db.With(c => Db.Exec(c, "UPDATE thread_turns SET blocks='{oops' WHERE thread_id=$t AND seq=1", ("$t", thread)));
        var back = Threads.Load(thread);
        Assert.NotNull(back);
        Assert.Contains(back!, t => t.Blocks.Any(b => b.Text == "one"));
    }

    static void Cleanup(string id)
    {
        var s = SessionStore.Load();
        if (s.Sessions.FirstOrDefault(r => r.Id == id) is { } r) { s.Remove(r); s.Save(); }
        Db.With(c =>
        {
            Db.Exec(c, "DELETE FROM sessions WHERE id=$s", ("$s", id));
            Db.Exec(c, "DELETE FROM session_turns WHERE session_id=$s", ("$s", id));
        });
    }
}
