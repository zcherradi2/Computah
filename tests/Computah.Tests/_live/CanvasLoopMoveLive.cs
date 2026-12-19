using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A part moved beside one a loop makes (the React app's KPI cards: kpis.map): written beside that card's template line
/// it would be inside the loop, once for each card (it doubled). It goes to the agent, told to put it outside the loop;
/// a move beside a plain part is still written at once. A stand-in agent (no model call). COMPUTAH_LIVE=1,
/// COMPUTAH_R7_ROOT, COMPUTAH_R7_URL.
public class CanvasLoopMoveLive
{
    [Fact]
    public void A_move_beside_a_loops_item_goes_to_the_agent_not_into_the_loop()
    {
        var root = Environment.GetEnvironmentVariable("COMPUTAH_R7_ROOT");
        var url = Environment.GetEnvironmentVariable("COMPUTAH_R7_URL");
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || root == null || url == null) return;
        var stage = Path.Combine(Path.GetTempPath(), "loopmove-" + Path.GetFileName(root) + ".stage.json");
        foreach (var f in new[] { stage, Path.ChangeExtension(stage, ".commit.json") }) try { File.Delete(f); } catch { }
        // a fresh image each run (the canvas would find its earlier one, with the last run's moves in it)
        var wt = CanvasMirror.Git(root, "worktree list --porcelain").output;
        foreach (var line in wt.Split('\n').Where(l => l.StartsWith("worktree ") && l.Contains("/canvas-images/") && l.Contains("-675d8244")))
            CanvasMirror.Discard(root, line[9..].Trim().Replace('/', '\\'));
        CanvasWindow.WriteDirectly = true;
        App1.Session? s = null;
        var prompts = new List<string>();
        var early = new List<string>();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "app-loopmove", Title = "Volta ERP", Path = stage, Url = url, Root = root })
                    { Left = -4000, Top = -4000, Width = 1280, Height = 860, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
                    w.ChatSend += (win, id, ctx, text, imgs, reply) => { lock (prompts) prompts.Add(ctx + "\n" + text); reply("Done."); };
                    w.Show();
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && App5.Field<string>(w, "mirrorState") is "on" or "off", 300000);
                    var m = App5.Field<CanvasMirror>(w, "mirror")!;
                    s.Expect(m != null, "the canvas works on an image");
                    await s.Until(async () => await s.Js("document.querySelectorAll('tbody tr').length > 1 ? 'y' : ''") == "y", 20000);
                    await Task.Delay(1500);
                    var card = await s.Js("document.querySelector('tbody tr').getAttribute('data-cz-src')");
                    var cards = await s.Js($"String(document.querySelectorAll('[data-cz-src=\"' + {System.Text.Json.JsonSerializer.Serialize(card)} + '\"]').length)");
                    var export = await s.Js("[...document.querySelectorAll('button')].find(b => b.textContent.trim() === 'Exporter').getAttribute('data-cz-src')");
                    var refresh = await s.Js("[...document.querySelectorAll('button')].find(b => b.textContent.trim() === 'Actualiser').getAttribute('data-cz-src')");
                    s.Note($"card {card} ×{cards}; Exporter {export}; Actualiser {refresh}");
                    s.Expect(int.Parse(cards) > 1, "the cards are a loop's");
                    var rel = CanvasMirror.FileOf(export);
                    var before = m.Read(rel);
                    var cardFile = CanvasMirror.FileOf(card);
                    var cardBefore = m.Read(cardFile);

                    JsonObject Move(string what, string beside, bool after) => new()
                    {
                        ["kind"] = "move",
                        ["loc"] = new JsonObject { ["tag"] = "button", ["text"] = "Exporter", ["src"] = new JsonObject { ["at"] = what, ["own"] = true } },
                        ["where"] = new JsonObject { ["ref"] = new JsonObject { ["src"] = new JsonObject { ["at"] = beside } }, ["after"] = after },
                        ["changes"] = new JsonArray("moved"),
                    };
                    var queue = App5.Field<List<JsonObject>>(w, "queue")!;

                    // 1. beside a KPI card (a loop's item): to the agent, nothing written into the loop
                    queue.Add(Move(export, card, true));
                    await (Task)App5.Call(w, "FlushMirrorAsync")!;
                    await s.Until(async () => { await Task.CompletedTask; lock (prompts) return prompts.Count > 0; }, 15000);
                    await Task.Delay(1500);
                    var p1 = prompts.FirstOrDefault() ?? "";
                    s.Note("to the agent: " + p1.Replace("\n", " ⏎ ")[..Math.Min(600, p1.Length)]);
                    s.Expect(p1.Contains("outside that loop"), "the agent is told to put it outside the loop");
                    s.Expect(m.Read(rel) == before && m.Read(cardFile) == cardBefore, "nothing was written beside the card's template line (inside the loop)");
                    var cardsNow = await s.Js($"String(document.querySelectorAll('[data-cz-src=\"' + {System.Text.Json.JsonSerializer.Serialize(card)} + '\"]').length)");
                    var exports = await s.Js("String([...document.querySelectorAll('button')].filter(b => !b.closest('[id^=__cz]') && b.textContent.trim() === 'Exporter' && !b.classList.contains('__cz_ghost') && !b.dataset.czGone).length)");
                    s.Note($"page after: cards ×{cardsNow}, Exporter buttons {exports}");

                    // 2. beside a plain part (Actualiser): written at once, no agent
                    int n0; lock (prompts) n0 = prompts.Count;
                    var direct = typeof(CanvasWindow).GetMethod("MirrorEdit", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, new object[] { m, Move(export, refresh, true) });
                    s.Note("written at once would be: " + (direct == null ? "nothing" : "an edit") + "; image has Exporter mark: " + (m.Read(rel)?.Contains(export) ?? false) + ", Actualiser mark: " + (m.Read(rel)?.Contains(refresh) ?? false));
                    queue.Add(Move(export, refresh, true));
                    await (Task)App5.Call(w, "FlushMirrorAsync")!;
                    await Task.Delay(2500);
                    foreach (var px in prompts.Skip(n0)) s.Note("second prompt: " + px[Math.Max(0, px.Length - 700)..].Replace('\n', '/'));
                    s.Expect(prompts.Count == n0, "a move beside a plain part needs no agent");
                    var after = CanvasMirror.Unmarked(m.Read(rel) ?? "");
                    var ie = after.IndexOf(">Exporter<", StringComparison.Ordinal); var ia = after.IndexOf(">Actualiser<", StringComparison.Ordinal);
                    s.Expect(ie > ia && ia > 0, "it was written right after Actualiser in the source");
                    s.Expect(after.Split(">Exporter<").Length == 2, "once");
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
        t.Join(600_000);
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }
}
