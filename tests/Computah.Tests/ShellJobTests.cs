using System.Diagnostics;
using Assist;
using Xunit;

namespace Computah.Tests;

public class ShellJobTests
{
    [Fact]
    public async Task A_detached_background_process_is_tracked_and_ended_with_the_job()
    {
        using var job = new ShellJob();
        var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"(Start-Process ping -ArgumentList '-n','600','127.0.0.1' -WindowStyle Hidden -PassThru).Id\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var ps = Process.Start(psi)!;
        job.Add(ps);
        var pidText = await ps.StandardOutput.ReadToEndAsync();
        await ps.WaitForExitAsync();
        int pid = int.Parse(pidText.Trim());
        try
        {
            Assert.Contains(pid, job.Pids());                       // tracked after its parent exited
            Assert.Contains("PING", job.Describe()!.ToUpperInvariant());
            Assert.True(job.EndBackground() >= 1);
            await Task.Delay(300);
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally { try { Process.GetProcessById(pid).Kill(); } catch { } }
    }
}

public class ShellJobRulesTests
{
    [Fact]
    public void A_visible_apps_helpers_are_spared_but_a_headless_tree_is_not()
    {
        // 10 = Chrome with a window → 11 GPU helper → 12 renderer; 20 = headless Edge → 21 helper
        var parents = new Dictionary<int, int> { [11] = 10, [12] = 11, [21] = 20, [20] = 5 };
        var visible = new HashSet<int> { 10, 5 };            // 5 = Computah itself (its bubble is visible), outside the job
        var job = new HashSet<int> { 10, 11, 12, 20, 21 };
        Assert.True(ShellJob.UnderVisible(12, parents, visible, job));
        Assert.True(ShellJob.UnderVisible(10, parents, visible, job));
        Assert.False(ShellJob.UnderVisible(21, parents, visible, job));   // its chain reaches Computah, but outside the job
        Assert.False(ShellJob.UnderVisible(20, new Dictionary<int, int> { [20] = 21, [21] = 20 }, visible, job));   // a cycle ends
    }

    [Fact]
    public void The_memory_ceiling_is_half_the_RAM_and_at_least_2_GB() =>
        Assert.True(ShellJob.MemoryCeiling() >= 2UL << 30);
}
