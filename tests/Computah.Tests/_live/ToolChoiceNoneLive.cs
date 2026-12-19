using System.Text.Json;
using Anthropic.Models.Messages;
using Assist;
using Xunit;

namespace Computah.Tests;

/// After a model calls a reply tag as a tool, the next request sends tool_choice none. The DeepSeek endpoint must
/// accept it (with tools defined and tool blocks in the history). COMPUTAH_LIVE=1 only; one tiny request.
public class ToolChoiceNoneLive
{
    [Fact]
    public async Task DeepSeek_accepts_tool_choice_none_after_a_tool_call()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var p = BuiltinProviders.DeepSeek;
        Assert.NotNull(BuiltinProviders.Key(p));   // must really call it
        var client = BuiltinProviders.Client(p);
        var tool = new Tool
        {
            Name = "powershell", Description = "Run a command.",
            InputSchema = new() { Properties = new Dictionary<string, JsonElement> { ["command"] = JsonSerializer.SerializeToElement(new { type = "string" }) } },
        };
        var msgs = new List<MessageParam>
        {
            new UserMessageParam { Content = new List<ContentBlockParam> { new TextBlockParam { Text = "Say hi in two words." } } },
            new AssistantMessageParam { Content = new List<ContentBlockParam> { new ToolUseBlockParam { ID = "call_1", Name = "action", Input = new Dictionary<string, JsonElement>() } } },
            new UserMessageParam { Content = new List<ContentBlockParam> { new ToolResultBlockParam { ToolUseID = "call_1", Content = "\"action\" is not a tool. Write your reply now.", IsError = true } } },
        };
        var msg = await client.Messages.Create(new MessageCreateParams
        {
            Model = p.DefaultModel, MaxTokens = 300, Tools = new List<ToolUnion> { tool }, Messages = msgs,
            ToolChoice = new ToolChoice(new ToolChoiceNone()),
        });
        Assert.DoesNotContain(msg.Content, b => b.TryPickToolUse(out _));
        Assert.Contains(msg.Content, b => b.TryPickText(out _));
        System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cz_toolnone.txt"), msg.Model + " " + msg.StopReason);
    }
}
