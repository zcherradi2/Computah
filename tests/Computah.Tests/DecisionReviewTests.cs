using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("session store")]
public class DecisionReviewTests
{
    static void Sta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception("on the STA thread: " + error, error);
    }

    [Fact]
    public void Decisions_survive_a_save_and_reload()
    {
        var store = SessionStore.Load();
        var rec = store.Create("computah-deepseek");
        rec.History.Add(new Turn(true, "hi", null)); // empty sessions aren't kept
        rec.Decisions.Add(new Decision { Id = "D1", Question = "JSON or pretty?", Answer = "pretty", Why = "terminal use", Confidence = "high" });
        rec.Decisions.Add(new Decision { Id = "D2", Question = "Tie-break", Answer = "alphabetical", Status = "changed", NewAnswer = "common words" });
        store.Save();

        var again = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        Assert.Equal(2, again.Decisions.Count);
        Assert.Equal("pretty", again.Decisions[0].Answer);
        Assert.Equal("pending", again.Decisions[0].Status);
        Assert.Equal("common words", again.Decisions[1].NewAnswer);
    }

    [Fact]
    public void Edited_answers_are_changes_and_unchanged_or_empty_ones_are_kept()
    {
        var a = new Decision { Id = "D1", Answer = "pretty" };
        var b = new Decision { Id = "D2", Answer = "4 letters" };
        var c = new Decision { Id = "D3", Answer = "alphabetical" };
        var (changed, kept) = BubbleWindow.Mark(new[] { (a, " pretty "), (b, "3 to 5 letters"), (c, "") });
        Assert.Equal(new[] { "D2" }, changed.Select(d => d.Id));
        Assert.Equal("3 to 5 letters", b.NewAnswer);
        Assert.Equal("changed", b.Status);
        Assert.Equal(new[] { "D1", "D3" }, kept.Select(d => d.Id));
        Assert.All(kept, d => Assert.Equal("accepted", d.Status));
    }

    [Fact]
    public void Correction_message_names_each_change_and_what_was_kept()
    {
        var changed = new List<Decision> { new() { Id = "D2", Question = "Tie-break", Answer = "alphabetical", NewAnswer = "common words" } };
        var kept = new List<Decision> { new() { Id = "D1", Question = "Output", Answer = "pretty" } };
        var m = BubbleWindow.CorrectionMessage(changed, kept);
        Assert.Contains("Kept as they are: D1", m);
        Assert.Contains("D2 (Tie-break): Responsible chose \"alphabetical\"; they want \"common words\"", m);
        Assert.Contains("re-run", m);
    }

    static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in All<T>(c)) yield return x;
        }
    }

    static Button ButtonNamed(DependencyObject root, string text) =>
        All<Button>(root).First(b => b.Content is TextBlock tb && tb.Text == text);

    [Fact]
    public void Decisions_window_keeps_all_without_starting_the_agent() => Sta(() =>
    {
        var rec = new SessionRecord { Name = "ladder" };
        rec.Decisions.Add(new Decision { Id = "D1", Question = "JSON or pretty?", Answer = "pretty" });
        rec.Decisions.Add(new Decision { Id = "D2", Question = "Tie-break", Answer = "alphabetical", Status = "accepted" });
        int saves = 0, starts = 0;
        var w = DecisionsWindow.ShowFor(rec, _ => { starts++; return null; }, () => saves++);
        Assert.NotNull(w);
        w.UpdateLayout();
        var boxes = All<TextBox>(w).ToList();
        Assert.Single(boxes);                       // only the waiting decision is editable
        Assert.Equal("pretty", boxes[0].Text);
        ButtonNamed(w, "Keep all").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal("accepted", rec.Decisions[0].Status);
        Assert.Equal(0, starts);                    // nothing changed: the agent isn't started
        Assert.True(saves > 0);
    });
}
