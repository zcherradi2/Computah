using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

public class ScreenDiffTests
{
    static Bitmap Screen(Action<Graphics>? draw = null)
    {
        var b = new Bitmap(800, 400);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.White);
        draw?.Invoke(g);
        return b;
    }

    [Fact]
    public void Nothing_changed_means_no_cells()
    {
        using var a = Screen(); using var b = Screen();
        Assert.Empty(ScreenDiff.ChangedCells(a, b, 8)!);
    }

    [Fact]
    public void Only_the_cells_that_changed_are_found_and_neighbours_merge()
    {
        using var a = Screen();
        using var b = Screen(g => g.FillRectangle(Brushes.Black, 150, 60, 100, 30));   // spans cells (1,1) and (2,1) of an 8x8 grid
        var cells = ScreenDiff.ChangedCells(a, b, 8)!;
        Assert.Equal(2, cells.Count);
        var r = Assert.Single(ScreenDiff.Merge(cells));
        Assert.Equal(new Rectangle(100, 50, 200, 50), r);
    }

    [Fact]
    public void Far_apart_changes_stay_separate_and_too_many_become_one_box()
    {
        using var a = Screen();
        using var b = Screen(g => { g.FillRectangle(Brushes.Black, 10, 10, 20, 20); g.FillRectangle(Brushes.Black, 700, 350, 20, 20); });
        Assert.Equal(2, ScreenDiff.Merge(ScreenDiff.ChangedCells(a, b, 8)!).Count);
        var scattered = Enumerable.Range(0, 6).Select(i => new Rectangle(i * 200, (i % 2) * 300, 50, 50)).ToList();
        Assert.Single(ScreenDiff.Merge(scattered));
    }

    [Fact]
    public void A_region_image_maps_back_to_its_place_on_screen()
    {
        var c = new CapturedContext
        {
            Monitor = new Rectangle(0, 0, 1920, 1080), FullW = 1568, FullH = 882, Sight = "perfect",
            Regions = new() { new Rectangle(400, 300, 240, 135) }, RegionJpegs = new() { "AAAA" }, OverviewJpeg = "BBBB", Grid = 8,
            ProcessName = "x", WindowTitle = "x", ProcessPath = "",
        };
        var map = new ScreenMap(c);
        Assert.Equal(new System.Windows.Point(410, 320), map.ToScreen(10, 20, 2));          // inside the changed area
        Assert.Equal(2, c.ImageBlocks().Count);                                              // overview + the area
        Assert.Contains("Image 2: screen-space box", c.ContextText());
        Assert.Equal(1920.0 / 1568 * 100, map.ToScreen(100, 0, 1).X, 3);                    // plain x/y: screen space as always
    }
}

public class ScreenDiffRound1Tests
{
    static Bitmap Screen(Action<Graphics>? draw = null)
    {
        var b = new Bitmap(800, 400);
        using var g = Graphics.FromImage(b);
        g.Clear(Color.White);
        draw?.Invoke(g);
        return b;
    }

    [Fact]
    public void A_typed_period_and_a_thin_stroke_are_seen_but_one_stray_pixel_is_not()
    {
        using var a = Screen();
        using var dot = Screen(g => g.FillRectangle(Brushes.Black, 151, 61, 2, 2));
        using var line = Screen(g => g.FillRectangle(Brushes.Black, 152, 60, 1, 9));
        using var one = Screen(); one.SetPixel(300, 200, Color.Black);
        Assert.Single(ScreenDiff.ChangedCells(a, dot, 8)!);
        Assert.Single(ScreenDiff.ChangedCells(a, line, 8)!);
        Assert.Empty(ScreenDiff.ChangedCells(a, one, 8)!);
    }

    static CapturedContext Ctx(List<Rectangle>? regions = null, bool noChange = false, string? crop = null) => new()
    {
        Monitor = new Rectangle(0, 0, 1920, 1080), FullW = 1568, FullH = 882, Sight = "perfect", Regions = regions,
        RegionJpegs = regions?.Select(_ => "A").ToList(), NoChange = noChange, CropJpeg = crop, CropX = 900, CropY = 500,
        ProcessName = "x", WindowTitle = "x", ProcessPath = "",
    };

    [Fact]
    public void Nothing_changed_keeps_the_images_the_agent_saw_and_unsent_images_are_refused()
    {
        var before = new ScreenMap(Ctx(new() { new Rectangle(400, 300, 240, 135) }));
        var after = before.WithElements(Ctx(noChange: true, crop: "C"));
        Assert.Equal(new System.Windows.Point(410, 320), after.ToScreen(10, 20, 2));
        Assert.True(after.HasImage(2));
        Assert.False(after.HasImage(5));
        Assert.True(after.HasImage(1));
        // a NoChange capture on its own never claims the (unsent) pointer crop
        Assert.False(new ScreenMap(Ctx(noChange: true, crop: "C")).HasImage(2));
    }

    [Fact]
    public void Responsible_tags_a_kind_and_the_track_record_counts_only_reviewed_ones()
    {
        var a = Responsible.Parse("""{"reply": "go", "decisions": [{"question": "q", "answer": "a", "category": "Wording"}, {"question": "q2", "answer": "b", "category": "weird"}]}""")!;
        Assert.Equal(new[] { "wording", "other" }, a.Decisions.Select(d => d.Category));
        var ds = new List<Decision>
        {
            new() { Category = "wording", Status = "accepted", Reviewed = true },
            new() { Category = "wording", Status = "changed", Reviewed = true },
            new() { Category = "wording", Status = "accepted", Reviewed = false },   // "keep all": not counted
            new() { Category = "code", Status = "pending" },
        };
        var r = Assert.Single(Responsible.TrackRecord(ds));
        Assert.Equal(("wording", 2, 1), (r.Category, r.Reviewed, r.Kept));
        var (_, kept) = BubbleWindow.Mark(new[] { (new Decision { Answer = "x" }, "x") }, reviewed: false);
        Assert.False(kept[0].Reviewed);
    }
}

public class HoldBackTests
{
    [Fact]
    public async Task A_missing_element_holds_back_the_typing_that_followed_it()
    {
        var ctx = new CapturedContext { Time = DateTime.Now, Monitor = new Rectangle(0, 0, 1920, 1080), FullW = 1568, FullH = 882, ProcessName = "x", WindowTitle = "x", ProcessPath = "" };
        var map = new ScreenMap(ctx) { Elements = new UiMap() };
        HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }
        var acts = new List<HintTag> { T(("type", "click"), ("element", "99")), T(("type", "type"), ("text", "secret")), T(("type", "key"), ("keys", "enter")) };
        var res = await ActionRunner.RunAsync(acts, map, IntPtr.Zero, null);
        Assert.Empty(res.Done);                                    // nothing was typed or pressed
        Assert.Equal(3, res.HeldBack!.Count);
        Assert.Contains("not in the latest element list", res.HeldBackWhy);
    }
}
