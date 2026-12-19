using System.Diagnostics;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 probes: the session database's newer columns round-trip.
[Collection("session store")]
public class Round4ProbeStoreTests
{
    [Fact]
    public void Imaginations_canvases_and_schedule_round_trip_with_odd_values()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        try
        {
            rec.History.Add(new Turn(true, "hi", null));
            rec.Model = "  ";                       // blank: stored as none
            rec.Effort = "max";
            var m = new MockupState { Id = "Ünï", Label = null, Html = "<p>\"quotes\" & 🎬 \u2028</p>", X = -1900, Y = 5, W = 300, H = 40, MovedByUser = true };
            m.Versions.Add(new ImaginationVersion { Html = "<p>v1</p>", By = "earlier" });
            m.Chat.Add(new ImaginationTurn { User = true, Text = "make it red\nplease" });
            rec.Mockups.Add(m);
            rec.Canvases.Add(new CanvasRef { Id = "c1", Title = "Plan 🗺", Path = @"C:\x\c1.html", Icon = "🎬", IconColor = "#E53935", IconImage = null });
            var at = new DateTime(2026, 12, 2, 20, 0, 0, DateTimeKind.Local);
            rec.Scheduled.Add(new ScheduledMessage { At = at, Text = "/shift 5m check\nthe tests" });
            store.Save();

            var r = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
            Assert.Null(r.Model);
            Assert.Equal("max", r.Effort);
            var m2 = Assert.Single(r.Mockups);
            Assert.Equal(m.Html, m2.Html);
            Assert.Null(m2.Label);
            Assert.Equal(-1900, m2.X);
            Assert.True(m2.MovedByUser);
            Assert.Equal(m.Versions[0].Id, Assert.Single(m2.Versions).Id);
            Assert.Equal("make it red\nplease", Assert.Single(m2.Chat).Text);
            Assert.True(Assert.Single(m2.Chat).User);
            var c = Assert.Single(r.Canvases);
            Assert.Equal(("c1", "Plan 🗺", "🎬", "#E53935"), (c.Id, c.Title, c.Icon, c.IconColor));
            var sch = Assert.Single(r.Scheduled);
            Assert.Equal(at, sch.At);
            Assert.Equal("/shift 5m check\nthe tests", sch.Text);

            // emptied lists come back empty, not as the old content
            r.Mockups.Clear(); r.Canvases.Clear(); r.Scheduled.Clear();
            var s2 = SessionStore.Load();
            var r2 = s2.Sessions.Single(s => s.Id == rec.Id);
            r2.Mockups.Clear(); r2.Canvases.Clear(); r2.Scheduled.Clear();
            s2.Save();
            var r3 = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
            Assert.Empty(r3.Mockups); Assert.Empty(r3.Canvases); Assert.Empty(r3.Scheduled);
        }
        finally
        {
            var s3 = SessionStore.Load();
            if (s3.Sessions.FirstOrDefault(s => s.Id == rec.Id) is { } x) { s3.Remove(x); s3.Save(); }
        }
    }

    [Fact]
    public void A_shorter_history_is_rewritten()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        try
        {
            rec.History.Add(new Turn(true, "a", null));
            rec.History.Add(new Turn(false, "b", null));
            rec.History.Add(new Turn(true, "c", "att"));
            store.Save();
            rec.History.RemoveAt(2);
            rec.History.RemoveAt(1);
            rec.History.Add(new Turn(false, "B2", null));
            store.Save();
            var r = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
            Assert.Equal(new[] { "a", "B2" }, r.History.Select(t => t.Text));
        }
        finally
        {
            var s3 = SessionStore.Load();
            if (s3.Sessions.FirstOrDefault(s => s.Id == rec.Id) is { } x) { s3.Remove(x); s3.Save(); }
        }
    }
}

