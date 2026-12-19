using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")]
public class ControlBlockTests
{
    [Fact]
    public void The_worker_is_told_it_is_a_block_and_not_how_to_start_blocks()
    {
        var s = new Settings { Control = "on" };
        var worker = Prompts.Block(s);
        Assert.Contains("YOU ARE A CONTROL BLOCK", worker);
        Assert.Contains("<report>", worker);
        Assert.DoesNotContain("CONTROL BLOCKS: for an on-screen task", worker);   // a block can't start blocks
        Assert.Contains("CONTROL BLOCKS: for an on-screen task", Prompts.Build(s, ""));
        Assert.DoesNotContain("CONTROL BLOCKS", Prompts.Build(new Settings { Control = "off" }, ""));
    }
}
