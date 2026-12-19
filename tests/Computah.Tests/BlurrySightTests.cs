using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

public class BlurrySightTests
{
    static CapturedContext Ctx() => new()
    {
        Sight = "blurry", Monitor = new Rectangle(0, 0, 1920, 1080), FullW = 640, FullH = 360, FullJpeg = "AAAA", CropJpeg = "BBBB",
        CropW = 640, CropH = 400, CropX = 640, CropY = 340, CropCursorX = 320, CropCursorY = 200, PointerOnMonitor = true,
        ProcessName = "notepad", WindowTitle = "x", ProcessPath = "",
    };

    [Fact]
    public void Blurry_sends_the_small_screen_and_the_sharp_crop_and_says_how_to_aim()
    {
        var c = Ctx();
        Assert.Equal(2, c.ImageBlocks().Count);
        var text = c.ContextText();
        Assert.Contains("SIGHT: blurry", text);
        Assert.Contains("Screen space = Image 1 = 640x360", text);
        Assert.Contains("SHARP full-resolution 640x400 view of screen-space box (213,113)-(426,246)", text);
    }

    [Fact]
    public void Blurry_is_a_valid_setting() => Assert.Equal("blurry", new Settings { Sight = "Blurry" }.SightMode);
}
