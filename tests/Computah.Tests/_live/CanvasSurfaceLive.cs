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

/// Live, the owner's point: the agent changes the image's files (as it does: straight to the disk) and the canvas shows
/// each change the moment the file changes, not when the dev server has rebuilt; when the rebuild is in, the page is
/// as the source says without being loaded again (its state kept). A template's words and classes, a global
/// stylesheet, a string of the code shown through a binding, an element taken out and one put in.
/// COMPUTAH_LIVE=1; COMPUTAH_SURFACE_ROOT (default: the Angular fixture); report in COMPUTAH_SHOTS.
public class CanvasSurfaceLive
{
    [Fact]
    public void The_agents_file_changes_show_at_once_and_the_rebuild_takes_over_without_a_reload()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_SURFACE_ROOT") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "surface-report.txt");
        var stage = Path.Combine(Path.GetTempPath(), "czsf-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var log = new List<string>(); var fails = new List<string>();
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "surface-" + Guid.NewGuid().ToString("N")[..6], Title = "Surface", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            CanvasMirror? m = null;
            // a file written as an agent writes it: its own tools, straight to the disk
            void AgentEdit(string rel, string find, string replace)
            {
                var cur = m!.Read(rel)!;
                if (!cur.Contains(find)) { fails.Add($"{rel}: '{find}' not in the image's file"); return; }
                File.WriteAllBytes(m.Full(rel), System.Text.Encoding.Latin1.GetBytes(cur.Replace(find, replace)));
            }
            // how long until the page shows it (polled every 20 ms)
            async Task<double> Until(string what, string js, int maxMs = 8000)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < maxMs) { if (await Js(js) == "y") return sw.Elapsed.TotalMilliseconds; await Task.Delay(20); }
                fails.Add(what + ": not on the page after " + maxMs + " ms");
                return -1;
            }
            async void Go()
            {
                try
                {
                    w.Show();
                    for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    m = F<CanvasMirror>("mirror");
                    for (var i = 0; i < 80 && await Js("document.querySelector('.export') && typeof __czApi === 'object' ? 'y' : ''") != "y"; i++) await Task.Delay(250);
                    await Task.Delay(2500);   // the surface's cache of the files
                    await Js("window.__czSame = 'kept'; 'ok'");   // gone if the page is loaded again
                    var checks = new List<(string what, string js)>();
                    async Task Step(string what, string js, Action write)
                    {
                        write();
                        var ms = await Until(what, js);
                        log.Add($"{what}: {(ms < 0 ? "never" : ms.ToString("0") + " ms")}");
                        if (ms > 1500) fails.Add($"{what}: {ms:0} ms (the dev server's pace, not the canvas's)");
                        checks.Add((what, js));
                    }
                    await Step("words and a class of the button (template)",
                        "(() => { const b = document.querySelector('.export'); return b && b.textContent.trim() === 'Exporter en PDF' && b.classList.contains('big') ? 'y' : ''; })()",
                        () => AgentEdit("src/app/app.ts", "class=\"export\">Exporter</button>", "class=\"export big\">Exporter en PDF</button>"));
                    await Step("a global stylesheet's rule",
                        "getComputedStyle(document.querySelector('.export')).backgroundColor === 'rgb(245, 60, 86)' ? 'y' : ''",
                        () => AgentEdit("src/styles.css", ".export { background: #2563eb;", ".export { background: #F53C56;"));
                    await Step("a string of the code, shown through a binding",
                        "[...document.querySelectorAll('.site h3')].some(h => h.textContent.trim() === 'Lyon Confluence') ? 'y' : ''",
                        () => AgentEdit("src/app/data.ts", "'Lyon Part-Dieu'", "'Lyon Confluence'"));
                    await Step("an element taken out and one put in",
                        "(() => { const s = document.querySelector('p.sub'); const n = document.querySelector('small.note'); return (!s || getComputedStyle(s).display === 'none') && n && n.textContent === 'Mis à jour' ? 'y' : ''; })()",
                        () =>
                        {
                            var cur = m!.Read("src/app/app.ts")!;
                            var sub = System.Text.RegularExpressions.Regex.Match(cur, @"\s*<p data-cz-src=""[^""]+"" class=""sub"">Vue d'ensemble</p>").Value;
                            if (sub.Length == 0) { fails.Add("p.sub not found marked"); return; }
                            cur = cur.Replace(sub, "\n      <small class=\"note\">Mis \u00C3\u00A0 jour</small>");
                            File.WriteAllBytes(m.Full("src/app/app.ts"), System.Text.Encoding.Latin1.GetBytes(cur));
                        });
                    lock (w.SurfaceLog) log.Add("surface: " + string.Join(" | ", w.SurfaceLog.Select(s => $"{s.rel} ops={s.ops} css={s.css} partial={s.partial} {s.ms:0}ms")));
                    // the rebuild: the server's reload is held (everything is on the page): never loaded again, all of it still shown
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 60_000 && await Js("window.__czOwed ? 'y' : ''") != "y") await Task.Delay(250);
                    log.Add(await Js("window.__czOwed ? 'y' : ''") == "y" ? $"the server's reload held after {sw.ElapsedMilliseconds} ms" : "no reload from the server (hot replacement)");
                    await Task.Delay(5000);
                    foreach (var (what, js) in checks)
                        if (await Js(js) != "y") fails.Add(what + ": not on the page after the rebuild");
                    if (await Js("window.__czSame || 'reloaded'") != "kept") fails.Add("the page was loaded again");
                    // then a change the canvas can't show (logic): the server's next reload goes through, and the app as built
                    // shows every change by itself: nothing of the surface's left
                    var cur = m!.Read("src/app/app.ts")!;
                    File.WriteAllBytes(m.Full("src/app/app.ts"), System.Text.Encoding.Latin1.GetBytes(cur.Replace("sites = SITES;", "sites = SITES.slice(0);")));
                    sw.Restart();
                    while (sw.ElapsedMilliseconds < 60_000 && await Js("window.__czSame || 'reloaded'") == "kept") await Task.Delay(200);
                    log.Add($"a logic change: the page loaded again after {sw.ElapsedMilliseconds} ms");
                    while (sw.ElapsedMilliseconds < 60_000 && F<System.Collections.ICollection>("surface").Count > 0) await Task.Delay(250);
                    await Task.Delay(2500);
                    foreach (var (what, js) in checks)
                        if (await Js(js) != "y") fails.Add(what + ": not shown by the rebuilt app itself");
                    if (F<System.Collections.ICollection>("surface").Count > 0) fails.Add("surface left after the page loaded again");
                    if (await Js("document.querySelectorAll('[data-cz-surf],[data-cz-surf-hid]').length + ''") != "0") fails.Add("the surface's own elements left on the page");
                    if (await Js("document.querySelectorAll('small.note').length + ''") != "1") fails.Add("small.note not there exactly once: " + await Js("document.querySelectorAll('small.note').length + ''"));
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

    /// Angular 20's way (the owner's app): a component's template and stylesheet in files of their own. The canvas shows
    /// the template's and the SCSS's change at once (the rule kept to that component's elements); the server's
    /// component update then takes over: no reload, nothing of the surface's left.
    [Fact]
    public void A_components_own_template_and_scss_show_at_once_and_its_hot_update_takes_over()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_SURFACE_ROOT2") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular-ext");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "surface-report2.txt");
        var stage = Path.Combine(Path.GetTempPath(), "czsf-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var log = new List<string>(); var fails = new List<string>();
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "surface2-" + Guid.NewGuid().ToString("N")[..6], Title = "Surface 2", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            CanvasMirror? m = null;
            void AgentEdit(string rel, string find, string replace)
            {
                var cur = m!.Read(rel)!;
                if (!cur.Contains(find)) { fails.Add($"{rel}: '{find}' not in the image's file"); return; }
                File.WriteAllBytes(m.Full(rel), System.Text.Encoding.Latin1.GetBytes(cur.Replace(find, replace)));
            }
            async Task<double> Until(string what, string js, int maxMs = 8000)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < maxMs) { if (await Js(js) == "y") return sw.Elapsed.TotalMilliseconds; await Task.Delay(20); }
                fails.Add(what + ": not on the page after " + maxMs + " ms");
                return -1;
            }
            async void Go()
            {
                try
                {
                    w.Show();
                    for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    m = F<CanvasMirror>("mirror");
                    for (var i = 0; i < 80 && await Js("document.querySelector('.tag') && typeof __czApi === 'object' ? 'y' : ''") != "y"; i++) await Task.Delay(250);
                    await Task.Delay(2500);
                    await Js("window.__czSame = 'kept'; 'ok'");
                    var tag = "(() => { const ts = [...document.querySelectorAll('app-card .tag')]; return ts.length && ts.every(x => x.textContent.trim() === 'En cours' && x.classList.contains('hot')) ? 'y' : ''; })()";
                    var red = "(() => { const ts = [...document.querySelectorAll('app-card .tag')]; return ts.length && ts.every(x => getComputedStyle(x).color === 'rgb(220, 38, 38)') && getComputedStyle(document.querySelector('.foot')).color !== 'rgb(220, 38, 38)' ? 'y' : ''; })()";
                    AgentEdit("src/app/card.html", "class=\"tag\">Suivi</span>", "class=\"tag hot\">En cours</span>");
                    var ms1 = await Until("the template's words and class", tag);
                    AgentEdit("src/app/card.scss", ".tag { color: #6b7280;", ".tag { color: #DC2626;");
                    var ms2 = await Until("the component's SCSS rule", red);
                    log.Add($"template: {ms1:0} ms; scss: {ms2:0} ms");
                    if (ms1 > 1500 || ms2 > 1500) fails.Add("slower than the canvas should be");
                    lock (w.SurfaceLog) log.Add("surface: " + string.Join(" | ", w.SurfaceLog.Select(s => $"{s.rel} ops={s.ops} css={s.css} partial={s.partial} {s.ms:0}ms")));
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 60_000 && (F<System.Collections.ICollection>("surface").Count > 0 || F<System.Collections.ICollection>("bridges").Count > 0)) await Task.Delay(250);
                    log.Add($"handed over to the server's update after {sw.ElapsedMilliseconds} ms; reload held: {await Js("window.__czOwed ? 'y' : 'n'")}");
                    await Task.Delay(1500);
                    if (await Js(tag) != "y") fails.Add("the template's change not shown by the app itself");
                    if (await Js(red) != "y") fails.Add("the scss rule not given by the app itself");
                    if (await Js("window.__czSame || 'reloaded'") != "kept") fails.Add("the page was loaded again");
                    if (F<System.Collections.ICollection>("surface").Count > 0) fails.Add("surface left");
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
