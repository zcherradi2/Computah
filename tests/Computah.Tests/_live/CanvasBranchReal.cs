using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A canvas's requests as a branch of its session, for real (Claude Code, Sonnet), on the React app: the session's trunk
/// made, the first request forks it (its start read from the cache), a follow-up continues the branch, Commit merges it
/// (the branch's own summary.md, its transcript.md, a line in INDEX.md, the summary in the trunk, the session's chat
/// told), and the next request forks a new branch from the trunk with the summary in it. The session's conversation is
/// never asked. COMPUTAH_LIVE=1, CZ_REAL_TURN=1, COMPUTAH_R7_ROOT, COMPUTAH_R7_URL. Costs real model calls.
public class CanvasBranchReal
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static string GitOut(string root, string args) => CanvasMirror.Git(root, args).output.Trim();

    [Fact]
    public void A_canvas_branch_forks_merges_and_forks_again()
    {
        var root = Environment.GetEnvironmentVariable("COMPUTAH_R7_ROOT");
        var url = Environment.GetEnvironmentVariable("COMPUTAH_R7_URL");
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1" || root == null || url == null) return;
        Directory.CreateDirectory(Dir);
        var st = Settings.Load(); st.Agent = "claude"; st.Models["claude"] = "sonnet"; st.Save();   // (the test run's own settings)
        var repoBefore = GitOut(root, "diff");
        var stage = Path.Combine(Path.GetTempPath(), "branch-" + Path.GetFileName(root) + ".stage.json");
        foreach (var f in new[] { stage, Path.ChangeExtension(stage, ".commit.json") }) try { File.Delete(f); } catch { }
        // a fresh image each run (the canvas would find its earlier one, with the last run's changes in it)
        foreach (var line in GitOut(root, "worktree list --porcelain").Split('\n').Where(l => l.StartsWith("worktree ") && l.Contains("/canvas-images/erp-react-")))
            CanvasMirror.Discard(root, line[9..].Trim().Replace('/', '\\'));
        CanvasWindow.WriteDirectly = true;
        var sessionId = "live" + Guid.NewGuid().ToString("N")[..8];
        var merged = new List<string>();
        SessionContext.Merged += (sid, line) => { if (sid == sessionId) lock (merged) merged.Add(line); };
        App1.Session? s = null;
        var sessionCalls = 0;
        var early = new List<string>();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "app-branch", Title = "Volta ERP", Path = stage, Url = url, Root = root })
                    { Left = -4000, Top = -4000, Width = 1280, Height = 860, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    w.SessionId = sessionId; w.SessionTitle = "Volta (live test)";
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
                    w.ChatSend += (win, id, ctx, text, imgs, reply) => { Interlocked.Increment(ref sessionCalls); reply("(the session's agent)"); };
                    w.Show();
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && App5.Field<string>(w, "mirrorState") is "on" or "off", 300000);
                    var title = "[...document.querySelectorAll('h1')].filter(n => !n.closest('[id^=__cz]') && /tableau de bord/i.test(n.textContent)).pop()";
                    await s.Until(async () => await s.Js($"({title}) ? 'y' : ''") == "y", 20000);
                    await Task.Delay(1500);

                    async Task<string> Ask(string text)
                    {
                        await s!.Js($"(() => {{ const n = {title}; n.dataset.czId = 'br1'; n.dataset.czLive = '1'; return 'ok'; }})()");
                        var b = (await s.Box(title))!;
                        App5.Call(w!, "OpenChat", "br1", "Tableau de bord", b[0] + b[2] / 2, b[1] + b[3] / 2, false);
                        await Task.Delay(400);
                        var ch = App5.Field<CanvasChat>(w!, "chat")!;
                        var l0 = App5.Field<IList>(w!, "miniLog")!.Count;
                        ch.SendNow(text);
                        await s.Until(async () => { await Task.CompletedTask; return App5.Field<IList>(w!, "miniLog")!.Count > l0; }, 420_000);
                        await Task.Delay(2500);
                        var log = App5.Field<IList>(w!, "miniLog")!;
                        var said = log.Count > l0 ? log[^1]!.ToString() ?? "" : "(nothing)";
                        ch.Close(); await Task.Delay(300);
                        return said;
                    }
                    string Stats(CanvasBranch? x) => x == null ? "(no branch)" : $"first call {x.FirstContext / 1000}k tokens ({x.FirstCacheRead / 1000}k from the cache), last {x.LastContext / 1000}k, {x.LastCalls} calls, ${x.LastCost:0.000}";

                    var r1 = await Ask("Ajoute juste sous ce titre une petite ligne « Mis à jour à l'instant », en gris et en italique.");
                    var br = App5.Field<CanvasBranch>(w, "branch");
                    var dir1 = br?.BranchDir;
                    s.Note($"1: «{r1}» — {Stats(br)}; branch folder {dir1}");
                    s.Expect(br != null && br.LastCalls > 0, "the canvas's branch took it");
                    s.Expect(br?.FirstCacheRead > 10_000, "the fork's start came from the cache (the trunk's)");
                    var r2 = await Ask("Un peu plus petite, s'il te plaît.");
                    s.Note($"2 (follow-up): «{r2}» — {Stats(br)}");
                    s.Expect(br?.BranchDir == dir1, "the follow-up continued the same branch");

                    // Commit: into the project, and the branch merges
                    int m0; lock (merged) m0 = merged.Count;
                    s.Expect(m0 == 0, $"no merge before the commit ({m0})");
                    s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
                    await s.Until(async () => { await Task.CompletedTask; lock (merged) return merged.Count > m0; }, 300_000);
                    await Task.Delay(1000);
                    s.Note("merged: " + string.Join(" | ", merged));
                    var ctx = br!.Context;
                    s.Expect(merged.Count == 1, "the session's chat is told once");
                    s.Expect(dir1 != null && File.Exists(Path.Combine(dir1, "summary.md")), "the branch wrote its summary.md");
                    s.Expect(dir1 != null && File.Exists(Path.Combine(dir1, "transcript.md")), "its transcript.md is there");
                    if (dir1 != null && File.Exists(Path.Combine(dir1, "summary.md"))) s.Note("summary.md:\n" + File.ReadAllText(Path.Combine(dir1, "summary.md")));
                    if (dir1 != null && File.Exists(Path.Combine(dir1, "transcript.md")))
                    {
                        var tr = File.ReadAllText(Path.Combine(dir1, "transcript.md"));
                        s.Note($"transcript.md: {tr.Length} chars, {tr.Split("\n## ").Length - 1} messages; starts: " + tr[..Math.Min(500, tr.Length)].Replace("\n", " / "));
                        s.Expect(tr.Contains("## 1. Request") && tr.Contains(". Agent"), "the transcript has the branch's messages");
                    }
                    s.Expect(File.ReadAllText(ctx.IndexPath).Contains(Path.GetFileName(dir1 ?? "?")), "INDEX.md lists it");
                    s.Expect(br.BranchDir == null, "the branch is closed");

                    // the next request: a new branch, forked from the trunk that now has the summary
                    var r3 = await Ask("Mets cette ligne en gras aussi.");
                    s.Note($"3 (new branch): «{r3}» — {Stats(br)}; folder {br.BranchDir}");
                    s.Expect(br.BranchDir != null && br.BranchDir != dir1, "a new branch");
                    s.Expect(br.FirstCacheRead > 10_000, "its start came from the cache too");
                    s.Expect(sessionCalls == 0, "the session's conversation was never asked");

                    // Restore: the project back as it was
                    s.Expect(await s.ClickBox(App1.BarBtn("restore")), "Restore is on the bar");
                    await s.Until(async () => { await Task.CompletedTask; return GitOut(root, "diff") == repoBefore; }, 15000);
                    s.Expect(GitOut(root, "diff") == repoBefore, "Restore puts the project back");
                    s.Note("context folder: " + ctx.Dir);
                }
                catch (Exception ex) { s?.Fails.Add("TEST ERROR " + ex); }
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
        t.Join(1800_000);
        var logs = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        File.WriteAllText(Path.Combine(Dir, "branch.txt"), string.Join("\n", logs) + "\n\nFAILS:\n" + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", logs));
    }
}
