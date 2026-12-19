using System.Collections.Generic;
using Assist;
using Xunit;

namespace Computah.Tests;

/// HtmlSource.RevertHunks: Ctrl+Z after an agent's turn takes back the turn's own lines and keeps what others saved meanwhile.
public class HtmlSourceRevertTests
{
    const string Before = "<main>\n<h1>Title</h1>\n<p>One</p>\n<p>Two</p>\n<footer>Foot</footer>\n</main>\n";

    [Fact]
    public void The_turns_lines_go_back_and_another_writers_stay()
    {
        // the turn changed line 1 (<h1>); an editor changed the footer (line 4) meanwhile
        var after = "<main>\n<h1 style=\"color:red\">Title</h1>\n<p>One</p>\n<p>Two</p>\n<footer>Foot, any time</footer>\n</main>\n";
        var back = HtmlSource.RevertHunks(Before, after, new HashSet<int> { 1 });
        Assert.Equal("<main>\n<h1>Title</h1>\n<p>One</p>\n<p>Two</p>\n<footer>Foot, any time</footer>\n</main>\n", back);
    }

    [Fact]
    public void Nothing_of_anyone_elses_gives_the_file_exactly_as_it_was()
    {
        var crlf = Before.Replace("\n", "\r\n");
        var after = "<main>\n<h1>Title</h1>\n<p>One!</p>\n<p>Two</p>\n<footer>Foot</footer>\n</main>\n";   // saved with LF
        Assert.Equal(crlf, HtmlSource.RevertHunks(crlf, after, new HashSet<int> { 2 }));
    }

    [Fact]
    public void A_line_ending_change_alone_is_not_a_change()
    {
        var after = Before.Replace("\n", "\r\n").Replace("<p>Two</p>", "<p>Two more</p>");
        var back = HtmlSource.RevertHunks(Before, after, new HashSet<int> { 1 });   // the turn was about line 1 (unchanged)
        Assert.Contains("<p>Two more</p>", back);
        Assert.Contains("\r\n", back);
    }

    [Fact]
    public void An_element_without_an_id_is_found_by_its_words_and_tag()
    {
        var src = "<div>\n<div class=\"card\">\n<h3>Starter</h3>\n<p>One bag</p>\n</div>\n</div>";
        var r = HtmlSource.ElementAt(src, "Starter", "h3");
        Assert.NotNull(r);
        Assert.Equal("<h3>Starter</h3>", src[r!.Value.start..r.Value.end]);
        var card = HtmlSource.ElementAt(src, "Starter", "div");
        Assert.StartsWith("<div class=\"card\">", src[card!.Value.start..card.Value.end]);
        Assert.EndsWith("</div>", src[card.Value.start..card.Value.end]);
    }

    [Fact]
    public void Another_windows_change_is_made_again_on_the_file_before_this_turn()
    {
        var other = Before.Replace("<p>Two</p>", "<p>Two, again</p>");
        Assert.Equal(other, HtmlSource.ApplyPatch(Before, Before, other));
        // already there: nothing to do
        Assert.Equal(other, HtmlSource.ApplyPatch(other, Before, other));
    }

    [Fact]
    public void Changes_away_from_the_request_are_named_by_their_line()
    {
        var after = Before.Replace("<h1>Title</h1>", "<h1 class=\"big\">Title</h1>").Replace("<footer>Foot</footer>", "<footer>Foot!</footer>");
        Assert.Equal(new List<int> { 5 }, HtmlSource.OutsideLines(Before, after, new HashSet<int> { 1 }));
    }
}
