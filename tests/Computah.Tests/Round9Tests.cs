using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 9: a settings file that can't be read for a moment (locked by antivirus or sync) never turns into defaults
/// that get saved over it; scheduled messages long overdue wait for the person.
[Collection("settings file")]
public class Round9SettingsTests
{
    [Fact]
    public void A_locked_settings_file_keeps_the_last_settings_and_is_never_overwritten_with_defaults()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, "{ \"agent\": \"codex\" }");
            Assert.Equal("codex", Settings.Load().Agent);          // read once: remembered
            using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))   // now locked
            {
                var s = Settings.Load();
                Assert.Equal("codex", s.Agent);                     // the last settings read, not defaults
            }
            Assert.Contains("codex", File.ReadAllText(f));
        }
        finally
        {
            if (before == null) File.Delete(f); else File.WriteAllText(f, before);
        }
    }
}

public class Round9ScheduleTests
{
    [Fact]
    public void The_late_limit_is_half_an_hour() => Assert.Equal(TimeSpan.FromMinutes(30), BubbleWindow.LateLimit);
}
