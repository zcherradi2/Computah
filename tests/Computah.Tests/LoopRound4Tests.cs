using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Findings of the fourth review (second loop).
public class LoopRound4Tests
{
    static List<string> Risks(string cmd, string dir) =>
        CommandRisk.Reasons(cmd, dir, new[] { dir }, new[] { Paths.LogFile, Db.FilePath, Db.ImagesDir });

    [Theory]
    [InlineData("git commit -m \"Fix powershell quoting\"")]
    [InlineData("git commit -m \"add sh helper\"")]
    [InlineData("echo \"use cmd later\"")]
    public void Shell_names_inside_quoted_text_are_just_text(string cmd) => Assert.Empty(Risks(cmd, @"C:\work\proj"));

    [Fact]
    public void Computahs_own_files_are_protected_however_the_path_is_written()
    {
        var ws = Paths.Workspace;                       // a session with nothing shared runs here
        var images = Path.GetRelativePath(ws, Db.ImagesDir);
        Assert.Contains(Risks($@"Remove-Item {images}\abc\00003_0.jpg", ws), r => r.Contains("Computah"));
        Assert.Contains(Risks($@"Clear-Content ""{Db.FilePath}""", ws), r => r.Contains("Computah"));
        Assert.Contains(Risks(@"Remove-Item ""C:\Windows\System32\cmd.exe""", ws), _ => true); // and other things still ask
    }

    [Theory]
    [InlineData("gpt-5.1-codex", true)]
    [InlineData("claude-opus-5-5[1m]", true)]
    [InlineData("x&calc", false)]
    [InlineData(@"\host\share\x", false)]
    [InlineData("a b", false)]
    public void Model_names_cant_carry_shell_syntax(string model, bool ok)
    {
        var (good, _) = MetaSettings.Validate(new Dictionary<string, string> { ["model:codex"] = model }, new Settings());
        Assert.Equal(ok, good.Count == 1);
    }

    [Fact]
    public void Npm_shims_start_node_with_the_script()
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-shim-" + Guid.NewGuid().ToString("N")[..6]);
        var script = Path.Combine(dir, "node_modules", "@anthropic-ai", "claude-code", "cli.js");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "");
        var shim = Path.Combine(dir, "claude.cmd");
        File.WriteAllText(shim, "@ECHO off\r\nGOTO start\r\n:find_dp0\r\nSET dp0=%~dp0\r\nEXIT /b\r\n:start\r\nSETLOCAL\r\nCALL :find_dp0\r\n" +
                                @"endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & ""%_prog%""  ""%dp0%\node_modules\@anthropic-ai\claude-code\cli.js"" %*" + Environment.NewLine);
        try
        {
            var (file, prefix) = Agents.Launcher(shim);
            Assert.EndsWith("node", Path.GetFileNameWithoutExtension(file));
            Assert.Equal(script, Assert.Single(prefix), ignoreCase: true);
            Assert.Equal(@"C:\x\codex.exe", Agents.Launcher(@"C:\x\codex.exe").File);   // a real exe starts as is
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class ThreadRewriteTests
{
    [Fact]
    public void A_repaired_thread_is_saved_without_duplicates()
    {
        var id = "t-" + Guid.NewGuid().ToString("N")[..8];
        var turns = new List<BuiltinSession.Turn>
        {
            new() { Role = "user", Blocks = { new() { Type = "text", Text = "go" } } },
            new() { Role = "assistant", Blocks = { new() { Type = "tool_use", Id = "a", Name = "powershell", InputJson = "{}" } } },
            new() { Role = "user", Blocks = { new() { Type = "text", Text = "next" } } },
        };
        Threads.Save(id, turns);
        Assert.Equal(1, BuiltinSession.RepairDangling(turns));   // the result goes into the saved user turn
        Threads.Rewrite(id, turns);
        var back = Threads.Load(id)!;
        Assert.Equal(3, back.Count);
        Assert.Equal("tool_result", back[2].Blocks[0].Type);
        Assert.Equal(0, BuiltinSession.RepairDangling(back));    // nothing left to repair
    }
}

public class LoopRound5Tests
{
    static List<string> Risks(string cmd) => CommandRisk.Reasons(cmd, @"C:\work\proj", new[] { @"C:\work\proj" }, Array.Empty<string>());

    [Theory]
    [InlineData(@"$null = Remove-Item C:\Users\me\Documents -Recurse -Force")]
    [InlineData(@"$null = New-Item -ItemType File C:\Windows\x.txt")]
    [InlineData(@"& 'cmd' /c ""rd /s /q C:\Users\me\Documents""")]
    [InlineData(@"saps cmd -ArgumentList '/c rd /s /q C:\x'")]
    public void Assignments_and_quoted_shells_dont_get_around_auto_mode(string cmd) => Assert.NotEmpty(Risks(cmd));

    [Fact]
    public void Inside_the_project_an_assignment_is_still_fine() => Assert.Empty(Risks(@"$null = New-Item -ItemType Directory C:\work\proj\out"));

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("-x")]
    public void Model_names_cant_look_like_flags(string model)
    {
        var (ok, _) = MetaSettings.Validate(new Dictionary<string, string> { ["model:claude"] = model }, new Settings());
        Assert.Empty(ok);
    }
}
