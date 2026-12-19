using Assist;
using Xunit;

namespace Computah.Tests;

/// Words as the page shows them, found in the file as it is written (entities, wrapped lines, beside markup).
public class HtmlSourceRunTests
{
    const string Src = "<!doctype html><html><body>\n<p>Tom &amp; Jerry show</p>\n<p>Only&nbsp;today at noon</p>\n<p>Read the <a href=\"terms.html\">terms</a> first</p>\n" +
                       "<p>This sentence is written\n   across two lines</p>\n<script>const terms = 1;</script>\n</body></html>";

    [Fact]
    public void Entities_are_found_as_written()
    {
        var r = HtmlSource.FindRun(Src, "Tom & Jerry show");
        Assert.NotNull(r);
        Assert.Equal("Tom &amp; Jerry show", r!.Value.old);
        Assert.Equal(2, r.Value.line);
        Assert.Equal("Only&nbsp;today at noon", HtmlSource.FindRun(Src, "Only today at noon")!.Value.old);
    }

    [Fact]
    public void Words_also_in_an_attribute_are_given_with_their_tags()
    {
        var r = HtmlSource.FindRun(Src, "terms");
        Assert.NotNull(r);
        Assert.Equal(">terms</a>", r!.Value.old);
        Assert.Equal(">", r.Value.before); Assert.Equal("</a>", r.Value.after);
    }

    [Fact]
    public void Wrapped_lines_and_no_break_spaces()
    {
        var r = HtmlSource.FindRun(Src, "This sentence is written across two lines");
        Assert.NotNull(r);
        Assert.Equal(5, r!.Value.line); Assert.Equal(6, r.Value.endLine);
        Assert.Equal("Only&nbsp;night", HtmlSource.Encode("Only night"));
        Assert.Null(HtmlSource.FindRun(Src, "missing words"));
    }

    [Fact]
    public void Words_a_script_builds()
    {
        var s = "<h2 class=\"count\"></h2>\n<script>\nh2.textContent = `${n} tasks left`;\n</script>";
        Assert.Equal(3, HtmlSource.ScriptBuilt(s, "3 tasks left"));
    }
}
