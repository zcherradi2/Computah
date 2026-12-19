using System.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

public class BackgroundStripTests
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
    public void Ghosts_show_hide_and_survive_repeated_refreshes() => Sta(() =>
    {
        var strip = new BackgroundStrip(() => null);
        var a = new SessionRecord { Name = "Fix the tests" };
        var b = new SessionRecord { Name = "Write the report" };
        strip.Show(new[] { a, b });
        Assert.True(strip.IsVisible);
        strip.Show(new[] { a, b });          // same list: refresh in place
        strip.Show(new[] { b });
        Assert.True(strip.IsVisible);
        strip.Show(Array.Empty<SessionRecord>());
        Assert.False(strip.IsVisible);
        strip.Close();
    });
}
