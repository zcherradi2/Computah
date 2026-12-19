using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 probes of the streaming tag filter (HintFilter): body tags, self-closing tags, chunk splits, code.
public class Round4ProbeHintFilterTests
{
    static (string Shown, List<HintTag> Tags) Run(params string[] chunks)
    {
        var f = new HintFilter();
        var tags = new List<HintTag>();
        var shown = string.Concat(chunks.Select(c => f.Feed(c, tags))) + f.Flush();
        return (shown, tags);
    }

    static string Sig(List<HintTag> tags) =>
        string.Join(" | ", tags.Select(t => t.Name + "{" + string.Join(",", t.Attr.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "=" + a.Value)) + "}"));

    public static IEnumerable<object[]> Streams() => new[]
    {
        new object[] { "Look <hint type=\"point\" x=\"1\" y=\"2\" label=\"a>b\"/> here <mockup id=\"a\" label=\"Save\">\n<b style=\"x\">x</b>\n</mockup> and <canvas-open id=\"c\" title=\"T\"><p>hi</p></canvas-open> end <canvas-icon id=\"c\"/>." },
        new object[] { "```\n<hint type=\"point\"/>\n```\nthen <action type=\"click\" x=\"1\" y=\"1\"/> `<hint type=\"z\"/>` x<y and a < b <hint type=\"tail\"/>" },
        new object[] { "<<hint type=\"a\"/> <canvas-edit canvas=\"c\" id=\"e\"><div>`code` <hint type=\"x\"/></div></canvas-edit> ~~~\n<hint/>\n~~~ <canvas-add canvas=\"c\" id=\"n\" x=\"1\"><i>n</i></canvas-add>" },
        new object[] { "<MOCKUP id=\"u\">A</Mockup><imagination-history id=\"u\" show=\"recent:3\"/><request-control reason=\"r\"/><canvas-remove canvas=\"c\" id=\"n\"/>" },
    };

    [Theory]
    [MemberData(nameof(Streams))]
    public void Any_two_chunk_split_gives_the_same_result(string text)
    {
        var (shown, tags) = Run(text);
        for (int i = 1; i < text.Length; i++)
        {
            var (s2, t2) = Run(text[..i], text[i..]);
            Assert.True(shown == s2, $"split at {i}: shown \"{s2}\" vs \"{shown}\"");
            Assert.True(Sig(tags) == Sig(t2), $"split at {i}: tags {Sig(t2)} vs {Sig(tags)}");
        }
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void Char_by_char_gives_the_same_result(string text)
    {
        var (shown, tags) = Run(text);
        var (s2, t2) = Run(text.Select(c => c.ToString()).ToArray());
        Assert.Equal(shown, s2);
        Assert.Equal(Sig(tags), Sig(t2));
    }

    [Fact]
    public void First_stream_yields_the_expected_tags_and_text()
    {
        var (shown, tags) = Run((string)Streams().First()[0]);
        Assert.Equal("Look  here  and  end .", shown);
        Assert.Equal(new[] { "hint", "mockup", "canvas-open", "canvas-icon" }, tags.Select(t => t.Name));
        Assert.Equal("a>b", tags[0].Label);
        Assert.Equal("\n<b style=\"x\">x</b>\n", tags[1].Get("html"));
        Assert.Equal("<p>hi</p>", tags[2].Get("html"));
        Assert.Null(tags[3].Get("html"));
    }

    [Fact]
    public void Tags_in_code_are_shown_not_run()
    {
        var (shown, tags) = Run((string)Streams().Skip(1).First()[0]);
        Assert.Equal(new[] { "action", "hint" }, tags.Select(t => t.Name));
        Assert.Equal("tail", tags[1].Type);
        Assert.Contains("```\n<hint type=\"point\"/>\n```", shown);
        Assert.Contains("`<hint type=\"z\"/>`", shown);
        Assert.Contains("x<y and a < b ", shown);
    }

    [Fact]
    public void A_tag_inside_a_body_stays_in_the_body()
    {
        var (_, tags) = Run("<canvas-edit canvas=\"c\" id=\"e\"><div><hint type=\"x\"/></div></canvas-edit>");
        var t = Assert.Single(tags);
        Assert.Equal("<div><hint type=\"x\"/></div>", t.Get("html"));
    }

    [Theory]
    [InlineData("<mockup id=\"a\" remove=\"true\"/> after")]
    [InlineData("<mockup id=\"a\" remove=\"true\" /> after")]
    [InlineData("<canvas-icon id=\"c\"/> after")]
    [InlineData("<canvas-open id=\"c\" title=\"a/b\"/> after")]
    public void Self_closing_body_tags_do_not_swallow_the_rest(string text)
    {
        var (shown, tags) = Run(text);
        Assert.Single(tags);
        Assert.Equal(" after", shown);
    }

    [Fact]
    public void An_unclosed_body_shows_nothing_and_runs_nothing()
    {
        var (shown, tags) = Run("before <mockup id=\"a\"><div>never closed");
        Assert.Equal("before ", shown);
        Assert.Empty(tags);
    }

    /// The body limit drops an endless body; the rest of that body (and its closing tag) must not then pour into the chat.
    [Fact]
    public void A_too_long_body_is_dropped_whole_not_shown_from_the_middle()
    {
        var big = new string('x', 400_100);
        var (shown, tags) = Run("A <mockup id=\"a\">" + big, "</mockup> B");
        Assert.Empty(tags);
        Assert.DoesNotContain("</mockup>", shown);
        Assert.DoesNotContain("xxxx", shown);
    }

    /// "```" written in the middle of a sentence is not a Markdown fence: later tags still run.
    [Fact]
    public void Backticks_in_prose_do_not_open_a_fence()
    {
        var (shown, tags) = Run("Wrap code in ``` fences. <hint type=\"point\" x=\"1\" y=\"1\"/> Done.");
        Assert.Single(tags);
        Assert.DoesNotContain("<hint", shown);
    }

    [Fact]
    public void An_unclosed_inline_backtick_ends_at_the_line()
    {
        var (_, tags) = Run("it's `x\n<hint type=\"point\" x=\"1\" y=\"1\"/>");
        Assert.Single(tags);
    }

    [Fact]
    public void Body_closing_tag_with_a_space_still_closes()
    {
        var (shown, tags) = Run("<mockup id=\"a\"><b>x</b></mockup > after");
        Assert.Single(tags);
        Assert.Equal(" after", shown);
    }

    [Fact]
    public void Reset_between_turns_clears_an_open_fence()
    {
        var f = new HintFilter();
        var tags = new List<HintTag>();
        f.Feed("```\nunclosed", tags);
        f.Reset();
        f.Feed("<hint type=\"point\" x=\"1\" y=\"1\"/>", tags);
        Assert.Single(tags);
    }

    [Fact]
    public void Attributes_are_html_decoded_and_el_is_element()
    {
        var (_, tags) = Run("<action type=\"click\" el=\"7\" label=\"a &amp; &quot;b&quot;\"/>");
        Assert.Equal("7", tags[0].Get("element"));
        Assert.Equal("a & \"b\"", tags[0].Label);
    }

    [Fact]
    public void A_runaway_unquoted_tag_is_shown_after_2000_chars_and_later_tags_still_run()
    {
        var text = "<hint label=\"oops/> " + new string('y', 2100) + " <hint type=\"point\" x=\"1\" y=\"1\"/>";
        var (shown, tags) = Run(text);
        Assert.Contains("yyyy", shown);
        Assert.Contains(tags, t => t.Type == "point");
    }
}
