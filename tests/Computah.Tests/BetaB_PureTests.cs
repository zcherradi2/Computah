using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Assist;
using Xunit;
using BTurn = Assist.BuiltinSession.Turn;
using BBlock = Assist.BuiltinSession.Block;

namespace Computah.Tests;

/// Pure logic (no shared files): Telegram command parsing, conversation repair, usage limits, Responsible/Profile
/// parsing, model choice, shift helpers.
public class BetaB_TelegramParsingTests
{
    static SessionRecord Rec(string id, string title, int decisions = 0)
    {
        var r = new SessionRecord { Id = id, Name = title };
        for (int i = 1; i <= decisions; i++) r.Decisions.Add(new Decision { Id = "D" + i, Question = "q" + i, Answer = "a" + i });
        return r;
    }

    [Theory]
    [InlineData("8-10", new[] { 8, 9, 10 })]       // the form develop.md documents: "/keep D1..D3 D5 8-10"
    [InlineData("1..3", new[] { 1, 2, 3 })]
    [InlineData("12-14", new[] { 12, 13, 14 })]
    [Trait("bug", "keep-ranges")]
    public void Bare_number_ranges_are_decisions_not_a_session_code(string args, int[] ids)
    {
        var (got, sel) = TelegramControl.ParseKeepArgs(args);
        Assert.Equal(ids, got);
        Assert.Equal("", sel);
    }

    [Theory]
    [InlineData("D1..D3 D5", new[] { 1, 2, 3, 5 }, "")]
    [InlineData("d2 D4", new[] { 2, 4 }, "")]
    [InlineData("D1–D3", new[] { 1, 2, 3 }, "")]        // en dash from phone keyboards
    [InlineData("D1,D2,", new[] { 1, 2 }, "")]
    [InlineData("12345 D1", new[] { 1 }, "12345")]
    [InlineData("", new int[0], "")]
    public void Keep_args_parse(string args, int[] ids, string selector)
    {
        var (got, sel) = TelegramControl.ParseKeepArgs(args);
        Assert.Equal(ids, got);
        Assert.Equal(selector, sel);
    }

    [Fact]
    public void Huge_ranges_are_capped()
    {
        var (got, _) = TelegramControl.ParseKeepArgs("D1..D100000");
        Assert.Equal(500, got.Count);
    }

    [Fact]
    public void Computah_command_finds_the_session_by_code()
    {
        var a = Rec("a3f9aaaa", "A");
        var b = Rec("b7c2bbbb", "B");
        var (rec, msg) = TelegramControl.ParseComputah(new[] { a, b }, "  A3F9 fix the bug ");
        Assert.Same(a, rec);
        Assert.Equal("fix the bug", msg);
        Assert.Equal((null, "beef up the tests"), TelegramControl.ParseComputah(new[] { a, b }, "beef up the tests"));
        var (only, empty) = TelegramControl.ParseComputah(new[] { a, b }, "b7c2");
        Assert.Same(b, only);
        Assert.Equal("", empty);
    }

    [Fact]
    public void Ambiguous_codes_start_a_new_session()
    {
        var a = Rec("a3f9aaaa", "A");
        var b = Rec("a3f9bbbb", "B");
        var (rec, msg) = TelegramControl.ParseComputah(new[] { a, b }, "a3f9 hi");
        Assert.Null(rec);
        Assert.Equal("a3f9 hi", msg);
    }

    [Fact]
    public void Code_followed_by_a_new_line_still_targets_the_session()
    {
        var a = Rec("a3f9aaaa", "A");
        var (rec, msg) = TelegramControl.ParseComputah(new[] { a }, "a3f9\nfix it");
        Assert.Same(a, rec);
        Assert.Equal("fix it", msg);
    }

    [Theory]
    [InlineData("ok"), InlineData("OK."), InlineData("Okay!"), InlineData(" yes "), InlineData("👍"), InlineData("✅"), InlineData("keep")]
    public void Keep_words(string t) => Assert.True(TelegramControl.IsKeep(t));

