using Assist;
using Anthropic.Models.Messages;
using Xunit;
using T = Assist.BuiltinSession.Turn;
using B = Assist.BuiltinSession.Block;

namespace Computah.Tests;

/// Forgetful mode: big tool inputs/outputs (file contents, mostly) older than the last turns are shortened in requests,
/// in one rare step, and the recall tool gives them back.
public class ForgetfulTests
{
    static T Call(int i) => new() { Role = "assistant", Blocks = { new B { Type = "tool_use", Id = "t" + i, Name = "str_replace_based_edit_tool", InputJson = "{\"command\":\"view\",\"path\":\"f" + i + "\"}" } } };
    static T Result(int i) => new() { Role = "user", Blocks = { new B { Type = "tool_result", ToolUseId = "t" + i, Text = new string('x', 20_000) } } };

    [Fact]
    public void Old_big_tool_outputs_are_shortened_in_one_step_and_the_latest_stay()
    {
        var h = new List<T>();
        int tools = 0, steps = 0;
        for (int i = 0; i < 40; i++)
        {
            h.Add(Call(i)); h.Add(Result(i));
            var (_, _, t) = BuiltinSession.TrimPoints(h, 0, 0, tools);
            if (t != tools) steps++;
            tools = t;
        }
        Assert.InRange(steps, 1, 8);
        Assert.True(tools > 0 && tools <= h.Count - BuiltinSession.KeepToolTurns);
    }

    [Fact]
    public void A_shortened_output_keeps_its_id_and_says_how_to_get_it_back()
    {
        var p = BuiltinSession.ToParam(Result(3), false, false, false, out var rewritten, dropToolTexts: true);
        Assert.True(rewritten);
        Assert.True(p.Content.TryPickContentBlockParams(out var blocks));
        Assert.True(blocks[0].TryPickToolResult(out var r));
        Assert.Equal("t3", r.ToolUseID);
        var text = r.Content!.Value.ToString();
        Assert.Contains("recall(id=\"t3\")", text);
        Assert.True(text.Length < 1000);
    }

    [Fact]
    public void Small_tool_texts_are_never_shortened()
    {
        var small = new T { Role = "user", Blocks = { new B { Type = "tool_result", ToolUseId = "t1", Text = "ok" } } };
        BuiltinSession.ToParam(small, false, false, false, out var rewritten, dropToolTexts: true);
        Assert.False(rewritten);
    }
}
