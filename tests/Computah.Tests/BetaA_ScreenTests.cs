using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// ScreenMap geometry, ScreenDiff edge cases, and what a capture tells the agent (text + images) for every sight.
public class BetaA_ScreenMapTests
{
    const int O = -30000;

    static HintTag T(params (string k, string v)[] kv) { var t = new HintTag { Name = "action" }; foreach (var (k, v) in kv) t.Attr[k] = v; return t; }

    static CapturedContext Ctx(int fullW = 1568, int fullH = 882, string? crop = null, List<Rectangle>? regions = null, bool noChange = false, UiMap? els = null) => new()
    {
        Time = DateTime.Now, Monitor = new Rectangle(O, O, 3136, 1764), FullW = fullW, FullH = fullH,
        CropJpeg = crop, CropX = 500, CropY = 300, CropW = 1000, CropH = 640, Regions = regions, NoChange = noChange,
        ElementsTask = els == null ? null : Task.FromResult<UiMap?>(els),
    };

    [Fact]
    public void Image1_is_scaled_to_physical_pixels_and_image2_is_the_full_resolution_crop()
    {
        var map = new ScreenMap(Ctx(crop: "c"));
        Assert.Equal(new System.Windows.Point(O + 200, O + 100), map.ToScreen(100, 50, 1));     // 2x scale
        Assert.Equal(new System.Windows.Point(O + 510, O + 320), map.ToScreen(10, 20, 2));      // crop origin + offset, no scale
        Assert.Equal(20, map.ScaleLength(10, 1));
        Assert.Equal(10, map.ScaleLength(10, 2));
    }

    [Fact]
    public void Without_a_crop_image2_is_not_claimed()
    {
        var map = new ScreenMap(Ctx());
        Assert.True(map.HasImage(1));
        Assert.False(map.HasImage(2));
    }

    [Fact]
    public void Changes_only_regions_map_one_to_one_and_unknown_indexes_are_refused()
    {
        var regions = new List<Rectangle> { new(100, 200, 300, 100), new(1000, 50, 200, 200) };
        var map = new ScreenMap(Ctx(crop: "c", regions: regions));
        Assert.True(map.HasImage(2));
        Assert.True(map.HasImage(3));
        Assert.False(map.HasImage(4));
        Assert.Equal(new System.Windows.Point(O + 110, O + 205), map.ToScreen(10, 5, 2));
        Assert.Equal(new System.Windows.Point(O + 1001, O + 51), map.ToScreen(1, 1, 3));
        // the pointer crop isn't sent with changes only: image 2 is the first region, never the crop
        Assert.NotEqual(new System.Windows.Point(O + 510, O + 305), map.ToScreen(10, 5, 2));
    }

    [Fact]
    public void A_no_change_capture_keeps_the_previous_images_and_takes_the_new_elements()
    {
        var regions = new List<Rectangle> { new(100, 200, 300, 100) };
        var before = new ScreenMap(Ctx(regions: regions));
        var els = new UiMap { Items = { new UiElement(1, "button", "OK", null, new Rectangle(O + 10, O + 10, 20, 20), true) } };
        var later = Ctx(noChange: true, els: els);
        later.Time = DateTime.Now.AddSeconds(5);
        var after = before.WithElements(later);
        Assert.True(after.HasImage(2));
        Assert.Equal(before.ToScreen(10, 10, 2), after.ToScreen(10, 10, 2));
        Assert.Same(els, after.Elements);
        Assert.Equal(later.Time, after.Captured);
    }

    [Fact]
    public void Resolving_an_element_round_trips_to_its_centre()
    {
        var els = new UiMap { Items = { new UiElement(7, "button", "Save", null, new Rectangle(O + 401, O + 203, 81, 31), true) } };
        var map = new ScreenMap(Ctx(els: els));
        var t = T(("type", "click"), ("element", "#7"), ("image", "2"));
        Assert.True(map.ResolveElement(t, "click"));
        Assert.Equal("1", t.Get("image"));     // element coordinates are always Image 1
        var p = map.ToScreen(t.Num("x"), t.Num("y"), t.Image);
        Assert.InRange(p.X, O + 401 + 40.5 - 0.6, O + 401 + 40.5 + 0.6);
        Assert.InRange(p.Y, O + 203 + 15.5 - 0.6, O + 203 + 15.5 + 0.6);
    }

    [Fact]
    public void Resolving_frames_and_underlines_uses_the_box_and_its_bottom_edge()
    {
        var els = new UiMap { Items = { new UiElement(3, "field", "Name", null, new Rectangle(O + 100, O + 100, 200, 40), true) } };
        var map = new ScreenMap(Ctx(els: els));
        var box = T(("type", "frame"), ("element", "[3]"));
        Assert.True(map.ResolveElement(box, "frame"));
        Assert.Equal(("50", "50", "100", "20"), (box.Get("x"), box.Get("y"), box.Get("w"), box.Get("h")));
        var line = T(("type", "underline"), ("el", "3"));
        Assert.True(map.ResolveElement(line, "underline"));
        Assert.Equal("50", line.Get("x1"));
        Assert.Equal("150", line.Get("x2"));
        Assert.Equal("71", line.Get("y1"));
    }

