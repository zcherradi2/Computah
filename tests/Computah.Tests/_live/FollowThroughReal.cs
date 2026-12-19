using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Carrying requests through, for real (Claude Code, Sonnet), from the Computah browser's chat on an empty tab, with
/// the app's own loop (FollowThrough.Carry): Ctrl+Alt (the page) raised on the window, never the real keys.
/// COMPUTAH_LIVE=1, CZ_REAL_TURN=1. Costs real model calls.
public class FollowThroughReal
{
    /// Used to end on "Which page did you want me to open?": the button is made.
    [Fact]
    public Task A_request_on_an_empty_page_is_carried_out_not_asked_back() => Run("a button in the center", TimeSpan.FromMinutes(6), async (r) =>
    {
        var button = (await r.Page.Eval("const b = document.querySelector('button, [role=button], input[type=button]'); if (!b) return 'none'; " +
                                        "const q = b.getBoundingClientRect(); return Math.round(q.left + q.width / 2 - innerWidth / 2) + ',' + Math.round(q.top + q.height / 2 - innerHeight / 2)"))?.ToString();
        r.Log("button off-center by: " + button);
        Assert.NotEqual("none", button);
        var off = button!.Split(',');
        Assert.True(Math.Abs(int.Parse(off[0])) < 40 && Math.Abs(int.Parse(off[1])) < 40, $"the button is in the center (off by {button})");
    });

    /// Used to open 3 pages and stop ("this is a quick tour"): it gets a real length (its own plan, or Computah's 15
    /// minutes for a plainly long request), and is kept going for it. Watched for 4 minutes (then the chat is closed,
    /// as the person would).
    [Fact]
    public Task A_long_tour_is_planned_long_and_kept_going() => Run("give me a long tour on the internet to show me what computah can do",
        TimeSpan.FromMinutes(4), async (r) =>
    {
        // (transcript.md leaves Computah's tags out: the plan shows as the notes that keep it going, which only a plan sends)
        var transcript = File.ReadAllText(Path.Combine(r.BranchDir, "transcript.md"));
        var given = transcript.Contains("The user asked for something long");
        var kept = Regex.Matches(transcript, "You planned until|The user asked for something long").Count;
        r.Log($"time given by Computah: {given} (else its own plan); kept going {kept} times");
        Assert.True(kept >= 3, $"it had a real length and was kept going ({kept} times)");
        var pages = Regex.Matches(transcript, "(https?://[a-z0-9.-]+)").Select(m => new Uri(m.Groups[1].Value).Host)
                         .Where(h => h != "127.0.0.1").Distinct().ToList();
        r.Log("sites: " + string.Join(", ", pages));
        Assert.True(pages.Count >= 6, $"a long tour, not 3 pages: {pages.Count} sites");
        await Task.CompletedTask;
    });

    sealed record Result(WebPage Page, string First, int Asks, string BranchDir, Action<string> Log);

    async Task Run(string message, TimeSpan watch, Func<Result, Task> check)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1") return;
        var st = Settings.Load(); st.Agent = "claude"; st.Models["claude"] = "sonnet"; st.Save();
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        var session = SessionContext.For("follow" + Guid.NewGuid().ToString("N")[..8], "Follow-through test (live)");
        var branch = BrowserBranch.ForChosen(session.Id, session.Title)!;
        var shown = new List<string>();
        var first = "";
        var asks = 0;
        var started = DateTime.Now;
        var finished = new TaskCompletionSource<string>();
        BrowserWindow.ChatSend = async (context, text, images, reply) =>
        {
            try
            {
                var r = await branch.Converse(context, text, images, s => { lock (shown) { shown.Add(s); if (first.Length == 0) first = s; } },
                                              () => DateTime.Now - started < watch) ?? "(no answer)";
                finished.TrySetResult(r);
            }
            catch (Exception ex) { finished.TrySetException(ex); }
        };
        var log = new System.Text.StringBuilder();
        try
        {
            var p = await BrowserWindow.OpenForAgent("about:blank", true);
            await ui.InvokeAsync(() => { var w = BrowserWindow.Current!; w.KeyForTest(System.Windows.Input.Key.LeftCtrl, true); w.KeyForTest(System.Windows.Input.Key.LeftAlt, true);
                                         w.KeyForTest(System.Windows.Input.Key.LeftAlt, false); w.KeyForTest(System.Windows.Input.Key.LeftCtrl, false); });
            CanvasChat? chat = null;
            for (var i = 0; i < 40 && (chat = await ui.InvokeAsync(() => BrowserWindow.Current!.Chat)) == null; i++) await Task.Delay(100);
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.SendNow(message));
            var last = await finished.Task.WaitAsync(watch + TimeSpan.FromMinutes(6));
            try { await check(new Result(p, first, asks, branch.BranchDir!, l => log.AppendLine(l))); }
            finally
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "follow-through-" + message.Split(' ')[^1] + ".txt"),
                                  $"{log}asks: {asks}, {(DateTime.Now - started).TotalSeconds:0} s\nreplies:\n{string.Join("\n---\n", shown)}\nlast: {last}\n");
            }
            await branch.Merge("the test ended");
        }
        finally
        {
            BrowserWindow.ChatSend = null;
            await ui.InvokeAsync(() => { BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
        }
    }
}
