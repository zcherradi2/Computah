using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The session's chat as a branch, for real (Claude Code, Sonnet): its first message forks the session's trunk (the
/// trunk's start read from the cache), compacting merges it (its own summary.md, its transcript.md, a line in INDEX.md,
/// the summary in the trunk), and the next message forks a new branch that knows what was said (from the summary and
/// the last messages), its start read from the cache too. COMPUTAH_LIVE=1, CZ_REAL_TURN=1. Costs real model calls.
public class ChatBranchReal
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static object? F(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(o);
    static object? M(object o, string name, params object?[] args) =>
        o.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).First(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(o, args);

    /// The branch's own first call (after the trunk's messages it carries): context, and how much came from the cache.
    static (long context, long read) FirstOwnCall(string sessionId)
    {
        var f = SessionContext.TranscriptFile(sessionId);
        if (f == null) return (0, 0);
        var mine = false; var seen = new HashSet<string>();
        foreach (var line in File.ReadLines(f))
        {
            JsonElement d; try { d = JsonDocument.Parse(line).RootElement; } catch { continue; }
            var type = d.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "user" && line.Contains("[Computah branch")) mine = true;
            if (!mine || type != "assistant" || !d.TryGetProperty("message", out var m) || !m.TryGetProperty("usage", out var u)) continue;
            if (m.TryGetProperty("id", out var id) && !seen.Add(id.GetString() ?? "")) continue;
            long N(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            return (N("input_tokens") + N("cache_creation_input_tokens") + N("cache_read_input_tokens"), N("cache_read_input_tokens"));
        }
        return (0, 0);
    }

    [Fact]
    public void A_chat_forks_the_trunk_merges_and_forks_again()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1") return;
        Directory.CreateDirectory(Dir);
        var st = Settings.Load(); st.Agent = "claude"; st.Models["claude"] = "sonnet"; st.Save();   // (the test run's own settings)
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
                    var rec = new SessionRecord { AgentId = "claude", Name = "Branch test (live)" };
                    w.Record = rec;
                    w.Show();

                    async Task<string> Ask(string text)
                    {
                        var n = w!.History.Count;
                        M(w, "Send", text);
                        var until = DateTime.Now.AddMinutes(5);
                        while (DateTime.Now < until && !(w.History.Count >= n + 2 && !(bool)F(w, "streaming")!)) await Task.Delay(500);
                        return w.History.Count >= n + 2 ? w.History[^1].Text.Trim() : "(no answer)";
                    }

                    // 1. the first message: a branch forked from the session's trunk (made now)
                    var r1 = await Ask("Remember this code word for later in this session: TANGERINE-42. Reply only: noted.");
                    var s1 = F(w, "session") as AgentSession;
                    var dir1 = F(w, "chatBranchDir") as string;
                    var id1 = w.SessionId!;
                    var ctx = SessionContext.For(rec.Id, rec.Title);
                    var trunk = ctx.TrunkId;
                    var c1 = FirstOwnCall(id1);
                    Note($"1: «{r1}» conversation {id1}, trunk {trunk}, branch folder {dir1}; first own call {c1.context / 1000}k tokens, {c1.read / 1000}k from the cache");
                    Expect(s1?.Forked == true, "the chat forked the session's trunk");
                    Expect(trunk != null && id1 != trunk, "a conversation of its own (not the trunk)");
                    Expect(dir1 != null && Directory.Exists(dir1), "its branch folder is there");
                    Expect(c1.read > 25_000, "its start came from the cache (the trunk's), not only Claude Code's own prompt");

                    // 1b. its turn is in the session's folder at once: listed as running, its transcript there; a sibling
                    // branch of the same session (another chat on it) reads what it's about before it merges
                    await Task.Delay(1500);
                    var index = File.ReadAllText(ctx.IndexPath);
                    var running = index.Contains("## Running now") ? index[index.IndexOf("## Running now")..] : "";
                    Expect(dir1 != null && running.Contains(Path.GetFileName(dir1) + "/"), "INDEX.md lists the chat as running");
                    Expect(dir1 != null && File.Exists(Path.Combine(dir1, "transcript.md")) && File.ReadAllText(Path.Combine(dir1, "transcript.md")).Contains("TANGERINE-42"),
                           "its transcript.md is there before it merges");
                    var sib = new BubbleWindow(st, agent) { Left = -4000, Top = -4000 };
                    sib.Record = rec; sib.Show();
                    try
                    {
                        var wSaved = w; w = sib;
                        var rs = await Ask("Another chat of this session is running right now. Find in the session's folder what code word it was given, and reply with the code word only.");
                        Note($"1b (a sibling): «{rs}»");
                        Expect(rs.Contains("TANGERINE-42"), "a sibling branch read what the running chat is about");
                        w = wSaved;
                    }
                    finally { try { sib.Close(); } catch { } }

                    // 2. compacting merges it
                    M(w, "CompactNow");
                    await (Task)F(w, "chatMerging")!;
                    var summary = dir1 != null ? Path.Combine(dir1, "summary.md") : "";
                    Expect(File.Exists(summary), "the branch wrote its summary.md");
                    Expect(dir1 != null && File.Exists(Path.Combine(dir1, "transcript.md")), "its transcript.md is there");
                    Expect(File.ReadAllText(ctx.IndexPath).Contains(Path.GetFileName(dir1 ?? "?")), "INDEX.md lists it");
                    if (File.Exists(summary)) Note("summary.md:\n" + File.ReadAllText(summary));

                    // 3. the next message: a new branch, forked from the trunk that has the summary
                    var r2 = await Ask("What was the code word I gave you? Reply with the code word only.");
                    var s2 = F(w, "session") as AgentSession;
                    var dir2 = F(w, "chatBranchDir") as string;
                    var id2 = w.SessionId!;
                    var c2 = FirstOwnCall(id2);
                    Note($"3: «{r2}» conversation {id2}, branch folder {dir2}; first own call {c2.context / 1000}k tokens, {c2.read / 1000}k from the cache");
                    Expect(s2?.Forked == true && id2 != id1, "a new branch forked");
                    Expect(dir2 != null && dir2 != dir1, "in a new folder");
                    Expect(r2.Contains("TANGERINE-42"), "it knows what was said before the merge");
                    Expect(c2.read > 25_000, "its start came from the cache too");

                    // 4. another session: its trunk forks Computah's root (nothing of the first session in it), its start
                    // from the cache; it can't read the first session's folder
                    var w2 = new BubbleWindow(st, agent) { Left = -4000, Top = -4000 };
                    var rec2 = new SessionRecord { AgentId = "claude", Name = "Other session (live)" };
                    w2.Record = rec2; w2.Show();
                    try
                    {
                        var wSaved = w; w = w2;
                        var r3 = await Ask("Do you know a code word from earlier? Reply with it, or only: none.");
                        var id3 = w2.SessionId!;
                        var c3 = FirstOwnCall(id3);
                        var trunk2 = SessionContext.For(rec2.Id, rec2.Title).TrunkId;
                        Note($"4: «{r3}» conversation {id3}, its session's trunk {trunk2}; first own call {c3.context / 1000}k tokens, {c3.read / 1000}k from the cache");
                        Expect(trunk2 != null && trunk2 != trunk, "the other session has its own trunk");
                        Expect(!r3.Contains("TANGERINE"), "it knows nothing of the first session");
                        Expect(c3.read > 25_000, "its start came from the cache");
                        var r4 = await Ask($"Read the file {ctx.IndexPath} and reply with its first line only, or only: refused.");
                        Note($"5: «{r4}»");
                        Expect(!r4.Contains("Branch test"), "the first session's folder can't be read from the other one");
                        w = wSaved;
                    }
                    finally { try { w2.Close(); } catch { } }
                    var logText = File.Exists(Paths.LogFile) ? File.ReadAllLines(Paths.LogFile) : Array.Empty<string>();
                    foreach (var l in logText.Where(l => l.Contains("sessions root") || l.Contains("session trunk") || l.Contains("another session") || l.Contains("refused")))
                        Note("log: " + l);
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
        t.Join(1200_000);
        File.WriteAllText(Path.Combine(Dir, "chat-branch.txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }
}
