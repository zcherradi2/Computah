using System.IO;
using System.Windows;
using Assist;
using Xunit;

namespace Computah.Tests;

/// "Undo this turn": every file change one agent turn made, newest first, stopping at one that was changed since.
public class UndoTurnTests
{
    static void Sta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception("on the STA thread: " + error.Message, error);
    }

    [Fact]
    public void The_order_is_this_turns_changes_still_in_place_newest_first()
    {
        var tabs = new List<(int, bool)> { (4, false), (5, false), (5, true), (5, false), (6, false), (5, false) };
        Assert.Equal(new[] { 5, 3, 1 }, PeekWindow.TurnOrder(tabs, 5));
        Assert.Empty(PeekWindow.TurnOrder(tabs, 0));
        Assert.Equal(new[] { 4 }, PeekWindow.TurnOrder(tabs, 6));
    }

    static string Dir()
    {
        var d = Path.Combine(Path.GetTempPath(), "cz-undoturn-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    static FileChange Change(string path, string before, string after)
    {
        File.WriteAllText(path, after);
        return new FileChange(path, before, after, "Edit", null, null, "Agent");
    }

    static readonly Rect OffScreen = new(-30000, -30000, 1200, 900);

    [Fact]
    public void One_click_undoes_every_change_of_the_turn_and_leaves_other_turns() => Sta(() =>
    {
        var d = Dir();
        var owner = new object();
        string a = Path.Combine(d, "a.txt"), b = Path.Combine(d, "b.txt"), c = Path.Combine(d, "c.txt");
        var undone = new List<string>();
        PeekWindow.ShowChange(Change(a, "a0", "a1"), OffScreen, owner, (p, u) => undone.Add(p), turn: 4);
        PeekWindow.ShowChange(Change(b, "b0", "b1"), OffScreen, owner, (p, u) => undone.Add(p), turn: 5);
        PeekWindow.ShowChange(Change(a, "a1", "a2"), OffScreen, owner, (p, u) => undone.Add(p), turn: 5);
        PeekWindow.ShowChange(Change(c, "c0", "c1"), OffScreen, owner, (p, u) => undone.Add(p), turn: 5);
        var w = PeekWindow.ChangeCardOf(owner)!;
        try
        {
            w.UndoTurn();
            Assert.Equal("b0", File.ReadAllText(b));
            Assert.Equal("a1", File.ReadAllText(a));   // back to the end of turn 4, not further
            Assert.Equal("c0", File.ReadAllText(c));
            Assert.Equal(3, undone.Count);
            Assert.Contains("Undid all 3", w.Label);
        }
        finally { w.Close(); Directory.Delete(d, true); }
    });

    [Fact]
    public void A_file_changed_since_stops_it_there_and_says_how_many() => Sta(() =>
    {
        var d = Dir();
        var owner = new object();
        string a = Path.Combine(d, "a.txt"), b = Path.Combine(d, "b.txt"), c = Path.Combine(d, "c.txt");
        PeekWindow.ShowChange(Change(a, "a0", "a1"), OffScreen, owner, null, turn: 2);
        PeekWindow.ShowChange(Change(b, "b0", "b1"), OffScreen, owner, null, turn: 2);
        PeekWindow.ShowChange(Change(c, "c0", "c1"), OffScreen, owner, null, turn: 2);
        File.WriteAllText(b, "b1 and the user's own edit");
        var w = PeekWindow.ChangeCardOf(owner)!;
        try
        {
            w.UndoTurn();
            Assert.Equal("c0", File.ReadAllText(c));
            Assert.Equal("b1 and the user's own edit", File.ReadAllText(b));
            Assert.Equal("a1", File.ReadAllText(a));
            Assert.StartsWith("Undid 1 of 3", w.Label);
            Assert.Contains("changed since", w.Label);
        }
        finally { w.Close(); Directory.Delete(d, true); }
    });
}
