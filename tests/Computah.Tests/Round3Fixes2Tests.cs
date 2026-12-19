using Assist;
using Xunit;

namespace Computah.Tests;

/// Findings of the third review (second loop).
public class LoopRound3Tests
{
    static BuiltinSession.Turn T(string role, params BuiltinSession.Block[] b) => new() { Role = role, Blocks = b.ToList() };
    static BuiltinSession.Block Use(string id) => new() { Type = "tool_use", Id = id, Name = "powershell", InputJson = "{}" };
    static BuiltinSession.Block Result(string id) => new() { Type = "tool_result", ToolUseId = id, Text = "ok" };
    static BuiltinSession.Block Text(string t) => new() { Type = "text", Text = t };

    [Fact]
    public void A_tool_call_cut_off_mid_run_gets_an_error_result()
    {
        // stopped while "powershell" ran: the next message is the user's interrupt, with no result for t1
        var h = new List<BuiltinSession.Turn> { T("user", Text("refactor X")), T("assistant", Text("on it"), Use("t1")), T("user", Text("use port 8080")) };
        Assert.Equal(1, BuiltinSession.RepairDangling(h));
        Assert.Equal("tool_result", h[2].Blocks[0].Type);     // the result comes first in that turn
        Assert.Equal("t1", h[2].Blocks[0].ToolUseId);
        Assert.Equal("use port 8080", h[2].Blocks[1].Text);

        // cut with nothing after it: a user turn with the result is added
        var h2 = new List<BuiltinSession.Turn> { T("user", Text("go")), T("assistant", Use("a"), Use("b")) };
        Assert.Equal(2, BuiltinSession.RepairDangling(h2));
        Assert.Equal(3, h2.Count);

        // a healthy conversation is left alone
        var ok = new List<BuiltinSession.Turn> { T("user", Text("go")), T("assistant", Use("a")), T("user", Result("a")), T("assistant", Text("done")) };
        Assert.Equal(0, BuiltinSession.RepairDangling(ok));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe /c rd /s /q C:\Users\me\Documents")]
    [InlineData(@"& ""C:\Windows\System32\cmd.exe"" /c rd /s /q C:\x")]
    [InlineData(@"Microsoft.PowerShell.Management\Remove-Item -Recurse -Force C:\Users\me\Documents")]
    public void Full_paths_and_module_names_dont_get_around_auto_mode(string cmd) =>
        Assert.NotEmpty(CommandRisk.Reasons(cmd, @"C:\work\proj", new[] { @"C:\work\proj" }, Array.Empty<string>()));

    [Fact]
    public void Loosening_from_tellme_needs_confirmation()
    {
        var strict = new Settings { Commands = "ask", Control = "off", AttachClipboard = false };
        var (ok, _) = MetaSettings.Validate(new Dictionary<string, string> { ["commands"] = "auto", ["control"] = "ask", ["attachClipboard"] = "true" }, strict);
        Assert.All(ok, c => Assert.True(c.Risky));
        var (tighter, _) = MetaSettings.Validate(new Dictionary<string, string> { ["commands"] = "ask", ["control"] = "off" }, new Settings { Commands = "all", Control = "on" });
        Assert.All(tighter, c => Assert.False(c.Risky));
    }

    [Fact]
    public void Checks_with_nothing_to_check_fail()
    {
        static HintTag C(string k, string v) { var t = new HintTag { Name = "action" }; t.Attr["type"] = "check"; t.Attr[k] = v; return t; }
        var s = new Checks.State("Notepad", "notepad", "", "", new List<(string, string)>(), _ => true, "");
        Assert.False(Checks.Evaluate(C("window", ""), s).Ok);
        Assert.False(Checks.Evaluate(C("file", "out.txt"), s).Ok);   // relative: ambiguous
        Assert.True(Checks.Evaluate(C("file", @"C:\out.txt"), s).Ok);
    }
}
