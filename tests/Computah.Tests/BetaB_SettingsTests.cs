using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// settings.json, keys.dat and notes.json robustness. Each test restores the files it touches.
[Collection("settings file")]
public class BetaB_SettingsTests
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
            if (badBefore == null) File.Delete(bad); else File.WriteAllText(bad, badBefore);
        }
    }

    [Fact]
    public void Corrupt_file_gives_defaults_and_is_kept()
    {
        const string broken = "{ \"agent\": \"codex\", \"telegramChatId\": 123, ";
        WithSettingsFile(broken, () =>
        {
            var s = Settings.Load();
            Assert.Equal("", s.Agent);
            Assert.Equal(broken, File.ReadAllText(Paths.SettingsFile));            // not overwritten by loading
            Assert.Equal(broken, File.ReadAllText(Paths.SettingsFile + ".unreadable"));
            return 0;
        });
    }

    [Fact]
    public void Comments_trailing_commas_any_case_and_missing_fields()
    {
        WithSettingsFile("// mine\n{ \"Agent\": \"codex\", /* x */ \"MODELS\": { \"codex\": \"gpt-5\" }, \"telegramUsers\": [1,2], }", () =>
        {
            var s = Settings.Load();
            Assert.Equal("codex", s.Agent);
            Assert.Equal("gpt-5", s.ModelFor("codex"));
            Assert.Equal(new long[] { 1, 2 }, s.TelegramUsers);
            Assert.Equal("off", s.Control);
            Assert.Equal(8, s.ScreenGrid);
            Assert.Equal("auto", s.CommandMode);
            return 0;
        });
    }

    [Fact]
    public void Old_single_model_moves_into_models_and_is_saved()
    {
        WithSettingsFile("{ \"agent\": \"claude\", \"model\": \"opus\" }", () =>
        {
            var s = Settings.Load();
            Assert.Equal("opus", s.ModelFor("claude"));
            Assert.Null(s.Model);
            var text = File.ReadAllText(Paths.SettingsFile);
            Assert.DoesNotContain("\"model\":", text);
            Assert.Equal("opus", Settings.Load().ModelFor("claude"));
            return 0;
        });
    }

    [Fact]
    public void Missing_file_is_created_and_round_trips_role_models()
    {
        WithSettingsFile(null, () =>
        {
            var s = Settings.Load();
            Assert.True(File.Exists(Paths.SettingsFile));
            s.Agent = "codex";
            s.SetRoleModel("codex", Roles.Responsible, "o3");
            s.SetRoleModel("codex", Roles.Tasks, "gpt-5");
            s.Thinking["computah"] = " High ";
            s.TelegramChatId = -100123;
            s.Save();
            Assert.False(File.Exists(Paths.SettingsFile + ".tmp"));
            var again = Settings.Load();
            Assert.Equal("o3", again.RoleModel("codex", Roles.Responsible));
            Assert.Equal("gpt-5", again.RoleModel("codex", Roles.Tasks));
            Assert.Equal("", again.RoleModel("codex", Roles.Helpers));
            Assert.Equal("high", again.ThinkingFor("computah"));
            Assert.Equal(-100123, again.TelegramChatId);
            return 0;
        });
    }

    [Fact]
    public void Odd_enum_values_fall_back_safely()
    {
        WithSettingsFile("{ \"commands\": \" ALL \", \"sight\": \"Blurry\", \"control\": \"on\", \"ultraTrust\": false }", () =>
        {
            var s = Settings.Load();
            Assert.Equal("all", s.CommandMode);
            Assert.Equal("blurry", s.SightMode);
            Assert.Equal("on", s.EffectiveControl);
            return 0;
        });
        Assert.Equal("auto", new Settings { Commands = null! }.CommandMode);
        Assert.Equal("perfect", new Settings { Sight = null! }.SightMode);
    }

    [Fact]
    public void Null_collections_do_not_crash_later()
    {
        WithSettingsFile("{ \"models\": null, \"roleModels\": null, \"thinking\": { \"computah\": null } }", () =>
        {
            var s = Settings.Load();
            Assert.Equal("", s.ModelFor("claude"));
            Assert.Equal("", s.RoleModel("claude", Roles.Helpers));
            Assert.Equal("", s.ThinkingFor("computah"));
            return 0;
        });
    }

    // ---------- keys.dat ----------

    [Fact]
    public void Keys_round_trip_trim_and_remove()
    {
        try
        {
            KeyStore.ForgetAll();
            KeyStore.Save("BETAB_A", "  sk-ünï-123  ");
            KeyStore.Save("BETAB_B", "b");
            Assert.Equal("sk-ünï-123", KeyStore.Get("BETAB_A"));
            Assert.DoesNotContain("sk-", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(KeyStore.FilePath)));  // encrypted
            KeyStore.Save("BETAB_A", "   ");
            Assert.Null(KeyStore.Get("BETAB_A"));
            Assert.Equal("b", KeyStore.Get("BETAB_B"));
            KeyStore.Save("BETAB_B", null);
            Assert.False(File.Exists(KeyStore.FilePath));     // nothing left: no file
            Assert.Empty(KeyStore.All());
            Assert.Null(KeyStore.Get("never-set"));
        }
        finally { KeyStore.ForgetAll(); }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4, 5 })]
    public void Corrupt_keys_file_reads_as_empty_and_can_be_replaced(byte[] junk)
    {
        try
        {
            Directory.CreateDirectory(Db.DataDir);
            File.WriteAllBytes(KeyStore.FilePath, junk);
            Assert.Null(KeyStore.Get("BETAB_A"));
            Assert.Empty(KeyStore.All());
            KeyStore.Save("BETAB_A", "v");
            Assert.Equal("v", KeyStore.Get("BETAB_A"));
        }
        finally { KeyStore.ForgetAll(); }
    }

    [Fact]
    public void Encrypted_garbage_json_reads_as_empty()
    {
        try
        {
            Directory.CreateDirectory(Db.DataDir);
            File.WriteAllBytes(KeyStore.FilePath, KeyStore.Protect(System.Text.Encoding.UTF8.GetBytes("[1,2]")));
            Assert.Empty(KeyStore.All());
            File.WriteAllBytes(KeyStore.FilePath, KeyStore.Protect(System.Text.Encoding.UTF8.GetBytes("null")));
            Assert.Empty(KeyStore.All());
        }
        finally { KeyStore.ForgetAll(); }
    }

    // ---------- notes.json ----------

    [Fact]
    public void Notes_ids_listing_and_a_corrupt_file()
    {
        var before = File.Exists(Notes.FilePath) ? File.ReadAllText(Notes.FilePath) : null;
        try
        {
            File.Delete(Notes.FilePath);
            Assert.Equal("", Notes.List());
            var a = Notes.Add("  learn Rust ", "telegram");
            var b = Notes.Add("visit Japan", "telegram");
            Assert.Equal((1, 2), (a.Id, b.Id));
            Assert.Equal("learn Rust", Notes.Get(1)!.Text);
            Assert.Null(Notes.Remove(99));
            Assert.Equal("learn Rust", Notes.Remove(1)!.Text);
            Assert.Equal(3, Notes.Add("third", "voice").Id);
            Assert.StartsWith("N2 (", Notes.List());
            Assert.Single(Notes.List(1).Split('\n'));

            File.WriteAllText(Notes.FilePath, "[{\"Id\": \"x\"");
            Assert.Empty(Notes.All());
            Assert.True(File.Exists(Notes.FilePath + ".unreadable"));
        }
        finally
        {
            if (before == null) File.Delete(Notes.FilePath); else File.WriteAllText(Notes.FilePath, before);
            File.Delete(Notes.FilePath + ".unreadable");
        }
    }
}

