using Assist;
using Xunit;

namespace Computah.Tests;

/// Decisions the owner made after the dev loop: name-wide kills ask (by id or by a filter still runs); the built-in
/// Claude API agent defaults to Sonnet.
public class OwnerDecisions2Tests
{
    const string Proj = @"C:\work\proj";
    static List<string> Risks(string cmd) => CommandRisk.Reasons(cmd, Proj, new[] { Proj }, Array.Empty<string>());

    [Theory]
    [InlineData("Stop-Process -Name node -ErrorAction SilentlyContinue")]
    [InlineData("taskkill /F /IM node.exe")]
    [InlineData("Get-Process node -ErrorAction SilentlyContinue | Stop-Process")]
    [InlineData("Get-Process python -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue")]
    public void Stopping_every_copy_of_a_dev_tool_asks(string cmd) =>
        Assert.Contains(Risks(cmd), r => r.StartsWith("stops every"));

    [Theory]
    [InlineData("Stop-Process -Id 1234")]
    [InlineData("taskkill /F /PID 1234")]
    public void Stopping_one_process_by_id_runs(string cmd) => Assert.Empty(Risks(cmd));

    [Fact]
    public void The_claude_api_agent_defaults_to_sonnet() => Assert.Equal("claude-sonnet-5-5", BuiltinProviders.Anthropic.DefaultModel);
}
