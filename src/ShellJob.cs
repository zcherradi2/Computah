using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace Assist;

/// Every process the built-in agent's shell starts goes into one Windows job object per conversation (it survives the
/// agent restarting after a settings change), so the ones it starts in the background (Start-Process msedge --headless,
/// `start /b node server.js`, a dev server…) are tracked even after the PowerShell that started them has exited,
/// which `Kill(entireProcessTree)` can't see.
/// - Ending: when the conversation ends (bubble closed, Stop) the windowless ones are ended, and on a timeout only those
///   the timed-out command started. A process with a visible window, and everything under it (a browser's GPU and
///   renderer helpers, an editor's language servers), is left alone: it may be the person's now.
/// - Ceiling: the job may use at most half the PC's memory and 200 processes, so a runaway loop of test runs makes its
///   own processes fail instead of starving Windows.
/// No KILL_ON_JOB_CLOSE: closing the handle never kills anything by itself.
public sealed class ShellJob : IDisposable
{
    IntPtr job;
    public const int MaxProcesses = 200;
    /// The agent's background commands (BackgroundCommands): their processes are in this job too.
    public BackgroundCommands Background { get; } = new();

    public ShellJob()
    {
        job = CreateJobObject(IntPtr.Zero, null);
        if (job != IntPtr.Zero) SetLimits(job, MemoryCeiling(), MaxProcesses);
    }

    /// Half the physical memory (bytes), at least 2 GB.
    internal static ulong MemoryCeiling()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        ulong total = GlobalMemoryStatusEx(ref m) ? m.ullTotalPhys : 8UL << 30;
        return Math.Max(2UL << 30, total / 2);
    }

    /// Puts a just-started process (and so everything it starts later) in the job.
    public void Add(Process p)
    {
        if (job == IntPtr.Zero) return;
        try { AssignProcessToJobObject(job, p.Handle); } catch { }
    }

    /// The ids of the processes in the job that are still running.
    public List<int> Pids()
    {
        var list = new List<int>();
        if (job == IntPtr.Zero) return list;
        // JOBOBJECT_BASIC_PROCESS_ID_LIST: two uints (assigned, in list) then the ids (pointer-sized); grow once if short
        for (int max = 256, attempt = 0; attempt < 2; attempt++)
        {
            int size = 8 + max * IntPtr.Size;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                bool ok = QueryInformationJobObject(job, 3 /* JobObjectBasicProcessIdList */, buf, size, out _);
                int assigned = Marshal.ReadInt32(buf, 0), inList = Marshal.ReadInt32(buf, 4);
                if (!ok && assigned > max) { max = assigned + 32; continue; }
                for (int i = 0; i < Math.Min(inList, max); i++) list.Add((int)Marshal.ReadIntPtr(buf, 8 + i * IntPtr.Size));
                return list;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return list;
    }

    /// The background processes still running, as "msedge ×6, node" (except the given one), or null.
    public string? Describe(int? except = null)
    {
        var names = new List<string>();
        foreach (var pid in Pids().Where(p => p != except))
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited && p.ProcessName is not ("powershell" or "conhost")) names.Add(p.ProcessName); } catch { }
        if (names.Count == 0) return null;
        return string.Join(", ", names.GroupBy(n => n).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key));
    }

    /// Ends the processes in the job that have no visible window and don't descend from one that has (except those in
    /// `keep`: e.g. what was already running before a timed-out command). Returns how many it ended.
    public int EndBackground(IReadOnlySet<int>? keep = null)
    {
        var pids = Pids();
        if (pids.Count == 0) return 0;
        var inJob = pids.ToHashSet();
        var parents = ParentPids();
        var visible = VisibleWindowPids();
        int ended = 0;
        foreach (var pid in pids)
        {
            if (keep?.Contains(pid) == true || pid == Environment.ProcessId || UnderVisible(pid, parents, visible, inJob)) continue;
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited) { p.Kill(); ended++; } } catch { }
        }
        return ended;
    }

    /// The process, or one of its ancestors INSIDE the job (an app the agent opened), owns a visible window. The walk
    /// stops at the job's edge: the PowerShell that started it descends from Computah, whose bubble is visible, and
    /// that must not spare everything.
    internal static bool UnderVisible(int pid, IReadOnlyDictionary<int, int> parents, IReadOnlySet<int> visible, IReadOnlySet<int> inJob)
    {
        var seen = new HashSet<int>();
        for (int p = pid; inJob.Contains(p) && seen.Add(p); p = parents.TryGetValue(p, out var up) ? up : 0)
            if (visible.Contains(p)) return true;
        return false;
    }

    public void Dispose()
    {
        try { EndBackground(); } catch { }
        if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
    }

    static HashSet<int> VisibleWindowPids()
    {
        var set = new HashSet<int>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h)) { GetWindowThreadProcessId(h, out var pid); set.Add((int)pid); }
            return true;
        }, IntPtr.Zero);
        return set;
    }

    /// Every running process's parent (ToolHelp snapshot).
    static Dictionary<int, int> ParentPids()
    {
        var map = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        return map;
    }

    static void SetLimits(IntPtr job, ulong memory, int processes)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x200 /* JOB_MEMORY */ | 0x8 /* ACTIVE_PROCESS */;
        info.BasicLimitInformation.ActiveProcessLimit = (uint)processes;
        info.JobMemoryLimit = (UIntPtr)memory;
        int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buf, false);
            if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, buf, (uint)size))
                Paths.Log("shell job limits: error " + Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
}
