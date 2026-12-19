using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace Assist;

/// The built-in agent's background commands (powershell with run_in_background): started, then read or stopped
/// later with the background tool. They live in the session's ShellJob, so they end when the session closes, and
/// survive the agent restarting (a settings change) like the job does.
public sealed class BackgroundCommands
{
    sealed class Entry
    {
        public required string Id;
        public required string Command;
        public required Process P;
        public readonly StringBuilder Out = new();
        public int ReadPos;              // how much of Out the agent has read
        public DateTime Started = DateTime.Now;
        public bool Reported;            // told the agent it finished
        public bool Stopped;             // stopped by the agent (or the session)
    }

    const int MaxKept = 1_000_000;       // per command: older output is dropped past this
    const int MaxRead = 20_000;          // per read
    readonly List<Entry> entries = new();
    int next;
    readonly object gate = new();

    public int Running { get { lock (gate) return entries.Count(e => !Exited(e)); } }

    static bool Exited(Entry e) { try { return e.P.HasExited; } catch { return true; } }

    /// Starts it (psi with redirected output) inside the job; returns its id.
    public string Start(ProcessStartInfo psi, ShellJob job, string command)
    {
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        Entry e;
        lock (gate) e = new Entry { Id = "b" + ++next, Command = command, P = p };
        void Keep(string? line, bool err)
        {
            if (line == null) return;
            lock (e.Out)
            {
                e.Out.Append(err ? "[stderr] " : "").AppendLine(line);
                if (e.Out.Length > MaxKept)
                {
                    int cut = e.Out.Length - MaxKept / 2;
                    e.Out.Remove(0, cut);
                    e.ReadPos = Math.Max(0, e.ReadPos - cut);
                }
            }
        }
        p.OutputDataReceived += (_, a) => Keep(a.Data, false);
        p.ErrorDataReceived += (_, a) => Keep(a.Data, true);
        p.Start();
        job.Add(p);
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        lock (gate) entries.Add(e);
        return e.Id;
    }

    Entry? Find(string id) { lock (gate) return entries.FirstOrDefault(x => string.Equals(x.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)); }

    string Status(Entry e)
    {
        if (e.Stopped) return "stopped";
        if (!Exited(e)) return $"running for {(int)(DateTime.Now - e.Started).TotalSeconds} s";
        try { return $"finished, exit code {e.P.ExitCode}"; } catch { return "finished"; }
    }

    public string List()
    {
        lock (gate)
        {
            if (entries.Count == 0) return "No background commands in this session.";
            return string.Join("\n", entries.Select(e => $"{e.Id}: {Status(e)}: {(e.Command.Length > 120 ? e.Command[..120] + "…" : e.Command)}"));
        }
    }

    /// The output it printed since the last read (at most MaxRead characters at a time), with its status.
    public (string, bool) Output(string id)
    {
        if (Find(id) is not { } e) return ($"There is no background command \"{id}\". " + List(), true);
        string text;
        bool more;
        lock (e.Out)
        {
            int n = Math.Min(MaxRead, e.Out.Length - e.ReadPos);
            text = e.Out.ToString(e.ReadPos, n);
            e.ReadPos += n;
            more = e.ReadPos < e.Out.Length;
        }
        if (Exited(e)) e.Reported = true;
        return ($"{e.Id} ({Status(e)})\n" + (text.Length > 0 ? text.TrimEnd() : "(no new output)") + (more ? "\n… (more: read again)" : ""), false);
    }

    public (string, bool) Stop(string id)
    {
        if (Find(id) is not { } e) return ($"There is no background command \"{id}\". " + List(), true);
        if (Exited(e)) return ($"{e.Id} had already {Status(e)}.", false);
        try { e.P.Kill(entireProcessTree: true); } catch (Exception ex) { return ($"Couldn't stop {e.Id}: {ex.Message}", true); }
        e.Stopped = true;
        e.Reported = true;
        return ($"Stopped {e.Id}.", false);
    }

    /// Background commands that finished since the agent last heard: one note, or null.
    public string? FinishedNotes()
    {
        List<Entry> done;
        lock (gate) done = entries.Where(e => !e.Reported && Exited(e)).ToList();
        if (done.Count == 0) return null;
        foreach (var e in done) e.Reported = true;
        return "[Computah] Background command" + (done.Count > 1 ? "s" : "") + " finished: " +
               string.Join("; ", done.Select(e => $"{e.Id} ({Status(e)})")) + ". Read the output with the background tool (action \"output\").";
    }
}
