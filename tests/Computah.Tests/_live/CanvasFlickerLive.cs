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

/// Live, the owner's report: a change made on the canvas (a quick look, the helper's stylesheet edit) shows, then goes
/// away for a moment, then comes back. Every frame of the page is recorded (requestAnimationFrame) from the change to
/// well after the dev server's update: the part never shows its old look again, the page is never loaded again, and
/// the change has its ↶. Angular with a component's own template and SCSS (the owner's app).
/// COMPUTAH_LIVE=1; COMPUTAH_SURFACE_ROOT2 (default: the angular-ext fixture); report in COMPUTAH_SHOTS.
public class CanvasFlickerLive
{
    [Fact]
    public void A_canvas_change_never_shows_its_old_look_again()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_SURFACE_ROOT2") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular-ext");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "flicker-report.txt");
        var stage = Path.Combine(Path.GetTempPath(), "czfl-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var log = new List<string>(); var fails = new List<string>();
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "flicker-" + Guid.NewGuid().ToString("N")[..6], Title = "Flicker", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            object? Call(string n, params object?[] a) => typeof(CanvasWindow).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, a);
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            CanvasMirror? m = null;
            // every frame: what the part looks like (only when it changes), and whether the page is the same one
            const string Rec = "(() => { const g = window.__czGen = (window.__czGen || 0) + 1; window.__czRec = []; const t0 = performance.now(); let last = ''; " +
                "const f = () => { if (window.__czGen !== g) return; const n = document.querySelector('app-card .tag'); const s = n ? getComputedStyle(n) : null; const v = s ? s.color + '|' + s.fontSize : 'none'; " +
                "if (v !== last) { window.__czRec.push([Math.round(performance.now() - t0), v]); last = v; } requestAnimationFrame(f); }; f(); return 'ok'; })()";
            async Task<List<(int t, string v)>> Frames()
            {
                var raw = await Js("JSON.stringify(window.__czRec || null)");
                if (raw is "" or "null") return new();
                return JsonSerializer.Deserialize<List<JsonElement>>(raw)!.Select(e => (e[0].GetInt32(), e[1].GetString()!)).ToList();
            }
            async Task Watch(string what, Func<string, bool> isNew, Func<Task> act)
            {
                await Js("window.__czRec = null; window.__czSame = 'kept'; 'ok'");
                var made0 = await Js("(window.__cardMade || 0) + ''");
                await Js("window.__tagNode = document.querySelector('app-card .tag'); 'ok'");
                log.Add("rec: " + await Js(Rec) + " app layer: " + await Js("typeof window.__czApp + ' ' + location.href + ' ' + !!document.getElementById('__cz_app')"));
                await act();
                await Task.Delay(15_000);   // the dev server's update and anything after it
                var fr = await Frames();
                var same = await Js("window.__czSame || 'reloaded'") == "kept";
                var made = await Js("(window.__cardMade || 0) + ''");
                log.Add($"{what}: same node: {await Js("window.__tagNode === document.querySelector('app-card .tag') ? 'yes' : 'no'")}; made {made0} → {made}; server says: " + string.Join(" / ", new StreamReader(new FileStream(m!.ServerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)).ReadToEnd().Split((char)10).Where(l => l.Trim().Length > 0).TakeLast(4)));
                if (made != made0) { log.Add($"{what}: the component was made again ({made0} → {made})"); fails.Add(what + ": the component was made again (its state lost, its data loaded again)"); }
                log.Add($"{what}: {string.Join(" → ", fr.Select(x => $"{x.t}ms {x.v}"))}{(same ? "" : "  [THE PAGE WAS LOADED AGAIN]")}");
                if (!same) fails.Add(what + ": the page was loaded again");
                var firstNew = fr.FindIndex(x => isNew(x.v));
                if (firstNew < 0) { fails.Add(what + ": never shown"); return; }
                if (fr[firstNew].t > 1500) fails.Add($"{what}: shown only after {fr[firstNew].t} ms");
                var back = fr.Skip(firstNew).FirstOrDefault(x => !isNew(x.v));
                if (back.v != null) fails.Add($"{what}: went back to {back.v} at {back.t} ms (after showing at {fr[firstNew].t} ms)");
                if (!isNew(fr[^1].v)) fails.Add(what + ": not shown at the end");
            }
            async Task<int> Marks() => int.TryParse(await Js("(() => { const h = document.getElementById('__cz_app'); return h && h.shadowRoot ? h.shadowRoot.querySelectorAll('.mark').length + '' : '0'; })()"), out var k) ? k : 0;
            async void Go()
            {
                try
                {
                    w.Show();
                    for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    m = F<CanvasMirror>("mirror");
                    if (m == null) { fails.Add("no image"); return; }
                    for (var i = 0; i < 80 && await Js("document.querySelector('app-card .tag') && typeof __czApi === 'object' ? 'y' : ''") != "y"; i++) await Task.Delay(250);
                    await Task.Delay(2500);
                    // 1. a quick look ("make this red", no model): the part's own style, in its template
                    var chat = new CanvasChat("Flicker", "tag");
                    var id = await Js("(() => { const n = document.querySelector('app-card .tag'); n.dataset.czId = 'fl1'; return 'fl1'; })()");
                    await Watch("a quick look on the component's template (make this red)", v => v.StartsWith("rgb(239, 68, 68)") || v.StartsWith("rgb(220, 38, 38)") || v.StartsWith("rgb(255, 0, 0)"),
                        async () => await (Task)Call("MiniChat", chat, id, null, null, "make this red", new List<string>(), false)!);
                    log.Add("stage after 1: " + string.Join("; ", F<StageFile>("appStage").Changes.Select(c => c.Label + " [" + string.Join(",", c.Writes?.Select(x => x.Path) ?? new List<string>()) + "]")));
                    log.Add("↶ on the page after 1: " + await Marks());
                    log.Add("layer: " + await Js("(() => { const h = document.getElementById('__cz_app'); return h ? (h.shadowRoot ? h.shadowRoot.innerHTML.split('</style>').pop().slice(0, 600) : 'closed') : 'no layer'; })()"));
                    log.Add("marked parts: " + await Js("[...document.querySelectorAll('[data-cz-src]')].map(n => n.tagName + ' ' + n.getAttribute('data-cz-src')).join(', ')"));
                    log.Add("stage json: " + await Js("JSON.stringify((window.__czApp && __czApp.st) || null).slice(0, 800)"));
                    // 2. the helper's change: a rule in the component's SCSS, shown first by its preview
                    var before = await Marks();
                    await Watch("the helper's stylesheet edit (bigger)", v => v.EndsWith("|20px"), async () =>
                    {
                        var ch = new StageChange
                        {
                            Label = "bigger tag", Mark = null,
                            Previews = new() { new StagePreview { Selector = "app-card .tag", Style = new() { ["font-size"] = "20px" } } },
                            Edits = new() { new StageEdit { File = "src/app/card.scss", Find = ".tag { color: #6b7280; font-size: 12px; }", Replace = ".tag { color: #6b7280; font-size: 20px; }" } },
                        };
                        ch.Id = "h" + DateTime.UtcNow.Ticks.ToString()[^8..]; ch.At = DateTime.UtcNow;
                        ch.Mark = await (Task<string?>)Call("MarkNear", id)!;
                        var made = (StageChange?)Call("MirrorHelper", ch);
                        if (made == null) { fails.Add("the helper's edit didn't apply"); return; }
                        Call("LoadStage"); F<StageFile>("appStage").Changes.Add(made); Call("SaveStage"); Call("PushStage", new object?[] { null });
                        await Task.CompletedTask;
                    });
                    var after = await Marks();
                    log.Add($"↶ on the page after 2: {after} (before it: {before}); marks: " + string.Join(", ", F<StageFile>("appStage").Changes.Select(c => c.Label + " @" + (c.Mark ?? "null") + " previews " + c.Previews.Count)));
                    if (after < 2) fails.Add($"the changes' ↶ on the page: {after}, 2 expected");
                    lock (w.SurfaceLog) log.Add("surface: " + string.Join(" | ", w.SurfaceLog.Select(s => $"{s.rel} ops={s.ops} css={s.css} partial={s.partial} {s.ms:0}ms")));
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
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(5));
        File.WriteAllText(report, string.Join("\n", log) + "\n\nfails: " + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", log) + "\n" + string.Join("\n", fails));
    }
}
