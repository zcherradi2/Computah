using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")] // read/write the shared settings.json: not in parallel
public class OwnerDecisionTests
{
    [Fact]
    public void Cli_agents_dont_get_Computahs_keys_but_keep_others()
    {
        var env = new Dictionary<string, string?>
        {
            ["ANTHROPIC_API_KEY"] = "sk-x", ["DEEPSEEK_API_KEY"] = "d", ["COMPUTAH_TELEGRAM_TOKEN"] = "t", ["GH_TOKEN"] = "g", ["PATH"] = "p",
        };
        Agents.HideComputahKeys(env);
        Assert.False(env.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.False(env.ContainsKey("DEEPSEEK_API_KEY"));
        Assert.False(env.ContainsKey("COMPUTAH_TELEGRAM_TOKEN"));
        Assert.True(env.ContainsKey("GH_TOKEN"));
        Assert.True(env.ContainsKey("PATH"));
    }

    [Fact]
    public void Settings_live_in_the_per_user_data_folder()
    {
        Assert.Equal(Path.Combine(Db.DataDir, "settings.json"), Paths.SettingsFile);
        var s = Settings.Load();
        s.Sight = "narrow";
        s.Save();
        Assert.True(File.Exists(Paths.SettingsFile));
        Assert.False(File.Exists(Paths.SettingsFile + ".tmp"));   // written via a temp file, swapped in
        Assert.Equal("narrow", Settings.Load().Sight);
    }
}
