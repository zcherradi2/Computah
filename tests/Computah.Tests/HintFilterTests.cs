using Assist;
using Xunit;

namespace Computah.Tests;

public class HintFilterTests
{
    [Fact]
    public void Tags_split_across_chunks_are_found_and_removed()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var text = f.Feed("Click here <hi", found) + f.Feed("nt type=\"point\" x=\"10\" y=", found) + f.Feed("\"20\" label=\"Save\"/> done", found);
        Assert.Equal("Click here  done", text);
        var t = Assert.Single(found);
        Assert.Equal("point", t.Type);
        Assert.Equal(10, t.Num("x"));
        Assert.Equal("Save", t.Label);
    }

    [Fact]
    public void A_greater_than_sign_inside_quotes_does_not_end_the_tag()
    {
        var found = new List<HintTag>();
        var text = new HintFilter().Feed("<action type=\"type\" text=\"a > b\"/>ok", found);
        Assert.Equal("ok", text);
        Assert.Equal("a > b", Assert.Single(found).Get("text"));
    }

    [Fact]
    public void Ordinary_angle_brackets_pass_through()
    {
        var found = new List<HintTag>();
        Assert.Equal("if a < b and <div> stays", new HintFilter().Feed("if a < b and <div> stays", found));
        Assert.Empty(found);
    }

    [Fact]
    public void Entities_in_attributes_are_decoded()
    {
        var found = new List<HintTag>();
        new HintFilter().Feed("<action type=\"type\" text=\"say &quot;hi&quot;\"/>", found);
        Assert.Equal("say \"hi\"", found[0].Get("text"));
    }
}

public class HintFilterCodeTests
{
    [Fact]
    public void Tags_quoted_in_a_code_block_are_not_run()
    {
        var found = new List<HintTag>();
        var f = new HintFilter();
        var text = f.Feed("Example:\n```\n<action type=\"key\" keys=\"delete\"/>\n``", found) + f.Feed("`\nand <hint type=\"point\" x=\"1\" y=\"2\"/>", found);
        Assert.Contains("<action type=\"key\" keys=\"delete\"/>", text); // shown, not run
        Assert.Equal("point", Assert.Single(found).Type);                 // the real tag after the block still works
    }

    [Fact]
    public void Tags_in_inline_code_are_not_run()
    {
        var found = new List<HintTag>();
        var text = new HintFilter().Feed("Use `<action type=\"look\"/>` to look.", found);
        Assert.Empty(found);
        Assert.Contains("<action type=\"look\"/>", text);
    }
}
