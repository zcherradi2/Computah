using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// One full agent turn on a live app canvas, for real: the React app on its Vite dev server, a request made on the
/// canvas (Alt chat on a part), the real Claude Code (Sonnet) called as Computah calls it (its system prompt, its MCP
/// server with the browser tool, file tools), the dev server's updates held through the turn and let go once, then
/// Commit into the repository and Restore. COMPUTAH_LIVE=1, CZ_REAL_TURN=1, COMPUTAH_R7_ROOT, COMPUTAH_R7_URL.
/// Costs real model calls.
public class CanvasTurnReal
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    sealed record Call(double Secs, double Cost, int Turns, string Result, List<string> Tools);

    static Call Claude(string root, string image, string prompt)
    {
        var psi = new ProcessStartInfo("claude") { WorkingDirectory = root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in new[] { "-p", "--model", "sonnet", "--output-format", "stream-json", "--verbose", "--permission-mode", "acceptEdits",
                                  "--append-system-prompt-file", Agents.PromptFile(Prompts.Build(new Settings())), "--add-dir", image,
                                  "--mcp-config", McpServer.ConfigFile(), "--strict-mcp-config",
                                  "--allowedTools", "Read", "Edit", "Write", "Glob", "Grep", "mcp__computah__" + BrowserTool.Name })
            psi.ArgumentList.Add(a);
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(k);
        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(prompt); p.StandardInput.Close();
        var tools = new List<string>(); string result = ""; double cost = 0; int turns = 0;
        string? line;
        while ((line = p.StandardOutput.ReadLine()) != null)
        {
            try
            {
                var d = JsonDocument.Parse(line).RootElement;
                var type = d.GetProperty("type").GetString();
                if (type == "assistant" && d.GetProperty("message").GetProperty("content") is { ValueKind: JsonValueKind.Array } c)
                    foreach (var b in c.EnumerateArray())
                        if (b.GetProperty("type").GetString() == "tool_use")
                        {
                            var input = b.GetProperty("input").ToString();
                            tools.Add(b.GetProperty("name").GetString() + " " + (input.Length > 160 ? input[..160] + "…" : input));
                        }
                if (type == "result")
                {
                    result = d.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "";
                    cost = d.TryGetProperty("total_cost_usd", out var tc) ? tc.GetDouble() : 0;
                    turns = d.TryGetProperty("num_turns", out var nt) ? nt.GetInt32() : 0;
                }
            }
            catch { }
        }
        p.WaitForExit(600_000);
        return new Call(sw.Elapsed.TotalSeconds, cost, turns, result, tools);
    }

    static string GitOut(string root, string args)
    {
        var p = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(30000); return o.Trim();
    }

    // the page watched through the turn: app mutations (not Computah's own), a full reload, the held updates
    const string WatchJs = """
        (() => {
          window.__tw = { muts: 0, firstMut: 0 };
          const root = document.getElementById('root') || document.body;
          new MutationObserver(ms => { const own = ms.filter(m => !(m.target.closest && m.target.closest('[id^=__cz]'))); if (own.length) { window.__tw.muts += own.length; window.__tw.firstMut = window.__tw.firstMut || performance.now(); } })
            .observe(root, { subtree: true, childList: true, characterData: true, attributes: true });
          return 'ok';
        })()
        """;

    [Fact]
    public void A_full_agent_turn_on_a_live_canvas()
    {
        var root = Environment.GetEnvironmentVariable("COMPUTAH_R7_ROOT");
        var url = Environment.GetEnvironmentVariable("COMPUTAH_R7_URL");
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1" || root == null || url == null) return;
        Directory.CreateDirectory(Dir);
        var repoBefore = GitOut(root, "diff");
        var stage = Path.Combine(Path.GetTempPath(), "turn-" + Path.GetFileName(root) + ".stage.json");
        foreach (var f in new[] { stage, Path.ChangeExtension(stage, ".commit.json") }) try { File.Delete(f); } catch { }
        CanvasWindow.WriteDirectly = true;
        var calls = new List<Call>();
        App1.Session? s = null;
        var early = new List<string>();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "app-turn", Title = "Volta ERP", Path = stage, Url = url, Root = root })
                    { Left = -4000, Top = -4000, Width = 1280, Height = 860, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
                    var ss = s;
                    // the turn's timeline, from the page: what it showed while the agent worked
                    var samples = new List<string>();
                    w.ChatSend += (win, id, ctx, text, imgs, reply) =>
                    {
                        var prompt = ctx + "\n" + text;
                        ss.Prompts.Add(prompt);
                        var image = App5.Field<CanvasMirror>(win, "mirror")?.Dir ?? root;
                        _ = Task.Run(() =>
                        {
                            var c = Claude(root, image, prompt);
                            lock (calls) calls.Add(c);
                            ss.Note($"AGENT: {c.Secs:0} s, {c.Turns} turns, ${c.Cost:0.000}, prompt {prompt.Length} chars → «{c.Result.Replace("\n", " ")}»");
                            foreach (var x in c.Tools) ss.Note("   tool: " + x);
                            reply(c.Result);
                        });
                    };
                    w.Show();
                    var t0 = DateTime.UtcNow;
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && App5.Field<string>(w, "mirrorState") is "on" or "off", 300000);
                    s.Note($"canvas ready after {(DateTime.UtcNow - t0).TotalSeconds:0} s: image {App5.Field<string>(w, "mirrorState")} {App5.Field<string>(w, "mirrorWhy")} at {await s.Js("location.href")}");
                    var m = App5.Field<CanvasMirror>(w, "mirror");
                    s.Expect(m != null, "the canvas works on an image of the project");
                    if (m == null) return;
                    s.Note("image: " + m.Dir);
                    var title = "[...document.querySelectorAll('h1')].filter(n => !n.closest('[id^=__cz]') && /tableau de bord/i.test(n.textContent)).pop()";
                    await s.Until(async () => await s.Js($"({title}) ? 'y' : ''") == "y", 20000);
                    await Task.Delay(1500);
                    await s.Shot("turn-00-start");
                    s.Note("the browser tool sees: " + string.Join(", ", WebPages.All.Select(p => p.Id + " " + p.Kind)));

                    // the request, on the title, as a person makes it (Alt chat on the part)
                    var id = "turn1";
                    await s.Js($"(() => {{ const n = {title}; n.dataset.czId = '{id}'; n.dataset.czLive = '1'; return 'ok'; }})()");
                    var b = (await s.Box(title))!;
                    App5.Call(w, "OpenChat", id, "Tableau de bord", b[0] + b[2] / 2, b[1] + b[3] / 2, false);
                    await Task.Delay(400);
                    var ch = App5.Field<CanvasChat>(w, "chat")!;
                    int n0 = s.StageNow().Changes.Count, l0 = App5.Field<IList>(w, "miniLog")!.Count;
                    s.Note("watch: " + await s.Js(WatchJs) + "; marker set: " + await s.Js("(window.__twMark = 1, 'ok')"));
                    var sw = Stopwatch.StartNew();
                    ch.SendNow("Ajoute juste sous ce titre une petite ligne « Mis à jour à l'instant », en gris et en italique, avec une classe à elle dont le style va dans Dashboard.css.");
                    var maxWaiting = 0; var mutsInTurn = -1; var reloadInTurn = false;
                    while (sw.Elapsed.TotalSeconds < 420 && App5.Field<IList>(w, "miniLog")!.Count == l0)
                    {
                        var st = await s.Js("JSON.stringify({ w: window.__czAgentWaiting ? window.__czAgentWaiting() : -1, m: window.__tw ? window.__tw.muts : -1, k: window.__twMark === 1 })");
                        var d = JsonDocument.Parse(st).RootElement;
                        var wn = d.GetProperty("w").GetInt32(); maxWaiting = Math.Max(maxWaiting, wn);
                        if (!d.GetProperty("k").GetBoolean()) reloadInTurn = true;
                        if (App5.Field<bool>(w, "inFlight")) mutsInTurn = d.GetProperty("m").GetInt32();
                        if (samples.Count == 0 || samples[^1].Split('|')[1] != st) samples.Add($"{sw.Elapsed.TotalSeconds:0.0}s|{st}");
                        await Task.Delay(250);
                    }
                    var turnSecs = sw.Elapsed.TotalSeconds;
                    await Task.Delay(3000);
                    var after = await s.Js("JSON.stringify({ w: window.__czAgentWaiting ? window.__czAgentWaiting() : -1, m: window.__tw ? window.__tw.muts : -1, k: window.__twMark === 1 })");
                    s.Note($"turn took {turnSecs:0} s; page through the turn (time|held updates, app mutations, no reload):\n      " + string.Join("\n      ", samples) + "\n   after: " + after);
                    var line = $"[...document.querySelectorAll('*')].filter(n => !n.closest('[id^=__cz]') && n.children.length === 0 && /mis à jour à l.instant/i.test(n.textContent)).pop()";
                    var look = await s.Js($"(() => {{ const n = {line}; if (!n) return 'none'; const c = getComputedStyle(n); return n.tagName + '.' + n.className + ' ' + c.color + ' ' + c.fontStyle; }})()");
                    s.Note("the new line on the page: " + look);
                    await s.Shot("turn-01-after");
                    s.Expect(calls.Count == 1, $"one agent call ({calls.Count})");
                    s.Expect(look != "none", "the page shows the new line");
                    s.Expect(look.Contains("italic"), "it's italic (its style from Dashboard.css reached the page)");
                    s.Expect(!reloadInTurn && after.Contains("\"k\":true"), "no full page reload during or after the turn");
                    s.Expect(mutsInTurn <= 0, $"the app's page didn't change while the agent was working (mutations seen in the turn: {mutsInTurn})");
                    s.Note($"most updates held at once during the turn: {maxWaiting}");
                    var changes = s.StageNow().Changes.Skip(n0).ToList();
                    s.Expect(changes.Count == 1, $"the turn is one change on the canvas ({changes.Count})");
                    foreach (var c in changes) s.Note($"change «{c.Label}»: {string.Join(", ", (c.Writes ?? new()).Select(x => x.Path))}; note «{c.Note}»");
                    s.Expect(GitOut(root, "diff") == repoBefore, "the repository is untouched before Commit");
                    ch.Close(); await Task.Delay(300);

                    // Commit: into the repository (no model call), then Restore
                    int p0 = s.Prompts.Count;
                    s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
                    await s.Until(async () => { await Task.CompletedTask; return GitOut(root, "diff") != repoBefore; }, 30000);
                    await Task.Delay(1500);
                    var diff = GitOut(root, "diff");
                    File.WriteAllText(Path.Combine(Dir, "turn-commit.diff"), diff);
                    s.Note("repository after Commit:\n" + GitOut(root, "diff --stat"));
                    s.Expect(s.Prompts.Count == p0, "Commit makes no model call");
                    s.Expect(diff.Contains("Mis à jour") && diff.Contains("Dashboard.css"), "the line and its style are in the repository");
                    s.Expect(!diff.Contains("data-cz-src"), "no image marks in the repository");
                    s.Expect(await s.ClickBox(App1.BarBtn("restore")), "Restore is on the bar");
                    await s.Until(async () => { await Task.CompletedTask; return GitOut(root, "diff") == repoBefore; }, 15000);
                    s.Expect(GitOut(root, "diff") == repoBefore, "Restore puts the repository back exactly");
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
        t.Join(1200_000);
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        log.Add($"\nMODEL CALLS: {calls.Count}, ${calls.Sum(c => c.Cost):0.000}, {calls.Sum(c => c.Secs):0} s");
        File.WriteAllText(Path.Combine(Dir, "turn-real.txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }
}