    [Theory]
    [InlineData("no, use blue"), InlineData("ok but use blue"), InlineData("blue")]
    public void Real_answers_are_not_keep(string t) => Assert.False(TelegramControl.IsKeep(t));

    [Theory]
    [InlineData("keep it"), InlineData("ok thanks"), InlineData("sounds good"), InlineData("👍🏻")]
    public void Natural_keep_replies(string t) => Assert.True(TelegramControl.IsKeep(t));

    [Fact]
    public void Reply_answers_the_decision_including_reposted_ones()
    {
        var a = Rec("a3f9aaaa", "A", 2);
        a.Decisions[1].TelegramMessageId = 900;
        a.Decisions[1].OlderTelegramMessageIds.Add(700);
        var hit = TelegramControl.Answer(new[] { a }, 700, "  use tabs ");
        Assert.NotNull(hit);
        Assert.Equal("changed", a.Decisions[1].Status);
        Assert.Equal("use tabs", a.Decisions[1].NewAnswer);
        Assert.False(a.Decisions[1].Delivered);
        Assert.True(a.Decisions[1].Reviewed);
        // then "ok" on the new post: kept, the earlier change undone
        TelegramControl.Answer(new[] { a }, 900, "ok");
        Assert.Equal("accepted", a.Decisions[1].Status);
        Assert.Null(a.Decisions[1].NewAnswer);
        Assert.Null(TelegramControl.Answer(new[] { a }, 123, "ok"));
        Assert.Null(TelegramControl.Answer(new[] { a }, 900, "   "));
    }

    [Fact]
    public void Keep_by_number_reports_unknown_and_done_ones()
    {
        var a = Rec("a3f9aaaa", "A", 3);
        a.Decisions[2].Status = "changed";
        var (kept, skipped) = TelegramControl.Keep(a, new SortedSet<int> { 1, 3, 9 });
        Assert.Equal(new[] { "D1" }, kept.Select(d => d.Id));
        Assert.Equal(2, skipped.Count);
        Assert.True(a.Decisions[0].Reviewed);
        var (all, _) = TelegramControl.Keep(a, null);
        Assert.Equal(new[] { "D2" }, all.Select(d => d.Id));
        Assert.False(a.Decisions[1].Reviewed);   // bulk keep doesn't count as reviewed
    }

    [Fact]
    public void Code_of_a_short_id() => Assert.Equal("ab", TelegramControl.Code(new SessionRecord { Id = "ab" }));
}

public class BetaB_ConversationRepairTests
{
    static BBlock Text(string t) => new() { Type = "text", Text = t };
    static BBlock Use(string id) => new() { Type = "tool_use", Id = id, Name = "shell", InputJson = "{}" };
    static BBlock Result(string id) => new() { Type = "tool_result", ToolUseId = id, Text = "done" };

    [Fact]
    public void Missing_results_are_added_first_and_repair_is_idempotent()
    {
        var turns = new List<BTurn>
        {
            new() { Role = "user", Blocks = { Text("go") } },
            new() { Role = "assistant", Blocks = { Use("a"), Use("b") } },
            new() { Role = "user", Blocks = { Result("b"), Text("next") } },
            new() { Role = "assistant", Blocks = { Use("c") } },
        };
        Assert.Equal(2, BuiltinSession.RepairDangling(turns));
        Assert.Equal("a", turns[2].Blocks[0].ToolUseId);
        Assert.True(turns[2].Blocks[0].IsError);
        Assert.Equal(5, turns.Count);
        Assert.Equal("c", turns[4].Blocks.Single().ToolUseId);
        Assert.Equal(0, BuiltinSession.RepairDangling(turns));
    }

    [Fact]
    public void Two_assistant_turns_in_a_row_get_a_result_turn_between()
    {
        var turns = new List<BTurn>
        {
            new() { Role = "assistant", Blocks = { Use("a") } },
            new() { Role = "assistant", Blocks = { Text("hi") } },
        };
        Assert.Equal(1, BuiltinSession.RepairDangling(turns));
        Assert.Equal(new[] { "assistant", "user", "assistant" }, turns.Select(t => t.Role));
    }