/// Round 4 probes: settings.json with odd JSON, and hooks.
[Collection("settings file")]
public class Round4ProbeSettingsTests
{
    static T WithSettingsFile<T>(string? content, Func<T> test)
    {
        var f = Paths.SettingsFile;
        var bad = f + ".unreadable";
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        string? badBefore = File.Exists(bad) ? File.ReadAllText(bad) : null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            if (File.Exists(bad)) File.Delete(bad);
            if (content == null) File.Delete(f); else File.WriteAllText(f, content);
            return test();
        }
        finally
        {
            if (before == null) File.Delete(f); else File.WriteAllText(f, before);
            if (badBefore == null) { if (File.Exists(bad)) File.Delete(bad); } else File.WriteAllText(bad, badBefore);
        }
    }

    static async Task<T> WithHooks<T>(List<HookSpec> hooks, Func<Task<T>> test)
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            var s = Settings.Load();
            s.Hooks = hooks;
            s.Save();
            return await test();
        }
        finally { if (before == null) File.Delete(f); else File.WriteAllText(f, before); }
    }

    /// A hand-edited null where a text belongs is treated like the field missing (Normalize does this for lists).
    [Fact]
    public void Null_texts_become_their_defaults()
    {
        WithSettingsFile("{ \"agent\": null, \"instruction\": null, \"allowedTools\": null, \"systemPrompt\": null, \"control\": null, \"voiceLanguage\": null }", () =>
        {
            var s = Settings.Load();
            Assert.NotNull(s.Agent);
            Assert.NotNull(s.Instruction);
            Assert.NotNull(s.AllowedTools);
            Assert.NotNull(s.SystemPrompt);
            Assert.NotNull(s.Control);
            Assert.NotNull(s.VoiceLanguage);
            return 0;
        });
    }

    [Fact]
    public void Null_entries_in_maps_are_dropped_and_modes_fall_back()
    {
        WithSettingsFile("{ \"models\": { \"claude\": null, \"qwen\": \"q\" }, \"thinking\": null, \"roleModels\": { \"claude/helpers\": null }, \"telegramUsers\": null, \"commands\": \"  ALL \", \"sight\": \"weird\" }", () =>
        {
            var s = Settings.Load();
            Assert.Equal("", s.ModelFor("claude"));
            Assert.Equal("q", s.ModelFor("qwen"));
            Assert.Empty(s.Thinking);
            Assert.Empty(s.RoleModels);
            Assert.Empty(s.TelegramUsers);
            Assert.Equal("all", s.CommandMode);
            Assert.Equal("perfect", s.SightMode);
            Assert.Null(EffortLevels.For(s, "claude"));
            return 0;
        });
    }

    [Fact]
    public void A_wrong_type_keeps_the_file_and_gives_defaults()
    {
        const string text = "{ \"agent\": \"claude\", \"thinking\": { \"claude\": 5 } }";
        WithSettingsFile(text, () =>
        {
            var s = Settings.Load();
            Assert.Equal("", s.Agent);
            Assert.Equal(text, File.ReadAllText(Paths.SettingsFile));
            Assert.True(File.Exists(Paths.SettingsFile + ".unreadable"));
            return 0;
        });
    }

    [Fact]
    public void Copy_is_independent()
    {
        var s = new Settings();
        s.Thinking["claude"] = "high";
        s.Hooks.Add(new HookSpec { Event = "turn_end", Command = "x" });
        var c = s.Copy();
        c.Thinking["claude"] = "low";
        c.Hooks[0].Command = "y";
        Assert.Equal("high", s.Thinking["claude"]);
        Assert.Equal("x", s.Hooks[0].Command);
    }

    [Fact]
    public async Task Hook_exit_codes_and_event_matching()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = " TURN_END ", Command = "Write-Output 'a'; exit 0" },
            new HookSpec { Event = "turn_end", Command = "   " },                       // blank: ignored
            new HookSpec { Event = "turn_end", Command = "Write-Output 'warn'; exit 3" },
            new HookSpec { Event = "turn_end", Command = "[Console]::Error.WriteLine('stop'); exit 2" },
            new HookSpec { Event = "turn_end", Command = "Write-Output 'never'" },
        }, async () =>
        {
            var r = await Hooks.RunAsync(Hooks.TurnEnd, new() { ["x"] = null });
            Assert.Equal(new[] { 0, 3, 2 }, r.Select(x => x.ExitCode));
            Assert.Equal("stop", Hooks.Blocked(r));
            Assert.Equal("[Computah] The user's turn_end hook added:\na", Hooks.Context(Hooks.TurnEnd, r));
            return 0;
        });
    }

    [Fact]
    public async Task Hook_gets_unicode_and_quotes_on_stdin_and_in_variables()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "user_message", Command = "$j = [Console]::In.ReadToEnd() | ConvertFrom-Json; if ($j.text -eq $env:COMPUTAH_TEXT) { Write-Output ('same ' + $j.text.Length) } else { Write-Output 'differ' }" },
        }, async () =>
        {
            var text = "fix \"it\" — ça marche 🎬 & <b>";
            var r = await Hooks.RunAsync(Hooks.UserMessage, new() { ["text"] = text });
            Assert.Equal("same " + text.Length, r.Single().Stdout);
            return 0;
        });
    }

    /// A long message (well past a pipe's buffer) to a hook that never reads stdin and runs long: the timeout must
    /// still end it on time.
    [Fact]
    public async Task Hook_timeout_holds_when_the_hook_does_not_read_a_big_stdin()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "user_message", Command = "Start-Sleep -Seconds 25", TimeoutSeconds = 2 },
        }, async () =>
        {
            var sw = Stopwatch.StartNew();
            var r = await Hooks.RunAsync(Hooks.UserMessage, new() { ["text"] = new string('x', 300_000) });
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(12), $"took {sw.Elapsed.TotalSeconds:F1} s");
            Assert.Equal(-1, r.Single().ExitCode);
            return 0;
        });
    }

    [Fact]
    public async Task Hook_match_is_a_case_insensitive_regex_against_the_subject()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "before_command", Match = "^git\\s+push", Command = "exit 2" },
        }, async () =>
        {
            Assert.Single(await Hooks.RunAsync(Hooks.BeforeCommand, new(), "GIT  push origin"));
            Assert.Empty(await Hooks.RunAsync(Hooks.BeforeCommand, new(), "echo git push"));
            Assert.Empty(await Hooks.RunAsync(Hooks.BeforeCommand, new(), null));
            return 0;
        });
    }
}
