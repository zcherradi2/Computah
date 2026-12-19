using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")]
public class NotesTests
{
    [Fact]
    public void Notes_are_saved_listed_and_removed()
    {

        foreach (var n in Notes.All()) Notes.Remove(n.Id);
        var a = Notes.Add("learn Rust", "voice");
        var b = Notes.Add("redo the portfolio", "telegram");
        Assert.Equal(a.Id + 1, b.Id);
        Assert.Contains($"N{a.Id}", Notes.List());
        Assert.Contains("redo the portfolio", Notes.List());
        Assert.NotNull(Notes.Remove(a.Id));
        Assert.Null(Notes.Get(a.Id));
        Assert.Null(Notes.Remove(999));
        Notes.Remove(b.Id);
    }

    [Theory]
    [InlineData("""{"kind": "later", "note": "learn Rust"}""", true)]
    [InlineData("""{"kind": "now", "note": ""}""", false)]
    [InlineData("""{"kind": "later", "note": ""}""", false)]   // nothing to save: treat as now
    [InlineData("garbage", false)]
    public void The_classifier_reply_is_read_safely(string reply, bool later) =>
        Assert.Equal(later, Notes.ParseIntent(reply).Later);

    [Fact]
    public void Meta_can_save_a_note() =>
        Assert.Equal("visit Japan", Meta.Parse("""{"reply": "Saved.", "screenshots": [], "note": "visit Japan"}""").Note);
}