    [Theory]
    [InlineData("99")]
    [InlineData("abc")]
    [InlineData("-3")]
    [InlineData("")]
    public void Unknown_or_malformed_elements_do_not_resolve(string id)
    {
        var els = new UiMap { Items = { new UiElement(3, "field", "Name", null, new Rectangle(O + 100, O + 100, 200, 40), true) } };
        Assert.False(new ScreenMap(Ctx(els: els)).ResolveElement(T(("element", id)), "click"));
    }

    [Fact]
    public void No_element_list_means_no_element_resolves_but_plain_tags_do()
    {
        var map = new ScreenMap(Ctx());
        Assert.False(map.ResolveElement(T(("element", "1")), "click"));
        Assert.True(map.ResolveElement(T(("x", "1"), ("y", "1")), "click"));
    }

    [Fact]
    public void A_zero_size_screenshot_never_divides_by_zero()
    {
        var map = new ScreenMap(Ctx(fullW: 0, fullH: 0));
        var p = map.ToScreen(1, 1, 1);
        Assert.False(double.IsNaN(p.X) || double.IsInfinity(p.X));
    }
}

public class BetaA_ScreenDiffTests
{
    static Bitmap Img(int w, int h, Color c, Action<Graphics>? draw = null)
    {
        var b = new Bitmap(w, h);
        using var g = Graphics.FromImage(b);
        g.Clear(c);
        draw?.Invoke(g);
        return b;
    }

    [Fact]
    public void Different_sizes_or_a_bad_grid_cannot_be_compared()
    {
        using var a = Img(100, 100, Color.White);
        using var b = Img(101, 100, Color.White);
        Assert.Null(ScreenDiff.ChangedIndexes(a, b, 8));
        Assert.Null(ScreenDiff.ChangedCells(a, b, 8));
        Assert.Null(ScreenDiff.ChangedIndexes(a, a, 0));
        Assert.Null(ScreenDiff.ChangedIndexes(a, a, -1));
    }

    [Fact]
    public void Identical_images_have_no_changes()
    {
        using var a = Img(333, 177, Color.Teal);
        using var b = Img(333, 177, Color.Teal);
        Assert.Empty(ScreenDiff.ChangedCells(a, b, 16)!);
    }

    [Fact]
    public void Odd_sizes_cover_every_pixel_including_the_last_row_and_column()
    {
        using var a = Img(401, 199, Color.White);
        using var b = Img(401, 199, Color.White, g => g.FillRectangle(Brushes.Black, 398, 196, 3, 3));
        var cells = ScreenDiff.ChangedCells(a, b, 8)!;
        var cell = Assert.Single(cells);
        Assert.Equal(401, cell.Right);
        Assert.Equal(199, cell.Bottom);
        Assert.Equal(new[] { 63 }, ScreenDiff.ChangedIndexes(a, b, 8)!);
    }

    [Fact]
    public void Cells_tile_the_image_without_gaps_or_overlaps()
    {
        using var a = Img(103, 61, Color.White);
        using var b = Img(103, 61, Color.Black);
        var cells = ScreenDiff.ChangedCells(a, b, 7)!;
        Assert.Equal(49, cells.Count);
        Assert.Equal(103 * 61, cells.Sum(c => c.Width * c.Height));
        for (int i = 0; i < cells.Count; i++)
            for (int j = i + 1; j < cells.Count; j++)
                Assert.False(cells[i].IntersectsWith(cells[j]));
    }

    [Fact]
    public void A_single_stray_pixel_is_noise_but_two_are_a_change()
    {
        using var a = Img(64, 64, Color.White);
        using var one = Img(64, 64, Color.White, g => g.FillRectangle(Brushes.Black, 10, 10, 1, 1));
        using var two = Img(64, 64, Color.White, g => g.FillRectangle(Brushes.Black, 10, 10, 2, 1));
        Assert.Empty(ScreenDiff.ChangedIndexes(a, one, 4)!);
        Assert.Single(ScreenDiff.ChangedIndexes(a, two, 4)!);
    }

    [Fact]
    public void Small_colour_shifts_under_the_threshold_are_not_changes()
    {
        using var a = Img(64, 64, Color.FromArgb(100, 100, 100));
        using var b = Img(64, 64, Color.FromArgb(120, 120, 120));
        Assert.Empty(ScreenDiff.ChangedIndexes(a, b, 4)!);
    }

