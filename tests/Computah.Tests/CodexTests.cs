using System.Drawing;
using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

public class CodexTests
{
    [Fact]
    public void Args_use_the_sandbox_unless_UltraTrust()
    {
        var codex = Agents.All().First(a => a.Id == "codex");
        var normal = codex.Args(new Settings(), null, new List<string>());
        Assert.Equal(new[] { "exec", "--json", "--skip-git-repo-check" }, normal.Take(3));
        Assert.Contains("workspace-write", normal);
        foreach (var f in new[] { "computer_use", "browser_use", "browser_use_external" })
            Assert.Contains(f, normal);                      // Codex's own screen/browser tools are off under Computah
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", normal);
        var ultra = codex.Args(new Settings { UltraTrust = true }, null, new List<string>());
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", ultra);
        Assert.DoesNotContain("workspace-write", ultra);
    }

    [Fact]
    public void Live_session_when_asked()
    {
        if (Environment.GetEnvironmentVariable("CODEX_LIVE") is not { } outFile) return;
        var log = new List<string>();
        var agent = Agents.ById("codex");
        log.Add("path: " + (agent?.Path ?? "NOT FOUND"));
        if (agent == null) { File.WriteAllLines(outFile, log); return; }
        log.Add("check: " + (Agents.CheckAsync(agent).GetAwaiter().GetResult() ?? "ok"));

        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Red);
        var (b64, _, _, _) = Img.ScaledJpeg(bmp, 64, 64 * 64);

        var s = new CodexSession(new Settings(), agent, null, false, new List<string>());
        var text = new System.Text.StringBuilder();
        var done = new ManualResetEventSlim();
        bool err = false; string? msg = null;
        s.Text += t => text.Append(t);
        s.TurnDone += (e, m) => { err = e; msg = m; done.Set(); };
        s.Send(new List<object> { Img.Block(b64), new { type = "text", text = "What single colour fills the attached image? One word." } });
        done.Wait(TimeSpan.FromMinutes(3));
        log.Add($"turn1 err={err} msg={msg} id={s.SessionId} text={text}");

        text.Clear(); done.Reset();
        var s2 = new CodexSession(new Settings(), agent, s.SessionId, false, new List<string>());
        s2.Text += t => text.Append(t);
        s2.TurnDone += (e, m) => { err = e; msg = m; done.Set(); };
        s2.Send(new List<object> { new { type = "text", text = "What colour did you just tell me? One word." } });
        done.Wait(TimeSpan.FromMinutes(3));
        log.Add($"turn2 err={err} msg={msg} text={text}");
        File.WriteAllLines(outFile, log);
    }
}
