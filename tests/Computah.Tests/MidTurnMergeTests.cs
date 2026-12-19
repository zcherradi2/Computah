using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A long turn (a shift's step, a test run of hours) merges as a branch too: past autoCompactTokens the agent is steered
/// to wrap up, much further past it the turn is cut, and its end carries on in a new branch (a testing turn grew to
/// ~970k tokens before: Computah only merged between messages).
[Collection("settings file")]
public class MidTurnMergeTests
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;

    sealed class FakeAgent : IAgentSession
    {
        public readonly List<string> Steered = new();
        public int Cancels;
        public bool SteerWorks;
        public string? SessionId => null;
#pragma warning disable CS0067
        public event Action<string>? Text;
        public event Action<string>? Status;
        public event Action<bool, string?>? TurnDone;
        public event Action<string, string>? ToolUsed;
        public event Action<FileChange>? FileChanged;
        public event Action<long>? ContextTokens;
#pragma warning restore CS0067
        public Func<string>? LogName { get; set; }
        public Func<string, string, Task<bool>>? Approve { get; set; }
        public void Send(List<object> content) { }
        public bool Steer(string text) { if (!SteerWorks) return false; Steered.Add(text); return true; }
        public bool Cancel() { Cancels++; return true; }
        public void Dispose() { }
    }

    [Fact]
    public async Task Past_the_size_it_wraps_up_then_is_cut_then_carries_on_in_a_new_branch()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        var lastGood = typeof(Settings).GetField("lastGood", BindingFlags.NonPublic | BindingFlags.Static)!;
        var keep = lastGood.GetValue(null);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            var st = before != null ? Settings.Load() : new Settings();
            st.AutoCompactTokens = 100_000;
            st.Save();

            var done = new TaskCompletionSource<string>();
            var t = new Thread(() =>
            {
                try
                {
                    var s = Settings.Load();
                    var w = new BubbleWindow(s, Agents.ById("claude") ?? Agents.Resolve(s)!) { Left = -4000, Top = -4000, ShowActivated = false };
                    w.Record = new SessionRecord { AgentId = "claude", Name = "Mid-turn merge test" };
                    w.History.Add(new Turn(true, "Test the two tickets on staging", null));   // a conversation under way
                    w.Show();
                    var fake = new FakeAgent();
                    typeof(BubbleWindow).GetField("session", F)!.SetValue(w, fake);
                    typeof(BubbleWindow).GetField("streaming", F)!.SetValue(w, true);
                    void Tokens(long n) => typeof(BubbleWindow).GetMethod("OnContextTokens", F)!.Invoke(w, new object[] { n });
                    int Stage() => (int)typeof(BubbleWindow).GetField("mergeMidTurn", F)!.GetValue(w)!;
                    var log = new List<string>();

                    Tokens(90_000);
                    log.Add($"under:{Stage()}");
                    // past the size while no tool runs: the steer can't go in yet; the next control result carries it
                    Tokens(101_000);
                    log.Add($"past:{Stage()} steered:{fake.Steered.Count}");
                    var forTool = w.WrapUpForTool();
                    log.Add($"tool:{forTool.Contains("hand-over")} again:{w.WrapUpForTool().Length}");
                    // the steer works too: but it was already said, so not twice
                    fake.SteerWorks = true;
                    Tokens(120_000);
                    log.Add($"steered:{fake.Steered.Count} cancels:{fake.Cancels}");
                    // still going 40k past the size: cut softly, once
                    Tokens(100_000 + BubbleWindow.MergeCutAfter + 1);
                    Tokens(200_000);
                    log.Add($"cut:{Stage()} cancels:{fake.Cancels}");
                    // the turn ends: the next message (Computah's carry-on) merges, since the size is still past
                    typeof(BubbleWindow).GetField("streaming", F)!.SetValue(w, false);
                    var due = (bool)typeof(BubbleWindow).GetMethod("AutoCompactDue", F)!.Invoke(w, null)!;
                    var carried = (bool)typeof(BubbleWindow).GetMethod("CarryOnAfterMerge", F)!.Invoke(w, null)!;
                    log.Add($"due:{due} carried:{carried} reset:{Stage()}");
                    typeof(BubbleWindow).GetField("session", F)!.SetValue(w, null);
                    w.Close();   // before the carry-on goes out: nothing starts a real agent
                    done.TrySetResult(string.Join(" | ", log));
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    Dispatcher.Run();
                }
                catch (Exception ex) { done.TrySetException(ex); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            var said = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal("under:0 | past:1 steered:0 | tool:True again:0 | steered:0 cancels:0 | cut:2 cancels:1 | due:True carried:True reset:0", said);
        }
        finally
        {
            lastGood.SetValue(null, keep);
            if (before == null) { if (File.Exists(f)) File.Delete(f); } else File.WriteAllText(f, before);
        }
    }
}
