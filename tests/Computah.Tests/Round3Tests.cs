using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Bypasses found in the third review, and the fixes for them.
public class Round3ShellTests
{
    static readonly string[] Readable = { @"C:\proj" };
    static bool Auto(string cmd) => BuiltinSession.IsReadOnly(cmd, @"C:\proj", Readable);

    [Theory]
    [InlineData(@"Get-Content a,..\..\.ssh\id_rsa")]       // comma array: two paths checked as one
    [InlineData(@"gc ,..\..\Windows\win.ini")]
    [InlineData("calc --help")]                             // any program via the --help escape
    [InlineData("shutdown --version")]
    [InlineData("ipconfig -release")]                       // native tools are no longer auto-run
    [InlineData("netstat -an 1")]
    [InlineData("systeminfo")]
    [InlineData("Get-Content -Wait x.log")]                 // never ends
    [InlineData("Get-Content -Wa x.log")]                   // abbreviation of -Wait
    [InlineData("gci -Recu")]                               // abbreviations aren't on the list either
    public void New_bypasses_need_approval(string cmd) => Assert.False(Auto(cmd));

    [Theory]
    [InlineData("gci -Recurse -Filter *.cs")]
    [InlineData("Get-Content app.js -Tail 20")]
    public void Normal_reads_still_run(string cmd) => Assert.True(Auto(cmd));

    [Theory]
    [InlineData(@"C:\proj\.git\config", true)]
    [InlineData(@"C:\proj\.GIT\hooks\pre-commit", true)]
    [InlineData(@"C:\proj\src\git.cs", false)]
    public void Git_internals_are_protected(string path, bool isProtected) => Assert.Equal(isProtected, BuiltinSession.Protected(path));

    [Fact]
    public void Computah_settings_are_protected() => Assert.True(BuiltinSession.Protected(Path.GetFullPath(Paths.SettingsFile)));
}

public class Round3TagTests
{
    [Fact]
    public void A_lone_angle_bracket_before_inline_code_does_not_break_tracking()
    {
        var found = new List<HintTag>();
        var text = new HintFilter().Feed("if a <`b` then: `<action type=\"key\" keys=\"enter\"/>`", found);
        Assert.Empty(found);
        Assert.Contains("<action type=\"key\" keys=\"enter\"/>", text);
    }

    [Fact]
    public void Tags_in_tilde_fences_are_not_run()
    {
        var found = new List<HintTag>();
        new HintFilter().Feed("~~~\n<action type=\"key\" keys=\"delete\"/>\n~~~\n", found);
        Assert.Empty(found);
    }

    [Fact]
    public void A_real_tag_after_a_lone_angle_bracket_still_runs()
    {
        var found = new List<HintTag>();
        new HintFilter().Feed("a <b and <hint type=\"point\" x=\"1\" y=\"1\"/>", found);
        Assert.Equal("point", Assert.Single(found).Type);
    }
}

public class Round3ActionTests
{
    static HintTag A(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static ScreenMap Map(bool terminal = false) =>
        new(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080,
                                  FocusedTerminal = terminal, ElementsTask = Task.FromResult<UiMap?>(new UiMap()) });

    [Theory]
    [InlineData("ctrl+m")]
    [InlineData("ctrl+j")]
    public void Ctrl_m_and_ctrl_j_count_as_enter(string keys) =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", keys)) }, Map(), IntPtr.Zero));

    [Fact]
    public void Typing_into_an_editor_terminal_needs_confirmation() =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "type"), ("text", "ls")) }, Map(terminal: true), IntPtr.Zero));

    [Fact]
    public void Typing_elsewhere_runs() =>
        Assert.Empty(ActionSafety.Reasons(new() { A(("type", "type"), ("text", "ls")) }, Map(), IntPtr.Zero));

    [Fact]
    public void Remote_desktop_counts_as_a_terminal() => Assert.Contains("mstsc", ContextCapture.Terminals);
}
