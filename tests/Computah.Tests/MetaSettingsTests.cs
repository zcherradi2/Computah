using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("session store")]
public class MetaSettingsTests
{
    static Dictionary<string, string> D(params (string, string)[] kv) => kv.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void Valid_changes_pass_and_bad_ones_are_named()
    {
        var s = new Settings { Control = "off", Commands = "auto" };
        var (ok, bad) = MetaSettings.Validate(D(("sight", "Narrow"), ("voice", "false"), ("keepScreenshotsDays", "14"),
                                                ("thinking:computah-deepseek", "high"), ("sight2", "x"), ("control", "sideways")), s);
        Assert.Contains(ok, c => c.Key == "sight" && c.Value == "narrow" && !c.Risky);
        Assert.Contains(ok, c => c.Key == "voice" && c.Value == "false");
        Assert.Contains(ok, c => c.Key == "keepScreenshotsDays" && c.Value == "14");
        Assert.Contains(ok, c => c.Key == "thinking:computah-deepseek" && c.Value == "high");
        Assert.Equal(2, bad.Count);  // unknown key, bad value
    }

    [Fact]
    public void More_power_needs_confirmation_less_does_not()
    {
        var s = new Settings { Control = "ask", Commands = "auto", UltraTrust = false };
        var (ok, _) = MetaSettings.Validate(D(("ultraTrust", "true"), ("control", "on"), ("commands", "all")), s);
        Assert.All(ok, c => Assert.True(c.Risky));
        var (down, _) = MetaSettings.Validate(D(("ultraTrust", "false"), ("control", "off"), ("commands", "ask")), new Settings { UltraTrust = true, Control = "on", Commands = "all" });
        Assert.All(down, c => Assert.False(c.Risky));
    }

    [Fact]
    public void Unknown_agents_are_refused()
    {
        var (ok, bad) = MetaSettings.Validate(D(("agent", "gpt-99")), new Settings());
        Assert.Empty(ok);
        Assert.Single(bad);
    }

    [Fact]
    public void Answers_carry_the_settings_to_change()
    {
        var a = Meta.Parse("{\"reply\": \"Done.\", \"screenshots\": [], \"set\": {\"agent\": \"codex\", \"sight\": \"narrow\", \"voice\": false}}");
        Assert.Equal("codex", a.Set!["agent"]);
        Assert.Equal("narrow", a.Set["sight"]);
        Assert.Equal("false", a.Set["voice"]);
        Assert.Null(Meta.Parse("{\"reply\": \"hi\", \"set\": {}}").Set);
    }

    [Fact]
    public void Live_when_asked()
    {
        if (Environment.GetEnvironmentVariable("META_LIVE") is not { } outFile) return;
        var a = Meta.AskAsync("switch the harness to codex and make vision narrow", SessionStore.Load()).GetAwaiter().GetResult();
        var (ok, bad) = MetaSettings.Validate(a.Set ?? new(), Settings.Load());
        File.WriteAllText(outFile, a.Reply + "\nset: " + string.Join(", ", (a.Set ?? new()).Select(kv => kv.Key + "=" + kv.Value)) +
                                   "\nvalid: " + string.Join("; ", ok.Select(c => c.Description + (c.Risky ? " (confirm)" : ""))) + "\nrejected: " + string.Join("; ", bad));
    }
}
