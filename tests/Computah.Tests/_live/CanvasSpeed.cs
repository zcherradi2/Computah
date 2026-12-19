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

/// Live: how fast each kind of change shows on an app canvas, and whether it ever goes back while the dev server
/// rebuilds. The user's own input (CDP mouse and keys), on a fresh image of a fixture project; the page sampled every
/// 50 ms for 15 s after each action. A change must show in under a second and never flash back.
/// COMPUTAH_LIVE=1; COMPUTAH_SPEED_KINDS=angular,react (fixtures in COMPUTAH_SCORE_DIR); report in COMPUTAH_SHOTS.
public class CanvasSpeed
{
    sealed record Result(string Kind, string Action, double VisibleMs, int Flashes, int Blanks, bool Final, string Timeline);

    [Fact]
    public void Every_change_shows_at_once_and_never_goes_back()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SCORE_DIR") ?? Path.Combine(Path.GetTempPath(), "czfix");
        var kinds = (Environment.GetEnvironmentVariable("COMPUTAH_SPEED_KINDS") ?? "angular,react").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var shots = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
        var results = new List<Result>(); var errors = new List<string>(); var infos = new List<string>();
        foreach (var kind in kinds) Run(kind, Path.Combine(dir, kind), results, errors, infos);
        var lines = new List<string> { "kind      action                 visible  flashes blanks final  timeline" };
        foreach (var r in results)
            lines.Add($"{r.Kind,-9} {r.Action,-22} {(r.VisibleMs < 0 ? "never" : r.VisibleMs.ToString("0") + " ms"),8} {r.Flashes,7} {r.Blanks,6} {(r.Final ? "ok" : "LOST"),5}  {r.Timeline}");
        var bad = results.Where(r => r.VisibleMs < 0 || r.VisibleMs > 1000 || r.Flashes > 0 || !r.Final).ToList();
        lines.Add(""); lines.Add($"{results.Count - bad.Count}/{results.Count} changes visible in under 1 s, never going back, still there at the end");
        lines.AddRange(errors); lines.Add(""); lines.AddRange(infos);
        File.WriteAllText(Path.Combine(shots, "speed-report.txt"), string.Join("\n", lines));
        Assert.True(bad.Count == 0 && errors.Count == 0, string.Join("\n", lines));
    }

    // a file written as an agent writes it (its own tools, straight to the disk), not through Computah
    static void AgentWrite(CanvasMirror m, string rel, string text) => File.WriteAllBytes(m.Full(rel), System.Text.Encoding.Latin1.GetBytes(text));

    static void Run(string kind, string root, List<Result> results, List<string> errors, List<string> infos)
    {
        var stage = Path.Combine(Path.GetTempPath(), "czspeed-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        File.WriteAllText(stage, CanvasStage.Empty);
        var t = new Thread(() =>
        {
            var w = new CanvasWindow(new CanvasRef { Id = "speed-" + Guid.NewGuid().ToString("N")[..6], Title = "Speed " + kind, Path = stage, Url = CanvasBoard.ProjectUrl, Root = root })
            { Left = 30, Top = 30, Width = 1200, Height = 820, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
            T F<T>(string n) => (T)typeof(CanvasWindow).GetField(n, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w)!;
            object? M(string n, params object?[] a) => typeof(CanvasWindow).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, a);
            Task Cdp(string method, object args) => w.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
            async Task<string> Js(string s) { var r = await w.Eval(s); return r == null ? "" : r.StartsWith("\"") ? JsonSerializer.Deserialize<string>(r)! : r; }
            async Task Mouse(string type, double x, double y, int buttons = 0, int clicks = 1) =>
                await Cdp("Input.dispatchMouseEvent", new { type, x, y, button = type == "mouseMoved" && buttons == 0 ? "none" : "left", buttons, clickCount = clicks });
            async Task Click(double x, double y) { await Mouse("mouseMoved", x, y); await Mouse("mousePressed", x, y, 1); await Mouse("mouseReleased", x, y); await Task.Delay(150); }
            async Task Key(string key, string code, int vk, int mods = 0, string? text = null)
            {
                if (text != null) await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key, code, windowsVirtualKeyCode = vk, text });
                else await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code, modifiers = mods, windowsVirtualKeyCode = vk });
                await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code, modifiers = mods, windowsVirtualKeyCode = vk });
                await Task.Delay(80);
            }
            async Task<double[]?> Box(string sel)
            {
                var s = await Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
                return s.Length == 0 ? null : s.Split(',').Select(double.Parse).ToArray();
            }
            async Task Ready(string sel)
            {
                for (var i = 0; i < 120; i++) { if (F<bool>("ready") && await Js($"document.querySelector({JsonSerializer.Serialize(sel)}) && typeof __czApi === 'object' ? 'y' : ''") == "y") return; await Task.Delay(250); }
            }
            async Task Shaping()
            {
                if (await Js("document.body.classList.contains('__cz_use') ? 'y' : 'n'") == "y") { await Key("e", "KeyE", 69, 2); await Task.Delay(300); }
            }
            async Task Pick(string sel) { var b = await Box(sel); if (b != null) await Click(b[0] + Math.Min(10, b[2] / 3), b[1] + b[3] / 2); await Task.Delay(200); }

            // the page sampled after an action: 'ok' (shows the change), 'no' (doesn't), '' (no page or part: loading)
            async Task<Result> Measure(string action, string probe, Func<Task> act, int seconds = 15)
            {
                var samples = new List<(double ms, string v)>();
                var sw = Stopwatch.StartNew();
                await act();
                var actMs = sw.Elapsed.TotalMilliseconds;
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    string v;
                    try { v = F<bool>("ready") ? await Js($"(() => {{ try {{ return ({probe}) }} catch (e) {{ return '' }} }})()") : ""; } catch { v = ""; }
                    samples.Add((sw.Elapsed.TotalMilliseconds, v));
                    await Task.Delay(50);
                }
                var first = samples.FindIndex(s => s.v == "ok");
                var after = first < 0 ? new List<(double ms, string v)>() : samples.Skip(first).ToList();
                // the timeline: each change of state, with its time
                var tl = new List<string>(); string? last = null;
                foreach (var (ms, v) in samples) if (v != last) { tl.Add($"{ms / 1000:0.00}s:{(v == "" ? "blank" : v)}"); last = v; }
                return new Result(kind, action, first < 0 ? -1 : Math.Max(0, samples[first].ms - actMs) + actMs * 0, after.Count(s => s.v.StartsWith("no")), after.Count(s => s.v == ""), samples[^1].v == "ok", string.Join(" ", tl.Take(14)));
            }

            async void Go()
            {
                CanvasMirror? m = null;
                try
                {
                    w.Show();
                    for (var i = 0; i < 800 && F<string>("mirrorState") is not ("on" or "off"); i++) await Task.Delay(300);
                    if (F<string>("mirrorState") != "on") { errors.Add($"{kind}: not served: {F<string>("mirrorState")}"); return; }
                    m = F<CanvasMirror>("mirror");
                    // a stand-in agent: ~4 s (a model's time), then the source change asked for (a repeated card: one more
                    // item in the data the loop reads); anything else: nothing
                    var mm = m;
                    w.ChatSend += (win, id, ctx, text, imgs, reply) => _ = Task.Run(async () =>
                    {
                        await Task.Delay(4000);
                        // the data: a code file (not a template) that names the first site
                        var data = CanvasMirror.Git(mm.Dir, "ls-files").output.Split('\n').Select(f => f.Trim())
                            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(f, @"\.(ts|js|py|php|rb|json)$") && !f.Contains("node_modules"))
                            .FirstOrDefault(f => mm.Read(f)?.Contains("Lyon Part-Dieu") == true);
                        if (ctx.Contains("times: its template makes one for each item") && data != null)
                        {
                            var d = mm.Read(data)!;
                            var obj = System.Text.RegularExpressions.Regex.Match(d, @"\{ name: '[^']*' \},");
                            // the copy gets a name of its own (a list keyed by name can't have the same twice)
                            if (obj.Success) AgentWrite(mm, data, d.Insert(obj.Index + obj.Length, "\n  " + obj.Value.Replace("' }", " (copie)' }")));
                            else AgentWrite(mm, data, d.Replace("\"Lyon Part-Dieu\",", "\"Lyon Part-Dieu\", \"Lyon Part-Dieu (copie)\","));   // a list of names
                            reply("Added a copy of that site to the data.");
                        }
                        else reply("I didn't change anything.");
                    });
                    await Ready("h1"); await Task.Delay(1500);
                    await Shaping();

                    // 1. the title retyped (double-click, type, Enter)
                    results.Add(await Measure("retype title", "document.querySelector('h1') ? (document.querySelector('h1').textContent.includes('Synthèse') ? 'ok' : 'no') : ''", async () =>
                    {
                        var b = await Box("h1");
                        await Click(b![0] + 8, b[1] + b[3] / 2);
                        await Mouse("mousePressed", b[0] + 8, b[1] + b[3] / 2, 1, 2); await Mouse("mouseReleased", b[0] + 8, b[1] + b[3] / 2, 0, 2); await Task.Delay(200);
                        await Js("(() => { const e = document.querySelector('h1'); const r = document.createRange(); r.selectNodeContents(e); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; })()");
                        await Cdp("Input.insertText", new { text = "Synthèse" });
                        await Key("Enter", "Enter", 13, 0, "\r");
                    }));
                    await Ready("h1"); await Shaping();

                    // 2. the button's fill from the style panel
                    results.Add(await Measure("style panel fill", "document.querySelector('.export') ? (getComputedStyle(document.querySelector('.export')).backgroundColor === 'rgb(185, 28, 28)' ? 'ok' : 'no') : ''", async () =>
                    {
                        await Pick(".export");
                        if (await Js("!!document.getElementById('__cz_insp')") != "true") { await Key("s", "KeyS", 83); await Task.Delay(300); }
                        await Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"background-color\"]'); if (!i) return 'none'; i.value = '#b91c1c'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return i.type; })()");
                        await Task.Delay(150);
                        await Key("Escape", "Escape", 27);
                    }));
                    await Ready(".export"); await Shaping();

                    // 3. the footer deleted
                    results.Add(await Measure("delete footer", "document.querySelector('main') ? ([...document.querySelectorAll('.foot')].some(n => n.offsetParent !== null && getComputedStyle(n).visibility !== 'hidden') ? 'no' : 'ok') : ''", async () =>
                    {
                        await Pick(".foot");
                        await Key("Delete", "Delete", 46);
                    }));
                    await Ready("h1"); await Shaping();

                    // 4. a site card duplicated (Ctrl+D)
                    var cards = int.Parse(await Js("String([...document.querySelectorAll('.card.site')].filter(n => n.offsetParent !== null).length)"));
                    results.Add(await Measure("duplicate card", $"document.querySelector('.sites') ? (() => {{ const k = [...document.querySelectorAll('.card.site')].filter(n => n.offsetParent !== null).length; return k === {cards + 1} ? 'ok' : 'no' + k; }})() : ''", async () =>
                    {
                        await Pick(".card.site");
                        await Key("d", "KeyD", 68, 2);
                    }));
                    await Ready(".export"); await Shaping();

                    // 5. the button dragged into free space (to its right, a little lower)
                    var eb = await Box(".export");
                    var (x0, y0) = (eb![0], eb[1]);
                    results.Add(await Measure("drag button", $"document.querySelector('.export') ? (Math.abs(document.querySelector('.export').getBoundingClientRect().left - {x0 + 300}) < 14 && Math.abs(document.querySelector('.export').getBoundingClientRect().top - {y0 + 30}) < 14 ? 'ok' : 'no') : ''", async () =>
                    {
                        double sx = eb[0] + eb[2] / 2, sy = eb[1] + eb[3] / 2;
                        await Mouse("mouseMoved", sx, sy); await Mouse("mousePressed", sx, sy, 1);
                        for (var i = 1; i <= 14; i++) { await Mouse("mouseMoved", sx + 300.0 * i / 14, sy + 30.0 * i / 14, 1); await Task.Delay(16); }
                        await Mouse("mouseReleased", sx + 300, sy + 30);
                        await Task.Delay(150);
                        await Key("Enter", "Enter", 13, 0, "\r");   // "Place here ⏎"
                    }));
                    {
                        var after = await Box(".export");
                        var line = m.Read(new[] { "src/app/app.ts", "src/App.tsx", "src/App.vue", "src/App.svelte", "app/page.tsx", "index.html", "templates/index.html" }.FirstOrDefault(f => m.Read(f) != null) ?? "index.html") ?? "".Split('\n').FirstOrDefault(l => l.Contains("export\"")) ?? "";
                        infos.Add($"{kind} drag: from {x0:0},{y0:0} to {(after == null ? "none" : $"{after[0]:0},{after[1]:0}")} (wanted +300,+30); source: {line.Trim()}; status: {await Js("(document.getElementById('__cz_status')||{}).textContent||''")}; all: {await Js("JSON.stringify([...document.querySelectorAll('.export')].map(n => { const r = n.getBoundingClientRect(); return [Math.round(r.left), Math.round(r.top), n.className, n.dataset.czPending || '', n.dataset.czGone || '', n.getAttribute('style') || '', n.parentElement.tagName]; }))")}");
                    }
                    await Ready(".sub"); await Shaping();

                    // 6. "make the text green" in the canvas's chat (no model)
                    await Pick(".sub");
                    var subId = await Js("document.querySelector('.sub').dataset.czId || ''");
                    if (subId.Length == 0) { await Js("(() => { document.querySelector('.sub').dataset.czId = 'speedsub'; return 'ok'; })()"); subId = "speedsub"; }
                    var chat = (Window)Activator.CreateInstance(typeof(CanvasWindow).Assembly.GetType("Assist.CanvasChat")!, "Speed", "the subtitle")!;
                    results.Add(await Measure("chat: text green", "document.querySelector('.sub') ? (getComputedStyle(document.querySelector('.sub')).color === 'rgb(22, 163, 74)' ? 'ok' : 'no') : ''", async () =>
                    {
                        _ = (Task)M("MiniChat", chat, subId, null, null, "make the text green", new List<string>())!;
                        await Task.Delay(1);
                    }));
                    try { chat.Close(); } catch { }
                    await Ready(".card.site");

                    // 7. the agent's look (its tag), then its source 2.5 s later (as an agent's file edit comes)
                    var styles = new[] { "src/styles.css", "src/app.css", "src/index.css", "styles.css", "static/app.css", "app/app.css", "app/globals.css", "app.css", "assets/app.css" }.FirstOrDefault(f => m.Read(f) != null);
                    results.Add(await Measure("agent look + source", "document.querySelector('.card.site') ? (getComputedStyle(document.querySelector('.card.site')).borderTopColor === 'rgb(147, 51, 234)' ? 'ok' : 'no') : ''", async () =>
                    {
                        w.Bridge(".sites .card{border-color:#9333EA}");
                        _ = Task.Delay(2500).ContinueWith(_ => { if (styles != null) AgentWrite(m, styles, m.Read(styles)! + "\n.sites .card { border-color: #9333EA; }\n"); });
                        await Task.Delay(1);
                    }, 45));
                    if (styles == null) errors.Add(kind + ": no stylesheet found for the agent's source");
                }
                catch (Exception ex) { errors.Add($"{kind}: TEST ERROR {ex}"); }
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
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(TimeSpan.FromMinutes(12));
        try { File.Delete(stage); } catch { }
    }
}
