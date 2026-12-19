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

/// Live, on the Angular fixture: a look shows on the canvas at once and stays through the dev server's rebuild (never
/// a flash of the old look); the bridge goes by itself once the page shows the source's; a source that says otherwise
/// wins; "make this red" is on the page at once and in the image's source, with no model.
public class CanvasBridgeLive
{
    [Fact]
    public void Looks_show_at_once_and_give_way_to_the_source()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var root = Environment.GetEnvironmentVariable("COMPUTAH_BRIDGE_ROOT") ?? Path.Combine(Path.GetTempPath(), "czfix", "angular");
        var report = Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "bridge-report.txt");
        var stage = Path.Combine(Path.GetTempPath(), "czbr-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var log = new List<string>(); var fails = new List<string>();
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "bridge-test", Title = "Bridge", Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 40, Top = 40, Width = 1100, Height = 760, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            object? M(string n, params object?[] a) => typeof(CanvasWindow).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, a);
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            int Bridges() => ((System.Collections.ICollection)typeof(CanvasWindow).GetField("bridges", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!).Count;
            // a property's value sampled every 100 ms until the bridges are gone (or a limit): the values seen, in order
            async Task<(List<string> seen, double goneS)> Watch(string sel, string prop, int maxS)
            {
                var seen = new List<string>(); var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < maxS)
                {
                    var v = await Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? getComputedStyle(n).getPropertyValue({JsonSerializer.Serialize(prop)}) : 'none'; }})()");
                    if (seen.Count == 0 || seen[^1] != v) seen.Add(v);
                    if (Bridges() == 0) { await Task.Delay(1500); seen.Add(await Js($"getComputedStyle(document.querySelector({JsonSerializer.Serialize(sel)})).getPropertyValue({JsonSerializer.Serialize(prop)})")); return (seen, sw.Elapsed.TotalSeconds); }
                    await Task.Delay(100);
                }
                return (seen, -1);
            }
            async void Go()
            {
                try
                {
                    w.Show();
                    for (var i = 0; i < 600 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    if (F<string>("mirrorState") != "on") { fails.Add("not on: " + F<string>("mirrorState")); return; }
                    for (var i = 0; i < 60 && await Js("document.querySelector('.export') ? 'y' : ''") != "y"; i++) await Task.Delay(500);
                    var m = (CanvasMirror)typeof(CanvasWindow).GetField("mirror", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
                    var css0 = m.Read("src/styles.css")!;
                    // (the image keeps files between runs: an earlier run's red title taken out)
                    void Clean() { var ts = m.Read("src/app/app.ts")!; var ts2 = System.Text.RegularExpressions.Regex.Replace(ts.Replace(" style=\"color: #EF4444\"", ""), " style=\"background-color: #EAB308[^\"]*\"", ""); if (ts2 != ts) m.Write("src/app/app.ts", ts2); }
                    Clean();
                    if (css0.Contains("\nh1 { color")) { css0 = css0[..css0.IndexOf("\nh1 { color")]; m.Write("src/styles.css", css0); }
                    if (css0.Contains("background: #2563eb !important;")) { css0 = css0.Replace("background: #2563eb !important;", "background: #2563eb;"); m.Write("src/styles.css", css0); }   // (a run stopped before its step 4 was undone)
                    await Task.Delay(6000);

                    // 0. a look, then the whole page loaded again (a hot reload): never the old look on the new page
                    var web = F<Microsoft.Web.WebView2.Wpf.WebView2>("web");
                    await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                        "window.__czProbe = []; new MutationObserver(() => { const n = document.querySelector('.export'); if (n && window.__czProbe.length < 40) window.__czProbe.push(getComputedStyle(n).backgroundColor); }).observe(document, { childList: true, subtree: true });");
                    w.Bridge(".export{background-color:#7C3AED}");
                    await Task.Delay(800);
                    web.CoreWebView2.Reload();
                    await Task.Delay(500);
                    for (var i = 0; i < 60 && await Js("document.querySelector('.export') && window.__czProbe && window.__czProbe.length ? 'y' : ''") != "y"; i++) await Task.Delay(250);
                    await Task.Delay(1500);
                    var probe = await Js("JSON.stringify([...new Set(window.__czProbe || [])])");
                    log.Add("0. after a full reload, the button's background from its first frame: " + probe);
                    if (probe != "[\"rgb(124, 58, 237)\"]") fails.Add("0. the old look showed after the reload: " + probe);
                    foreach (var id in ((System.Collections.IEnumerable)typeof(CanvasWindow).GetField("bridges", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!).Cast<object>()
                        .Select(b => (string)b.GetType().GetField("Id")!.GetValue(b)!).ToList()) M("DropBridge", id);
                    await Task.Delay(500);

                    // 1. the agent's look, then the same look in the source
                    var sw = Stopwatch.StartNew();
                    w.Bridge(".export{background-color:#EF4444}");
                    string bg = "";
                    while (sw.ElapsedMilliseconds < 3000 && (bg = await Js("getComputedStyle(document.querySelector('.export')).backgroundColor")) != "rgb(239, 68, 68)") await Task.Delay(20);
                    log.Add($"1. look on the page after {sw.ElapsedMilliseconds} ms: {bg}");
                    if (bg != "rgb(239, 68, 68)") fails.Add("1. look not shown: " + bg);
                    m.Write("src/styles.css", css0.Replace(".export { background: #2563eb;", ".export { background: #EF4444;"));
                    var (seen1, gone1) = await Watch(".export", "background-color", 90);
                    log.Add($"1. source written; bridge gone after {gone1:0.0} s; values seen: {string.Join(" → ", seen1)}");
                    if (gone1 < 0) fails.Add("1. bridge never went");
                    if (seen1.Exists(v => v != "rgb(239, 68, 68)")) fails.Add("1. the old look flashed: " + string.Join(" → ", seen1));

                    // 2. a look the source then makes otherwise: the source's wins
                    w.Bridge("h1{color:#16A34A}");
                    await Task.Delay(400);
                    var h1 = await Js("getComputedStyle(document.querySelector('h1')).color");
                    log.Add("2. look on the page: " + h1);
                    m.Write("src/styles.css", m.Read("src/styles.css")! + "\nh1 { color: #2563EB; }\n");
                    var (seen2, gone2) = await Watch("h1", "color", 90);
                    log.Add($"2. source says blue; bridge gone after {gone2:0.0} s; values: {string.Join(" → ", seen2)}");
                    if (seen2[^1] != "rgb(37, 99, 235)") fails.Add("2. the source's colour didn't win: " + seen2[^1]);

                    // 3. "make this red" on the title (its own mark): no model, on the page at once, in the source
                    var q = CanvasWindow.QuickLook("make this red");
                    if (q is not { prop: "auto", value: "#EF4444" }) fails.Add("3. QuickLook: " + q);
                    await Js("(() => { const n = document.querySelector('h1'); n.dataset.czId = 'qtest'; return 'ok'; })()");
                    var qlTask = (Task)M("QuickLookOn", "qtest", q!.Value)!;
                    await qlTask;
                    var ql = qlTask.GetType().GetProperty("Result")!.GetValue(qlTask);
                    log.Add("3. QuickLookOn: " + ql);
                    var own = (string?)ql!.GetType().GetField("Item1")!.GetValue(ql);
                    var prop = (string)ql.GetType().GetField("Item2")!.GetValue(ql)!;
                    if (own == null || prop != "color") fails.Add($"3. part: own {own}, prop {prop}");
                    var queue = F<List<System.Text.Json.Nodes.JsonObject>>("queue");
                    sw.Restart();
                    queue.Add(new System.Text.Json.Nodes.JsonObject { ["kind"] = "style", ["prop"] = prop, ["value"] = "#EF4444", ["label"] = "make this red",
                        ["loc"] = new System.Text.Json.Nodes.JsonObject { ["src"] = new System.Text.Json.Nodes.JsonObject { ["at"] = own, ["own"] = true } } });
                    M("FlushMirror");
                    string c3 = "";
                    while (sw.ElapsedMilliseconds < 3000 && (c3 = await Js("getComputedStyle(document.querySelector('h1')).color")) != "rgb(239, 68, 68)") await Task.Delay(20);
                    log.Add($"3. on the page after {sw.ElapsedMilliseconds} ms: {c3}");
                    if (c3 != "rgb(239, 68, 68)") fails.Add("3. not shown: " + c3);
                    var src = m.Read("src/app/app.ts")!;
                    var line = src.Split('\n').FirstOrDefault(l => l.Contains("<h1")) ?? "";
                    log.Add("3. source: " + line.Trim());
                    if (!line.Contains("color: #EF4444")) fails.Add("3. not in the source: " + line);
                    await Task.Delay(8000);
                    var c3b = await Js("getComputedStyle(document.querySelector('h1')).color");
                    log.Add("3. after the rebuild: " + c3b);
                    if (c3b != "rgb(239, 68, 68)") fails.Add("3. lost after the rebuild: " + c3b);
                    // 4. "make this yellow" on a button whose background a stylesheet sets !important (a plain inline style loses)
                    m.Write("src/styles.css", css0.Replace(".export { background: #2563eb;", ".export { background: #2563eb !important;"));
                    for (var i = 0; i < 60 && await Js("getComputedStyle(document.querySelector('.export')).getPropertyPriority ? 'y' : ''") == "y"
                         && await Js("[...document.styleSheets].some(s => { try { return [...s.cssRules].some(r => r.cssText.includes('.export') && r.cssText.includes('important')); } catch { return false; } }) ? 'y' : ''") != "y"; i++) await Task.Delay(500);
                    await Js("(() => { document.querySelector('.export').dataset.czId = 'q4'; return 'ok'; })()");
                    var chat = (Window)Activator.CreateInstance(typeof(CanvasWindow).Assembly.GetType("Assist.CanvasChat")!, "Bridge", "the export button")!;
                    sw.Restart();
                    await (Task)M("MiniChat", chat, "q4", null, null, "make this yellow", new List<string>())!;
                    var c4 = await Js("getComputedStyle(document.querySelector('.export')).backgroundColor");
                    log.Add($"4. after {sw.ElapsedMilliseconds} ms: {c4}");
                    if (c4 != "rgb(234, 179, 8)") fails.Add("4. not yellow: " + c4);
                    var exportLine = m.Read("src/app/app.ts")!.Split('\n').FirstOrDefault(l => l.Contains("class=\"export\"")) ?? "";
                    log.Add("4. source: " + exportLine.Trim());
                    if (!exportLine.Contains("#EAB308 !important")) fails.Add("4. not important in the source: " + exportLine);
                    await Task.Delay(8000);
                    var c4b = await Js("getComputedStyle(document.querySelector('.export')).backgroundColor");
                    log.Add("4. after the rebuild: " + c4b);
                    if (c4b != "rgb(234, 179, 8)") fails.Add("4. lost after the rebuild: " + c4b);
                    try { chat.Close(); } catch { }
                    var ts4 = m.Read("src/app/app.ts")!;
                    m.Write("src/app/app.ts", System.Text.RegularExpressions.Regex.Replace(ts4, @" style=""background-color: #EAB308[^""]*""", ""));

                    m.Write("src/styles.css", css0); Clean();
                }
                catch (Exception ex) { fails.Add("TEST ERROR " + ex); }
                finally { try { w.Close(); } catch { } Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(8));
        File.WriteAllText(report, string.Join("\n", log) + "\n\nfails: " + string.Join("\n", fails));
        Assert.Empty(fails);
    }
}
