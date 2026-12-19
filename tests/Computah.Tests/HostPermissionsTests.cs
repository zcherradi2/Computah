using System.Text.Json;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Claude Code's permission prompts, answered by Computah with the built-in agent's rules.
[Collection("settings file")]   // reads the command mode from settings.json
public class HostPermissionsTests
{
    const string Proj = @"C:\work\proj";
    static readonly HostPermissions.Places P = new(new List<string> { Proj, @"C:\data\shared" }, new List<string> { Proj }, Proj);

    static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

    static async Task<(bool Allow, string? Message, List<string> Asked)> Decide(string tool, object input, bool answer = false, string? away = null)
    {
        var asked = new List<string>();
        var d = await HostPermissions.DecideAsync(tool, J(input), P, "auto",
            (title, detail) => { asked.Add(title); return Task.FromResult(answer); },
            away == null ? null : _ => away);
        return (d.Allow, d.Message, asked);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("npm install")]
    [InlineData("git commit -m \"fix\"")]
    [InlineData("dotnet build -c Release")]
    public async Task Everyday_commands_run_in_auto_mode_without_a_card(string cmd)
    {
        var d = await Decide("Bash", new { command = cmd });
        Assert.True(d.Allow);
        Assert.Empty(d.Asked);
    }

    [Fact]
    public async Task A_risky_command_gets_a_card_and_is_refused_when_declined()
    {
        var d = await Decide("Bash", new { command = "git push --force" });
        Assert.False(d.Allow);
        Assert.Single(d.Asked);
        Assert.StartsWith("Check this command first", d.Asked[0]);
        Assert.Equal(HostPermissions.Refused, d.Message);
    }

    [Fact]
    public async Task A_risky_command_runs_when_the_person_allows_it()
    {
        var d = await Decide("Bash", new { command = "git push" }, answer: true);
        Assert.True(d.Allow);
    }

    [Fact]
    public async Task On_a_shift_nobody_is_asked_and_the_agent_is_told_why()
    {
        var d = await Decide("Bash", new { command = "git push" }, away: "you're away; ask when back");
        Assert.False(d.Allow);
        Assert.Empty(d.Asked);
        Assert.Contains("you're away", d.Message);
    }

    [Fact]
    public async Task Edits_inside_the_shared_folders_run_outside_ask_and_Computahs_files_are_refused()
    {
        Assert.True((await Decide("Edit", new { file_path = @"C:\work\proj\src\a.cs" })).Allow);
        var outside = await Decide("Write", new { file_path = @"C:\data\shared\x.txt" });
        Assert.False(outside.Allow);
        Assert.Single(outside.Asked);
        var own = await Decide("Edit", new { file_path = Paths.SettingsFile });
        Assert.False(own.Allow);
        Assert.Empty(own.Asked);
        Assert.Contains("protected", own.Message);
    }

    [Fact]
    public async Task Web_reads_run_in_auto_mode()
    {
        var d = await Decide("WebFetch", new { url = "https://example.com" });
        Assert.True(d.Allow);
        Assert.Empty(d.Asked);
    }

    [Fact]
    public async Task Other_tools_ask()
    {
        var d = await Decide("mcp__someserver__do_thing", new { x = 1 });
        Assert.Single(d.Asked);
        Assert.False(d.Allow);
    }
}
