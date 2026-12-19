using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Findings of the fifth review.
public class Round5Tests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW")]
    static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint size);

    [Fact]
    public void Short_names_are_expanded_before_the_protection_check()
    {
        var repo = Path.Combine(Path.GetTempPath(), "computah-short-" + Guid.NewGuid().ToString("N")[..8]);
        var git = Path.Combine(repo, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "config"), "");
        try
        {
            var sb = new StringBuilder(1024);
            GetShortPathName(Path.Combine(git, "config"), sb, (uint)sb.Capacity);
            var shortForm = sb.ToString();
            if (!shortForm.Contains('~')) return; // 8.3 names are switched off on this drive: nothing to bypass
            var expanded = BuiltinSession.LongPath(shortForm);
            Assert.Contains(@"\.git\", expanded, StringComparison.OrdinalIgnoreCase);
            Assert.True(BuiltinSession.Protected(expanded));
        }
        finally { Directory.Delete(repo, true); }
    }

    [Theory]
    [InlineData(@"C:\repo\GIT~1\config", true)]
    [InlineData(@"C:\PROGRA~1\x", true)]
    [InlineData(@"C:\repo\src\app.js", false)]
    public void Leftover_short_names_are_recognised(string path, bool isShort) => Assert.Equal(isShort, BuiltinSession.HasShortName(path));

    [Fact]
    public void A_new_file_under_an_existing_folder_keeps_its_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-new-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try { Assert.EndsWith(@"\sub\new.txt", BuiltinSession.LongPath(Path.Combine(dir, "sub", "new.txt"))); }
        finally { Directory.Delete(dir, true); }
    }

    static HintTag A(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    [Fact]
    public void Typing_a_space_after_tab_needs_confirmation()
    {
        var map = new ScreenMap(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(new UiMap()) });
        bool tab = true;
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "type"), ("text", " ")) }, map, IntPtr.Zero, ref tab));
    }
}
