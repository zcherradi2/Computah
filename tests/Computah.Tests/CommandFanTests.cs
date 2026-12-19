using System.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The tags above the floating button: commands, and the files the agent changed (one tag per file, its click opens
/// the change); a finished command fades after 5 s, a change with the command that made it.
public class CommandFanTests
{
    static void Sta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception("on the STA thread: " + error.Message, error);
    }

    [Fact]
    public void Changes_list_with_the_commands_one_tag_per_file_and_a_click_opens_them() => Sta(() =>
    {
        var fan = new CommandFan(null);
        var rec = new SessionRecord { Name = "Fix the header" };
        fan.Add(rec, "Bash", "npm test");
        var opened = new List<FileChange>();
        var first = new FileChange(@"C:\app\header.scss", "a\nb\n", "a\nB\nc\n", "Edit", null, null, "Claude Code");
        var second = new FileChange(@"C:\app\header.scss", "a\nB\nc\n", "a\nB\nc\nd\n", "Edit", null, null, "Claude Code");
        fan.AddChange(rec, first, opened.Add);
        fan.AddChange(rec, second, opened.Add);          // the same file again: the same tag
        var tags = fan.Tags;
        Assert.Equal(2, tags.Count);
        Assert.False(tags[0].change);
        Assert.True(tags[1].change);
        Assert.Equal("header.scss +3 −1", tags[1].text);   // both edits counted
        fan.ClickChange(0);
        Assert.Equal(new[] { first, second }, opened);    // the card opens both edits
        fan.Close();
    });

    [Fact]
    public void A_finished_command_and_its_changes_fade_after_5_seconds() => Sta(() =>
    {
        var fan = new CommandFan(null);
        var rec = new SessionRecord { Name = "Build" };
        fan.Add(rec, "Bash", "dotnet build");
        Assert.True(fan.Tags[0].running);
        Assert.Equal(DateTime.MaxValue, fan.Tags[0].expires);
        fan.Add(rec, "Bash", "dotnet test");             // the build finished
        var t = fan.Tags;
        Assert.False(t[0].running);
        Assert.InRange((t[0].expires - DateTime.Now).TotalSeconds, 4, 5.5);
        Assert.True(t[1].running);
        fan.AddChange(rec, new FileChange(@"C:\app\a.cs", "x", "y", "Edit", null, null, "Claude Code"), _ => { });
        Assert.Equal(DateTime.MaxValue, fan.Tags[2].expires);   // made by the command still running
        fan.Add(rec, "Bash", "git status");               // the next command: the change fades as the test command does
        t = fan.Tags;
        Assert.InRange((t[2].expires - DateTime.Now).TotalSeconds, 4, 5.5);
        fan.AddChange(rec, new FileChange(@"C:\app\b.cs", "x", "y", "Edit", null, null, "Claude Code"), _ => { });
        fan.Done(rec);                                    // the turn ended
        t = fan.Tags;
        Assert.InRange((t[^2].expires - DateTime.Now).TotalSeconds, 4, 5.5);   // the last command
        Assert.InRange((t[^1].expires - DateTime.Now).TotalSeconds, 4, 5.5);   // its change, the same
        fan.Close();
    });
}
