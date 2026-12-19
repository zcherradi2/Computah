using System;
using System.Collections.Generic;
using System.Diagnostics;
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

/// Live, the owner's case: a button made yellow (Computah, no model), then red (the agent: a look on the canvas and a
/// rule in a stylesheet), then "return this to original": the page, the source and the canvas's looks all as the
/// project had them, at once, with no model.
public class CanvasRevertLive
{
    [Fact]
    public void Return_this_to_original_takes_back_every_change_to_the_part()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_BRIDGE_ROOT") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "revert-report.txt");
        var stage = Path.Combine(Path.GetTempPath(), "czrv-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var log = new List<string>(); var fails = new List<string>();
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "revert-" + Guid.NewGuid().ToString("N")[..6], Title = "Revert", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            object? M(string n, params object?[] a) => typeof(CanvasWindow).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, a);
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            Task<string> Bg() => Js("getComputedStyle(document.querySelector('.export')).backgroundColor");
            CanvasMirror? m = null;
            async void Go()
            {
                try
                {
                    w.Show();
                    for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    m = F<CanvasMirror>("mirror");
                    for (var i = 0; i < 80 && await Js("document.querySelector('.export') && typeof __czApi === 'object' ? 'y' : ''") != "y"; i++) await Task.Delay(250);
                    await Task.Delay(1500);
                    var original = await Bg();
                    var css0 = m.Read("src/styles.css")!; var ts0 = m.Read("src/app/app.ts")!;
                    // the agent: a look first, then its rule in the stylesheet (written as an agent writes, to the disk)
                    var mm = m;
                    w.ChatSend += (win, id, ctx, text, imgs, reply) => w.Dispatcher.BeginInvoke(async () =>
                    {
                        // what the agent gets to see: a picture of the part pointed at
                        log.Add($"agent got {imgs.Count} image(s); told: {ctx.Contains("A picture of the part")}");
                        if (imgs.Count == 0) fails.Add("the agent got no picture of the part");
                        else File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(report)!, "part-shot.jpg"), Convert.FromBase64String(imgs[0]));
                        w.Bridge(".export{background:#F53C56 !important}");
                        await Task.Delay(1500);
                        File.WriteAllBytes(mm.Full("src/styles.css"), System.Text.Encoding.Latin1.GetBytes(mm.Read("src/styles.css")! + "\n.export { background: #F53C56 !important; }\n"));
                        await Task.Delay(500);
                        reply("I made the button red (#F53C56).");
                    });
                    // the canvas's chat as the user types in it (toAgent: straight to the session's agent, never the helper's model)
                    async Task Chat(string text, bool toAgent = false)
                    {
                        await Js("(() => { document.querySelector('.export').dataset.czId = 'rv'; return 'ok'; })()");
                        var chat = (Window)Activator.CreateInstance(typeof(CanvasWindow).Assembly.GetType("Assist.CanvasChat")!, "Revert", "the button")!;
                        if (toAgent) await (Task)M("ToParent", chat, "rv", null, null, text, new List<string>(), null)!;
                        else await (Task)M("MiniChat", chat, "rv", null, null, text, new List<string>())!;
                        try { chat.Close(); } catch { }
                    }
                    await Chat("make this yellow");
                    await Task.Delay(1500);
                    log.Add("after yellow: " + await Bg());
                    await Chat("make this red like the project's danger colour", toAgent: true);
                    for (var i = 0; i < 60 && (F<bool>("inFlight") || await Bg() != "rgb(245, 60, 86)"); i++) await Task.Delay(250);
                    await Task.Delay(6000);
                    log.Add("after red: " + await Bg() + "; changes: " + string.Join(" | ", CanvasStage.Parse(File.ReadAllText(stage)).stage!.Changes.Select(c => c.Label + " [" + c.Mark + "]")));
                    var sw = Stopwatch.StartNew();
                    await Chat("return this to original");
                    string bg = "";
                    while (sw.ElapsedMilliseconds < 4000 && (bg = await Bg()) != original) await Task.Delay(30);
                    log.Add($"original was {original}; after revert {sw.ElapsedMilliseconds} ms: {bg}");
                    if (bg != original) fails.Add("not back on the page: " + bg);
                    await Task.Delay(8000);
                    var bg2 = await Bg();
                    log.Add("after the rebuild: " + bg2);
                    if (bg2 != original) fails.Add("not back after the rebuild: " + bg2);
                    if (m.Read("src/app/app.ts") != ts0) fails.Add("app.ts not as it was: " + (m.Read("src/app/app.ts")!.Split('\n').FirstOrDefault(l => l.Contains("export\"")) ?? "").Trim());
                    if (m.Read("src/styles.css") != css0) fails.Add("styles.css not as it was");
                    var left = ((System.Collections.ICollection)typeof(CanvasWindow).GetField("bridges", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!).Count;
                    if (left > 0) fails.Add(left + " canvas looks left");
                    log.Add("changes left: " + CanvasStage.Parse(File.ReadAllText(stage)).stage!.Changes.Count);
                }
                catch (Exception ex) { fails.Add("TEST ERROR " + ex); }
                finally
                {
                    try { w.Close(); } catch { }
                    if (m != null) try { CanvasMirror.Discard(m.Repo, m.Dir); } catch { }
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(6));
        File.WriteAllText(report, string.Join("\n", log) + "\n\nfails: " + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", log) + "\n" + string.Join("\n", fails));
    }
}
