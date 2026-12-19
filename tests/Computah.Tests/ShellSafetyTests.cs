using Assist;
using Xunit;

namespace Computah.Tests;

/// The built-in agent's PowerShell: which commands run without asking. Uses the real path check, with C:\proj as the
/// only shared folder and the shell starting there.
public class ShellSafetyTests
{
    static readonly string[] Readable = { @"C:\proj" };
    static bool Auto(string cmd) => BuiltinSession.IsReadOnly(cmd, @"C:\proj", Readable);

    [Theory]
    [InlineData("gci")]
    [InlineData(@"Get-Content C:\proj\app.js")]
    [InlineData(@"Get-Content .\src\app.js")]
    [InlineData(@"gc src\app.js")]
    [InlineData(@"Select-String -Pattern TODO -Path C:\proj\src\*.cs")]
    [InlineData("Get-Process | Sort-Object CPU | Select-Object -First 5")]
    [InlineData("gci | Select-Object -Property Name")]
    public void Read_only_commands_run(string cmd) => Assert.True(Auto(cmd));

    [Theory]
    [InlineData("git status")]
    [InlineData("git log --oneline -5")]
    [InlineData("git diff")]
    [InlineData("git log --show-signature")]
    [InlineData("git remote set-head origin main")]
    public void Git_always_asks(string cmd) => Assert.False(Auto(cmd));

    [Theory]
    // round 1 findings
    [InlineData(@"gci C:\proj -r | % Delete")]
    [InlineData(@"ls | % { [IO.File]::WriteAllText($_.FullName, '') }")]
    [InlineData("Get-ChildItem | Where-Object { $_.Length -gt 1 }")]
    [InlineData("gci env:")]
    [InlineData("$env:ANTHROPIC_API_KEY")]
    [InlineData(@"type C:\Users\me\.ssh\id_rsa")]
    [InlineData(@"Get-Content ..\secret.txt")]
    [InlineData(@"Get-Content C:\proj\..\secret.txt")]
    [InlineData(@"gc C:\proj\a.txt > C:\proj\b.txt")]
    [InlineData("[System.IO.File]::Delete('x')")]
    [InlineData("Remove-Item x")]
    [InlineData("git push")]
    [InlineData("git branch -D main")]
    [InlineData(@"gci HKCU:\Software")]
    [InlineData("Get-ChildItem | ForEach-Object Delete")]
    [InlineData("(gci).Delete()")]
    // round 2 findings
    [InlineData("Get-Date\ncalc")]                                   // second statement on a new line
    [InlineData("Get-Date\r\ncalc")]
    [InlineData("Get-Date\n")]
    [InlineData(@"Get-Item (rm -r -fo .\src)")]                      // sub-command in parentheses
    [InlineData("Get-Item (reg query HKCU\\Environment)")]
    [InlineData("Get-Content -Path:C:/Users/me/.ssh/id_rsa")]        // -Param:value
    [InlineData("git log --output=C:/any/file")]                     // git writing a file
    [InlineData("git branch --delete x")]
    [InlineData("git tag -d v1")]
    [InlineData("git remote remove origin")]
    [InlineData("git -c core.pager=calc log")]
    [InlineData("Get-Content http://example.com/x")]                 // not a local path
    [InlineData(@"gc \\server\share\secret.txt")]
    [InlineData(@"gc C:\proj\a.txt:hidden")]                         // alternate data stream
    [InlineData("Get-Content 'C:\\proj\\a.txt")]                     // unbalanced quote
    public void Risky_commands_need_approval(string cmd) => Assert.False(Auto(cmd));

    [Fact]
    public void The_screenshots_folder_is_never_readable() =>
        Assert.False(BuiltinSession.PathReadable(Paths.Screenshots + @"\x.png", @"C:\", new[] { @"C:\" , Paths.Screenshots }));

    [Theory]
    [InlineData("ANTHROPIC_API_KEY", true)]
    [InlineData("DEEPSEEK_API_KEY", true)]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("ANTHROPIC_AUTH_TOKEN", true)]
    [InlineData("PATH", false)]
    [InlineData("USERPROFILE", false)]
    public void Secrets_are_hidden_from_the_shell(string name, bool hidden) => Assert.Equal(hidden, BuiltinSession.SecretEnv.IsMatch(name));
}