    [Fact]
    public void Declined_tail_is_replaced_and_tool_results_stay_answered()
    {
        var turns = new List<BTurn>
        {
            new() { Role = "user", Blocks = { Text("first") } },
            new() { Role = "assistant", Blocks = { Text("sure"), Use("x") } },
            new() { Role = "user", Blocks = { Result("x"), new BBlock { Type = "image", Data = "AAAA" }, Text("bad request") } },
            new() { Role = "assistant", Blocks = { new BBlock { Type = "thinking", Text = "" }, Text("  ") } },
        };
        Assert.Equal(2, BuiltinSession.DropDeclined(turns));
        Assert.Equal(3, turns.Count);
        var last = turns[^1];
        Assert.Equal("user", last.Role);
        Assert.Equal("x", last.Blocks[0].ToolUseId);
        Assert.DoesNotContain(last.Blocks, b => b.Type == "image" || b.Text == "bad request");
        Assert.Equal(0, BuiltinSession.RepairDangling(turns));
    }

    [Fact]
    public void Nothing_to_drop_after_a_real_reply()
    {
        var turns = new List<BTurn> { new() { Role = "user", Blocks = { Text("a") } }, new() { Role = "assistant", Blocks = { Text("b") } } };
        Assert.Equal(0, BuiltinSession.DropDeclined(turns));
        Assert.Equal(2, turns.Count);
    }

    [Fact]
    public void Forgetful_mode_shortens_big_tool_texts_only_when_asked()
    {
        var big = new string('x', BuiltinSession.BigToolChars + 10);
        var t = new BTurn { Role = "user", Blocks = { new BBlock { Type = "tool_result", ToolUseId = "t1", Text = big } } };
        var kept = BuiltinSession.ToParam(t, false, false, false, out var rw1);
        Assert.False(rw1);
        BuiltinSession.ToParam(t, false, false, false, out var rw2, dropToolTexts: true);
        Assert.True(rw2);
        var note = BuiltinSession.Forgotten(big, "t1", "output");
        Assert.StartsWith(new string('x', 300), note);
        Assert.Contains("recall(id=\"t1\")", note);
    }

    [Fact]
    public void Empty_turn_still_has_content_and_missing_images_are_noted_once()
    {
        var t = new BTurn { Role = "user", Blocks = { new BBlock { Type = "image", ImagePath = @"C:\nope\missing.jpg" }, new BBlock { Type = "image", ImagePath = @"C:\nope\missing2.jpg" } } };
        var p = BuiltinSession.ToParam(t, false, false, false, out var rewritten);
        Assert.True(rewritten);
        Assert.NotNull(p);
        var empty = BuiltinSession.ToParam(new BTurn { Role = "assistant" }, false, false, false, out _);
        Assert.NotNull(empty);
    }

    [Fact]
    public void Trim_points_never_move_back_or_past_the_history()
    {
        var h = new List<BTurn>();
        for (int i = 0; i < 6; i++) h.Add(new BTurn { Role = i % 2 == 0 ? "user" : "assistant", Blocks = { Text("hi " + i) } });
        var (s, l, t) = BuiltinSession.TrimPoints(h, 100, 100, 100);
        Assert.Equal((6, 6, 6), (s, l, t));
        Assert.Equal((2, 3, 0), BuiltinSession.TrimPoints(h, 2, 3));
    }

    [Fact]
    public void Many_screenshots_get_trimmed_but_the_last_three_stay()
    {
        var h = new List<BTurn>();
        for (int i = 0; i < 90; i++)
        {
            h.Add(new BTurn { Role = "user", Blocks = { new BBlock { Type = "image", Data = "AAAA" }, Text("look " + i) } });
            h.Add(new BTurn { Role = "assistant", Blocks = { Text("ok") } });
        }
        var (shots, _, _) = BuiltinSession.TrimPoints(h, 0, 0);
        Assert.True(shots > 0);
        var keptShots = h.Skip(shots).Count(t => t.Blocks.Any(b => b.Type == "image"));
        Assert.Equal(BuiltinSession.KeepScreenshots, keptShots);
    }
}

