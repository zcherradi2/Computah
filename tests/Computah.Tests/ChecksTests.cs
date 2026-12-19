using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("checks reader")]
public class ChecksTests
{
    static HintTag C(params (string, string)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        t.Attr["type"] = "check";
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static readonly Checks.State Notepad = new("report.txt - Notepad", "notepad", "Text editor", "Hello world from Computah",
        new List<(string, string)> { ("Save", "button"), ("File", "menu item") }, p => p == @"C:\x\report.txt", "copied text");

    [Fact]
    public void Conditions_that_hold_pass()
    {
        Assert.True(Checks.Evaluate(C(("window", "notepad"), ("process", "notepad.exe")), Notepad).Ok);
        Assert.True(Checks.Evaluate(C(("element", "Save"), ("role", "button")), Notepad).Ok);
        Assert.True(Checks.Evaluate(C(("value", "from computah")), Notepad).Ok);
        Assert.True(Checks.Evaluate(C(("gone", "Save As"), ("file", @"C:\x\report.txt"), ("clipboard", "copied")), Notepad).Ok);
    }

    [Fact]
    public void Failures_say_what_was_found()
    {
        var (ok, why) = Checks.Evaluate(C(("window", "Save As"), ("value", "goodbye")), Notepad);
        Assert.False(ok);
        Assert.Contains("\"report.txt - Notepad\"", why);
        Assert.Contains("Hello world", why);
        Assert.False(Checks.Evaluate(C(("element", "Save"), ("role", "checkbox")), Notepad).Ok);
        Assert.False(Checks.Evaluate(C(("gone", "Save")), Notepad).Ok);
        Assert.False(Checks.Evaluate(C(("foo", "bar")), Notepad).Ok);   // nothing to check
    }

    [Fact]
    public void Real_checks_read_windows_and_files()
    {
        var file = Path.Combine(Path.GetTempPath(), "computah-check-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(file, "x");
        try
        {
            var title = Native.WindowTitle(Native.GetForegroundWindow());
            using var esc = new EscWatch();
            if (title.Length > 3)
                Assert.True(Checks.RunAsync(C(("window", title[..3])), esc).GetAwaiter().GetResult().Ok);
            Assert.True(Checks.RunAsync(C(("file", file)), esc).GetAwaiter().GetResult().Ok);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (ok, why) = Checks.RunAsync(C(("window", "zz-no-such-window-zz"), ("timeout", "400")), esc).GetAwaiter().GetResult();
            Assert.False(ok);
            Assert.InRange(sw.ElapsedMilliseconds, 350, 3000);          // it waited for the timeout, then gave up
            Assert.Contains("zz-no-such-window-zz", why);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Checks_never_need_a_confirmation_card()
    {
        var map = new ScreenMap(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(new UiMap()) });
        bool tab = false;
        Assert.Empty(ActionSafety.Reasons(new() { C(("window", "Send"), ("element", "Pay now")) }, map, IntPtr.Zero, ref tab));
    }
}
