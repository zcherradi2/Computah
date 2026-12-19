using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Stable element numbers and change-only element lists.
public class ScreenMemoryTests
{
    static readonly Rectangle Monitor = new(0, 0, 1920, 1080);

    static UiElement E(string type, string name, int x, int y, long win = 100) => new(0, type, name, null, new Rectangle(x, y, 80, 30), true, win);

    static CapturedContext Capture(List<UiElement> items)
    {
        var map = new UiMap { Items = items };
        map.Windows.Add(new UiWindow(100, "Game", "game", false));
        return new CapturedContext { Monitor = Monitor, FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(map) };
    }

    static List<UiElement> Screen(int claimed) =>
        new[] { E("tab", "WEEKLY", 100, 40), E("tab", "SEASON", 300, 40) }
            .Concat(Enumerable.Range(0, 10).Select(i => E("button", i < claimed ? "COMPLETED" : "CLAIM", 1000 + i % 2 * 460, 300 + i / 2 * 115)))
            .ToList();

    static ScreenMemory Fresh() => ScreenMemory.Load("test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Numbers_stay_the_same_and_only_changes_are_sent()
    {
        var mem = Fresh();
        var c1 = Capture(Screen(0));
        var first = mem.Describe(c1, diff: true)!;
        Assert.Contains("full list (12)", first);
        var before = c1.Elements!.Items.Select(e => e.Id).ToList();

        var c2 = Capture(Screen(1));
        var second = mem.Describe(c2, diff: true)!;
        var after = c2.Elements!.Items.Select(e => e.Id).ToList();
        Assert.Contains("same as in snapshot S1 except these 2 change(s)", second);
        Assert.Contains("+ [13] button \"COMPLETED\"", second);
        Assert.Contains("- [3] button \"CLAIM\"", second);
        Assert.Equal(before.Where(id => id != 3), after.Where(id => id != 13)); // everything else kept its number
    }

    [Fact]
    public void Unchanged_window_is_one_line()
    {
        var mem = Fresh();
        mem.Describe(Capture(Screen(0)), true);
        Assert.Contains("unchanged since snapshot S1", mem.Describe(Capture(Screen(0)), true));
    }

    [Fact]
    public void Big_change_sends_the_full_list_again()
    {
        var mem = Fresh();
        mem.Describe(Capture(Screen(0)), true);
        Assert.Contains("full list", mem.Describe(Capture(Screen(8)), true));
    }

    [Fact]
    public void Diff_off_always_sends_full_lists_but_numbers_stay()
    {
        var mem = Fresh();
        var c1 = Capture(Screen(0));
        mem.Describe(c1, false);
        var c2 = Capture(Screen(0));
        Assert.Contains("full list", mem.Describe(c2, false));
        Assert.Equal(c1.Elements!.Items.Select(e => e.Id), c2.Elements!.Items.Select(e => e.Id));
    }

    [Fact]
    public void Forgetting_bases_sends_full_lists_after_an_agent_restart()
    {
        var mem = Fresh();
        mem.Describe(Capture(Screen(0)), true);
        mem.ForgetBases();
        Assert.Contains("full list", mem.Describe(Capture(Screen(0)), true));
    }

    [Fact]
    public void Base_older_than_the_kept_lists_is_not_used()
    {
        var mem = Fresh();
        mem.Describe(Capture(Screen(0)), true);
        string last = "";
        for (int i = 0; i < ScreenMemory.KeepElementLists; i++) last = mem.Describe(Capture(Screen(0)), true)!;
        Assert.Contains("full list", last);
    }

    [Fact]
    public void Memory_survives_a_reload()
    {
        var id = "test-" + Guid.NewGuid().ToString("N");
        var c1 = Capture(Screen(0));
        ScreenMemory.Load(id).Describe(c1, true);
        var c2 = Capture(Screen(0));
        Assert.Contains("unchanged since snapshot S1", ScreenMemory.Load(id).Describe(c2, true));
        Assert.Equal(c1.Elements!.Items.Select(e => e.Id), c2.Elements!.Items.Select(e => e.Id));
    }
}

public class ScreenMemoryUnnamedTests
{
    [Fact]
    public void An_unnamed_element_that_moved_gets_a_new_number()
    {
        static System.Drawing.Rectangle R(int x) => new(x, 100, 30, 30);
        CapturedContext C(int x)
        {
            var map = new UiMap { Items = new() { new UiElement(0, "button", "", null, R(x), true, 7) } };
            map.Windows.Add(new UiWindow(7, "App", "app", false));
            return new CapturedContext { Monitor = new(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(map) };
        }
        var mem = ScreenMemory.Load("test-" + Guid.NewGuid().ToString("N"));
        var a = C(100); mem.Describe(a, true);
        var b = C(100); mem.Describe(b, true);
        var c = C(600); mem.Describe(c, true);
        Assert.Equal(a.Elements!.Items[0].Id, b.Elements!.Items[0].Id);    // same place: same number
        Assert.NotEqual(a.Elements!.Items[0].Id, c.Elements!.Items[0].Id); // elsewhere: could be another button
    }
}