public class BetaB_UsageLimitTests
{
    static readonly DateTime Now = new(2026, 11, 22, 15, 0, 0);

    [Theory]
    [InlineData("Rate limit exceeded. Please retry in 90 seconds.", 1.5)]
    [InlineData("429 Too Many Requests: try again in 2 minutes", 2)]
    [InlineData("You've hit your usage limit. try again in 1.5 hours", 90)]
    [InlineData("quota exceeded; resets in about 3 hrs", 180)]
    [InlineData("You've hit your usage limit. Upgrade to Pro or try again in 2 days", 2880)]
    public void Durations(string msg, double minutes) => Assert.Equal(Now.AddMinutes(minutes), UsageLimit.ResumeAt(msg, Now));

    [Fact]
    public void A_date_already_past_resumes_in_a_minute()
        => Assert.Equal(Now.AddMinutes(1), UsageLimit.ResumeAt("usage limit reached, try again at Jan 2nd, 2020 7:38 PM.", Now));

    [Fact]
    public void Full_dates_parse_with_any_ui_culture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");
            Assert.Equal(new DateTime(2026, 12, 21, 19, 38, 0), UsageLimit.ParseWhen("Dec 21st, 2026 7:38 PM", Now));
            Assert.Equal(new DateTime(2026, 11, 23, 9, 0, 0), UsageLimit.ParseWhen("9:00 AM", Now));   // past today: tomorrow
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public void Not_a_limit() => Assert.Null(UsageLimit.ResumeAt("connection reset by peer, try again in 5 minutes", Now));

    // Claude Code's own limit messages (the default CLI agent): a reset time is given but not understood, so the shift
    // waits a blind 30 minutes (or, for the last one, doesn't pause at all and keeps retrying into the limit).
    [Theory]
    [InlineData("Claude usage limit reached. Your limit will reset at 7pm (Europe/Paris).")]
    [InlineData("5-hour limit reached ∙ resets 7pm")]
    [InlineData("You've hit your limit · resets 7pm")]
    public void Claude_code_reset_times(string msg)
        => Assert.Equal(new DateTime(2026, 11, 22, 19, 0, 0), UsageLimit.ResumeAt(msg, Now));

    [Fact]
    public void Claude_code_epoch_form()
    {
        var at = new DateTimeOffset(2026, 11, 22, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal(at.LocalDateTime, UsageLimit.ResumeAt($"Claude AI usage limit reached|{at.ToUnixTimeSeconds()}", Now));
    }

    [Fact]
    public void Compound_and_short_durations()
    {
        Assert.Equal(Now.AddMinutes(90), UsageLimit.ResumeAt("rate limit: try again in 1 hour 30 minutes", Now));
        Assert.Equal(Now.AddHours(5), UsageLimit.ResumeAt("usage limit reached, try again in 5h", Now));
    }
}

public class BetaB_ResponsibleTests
{
    [Fact]
    public void Plain_text_is_the_reply()
    {
        var a = Responsible.Parse("Go ahead with the blue theme.");
        Assert.Equal("Go ahead with the blue theme.", a!.Reply);
        Assert.Empty(a.Decisions);
        Assert.Null(Responsible.Parse("   "));
    }

    [Fact]
    public void Json_in_a_code_fence_with_odd_values()
    {
        var a = Responsible.Parse("```json\n{\"reply\": \"\", \"decisions\": [{\"question\": \"Color?\", \"answer\": \" blue \", \"confidence\": \"HIGH\", \"category\": \"Wording\"}," +
                                  "{\"question\": \"skip\", \"answer\": \"\"}, {\"answer\": \"tabs\", \"confidence\": \"sure\", \"category\": \"nope\"}]}\n```");
        Assert.Equal(2, a!.Decisions.Count);
        Assert.Equal("blue", a.Decisions[0].Answer);
        Assert.Equal("high", a.Decisions[0].Confidence);
        Assert.Equal("wording", a.Decisions[0].Category);
        Assert.Equal("medium", a.Decisions[1].Confidence);
        Assert.Equal("other", a.Decisions[1].Category);
        Assert.Equal("blue tabs", a.Reply);     // no reply: the decisions say it
        Assert.Null(Responsible.Parse("{\"reply\": \"\", \"decisions\": []}"));
    }

