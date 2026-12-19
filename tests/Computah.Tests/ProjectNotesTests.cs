using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Repo notes: CLAUDE.md / AGENTS.md at a workspace's root go to the built-in agent with the session's setup.
public class ProjectNotesTests
{
    static string Dir(params (string Name, string Text)[] files)
    {
        var d = Path.Combine(Path.GetTempPath(), "cz-notes-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        foreach (var (n, t) in files) File.WriteAllText(Path.Combine(d, n), t);
        return d;
    }

    [Fact]
    public void Both_files_one_or_none()
    {
        var both = Dir(("CLAUDE.md", "Use tabs."), ("AGENTS.md", "Run make test."));
        var one = Dir(("AGENTS.md", "Never touch vendor/."));
        var none = Dir();
        try
        {
            var text = ProjectNotes.For(new[] { new Workspace { Path = both }, new Workspace { Path = one }, new Workspace { Path = none } })!;
            Assert.Contains("Use tabs.", text);
            Assert.Contains("Run make test.", text);
            Assert.Contains("Never touch vendor/.", text);
            Assert.Equal(3, text.Split("PROJECT NOTES from").Length - 1);
            Assert.Null(ProjectNotes.For(new[] { new Workspace { Path = none } }));
            Assert.True(ProjectNotes.Has(one));
            Assert.False(ProjectNotes.Has(none));
        }
        finally { foreach (var d in new[] { both, one, none }) Directory.Delete(d, true); }
    }

    [Fact]
    public void Long_notes_are_cut_and_files_or_missing_folders_are_ignored()
    {
        var big = Dir(("CLAUDE.md", new string('x', 9000)), ("AGENTS.md", "after the cap"));
        var file = Path.Combine(big, "CLAUDE.md");
        try
        {
            var text = ProjectNotes.For(new[] { new Workspace { Path = big }, new Workspace { Path = file }, new Workspace { Path = big + "-gone" } })!;
            Assert.Contains("(cut)", text);
            Assert.DoesNotContain("after the cap", text);
            Assert.True(text.Count(c => c == 'x') <= ProjectNotes.MaxChars);
        }
        finally { Directory.Delete(big, true); }
    }

    [Fact]
    public void The_setup_text_has_notes_only_for_the_built_in_agent()
    {
        var d = Dir(("CLAUDE.md", "Use tabs."));
        try
        {
            var rec = new SessionRecord();
            rec.Workspaces.Add(new Workspace { Path = d });
            Assert.Contains("PROJECT NOTES", Playgrounds.Describe(rec, withNotes: true));
            Assert.DoesNotContain("PROJECT NOTES", Playgrounds.Describe(rec));
        }
        finally { Directory.Delete(d, true); }
    }
}
