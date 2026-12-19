using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The mid-turn merge for real (Claude Code, Haiku; COMPUTAH_LIVE=1, CZ_REAL_TURN=1; a few cents). One request reads
/// eight big files in a single turn, with the compaction size at 60k: past it the agent is asked to wrap up, the turn
/// ends with a hand-over, the branch merges (its summary.md), and Computah's carry-on forks a new branch that finishes
/// the job. No call of either branch may carry much more than the size plus the cut margin (a test session's calls
/// averaged 501k before this).
public class MidTurnMergeReal
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static object? F(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(o);
    static object? M(object o, string name, params object?[] args) =>
        o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).First(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(o, args);

    /// Each call's context in a Claude Code conversation (input + cache write + cache read), in order.
    static List<long> Calls(string sessionId)
    {
        var list = new List<long>();
        if (SessionContext.TranscriptFile(sessionId) is not { } f) return list;
        var seen = new HashSet<string>();
        foreach (var line in File.ReadLines(f))
        {
            JsonElement d; try { d = JsonDocument.Parse(line).RootElement; } catch { continue; }
            if (!d.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("usage", out var u)) continue;
            if (m.TryGetProperty("id", out var id) && !seen.Add(id.GetString() ?? "")) continue;
            long N(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            list.Add(N("input_tokens") + N("cache_creation_input_tokens") + N("cache_read_input_tokens"));
        }
        return list;
    }

    [Fact]
    public void A_long_turn_merges_mid_way_and_carries_on_in_a_new_branch()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1") return;
        Directory.CreateDirectory(Dir);
        const int Limit = 60_000;
        var st = Settings.Load(); st.Agent = "claude"; st.Models["claude"] = "haiku"; st.AutoCompactTokens = Limit; st.AutoFollowThrough = false; st.Save();
        // eight files of ~14k tokens, each with its marker on line 1
        var big = Path.Combine(Paths.Workspace, "big");
        Directory.CreateDirectory(big);
        var markers = new[] { "ALPHA-71", "BRAVO-52", "CHARLIE-38", "DELTA-94", "ECHO-15", "FOXTROT-66", "GOLF-27", "HOTEL-83" };
        var files = new List<string>();
        var rnd = new Random(7);
        string[] words = "ledger invoice meter tariff account balance reading customer delivery voucher payment region".Split(' ');
        for (int i = 0; i < markers.Length; i++)
        {
            var sb = new StringBuilder($"MARKER: {markers[i]}\n");
            for (int l = 0; l < 700; l++) sb.AppendLine($"{l:0000} " + string.Join(" ", Enumerable.Range(0, 11).Select(_ => words[rnd.Next(words.Length)] + rnd.Next(1000))));
            var f = Path.Combine(big, $"part{i + 1}.txt");
            File.WriteAllText(f, sb.ToString());
            files.Add(f);
        }
        var started = DateTime.Now.AddSeconds(-1);
        bool Mine(string l) => l.Length > 21 && DateTime.TryParse(l.Substring(1, 19), out var at) && at >= started;   // the log is the machine's
        var log = new List<string>(); var fails = new List<string>();
        void Note(string s) { lock (log) log.Add(s); }
        void Expect(bool ok, string what) { Note((ok ? "ok   " : "FAIL ") + what); if (!ok) lock (fails) fails.Add(what); }
        var t = new Thread(() =>
        {
            if (System.Windows.Application.Current == null)
            {
                var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                try { app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Computah;component/src/Theme.xaml", UriKind.Relative) }); } catch { }
            }
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { lock (fails) fails.Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                BubbleWindow? w = null;
                try
                {
                    var agent = Agents.Resolve(st)!;
                    w = new BubbleWindow(st, agent) { Left = -4000, Top = -4000 };
                    var rec = new SessionRecord { AgentId = "claude", Name = "Mid-turn merge (live)" };
                    w.Record = rec;
                    w.Show();
                    M(w, "Send", "Read each of these files in full with the Read tool, one at a time, in this order, and keep going " +
                                 "until all eight are read: " + string.Join(", ", files) + ". Line 1 of each is its marker. When all " +
                                 "eight are read, reply with the eight markers in order, one per line, and nothing else.");
                    var sessions = new List<string>();
                    var until = DateTime.Now.AddMinutes(12);
                    string last = "";
                    while (DateTime.Now < until)
                    {
                        await Task.Delay(1000);
                        if (w.SessionId is { } sid && !sessions.Contains(sid)) { sessions.Add(sid); Note($"conversation {sessions.Count}: {sid}"); }
                        last = w.History.LastOrDefault(h => !h.User)?.Text ?? "";
                        bool busy = (bool)F(w, "streaming")! || (bool)F(w, "acting")!;
                        if (!busy && markers.All(last.Contains)) break;
                    }
                    var merging = F(w, "chatMerging") as Task;
                    if (merging != null) await merging;
                    Note("final reply: " + last.Replace("\n", " | "));
                    var lines = File.Exists(Paths.LogFile) ? File.ReadAllLines(Paths.LogFile).Where(l => Mine(l) && (l.Contains("mid-turn") || l.Contains("compact"))).ToList() : new();
                    foreach (var l in lines) Note("log: " + l);
                    Expect(lines.Any(l => l.Contains("asking it to wrap up")), "past the size, it was asked to wrap up");
                    Expect(lines.Any(l => l.Contains("compact (auto)")), "the branch merged");
                    Expect(sessions.Count >= 2, "the work went on in a new branch");
                    var ctx = SessionContext.For(rec.Id, rec.Title);
                    var summaries = Directory.Exists(ctx.Dir) ? Directory.GetFiles(ctx.Dir, "summary.md", SearchOption.AllDirectories) : Array.Empty<string>();
                    Expect(summaries.Length >= 1, "the merged branch wrote its summary.md");
                    foreach (var s in summaries) Note($"summary {s}:\n" + File.ReadAllText(s));
                    Expect(markers.All(last.Contains), "the job was finished: all eight markers");
                    long max = 0;
                    foreach (var sid in sessions)
                    {
                        var calls = Calls(sid);
                        Note($"{sid}: {calls.Count} calls, context {string.Join(" ", calls.Select(c => c / 1000 + "k"))}");
                        if (calls.Count > 0) max = Math.Max(max, calls.Max());
                    }
                    Expect(max > 0 && max <= Limit + BubbleWindow.MergeCutAfter + 20_000, $"no call much past the size (largest {max / 1000}k)");
                }
                catch (Exception ex) { lock (fails) fails.Add("TEST ERROR " + ex); }
                finally
                {
                    try { w?.Close(); } catch { }
                    await Task.Delay(300);
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1_000_000);
        File.WriteAllText(Path.Combine(Dir, "mid-turn-merge.txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }
}