    [Theory]
    [InlineData("{\"reply\": 42}")]
    [InlineData("{\"reply\": {\"text\": \"go\"}}")]
    [InlineData("{\"reply\": \"go\", \"decisions\": [\"use blue\"]}")]
    public void Wrong_value_types_do_not_throw(string json)
    {
        var ex = Record.Exception(() => Responsible.Parse(json));
        Assert.Null(ex);
    }

    [Fact]
    public void Track_record_counts_only_reviewed_ones()
    {
        var ds = new[]
        {
            new Decision { Category = "code", Status = "accepted", Reviewed = true },
            new Decision { Category = "code", Status = "changed", Reviewed = true },
            new Decision { Category = "code", Status = "accepted", Reviewed = false },
            new Decision { Category = "weird", Status = "accepted", Reviewed = true },
            new Decision { Category = "files", Status = "pending", Reviewed = true },
        };
        var tr = Responsible.TrackRecord(ds);
        Assert.Equal(("code", 2, 1), tr[0]);
        Assert.Equal(("other", 1, 1), tr[1]);
        Assert.Equal(2, tr.Count);
    }

    [Fact]
    public void Prompt_keeps_the_latest_and_clips_long_text()
    {
        var said = Enumerable.Range(1, 20).Select(i => "msg" + i).ToList();
        var p = Responsible.BuildPrompt("goal", said, Array.Empty<ResponsibleDecision>(), new string('w', 7000), "18:00", 60);
        Assert.Contains("msg20", p);
        Assert.DoesNotContain("- msg8\n", p);
        Assert.Contains("(none yet)", p);
        Assert.Contains(new string('w', 6000) + "…", p);
        Assert.Contains("(Computah has no profile of them yet)", p);
        Assert.Contains("3 times in a row", Responsible.BuildPrompt("g", said, Array.Empty<ResponsibleDecision>(), "w", "18:00", 60, idleTurns: 3));
    }
}

public class BetaB_ProfileTests
{
    static Profile.Op Add(string t, string? cat = null) => new("add", null, t, cat);

    [Fact]
    public void Adds_skip_duplicates_and_clip()
    {
        var p = new Profile();
        p.Facts.Add(new Profile.Fact { Id = "f0", Text = "Uses VS Code.", Source = "user" });
        var summary = p.Apply(new[] { Add("uses vs code"), Add("  Works   at\nAcme ", "WORK"), Add("Works at Acme!"), Add(new string('a', 300), "skills"), Add("   ") });
        Assert.Equal(3, p.Facts.Count);
        Assert.Equal("Works at Acme", p.Facts[1].Text);
        Assert.Equal("other", p.Facts[1].Category);   // category must already be lower case (Parse lowercases)
        Assert.Equal(Profile.MaxFactLength + 1, p.Facts[2].Text.Length);
        Assert.Contains("2 new", summary);
        Assert.Equal(new[] { "f0", "f1", "f2" }, p.Facts.Select(f => f.Id));
    }

