using Assist;
using Xunit;

namespace Computah.Tests;

public class ChatCommandLineTests
{
    [Theory]
    [InlineData("Bash", true)] [InlineData("PowerShell", true)] [InlineData("powershell", true)]
    [InlineData("Read", false)] [InlineData("Edit", false)] [InlineData("grep", false)]
    public void Only_shell_commands_get_a_line_in_the_chat(string tool, bool shown) => Assert.Equal(shown, BubbleWindow.IsShellTool(tool));

    [Fact]
    public void A_command_of_several_lines_is_one_line()
    {
        Assert.Equal("cd app ⏎ npm   run build".Replace("   ", " "), BubbleWindow.CommandLine("cd app\r\n\n   npm   run build  \n"));
    }
}