    [Fact]
    public void A_grid_larger_than_the_image_does_not_crash()
    {
        using var a = Img(5, 3, Color.White);
        using var b = Img(5, 3, Color.Black);
        var cells = ScreenDiff.ChangedCells(a, b, 32);
        Assert.NotNull(cells);
        Assert.All(cells!, c => Assert.True(c.Right <= 5 && c.Bottom <= 3));
    }

    [Fact]
    public void A_fully_changed_small_area_is_a_change()
    {
        using var a = Img(8, 8, Color.White);
        using var b = Img(8, 8, Color.Red);
        Assert.NotEmpty(ScreenDiff.ChangedIndexes(a, b, Tripwires.Grid)!);
    }

    [Fact]
    public void Pixel_formats_do_not_matter_for_the_comparison()
    {
        using var a = new Bitmap(40, 40, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(a)) g.Clear(Color.White);
        using var b = Img(40, 40, Color.White);
        Assert.Empty(ScreenDiff.ChangedIndexes(a, b, 4)!);
    }

    [Fact]
    public void Merge_of_nothing_is_nothing() => Assert.Empty(ScreenDiff.Merge(new()));

    [Fact]
    public void Merge_joins_neighbours_including_diagonal_ones()
    {
        var cells = new List<Rectangle> { new(0, 0, 10, 10), new(10, 0, 10, 10), new(20, 10, 10, 10), new(100, 100, 10, 10) };
        var merged = ScreenDiff.Merge(cells);
        Assert.Equal(2, merged.Count);
        Assert.Contains(new Rectangle(0, 0, 30, 20), merged);
        Assert.Contains(new Rectangle(100, 100, 10, 10), merged);
    }

    [Fact]
    public void More_than_max_regions_become_one_bounding_box()
    {
        var cells = Enumerable.Range(0, ScreenDiff.MaxRegions + 1).Select(i => new Rectangle(i * 100, 0, 10, 10)).ToList();
        var merged = ScreenDiff.Merge(cells);
        Assert.Equal(new[] { new Rectangle(0, 0, 410, 10) }, merged);
    }

    [Fact]
    public void Exactly_max_regions_stay_separate()
    {
        var cells = Enumerable.Range(0, ScreenDiff.MaxRegions).Select(i => new Rectangle(i * 100, 0, 10, 10)).ToList();
        Assert.Equal(ScreenDiff.MaxRegions, ScreenDiff.Merge(cells).Count);
    }

    [Fact]
    public void Merged_regions_never_overlap()
    {
        // cells on a 10-px grid, in row-major order as ChangedCells returns them:
        // row 0: (1,0) alone, (3,0); row 1: (3,1); row 2: (1,2), (2,2), (3,2) -> a U around (1,0)'s column
        Rectangle C(int gx, int gy) => new(gx * 10, gy * 10, 10, 10);
        var merged = ScreenDiff.Merge(new() { C(1, 0), C(3, 0), C(3, 1), C(1, 2), C(2, 2), C(3, 2) });
        for (int i = 0; i < merged.Count; i++)
            for (int j = i + 1; j < merged.Count; j++)
                Assert.False(merged[i].IntersectsWith(merged[j]), $"{merged[i]} overlaps {merged[j]}");
    }

    [Fact]
    public void Blank_ignores_alpha_and_handles_tiny_and_24bpp_images()
    {
        using var tiny = Img(1, 1, Color.Black);
        Assert.True(ScreenDiff.Blank(tiny));
        using var rgb = new Bitmap(300, 200, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(rgb)) g.Clear(Color.Black);
        Assert.True(ScreenDiff.Blank(rgb));
        using var line = Img(300, 200, Color.White, g => g.FillRectangle(Brushes.Black, 0, 0, 300, 20));
        Assert.False(ScreenDiff.Blank(line));
    }
}

public class BetaA_CaptureTextTests
{
    static CapturedContext Ctx(string sight, bool crop = false, bool noChange = false, int regions = 0, bool clipImage = false)
    {
        var c = new CapturedContext
        {
            Time = DateTime.Now, Monitor = new Rectangle(0, 0, 3136, 1764), FullW = 1568, FullH = 882, Sight = sight,
            FullJpeg = "full", ProcessName = "notepad", WindowTitle = "x", CursorX = 100, CursorY = 100, FullCursorX = 50, FullCursorY = 50,
            Grid = 16, NoChange = noChange,
        };
        if (crop) { c.CropJpeg = "crop"; c.CropW = 1000; c.CropH = 640; c.CropX = 0; c.CropY = 0; c.CropCursorX = 100; c.CropCursorY = 100; }
        if (regions > 0)
        {
            c.Regions = Enumerable.Range(0, regions).Select(i => new Rectangle(i * 400, 0, 300, 200)).ToList();
            c.RegionJpegs = c.Regions.Select((_, i) => "region" + i).ToList();
            c.OverviewJpeg = "overview";
        }
        if (clipImage) c.ClipboardImageJpeg = "clip";
        return c;
    }