    [Fact]
    public void Changes_to_existing_facts_are_only_suggested_and_user_facts_are_safe()
    {
        var p = new Profile();
        p.Apply(new[] { Add("Lives in Paris", "context") });
        p.Facts.Add(new Profile.Fact { Id = "u1", Text = "Prefers French", Source = "user" });
        var id = p.Facts[0].Id;
        p.Apply(new[] { new Profile.Op("update", id, "Lives in Lyon", null), new Profile.Op("update", "u1", "Prefers English", null), new Profile.Op("remove", "u1", null, null) });
        Assert.Equal("Lives in Paris", p.Facts[0].Text);
        Assert.Single(p.Suggestions);
        // a later removal replaces the update suggestion for the same fact
        p.Apply(new[] { new Profile.Op("remove", id, null, null) });
        Assert.Single(p.Suggestions);
        Assert.Equal("remove", p.Suggestions[0].Kind);
        p.Accept(p.Suggestions[0]);
        Assert.DoesNotContain(p.Facts, f => f.Id == id);
        Assert.Contains(p.Facts, f => f.Id == "u1" && f.Text == "Prefers French");
        Assert.Empty(p.Suggestions);
    }

    [Fact]
    public void Full_profile_drops_the_oldest_learned_fact_and_its_suggestion()
    {
        var p = new Profile();
        p.Facts.Add(new Profile.Fact { Id = "u", Text = "user fact", Source = "user", Updated = DateTime.Now.AddYears(-5) });
        for (int i = 0; i < Profile.MaxFacts - 1; i++)
            p.Facts.Add(new Profile.Fact { Id = "l" + i, Text = "learned " + i, Updated = DateTime.Now.AddDays(-100 + i) });
        p.Suggestions.Add(new Profile.Suggestion { Kind = "remove", FactId = "l0" });
        var summary = p.Apply(new[] { Add("a brand new fact") });
        Assert.Equal(Profile.MaxFacts, p.Facts.Count);
        Assert.Contains(p.Facts, f => f.Id == "u");
        Assert.DoesNotContain(p.Facts, f => f.Id == "l0");
        Assert.Empty(p.Suggestions);
        Assert.Contains("oldest dropped", summary);
    }

    [Fact]
    public void Learner_parse()
    {
        var ops = Profile.Learner.Parse("Sure:\n```{\"changes\": [{\"op\": \"ADD\", \"text\": \"x\", \"category\": \"Tools\"}, {\"op\": \"rename\"}, 5, {\"op\": \"remove\", \"id\": \"f1\"}]}```");
        Assert.Equal(2, ops!.Count);
        Assert.Equal("add", ops[0].Kind);
        Assert.Equal("tools", ops[0].Category);
        Assert.Null(Profile.Learner.Parse("no json"));
        Assert.Null(Profile.Learner.Parse("{\"changes\": 3}"));
        Assert.Null(Profile.Learner.Parse("{broken"));
        var many = "{\"changes\": [" + string.Join(",", Enumerable.Range(0, 30).Select(i => $"{{\"op\":\"add\",\"text\":\"t{i}\"}}")) + "]}";
        Assert.Equal(15, Profile.Learner.Parse(many)!.Count);
    }

    [Fact]
    public void Learning_is_due_on_enough_new_words_or_an_explicit_ask()
    {
        Turn U(string t) => new(true, t, null);
        Turn A(string t) => new(false, t, null);
        var h = new List<Turn> { U("hi"), A("hello"), U("[Computah] note"), U("fix it") };
        Assert.False(Profile.Learner.Due(h, 0, false));
        Assert.True(Profile.Learner.Due(h, 0, true));
        Assert.False(Profile.Learner.Due(h, 4, true));
        Assert.False(Profile.Learner.Due(h, 99, true));           // bookmark past the end (history trimmed)
        Assert.True(Profile.Learner.Due(new List<Turn> { U("From now on answer in French") }, 0, false));
        Assert.True(Profile.Learner.Due(new List<Turn> { U("a"), U("b"), U("c"), U("d") }, 0, false));
        Assert.True(Profile.Learner.Due(new List<Turn> { U(new string('x', 2000)) }, 0, false));
        Assert.False(Profile.Learner.Due(new List<Turn> { U("   "), U("[Computah] x") }, 0, true));
    }

