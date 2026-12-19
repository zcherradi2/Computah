using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Hiding a session's imaginations closes their windows (no memory held); showing builds them again from the saved
/// list, same place. Off-screen. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class MockupHideLive
{
    [Fact]
    public void Hidden_imaginations_hold_no_window_and_come_back()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var rec = new SessionRecord { AgentId = "codex" };
        var log = new List<string>();
        string? error = null;
        var t = new Thread(() =>
        {
            async void Run()
            {
                try
                {
                    var b = MockupBoard.For(rec);
                    int Open() => CountMockupWindows();
                    b.Upsert("a", "<b>A</b>", "A", new System.Drawing.Rectangle(-3000, -3000, 120, 40), () => default);
                    b.Upsert("b", "<b>B</b>", "B", new System.Drawing.Rectangle(-3000, -2900, 120, 40), () => default);
                    await Task.Delay(1500);
                    log.Add($"shown {b.Shown} windows {Open()}");
                    b.HideAll();
                    await Task.Delay(500);
                    log.Add($"hidden {b.Shown} windows {Open()} kept {b.Count}");
                    b.ShowAll();
                    await Task.Delay(1500);
                    log.Add($"again {b.Shown} windows {Open()} at {b.Items[1].X},{b.Items[1].Y}");
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { MockupBoard.Drop(rec.Id); MockupRenderer.Shutdown(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Run);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(60_000);
        Assert.Null(error);
        Assert.Equal(new[] { "shown True windows 2", "hidden False windows 0 kept 2", "again True windows 2 at -3000,-2900" }, log);
    }

    /// Open mockup windows of this thread (no Application object in tests: found through their HWNDs' titles).
    static int CountMockupWindows()
    {
        int n = 0;
        EnumThreadWindows(GetCurrentThreadId(), (h, _) => { var sb = new System.Text.StringBuilder(256); GetWindowText(h, sb, 256); if (sb.ToString().StartsWith("Computah mockup")) n++; return true; }, IntPtr.Zero);
        return n;
    }
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumThreadWindows(uint tid, EnumProc p, IntPtr l);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
}
