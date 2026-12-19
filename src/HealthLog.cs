using System.Collections.Generic;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Assist;

/// One line a minute about the machine's health: free RAM, memory committed, CPU, the biggest processes and Computah's
/// own memory, in %LOCALAPPDATA%\Computah\health.log (kept under 2 MB). After a freeze, its last lines show whether
/// something (Computah, an agent's program, anything else) was eating memory or CPU before it, or the machine was calm.
static class HealthLog
{
    static Timer? timer;
    public static string FilePath => Path.Combine(Db.DataDir, "health.log");

    public static void Start()
    {
        timer ??= new Timer(_ => { try { Write(); } catch (Exception ex) { Paths.Log("health log: " + ex.Message); } }, null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(1));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    static long prevIdle, prevBusy;

    internal static string Line(DateTime now, double freeGb, double totalGb, double commitGb, double commitLimitGb, int cpuPct, string top, double mineMb) =>
        $"{now:yyyy-MM-dd HH:mm:ss}  free {freeGb:0.0}/{totalGb:0.0} GB  commit {commitGb:0.0}/{commitLimitGb:0.0} GB  cpu {cpuPct}%  computah {mineMb:0} MB  top: {top}";

    static void Write()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref m);
        int cpu = 0;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            long busy = kernel + user - idle;   // kernel time includes idle time
            long dIdle = idle - prevIdle, dBusy = busy - prevBusy;
            if (prevBusy != 0 && dIdle + dBusy > 0) cpu = (int)(100 * dBusy / (dIdle + dBusy));
            prevIdle = idle; prevBusy = busy;
        }
        // the 5 biggest processes by memory, with how many of each name (e.g. "msedge x23 2100MB")
        var procs = Process.GetProcesses();
        IEnumerable<string> top;
        try
        {
        top = procs
            .GroupBy(p => { try { return p.ProcessName; } catch { return "?"; } })
            .Select(g => (Name: g.Key, Count: g.Count(), Mb: g.Sum(p => { try { return p.WorkingSet64; } catch { return 0L; } }) / 1048576.0))
            .OrderByDescending(x => x.Mb).Take(5)
            .Select(x => $"{x.Name}{(x.Count > 1 ? " x" + x.Count : "")} {x.Mb:0}MB").ToList();
        }
        finally { foreach (var p in procs) p.Dispose(); }
        var mine = Process.GetCurrentProcess();
        const double Gb = 1073741824.0;
        var line = Line(DateTime.Now, m.ullAvailPhys / Gb, m.ullTotalPhys / Gb, (m.ullTotalPageFile - m.ullAvailPageFile) / Gb, m.ullTotalPageFile / Gb,
                        cpu, string.Join(", ", top), mine.WorkingSet64 / 1048576.0);
        var f = FilePath;
        if (File.Exists(f) && new FileInfo(f).Length > 2_000_000) File.Move(f, f + ".old", true);
        File.AppendAllText(f, line + Environment.NewLine);
    }
}