    [Fact]
    public void Prompt_section_is_empty_without_a_profile()
    {
        Assert.Equal("", new Profile().ForPrompt());
        var p = new Profile { Name = " Sam " };
        p.Facts.Add(new Profile.Fact { Text = "x", Category = "tools" });
        p.Facts.Add(new Profile.Fact { Text = "y", Category = "work" });
        var s = p.ForPrompt();
        Assert.Contains("Name: Sam", s);
        Assert.True(s.IndexOf("[work] y") < s.IndexOf("[tools] x"));
    }
}

public class BetaB_ModelChoiceTests
{
    static AgentInfo A(string id) => Agents.All().Single(a => a.Id == id);

    [Fact]
    public void Role_models_fall_back_in_order()
    {
        var s = new Settings();
        s.Models["codex"] = "gpt-5";
        Assert.Equal("gpt-5", AgentCall.ModelFor(A("codex"), Roles.Responsible, s));
        Assert.Equal("", AgentCall.ModelFor(A("codex"), Roles.Helpers, s));          // harness default for small jobs
        Assert.Equal("haiku", AgentCall.ModelFor(A("claude"), Roles.Helpers, s));
        s.SetRoleModel("codex", Roles.Helpers, " gpt-5-mini ");
        Assert.Equal("gpt-5-mini", AgentCall.ModelFor(A("codex"), Roles.Helpers, s));
        s.SetRoleModel("codex", Roles.Helpers, "  ");
        Assert.False(s.RoleModels.ContainsKey("codex/helpers"));
        s.SetRoleModel("codex", Roles.Tasks, "o3");
        Assert.Equal("o3", s.Models["codex"]);
        Assert.Equal("o3", s.RoleModel("codex", Roles.Tasks));
        var builtin = A("computah");
        Assert.Equal(builtin.Provider.DefaultModel, AgentCall.ModelFor(builtin, Roles.Responsible, new Settings()));
        Assert.Equal(builtin.Provider.TitleModel, AgentCall.ModelFor(builtin, Roles.Helpers, new Settings()));
    }

    [Fact]
    public void One_shot_args_put_the_model_where_each_harness_wants_it()
    {
        var codex = AgentCall.OneShotArgs(A("codex"), "gpt-5");
        Assert.Equal(new[] { "exec", "-m", "gpt-5" }, codex.Take(3));
        Assert.Equal("-", codex[^1]);
        var claude = AgentCall.OneShotArgs(A("claude"), "");
        Assert.DoesNotContain("--model", claude);
        Assert.DoesNotContain("haiku", claude);
        var claudeOpus = AgentCall.OneShotArgs(A("claude"), "opus");
        Assert.Equal(1, claudeOpus.Count(a => a == "--model"));
        Assert.Equal("opus", claudeOpus[claudeOpus.IndexOf("--model") + 1]);
        var qwen = AgentCall.OneShotArgs(A("qwen"), "qwen3");
        Assert.Equal(new[] { "--model", "qwen3" }, qwen.TakeLast(2));
        Assert.Equal("-p", qwen[0]);
    }