    static int Images(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"^Image \d+:", System.Text.RegularExpressions.RegexOptions.Multiline).Count;

    [Theory]
    [InlineData("perfect", false, 1)]
    [InlineData("perfect", true, 2)]
    [InlineData("blurry", true, 2)]
    [InlineData("blurry", false, 1)]
    [InlineData("narrow", true, 1)]
    [InlineData("none", false, 0)]
    public void Each_sight_sends_as_many_images_as_it_describes(string sight, bool crop, int n)
    {
        var c = Ctx(sight, crop);
        Assert.Equal(n, c.ImageBlocks().Count);
        var text = c.ContextText();
        Assert.Contains($"SIGHT: {sight}", text);
        if (sight != "narrow") Assert.Equal(n, Images(text));
    }

    [Theory]
    [InlineData("perfect")]
    [InlineData("blurry")]
    public void No_change_sends_no_image_and_says_so(string sight)
    {
        var c = Ctx(sight, crop: true, noChange: true);
        Assert.Empty(c.ImageBlocks());
        var text = c.ContextText();
        Assert.Contains("No change detected", text);
        Assert.Equal(0, Images(text));
        Assert.DoesNotContain("SIGHT: perfect (whole screen)", text);
    }

    [Theory]
    [InlineData("perfect", 1)]
    [InlineData("blurry", 3)]
    public void Changes_only_sends_the_overview_and_each_region_never_the_crop(string sight, int regions)
    {
        var c = Ctx(sight, crop: true, regions: regions);
        Assert.Equal(1 + regions, c.ImageBlocks().Count);
        var text = c.ContextText();
        Assert.Equal(regions, Images(text));
        for (int i = 0; i < regions; i++) Assert.Contains($"Image {i + 2}:", text);
        Assert.DoesNotContain($"Image {regions + 2}:", text);
        Assert.DoesNotContain("crop around the pointer", text);
        // the map the agent aims with agrees with the text
        var map = new ScreenMap(c);
        Assert.True(map.HasImage(regions + 1));
        Assert.False(map.HasImage(regions + 2));
    }

    [Fact]
    public void Region_boxes_are_given_in_screen_space()
    {
        var c = Ctx("perfect", regions: 2);
        var text = c.ContextText();
        // region 2 is (400,0)-(700,200) in physical pixels; screen space is half that
        Assert.Contains("Image 3: screen-space box (200,0)-(350,100), 300x200 pixels.", text);
        Assert.Contains("Image 2: screen-space box (0,0)-(150,100), 300x200 pixels, pointer inside", text);
    }

    [Fact]
    public void A_withheld_screen_sends_no_screen_image_and_no_sight_text()
    {
        foreach (var c in new[] { Ctx("perfect", crop: true), Ctx("perfect", regions: 2), Ctx("blurry", noChange: true), Ctx("narrow", crop: true) })
        {
            c.IncludeScreen = false;
            Assert.Empty(c.ImageBlocks());
            var text = c.ContextText();
            Assert.DoesNotContain("SIGHT:", text);
            Assert.Contains("NOT to share: screenshot", text);
        }
    }

    [Fact]
    public void A_clipboard_image_is_numbered_after_the_screen_images()
    {
        var c = Ctx("perfect", crop: true, clipImage: true);
        Assert.Equal(3, c.ImageBlocks().Count);
        Assert.Contains("Clipboard image: attached as Image 3.", c.ContextText());
        var none = Ctx("none", clipImage: true);
        Assert.Single(none.ImageBlocks());
        Assert.Contains("Clipboard image: attached as Image 1.", none.ContextText());
        var off = Ctx("perfect", clipImage: true);
        off.IncludeClipboard = false;
        Assert.Single(off.ImageBlocks());
        Assert.DoesNotContain("Clipboard image", off.ContextText());
    }

    [Fact]
    public void Narrow_sight_numbers_the_clipboard_image_after_the_view()
    {
        var c = Ctx("narrow", crop: true, clipImage: true);
        Assert.Equal(2, c.ImageBlocks().Count);
        Assert.DoesNotContain("Clipboard image: attached as Image 1.", c.ContextText());
    }

    [Fact]
    public void Selection_equal_to_clipboard_is_sent_once_and_long_text_is_truncated()
    {
        var c = Ctx("none");
        c.SelectedText = c.ClipboardText = new string('a', 20000);
        var text = c.ContextText();
        Assert.Contains("Clipboard text: same as the selected text.", text);
        Assert.Contains("[truncated, 5000 more chars]", text);
        c.IncludeSelection = false;
        Assert.Contains("NOT to share: selected text", c.ContextText());
    }
}
