using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Fixes from reading real conversations ("Obama picture as button"): reply tags called as tools, images in mockups
/// by path instead of base64, binary files not shown as text.
public class ConversationReviewTests
{
    [Theory]
    [InlineData("action")]
    [InlineData("mockup")]
    [InlineData("look")]
    [InlineData("canvas-add")]
    public void Reply_tags_called_as_tools_are_recognised(string name) => Assert.True(BuiltinSession.IsTagName(name));

    [Theory]
    [InlineData("powershell")]
    [InlineData("str_replace_based_edit_tool")]
    [InlineData("background")]
    public void Real_tools_are_not_tags(string name) => Assert.False(BuiltinSession.IsTagName(name));

    [Fact]
    public void A_workspace_image_in_a_mockup_is_embedded_when_shown_and_other_places_are_not()
    {
        Directory.CreateDirectory(Paths.Workspace);
        var img = Path.Combine(Paths.Workspace, "cz_test_pic.png");
        File.WriteAllBytes(img, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 });
        try
        {
            var page = LiveMockupWindow.Page($"<img src=\"{img}\"><div style=\"background:url('{img.Replace('\\', '/')}')\"></div>");
            Assert.Contains("data:image/png;base64,", page);
            Assert.DoesNotContain(img, page);
            Assert.DoesNotContain(img.Replace('\\', '/'), page);
            // outside the workspace and temp: left as written (not read)
            var other = @"C:\Windows\Web\Wallpaper\Windows\img0.jpg";
            Assert.Contains(other, LiveMockupWindow.Page($"<img src=\"{other}\">"));
        }
        finally { File.Delete(img); }
    }

    [Fact]
    public void Binary_files_are_told_apart_from_text()
    {
        var bin = Path.GetTempFileName();
        var txt = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(bin, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A });
            File.WriteAllText(txt, "plain text\nline 2");
            Assert.True(BuiltinSession.LooksBinary(bin));
            Assert.False(BuiltinSession.LooksBinary(txt));
        }
        finally { File.Delete(bin); File.Delete(txt); }
    }

    [Fact]
    public void A_tag_only_reply_says_what_it_did()
    {
        Assert.Equal("changed \"trending-grid\"", BubbleWindow.DidText(new HintTag { Name = "canvas-edit", Attr = { ["id"] = "trending-grid" } }));
        Assert.Equal("changed the canvas icon", BubbleWindow.DidText(new HintTag { Name = "canvas-icon" }));
        Assert.Equal("removed every imagination", BubbleWindow.DidText(new HintTag { Name = "mockup", Attr = { ["id"] = "all", ["remove"] = "true" } }));
        Assert.Null(BubbleWindow.DidText(new HintTag { Name = "hint" }));
    }

    [Theory]
    [InlineData("</｜｜DSML｜｜ parameter>")]
    [InlineData("<｜tool▁calls▁begin｜>")]
    public void DeepSeek_call_markup_in_text_is_recognised(string escaped)
    {
        var text = System.Text.RegularExpressions.Regex.Unescape(escaped);
        Assert.Matches(BuiltinSession.LeakedCallMarkup, "before " + text + " after");
        Assert.Equal("before  after", BuiltinSession.LeakedCallMarkup.Replace("before " + text + " after", ""));
    }

    [Fact]
    public void The_imagination_cap_in_the_prompt_is_the_setting()
    {
        var s = new Settings { MaxImaginations = 37 };
        var prompt = Prompts.Build(s, "");
        Assert.Contains("At most 37 at once.", prompt);
        Assert.DoesNotContain("At most 12.", prompt);
    }
}