/// /tellme setting changes: every key family, risky flags.
public class BetaB_MetaValidateTests
{
    static Dictionary<string, string> D(params (string, string)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Model_role_and_thinking_keys()
    {
        var (ok, bad) = MetaSettings.Validate(D(("model:codex", "gpt-5.1-codex"), ("model:claude", ""), ("model:gpt", "x"), ("model:qwen", "rm -rf /"),
                                                ("role:responsible", "claude-opus-4-1[1m]"), ("role:boss", "x"), ("role:helpers", new string('a', 81)),
                                                ("thinking:computah", "HIGH"), ("thinking:computah-deepseek", "max"), ("thinking:nobody", "low")), new Settings());
        Assert.Equal(new[] { "model:codex", "model:claude", "role:responsible", "thinking:computah" }, ok.Select(c => c.Key));
        Assert.Equal("high", ok[3].Value);
        Assert.All(ok, c => Assert.False(c.Risky));
        Assert.Equal(6, bad.Count);
    }

    [Theory]
    [InlineData("screenGrid", "0", true), InlineData("screenGrid", "32", true), InlineData("screenGrid", "33", false), InlineData("screenGrid", "-1", false), InlineData("screenGrid", "8x8", false)]
    [InlineData("keepScreenshotsDays", "-1", true), InlineData("keepScreenshotsDays", "-2", false), InlineData("keepScreenshotsDays", "3651", false)]
    [InlineData("voiceLanguage", "FR", true), InlineData("voiceLanguage", "auto", true), InlineData("voiceLanguage", "english", false)]
    [InlineData("voiceModel", "small", true), InlineData("voiceModel", "large", false)]
    [InlineData("sight", " NONE ", true), InlineData("secondMouse", "yes", false), InlineData("showDock", "False", true)]
    [InlineData(" voice ", "true", true), InlineData("Voice", "true", false), InlineData("telegramChatId", "1", false), InlineData("systemPrompt", "x", false)]
    public void Each_key_is_checked(string key, string value, bool valid)
    {
        var (ok, bad) = MetaSettings.Validate(D((key, value)), new Settings());
        Assert.Equal(valid ? 1 : 0, ok.Count);
        Assert.Equal(valid ? 0 : 1, bad.Count);
    }

    [Theory]
    [InlineData("ultraTrust", "true", true), InlineData("loadMcpServers", "true", true), InlineData("attachClipboard", "true", true)]
    [InlineData("captureSelection", "true", false)]   // default is already on: not a change
    [InlineData("control", "ask", true), InlineData("control", "on", true), InlineData("commands", "all", true), InlineData("commands", "ask", false)]
    [InlineData("voice", "true", false), InlineData("sight", "perfect", false), InlineData("ultraTrust", "false", false)]
    public void Risky_from_defaults(string key, string value, bool risky)
    {
        var (ok, _) = MetaSettings.Validate(D((key, value)), new Settings());
        Assert.Equal(risky, ok.Single().Risky);
    }

    [Fact]
    public void Garbage_current_values_count_as_strictest()
    {
        var (ok, _) = MetaSettings.Validate(D(("commands", "ask"), ("control", "off")), new Settings { Commands = "whatever", Control = "OFF" });
        Assert.False(ok.Single(c => c.Key == "commands").Risky);   // "whatever" means auto: ask is stricter
        Assert.True(ok.Single(c => c.Key == "control").Risky);     // unknown current value: treated as loosening (safe side)
    }
}