    [Fact]
    public void Codex_cache_with_odd_entries()
    {
        var f = Path.Combine(Path.GetTempPath(), "betab-codex-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(f, "{\"models\": [{\"slug\": \"gpt-5\", \"display_name\": \"GPT-5\"}, {\"slug\": \"hidden\", \"visibility\": \"hide\"}," +
                                 "{\"display_name\": \"no slug\"}, {\"slug\": \"o3\", \"display_name\": null, \"visibility\": 3}, {\"slug\": 7}]}");
            var list = ModelCatalog.Codex(f);
            Assert.Equal(new[] { "gpt-5", "o3" }, list.Select(c => c.Id));
            Assert.Equal("GPT-5 (gpt-5)", list[0].Label);
            Assert.Equal("o3", list[1].Label);
            File.WriteAllText(f, "{\"other\": 1}");
            Assert.Empty(ModelCatalog.Codex(f));
            Assert.Empty(ModelCatalog.Codex(f + ".missing"));
        }
        finally { File.Delete(f); }
    }
}

public class BetaB_ShiftHelperTests
{
    [Theory]
    [InlineData("1h", 60, "")]
    [InlineData("90m write tests", 90, "write tests")]
    [InlineData("1h30m", 90, "")]
    [InlineData("1 hour 30 minutes polish", 90, "polish")]
    [InlineData("1.5 hours", 90, "")]
    [InlineData("45", 45, "")]
    [InlineData("2hrs fix 3 bugs", 120, "fix 3 bugs")]
    [InlineData("  20 min  ", 20, "")]
    [InlineData("24h", 1440, "")]
    public void Durations(string text, double minutes, string rest)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BubbleWindow.ParseDuration(text, out var r));
        Assert.Equal(rest, r);
    }

    [Theory]
    [InlineData("25h"), InlineData("0m"), InlineData("hello"), InlineData(""), InlineData("1,5h"), InlineData("10mn")]
    public void Not_durations(string text) => Assert.Null(BubbleWindow.ParseDuration(text, out _));

    [Fact]
    public void Hour_and_bare_minutes() => Assert.Equal(TimeSpan.FromMinutes(90), BubbleWindow.ParseDuration("1h30 task", out _));

    [Fact]
    public void Delays_back_off_and_stay_under_the_cache_window()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), BubbleWindow.ShiftDelay(true, 0, 0));
        Assert.Equal(TimeSpan.FromSeconds(15), BubbleWindow.ShiftDelay(true, 1, 0));
        Assert.Equal(TimeSpan.FromSeconds(60), BubbleWindow.ShiftDelay(true, 3, 0));
        Assert.Equal(TimeSpan.FromSeconds(120), BubbleWindow.ShiftDelay(true, 1000, 0));
        Assert.Equal(TimeSpan.FromSeconds(1), BubbleWindow.ShiftDelay(false, 0, 1));
        Assert.Equal(TimeSpan.FromSeconds(30), BubbleWindow.ShiftDelay(false, 0, 2));
        Assert.True(BubbleWindow.ShiftDelay(false, 0, 6) < TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(30), BubbleWindow.ShiftDelay(false, 0, 50));
    }

    [Fact]
    public void First_look()
    {
        Assert.Equal(3, FirstLook.Starters("CHROME").Count);
        Assert.Equal(3, FirstLook.Starters(null!).Count);
        Assert.Contains("formula", FirstLook.Starters("excel")[0]);
        Assert.Equal("", FirstLook.PromptFor(0, "Sam", true));
        Assert.Contains("(Sam)", FirstLook.PromptFor(2, "Sam", true));
        Assert.DoesNotContain("Greet", FirstLook.PromptFor(2, "Sam", false));
        Assert.DoesNotContain("Greet", FirstLook.PromptFor(2, "", true));
    }
}

public class BetaB_NotesIntentTests
{
    static Regex Later => (Regex)typeof(Notes).GetField("Later", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    [Theory]
    [InlineData("someday I want to learn Rust"), InlineData("remind me to call the bank next week"), InlineData("un jour je veux aller au Japon")]
    public void Later_words(string t) => Assert.Matches(Later, t);

    [Theory]
    [InlineData("open the report"), InlineData("what's on my screen?")]
    public void Now_words(string t) => Assert.DoesNotMatch(Later, t);

    [Theory]
    [InlineData("idea: an app that tracks plants"), InlineData("don’t forget to renew the passport")]
    public void Phone_style_notes(string t) => Assert.Matches(Later, t);

    [Fact]
    public void Intent_parse()
    {
        Assert.Equal(new Notes.Intent(true, "learn Rust"), Notes.ParseIntent("{\"kind\": \"later\", \"note\": \" learn Rust \"}"));
        Assert.False(Notes.ParseIntent("{\"kind\": \"later\", \"note\": \"\"}").Later);
        Assert.False(Notes.ParseIntent("{\"kind\": \"now\", \"note\": \"x\"}").Later);
        Assert.False(Notes.ParseIntent("{\"kind\": 1}").Later);
        Assert.False(Notes.ParseIntent("nonsense").Later);
        Assert.False(Notes.ParseIntent("{bad json}").Later);
    }
}
