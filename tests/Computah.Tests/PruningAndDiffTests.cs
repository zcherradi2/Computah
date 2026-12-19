using Assist;
using Xunit;

namespace Computah.Tests;

public class PruningAndDiffTests
{
    static BuiltinSession.Turn Shot(int i) => new() { Role = "user", Blocks = {
        new BuiltinSession.Block { Type = "image", Data = "AAAA", MediaType = "image/jpeg" },
        new BuiltinSession.Block { Type = "text", Text = "UI ELEMENTS, snapshot S" + i + new string('x', 2000) } } };
    static BuiltinSession.Turn Reply() => new() { Role = "assistant", Blocks = { new BuiltinSession.Block { Type = "text", Text = "clicking" } } };

    [Fact]
    public void Screens_are_trimmed_rarely_and_in_one_big_step()
    {
        var h = new List<BuiltinSession.Turn>();
        int from = 0, lists = 0, trims = 0;
        for (int i = 0; i < 60; i++)
        {
            h.Add(Shot(i));
            var (f, l, _) = BuiltinSession.TrimPoints(h, from, lists);
            if (f != from) trims++;
            Assert.True(f >= from && l >= lists);       // only moves forward: the prefix stays stable between trims
            (from, lists) = (f, l);
            h.Add(Reply());
        }
        Assert.InRange(trims, 1, 6);                    // not every 4 screenshots (was 14 trims for 60)
        // the latest screenshots and element lists always stay
        Assert.True(from <= h.Count - 2 * BuiltinSession.KeepScreenshots);
        Assert.True(lists <= h.Count - 2 * ScreenMemory.KeepElementLists);
    }

    [Fact]
    public void A_short_conversation_is_left_alone()
    {
        var h = new List<BuiltinSession.Turn>();
        for (int i = 0; i < 6; i++) { h.Add(Shot(i)); h.Add(Reply()); }
        Assert.Equal((0, 0, 0), BuiltinSession.TrimPoints(h, 0, 0));
    }

    [Fact]
    public void Element_lists_are_recognised()
    {
        Assert.True(ScreenMemory.IsElementList("UI ELEMENTS, snapshot S3 (...)"));
        Assert.False(ScreenMemory.IsElementList("Hello"));
    }

    [Fact]
    public void Diff_marks_changed_lines()
    {
        var lines = Diff.Lines("a\nb\nc\n", "a\nB\nc\n");
        Assert.Contains(lines, l => l.Kind == DiffKind.Removed && l.Text == "b");
        Assert.Contains(lines, l => l.Kind == DiffKind.Added && l.Text == "B");
    }

    [Fact]
    public void Diff_of_identical_text_has_no_changes() =>
        Assert.DoesNotContain(Diff.Lines("x\ny", "x\ny"), l => l.Kind != DiffKind.Same);
}
