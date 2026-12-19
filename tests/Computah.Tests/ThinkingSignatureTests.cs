using Assist;
using Anthropic.Models.Messages;
using Xunit;
using T = Assist.BuiltinSession.Turn;
using B = Assist.BuiltinSession.Block;

namespace Computah.Tests;

/// A thinking block's signature covers everything before it: once an old screenshot is left out of a request, later
/// thinking blocks must be left out too or the API answers "Invalid `signature` in `thinking` block".
public class ThinkingSignatureTests
{
    static T Shot() => new() { Role = "user", Blocks = { new B { Type = "image", Data = "AAAA", MediaType = "image/jpeg" }, new B { Type = "text", Text = "look" } } };
    static T Thought() => new() { Role = "assistant", Blocks = { new B { Type = "thinking", Text = "hm", Signature = "sig" }, new B { Type = "text", Text = "ok" } } };

    static int Thinking(MessageParam m) => m.Content.TryPickContentBlockParams(out var bs) ? bs.Count(b => b.TryPickThinking(out _)) : 0;

    [Fact]
    public void Dropping_an_image_marks_the_message_rewritten()
    {
        BuiltinSession.ToParam(Shot(), dropImages: true, dropElementList: false, dropThinking: false, out var rewritten);
        Assert.True(rewritten);
        BuiltinSession.ToParam(Shot(), dropImages: false, dropElementList: false, dropThinking: false, out rewritten);
        Assert.False(rewritten);
    }

    [Fact]
    public void Thinking_after_a_rewrite_is_left_out_and_kept_otherwise()
    {
        Assert.Equal(0, Thinking(BuiltinSession.ToParam(Thought(), false, false, dropThinking: true, out _)));
        Assert.Equal(1, Thinking(BuiltinSession.ToParam(Thought(), false, false, dropThinking: false, out _)));
    }
}

/// A declined request must not stay in the conversation, or every later message is declined too.
public class DeclinedRequestTests
{
    static T User(string text, bool shot = false)
    {
        var t = new T { Role = "user" };
        if (shot) t.Blocks.Add(new B { Type = "image", Data = "AAAA", MediaType = "image/jpeg" });
        t.Blocks.Add(new B { Type = "text", Text = text });
        return t;
    }
    static T Reply(string text) => new() { Role = "assistant", Blocks = { new B { Type = "text", Text = text } } };

    [Fact]
    public void The_declined_input_and_earlier_empty_refusals_are_replaced_by_one_note()
    {
        var h = new List<T> { User("search ayman"), Reply("searching"), User("capture", shot: true), Reply(""), User("why?") };
        Assert.Equal(3, BuiltinSession.DropDeclined(h));
        Assert.Equal(3, h.Count);
        Assert.Equal("searching", h[1].Blocks[0].Text);
        Assert.DoesNotContain(h[2].Blocks, b => b.Type == "image");
        Assert.Contains("declined", h[2].Blocks.Single().Text);
    }

    [Fact]
    public void Tool_results_keep_their_ids_so_the_last_tool_call_stays_answered()
    {
        var call = new T { Role = "assistant", Blocks = { new B { Type = "tool_use", Id = "t1", Name = "bash", InputJson = "{}" } } };
        var result = new T { Role = "user", Blocks = { new B { Type = "tool_result", ToolUseId = "t1", Text = "secret output" } } };
        var h = new List<T> { User("go"), call, result };
        BuiltinSession.DropDeclined(h);
        var r = h[2].Blocks.Single(b => b.Type == "tool_result");
        Assert.Equal("t1", r.ToolUseId);
        Assert.DoesNotContain("secret", r.Text);
    }
}
