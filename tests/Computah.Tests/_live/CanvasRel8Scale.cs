using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 8: real-world pages at scale and speed.
///  A. a 430-element landing page: morph cost, state kept by a morph (scroll, focus + caret + typed value, selection, the
///     style panel), drag preview cost, a press-drag in a grid, bursts of saves out of a turn (one written in two chunks)
///     and inside a turn (an agent that saves 5 times).
///  B. a docs page: sticky header, sticky sidebar with its own scroll (80 links), 30 sections, a small script.
///  C. a dashboard: KPI tiles, a <canvas> chart drawn by the page's script, an SVG bar chart, a 60-row table, a filter
///     field, a clock on a timer.
///  D. an app page whose script re-renders a list on a 400 ms timer, keeps a counter, shows a toast.
///  E. CSS variables, a media query (3 columns → 1), a transformed (rotated, scaled) panel.
/// Synthetic DevTools input into an off-screen canvas. The stand-in agent is round 3's literal agent (run in the canvas).
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel8Scale
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness ----------

    sealed class Ctx
    {
        public required CanvasMouse M;
        public string Name = "";
        public string Mode = "literal";   // literal | nothing
        public int Delay = 300, Steps = 1;   // Steps > 1: the agent saves Steps-1 work-in-progress versions first (400 ms apart)
        public TaskCompletionSource? Gate;
        public int Busy, Shots;
        public string LastLook = "";
        public readonly List<string> Prompts = new(), Log = new(), Fails = new(), Hits = new();
        public void Note(string s) { lock (Log) { Log.Add(s); try { File.AppendAllText(Path.Combine(Dir, Name + ".live.txt"), s + "\n"); } catch { } } }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
    }

    static void Wire(Ctx c)
    {
        c.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (c.Prompts) { c.Prompts.Add($"[#{c.Prompts.Count + 1}] summary=\"{text}\"\n{ctx}"); n = c.Prompts.Count; }
            c.Note($"  [prompt #{n}] {text}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref c.Busy);
                try
                {
                    await Task.Delay(c.Delay);
                    if (c.Gate != null) await c.Gate.Task;
                    var src = File.ReadAllText(c.M.Path); var now = src;
                    if (c.Mode == "nothing") c.Note($"  [agent #{n}] does nothing");
                    else
                    {
                        var raw = await c.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
                        using var jd = JsonDocument.Parse(raw);
                        foreach (var x in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (c.Hits) c.Hits.Add($"#{n} {x.GetString()}");
                        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) c.Note($"  [agent #{n}] {l.GetString()}");
                        now = jd.RootElement.GetProperty("src").GetString()!;
                    }
                    for (int k = 1; k < c.Steps; k++)
                    {
                        File.WriteAllText(c.M.Path, src.Replace("</body>", $"<p data-t=\"wip\">working {k}</p>\n</body>"));
                        await Task.Delay(400);
                    }
                    if (now != src || c.Steps > 1) File.WriteAllText(c.M.Path, now);
                    await Task.Delay(250);
                    c.Note($"  [agent #{n} replies Done.]");
                    reply("Done.");
                }
                catch (Exception ex) { c.Note("AGENT ERROR " + ex.Message); try { reply("Couldn't do it."); } catch { } }
                finally { Interlocked.Decrement(ref c.Busy); }
            }
        };
    }

    static void Scenario(string name, string html, Func<Ctx, Task> act, int w = 1000, int h = 760)
    {
        try { File.Delete(Path.Combine(Dir, name + ".live.txt")); } catch { }
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        Ctx? c = null;
        CanvasMouse.Run(html, async m =>
        {
            c = new Ctx { M = m, Name = name };
            var cc = c;
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { cc.Fails.Add("UI ERROR: " + e.Exception.GetType().Name + ": " + e.Exception.Message); cc.Note("UI ERROR " + e.Exception); e.Handled = true; };
            Wire(c);
            await m.Js(WatchJs);
            try { await act(c); }
            catch (Exception ex) { c.Fails.Add("TEST ERROR " + ex.Message); c.Note("TEST ERROR " + ex); }
            for (int i = 0; i < 40 && Volatile.Read(ref c.Busy) > 0; i++) await Task.Delay(150);
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", c!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", c.Fails) +
            "\n\n----- what the literal agent found -----\n" + string.Join("\n", c.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", c.Prompts));
        Assert.True(c.Fails.Count == 0, name + ":\n" + string.Join("\n", c.Fails));
    }

    // ---------- what the page says ----------

    // timing of every morph, long tasks, the time the editor's mousemove/mouseup handlers take, parts removed from the page
    const string WatchJs = "(() => { if (window.__m8) return 'had'; const W = window.__m8 = { morphs: [], long: [], moves: [], ups: [], removed: [], said: [] };" +
        "const o = __czApi.morph; __czApi.morph = function (...a) { const t = performance.now(); const r = o.apply(this, a); W.morphs.push(Math.round(performance.now() - t)); return r; };" +
        "try { new PerformanceObserver(l => { for (const e of l.getEntries()) W.long.push(Math.round(e.duration)); }).observe({ type: 'longtask' }); } catch (e) {}" +
        "document.addEventListener('mousemove', e => { if (e.buttons === 1) W.moves.push(performance.now() - e.timeStamp); }, true);" +
        "document.addEventListener('mouseup', e => W.ups.push(performance.now() - e.timeStamp), true);" +
        "const say = s => { if (W.said[W.said.length - 1] !== s) W.said.push(s); };" +
        "new MutationObserver(ms => { for (const m of ms) { for (const a of m.removedNodes) if (a.nodeType === 1 && a.hasAttribute('data-t') && !a.closest?.('#__cz_layer')) W.removed.push(a.getAttribute('data-t'));" +
        "   for (const a of m.addedNodes) if (a.nodeType === 1 && /^__cz_(again|spotchip|place)$/.test(a.id)) say(a.id.slice(5) + ': ' + a.textContent);" +
        "   const st = m.target.nodeType === 1 && m.target.id === '__cz_status' ? m.target : m.target.parentElement && m.target.parentElement.id === '__cz_status' ? m.target.parentElement : null; if (st && st.textContent) say('status: ' + st.textContent);" +
        "   for (const a of m.addedNodes) if (a.nodeType === 1 && a.id === '__cz_status' && a.textContent) say('status: ' + a.textContent); } })" +
        ".observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static Task<string> Said(Ctx c) => c.M.Js("window.__m8 ? window.__m8.said.join(' ¦ ') : '(reloaded)'");
    static Task Reset(Ctx c) => c.M.Js("window.__m8 ? (window.__m8.morphs = [], window.__m8.long = [], window.__m8.moves = [], window.__m8.ups = [], window.__m8.removed = [], window.__m8.said = [], 'ok') : 'none'");
    static async Task<bool> Reloaded(Ctx c) => await c.M.Js("String(!window.__m8)") == "true";
    static async Task Rewatch(Ctx c) { for (int i = 0; i < 60 && await c.M.Js("typeof __czApi") != "object"; i++) await Task.Delay(100); await Task.Delay(300); await c.M.Js(WatchJs); }

    // the page parts (data-t) in order, with their first words: on screen and in the file
    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (!n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + [...n.textContent.trim().replace(/\\s+/g, ' ')].slice(0, 22).join('')))";
    static async Task<string[]> Screen(Ctx c) => JsonSerializer.Deserialize<string[]>(await c.M.Js($"JSON.stringify({Outline}(document))"))!;
    static async Task<string[]> FileView(Ctx c) => JsonSerializer.Deserialize<string[]>(await c.M.Js($"JSON.stringify({Outline}(new DOMParser().parseFromString({JsonSerializer.Serialize(File.ReadAllText(c.M.Path))}, 'text/html')))"))!;
    static async Task SameAsFile(Ctx c, string what, string? skip = null)
    {
        var s = await Screen(c); var f = await FileView(c);
        if (skip != null) { s = s.Where(x => !Regex.IsMatch(x, skip)).ToArray(); f = f.Where(x => !Regex.IsMatch(x, skip)).ToArray(); }
        int i = 0; while (i < s.Length && i < f.Length && s[i] == f[i]) i++;
        var ok = s.Length == f.Length && i == s.Length;
        c.Expect(ok, $"{what}: the screen shows the file ({s.Length} parts on screen, {f.Length} in the file{(ok ? "" : $"; first difference at #{i}: screen '{(i < s.Length ? s[i] : "-")}' file '{(i < f.Length ? f[i] : "-")}'")})");
    }
    static Task<string> Chips(Ctx c) => c.M.Js("['__cz_status', '__cz_again', '__cz_spotchip', '__cz_place'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Pending(Ctx c) => c.M.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> Sel(Ctx c) => c.M.Js("(() => { const s = [...document.querySelectorAll('.__cz_sel')]; return s.length ? s.map(n => n.getAttribute('data-t') || n.tagName.toLowerCase()).join(',') : 'none'; })()");
    static async Task<double> ScrollY(Ctx c) => double.Parse(await c.M.Js("String(Math.round(scrollY))"));
    static async Task<double[]> Nums(Ctx c, string js) { var s = await c.M.Js(js); return s.Split(',').Select(double.Parse).ToArray(); }
    // the part just placed (a move or an addition waiting), and what comes before it
    const string PreviewJs = "(() => { const n = document.querySelector('[data-cz-pending=move],[data-cz-pending=add]'); if (!n) return 'none'; let a = n.previousElementSibling; while (a && (a.classList.contains('__cz_gone') || a.classList.contains('__cz_ghost') || a.dataset.czPending === 'add')) a = a.previousElementSibling; return (n.getAttribute('data-t') || n.tagName) + ' after ' + (a ? a.getAttribute('data-t') || a.tagName : 'start') + (n.style.position === 'absolute' ? ' (pinned)' : ''); })()";
    static Task<string> FilePrev(Ctx c, string t) => c.M.Js($"(() => {{ const d = new DOMParser().parseFromString({JsonSerializer.Serialize(File.ReadAllText(c.M.Path))}, 'text/html'); const n = d.querySelector('[data-t=\"{t}\"]'); if (!n) return 'none'; const a = n.previousElementSibling; return '{t} after ' + (a ? a.getAttribute('data-t') || a.tagName : 'start') + (/position:\\s*absolute/.test(n.getAttribute('style') || '') ? ' (pinned)' : ''); }})()");

    static async Task Snap(Ctx c, string label)
    {
        c.Note($"[{label}] sel {await Sel(c)} · pending {await Pending(c)} · scrollY {await ScrollY(c)}\n   {await Chips(c)}\n   said: {await Said(c)}");
        await c.M.Shot($"{c.Name}-{label}");
    }

    static async Task Idle(Ctx c, int extra = 900)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 100; i++)
        {
            if (Volatile.Read(ref c.Busy) == 0 && await c.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    /// an agent's save outside any request (the agent working from the main chat): the time until the page shows it
    static async Task<long> Write(Ctx c, string text, string probe, int chunked = 0)
    {
        var sw = Stopwatch.StartNew();
        if (chunked > 0)
        {
            using (var fs = new FileStream(c.M.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                var b = Encoding.UTF8.GetBytes(text);
                fs.Write(b, 0, b.Length * 6 / 10); fs.Flush(true);
                await Task.Delay(chunked);
                fs.Write(b, b.Length * 6 / 10, b.Length - b.Length * 6 / 10); fs.Flush(true);
            }
        }
        else File.WriteAllText(c.M.Path, text);
        for (int i = 0; i < 150; i++) { try { if (await c.M.Js(probe) == "true") return sw.ElapsedMilliseconds; } catch { } await Task.Delay(20); }
        return -1;
    }
    static async Task<string> Morphs(Ctx c) => await c.M.Js("window.__m8 ? window.__m8.morphs.join(',') + ' ms; long tasks: ' + (window.__m8.long.join(',') || 'none') : '(reloaded)'");

    static async Task Style(Ctx c, string prop, string value)
    {
        var m = c.M;
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); if (i.select) i.select(); return 'ok'; }})()");
        await m.Type(value); await m.Key("Enter", vk: 13); await Task.Delay(150);
        await m.Key("Escape", vk: 27); await Task.Delay(120);
    }

    /// a press-drag with timing: each move's round trip (C#) and the editor's handler time (page)
    static async Task<string> TimedDrag(Ctx c, double x0, double y0, double x1, double y1, int steps = 24)
    {
        var m = c.M; var rt = new List<double>();
        await m.Js("window.__m8 && (window.__m8.moves = [], window.__m8.ups = [], window.__m8.long = [], 'ok')");
        await m.Move(x0, y0); await m.Down(x0, y0);
        for (int i = 1; i <= steps; i++)
        {
            var sw = Stopwatch.StartNew();
            await m.Move(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps, pressed: true);
            rt.Add(sw.Elapsed.TotalMilliseconds);
            if (i == steps / 2) { c.LastLook = await m.Js(LookJs); await m.Shot(c.Name + "-mid-drag-" + (++c.Shots)); }
            await Task.Delay(16);
        }
        await Task.Delay(100);
        var su = Stopwatch.StartNew(); await m.Up(x1, y1, "ctrl"); var up = su.Elapsed.TotalMilliseconds;
        await Task.Delay(150);
        var pg = await m.Js("window.__m8 ? (a => a.length ? Math.round(a.reduce((x, y) => x + y, 0) / a.length * 10) / 10 + ' avg / ' + Math.round(Math.max(...a)) + ' max [' + a.map(Math.round).join(' ') + ']' : '-')(window.__m8.moves) + '; drop handler ' + (window.__m8.ups.map(Math.round).join(',') || '-') + ' ms; long tasks ' + (window.__m8.long.join(',') || 'none') : '-'");
        return $"look of the lifted copy vs the part: {c.LastLook}; round trip {rt.Average():0.0} avg / {rt.Max():0} max ms, release {up:0} ms; in page: moves {pg}";
    }
    static async Task PressDrag(Ctx c, double x0, double y0, double x1, double y1, int steps = 12)
    {
        var m = c.M;
        await m.Move(x0, y0); await m.Down(x0, y0);
        for (int i = 1; i <= steps; i++) { await m.Move(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps, pressed: true); await Task.Delay(16); }
        await Task.Delay(100); await m.Up(x1, y1, "ctrl"); await Task.Delay(200);
    }
    const string LookJs = "(() => { const n = document.querySelector('#__cz_layer > [data-cz-of]'); const o = document.querySelector('.__cz_ghost'); if (!n || !o) return 'none'; const a = getComputedStyle(n), b = getComputedStyle(o); return ['font-size', 'padding-left', 'background-color', 'list-style-type', 'color', 'font-weight', 'transform'].filter(p => a.getPropertyValue(p) !== b.getPropertyValue(p)).map(p => p + ' ' + b.getPropertyValue(p) + ' -> ' + a.getPropertyValue(p)).join('; ') || 'same'; })()";
    static Task Undo(Ctx c) => c.M.Key("z", "ctrl", "KeyZ", 90);
    static double MaxMove(string timing) { var m = Regex.Match(timing, @"in page: moves [\d.]+ avg / (\d+) max"); return m.Success ? double.Parse(m.Groups[1].Value) : -1; }

    /// a sketch made and Ctrl+dragged so its top-left lands at (tx, ty) of the view: baked there
    static async Task<string> Bake(Ctx c, string id, string html, double tx, double ty, int w = 220, int h = 40)
    {
        var m = c.M; var sy0 = await ScrollY(c);
        var vw = double.Parse(await m.Js("String(innerWidth)"));
        m.W.Add(id, html, Math.Min(700, vw - w - 30), sy0 + 560, w, h, false);
        await Task.Delay(400);
        var b = await m.Box($"[data-cz-id={id}]");
        await m.Move(b.x + 8, b.y + 8); await m.Down(b.x + 8, b.y + 8, "ctrl");
        for (int i = 1; i <= 14; i++) { await m.Move(b.x + 8 + (tx - b.x) * i / 14, b.y + 8 + (ty - b.y) * i / 14, "ctrl", pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(250);
        var prev = await m.Js(PreviewJs);
        c.Note($"  [bake {id}] top-left to ({tx:0},{ty:0}); preview {prev}");
        return prev;
    }

    static readonly string Svg = "<img alt=\"product\" src=\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 40 30'%3E%3Crect width='40' height='30' rx='3' fill='%23c7d2fe'/%3E%3Ccircle cx='12' cy='12' r='5' fill='%236366f1'/%3E%3C/svg%3E\">";

    // =====================================================================================================================
    // A. a long landing page
    // =====================================================================================================================

    static string Landing()
    {
        var b = new StringBuilder();
        b.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Acme</title><style id=\"cz-styles\">*{box-sizing:border-box;margin:0;padding:0}\n" +
                 "body{font:15px/1.5 Segoe UI,sans-serif;color:#111;background:#fafafa}\n.nav{display:flex;align-items:center;gap:18px;padding:12px 32px;background:#fff;border-bottom:1px solid #eee}\n.nav nav{display:flex;gap:14px;flex:1}\n.nav a{color:#333;text-decoration:none;font-size:14px}\n" +
                 ".btn{display:inline-block;background:#4f46e5;color:#fff;border:0;border-radius:8px;padding:8px 14px;font:inherit;text-decoration:none}\n.ghost{background:#fff;color:#4f46e5;border:1px solid #4f46e5}\n" +
                 ".hero{display:grid;grid-template-columns:1fr 1fr;gap:32px;max-width:1100px;margin:0 auto;padding:56px 32px}\n.hero h1{font-size:40px;line-height:1.1;margin-bottom:12px}\n.hero img{width:100%;height:260px}\n.ctas{display:flex;gap:10px;margin-top:18px}\n" +
                 ".logos{display:flex;flex-wrap:wrap;gap:22px;justify-content:center;padding:18px;color:#888}\nsection>h2{text-align:center;font-size:28px;margin:40px 0 18px}\n" +
                 ".grid{display:grid;grid-template-columns:repeat(3,1fr);gap:16px;max-width:1100px;margin:0 auto;padding:0 32px}\n.card{background:#fff;border-radius:12px;padding:16px 18px;box-shadow:0 1px 3px rgba(0,0,0,.08)}\n.card h3{font-size:17px}\n.card p{font-size:13px;color:#555}\n" +
                 ".quotes{display:grid;grid-template-columns:repeat(3,1fr);gap:16px;max-width:1100px;margin:0 auto;padding:0 32px}\nblockquote{background:#fff;padding:14px;border-left:3px solid #4f46e5}\n" +
                 ".plans{display:flex;gap:16px;max-width:1100px;margin:0 auto;padding:0 32px}\n.plan{flex:1;background:#fff;border-radius:12px;padding:18px}\n.plan ul{margin:10px 0 14px 18px;font-size:13px}\n" +
                 ".faq-list{max-width:760px;margin:0 auto}\ndetails{background:#fff;margin:6px 0;padding:10px 14px;border-radius:8px}\n.news{text-align:center;padding:30px}\n.news form{display:inline-flex;gap:8px}\n.news input{padding:8px;width:260px}\n" +
                 "footer{display:grid;grid-template-columns:repeat(4,1fr);gap:16px;padding:40px 32px;background:#111;color:#ccc;margin-top:40px}\nfooter a{display:block;color:#aaa;font-size:13px;text-decoration:none}\n</style></head><body>\n");
        b.Append("<header class=\"nav\" data-t=\"nav\"><b class=\"logo\">Acme</b><nav>");
        for (int i = 1; i <= 8; i++) b.Append($"<a href=\"#s{i}\">Link {i}</a>");
        b.Append("</nav><button class=\"btn\">Sign up</button></header>\n");
        b.Append($"<section class=\"hero\" data-t=\"hero\"><div><h1 data-t=\"h1\">Ship faster with Acme</h1><p data-t=\"lead\">Everything your team needs to plan, build and ship, in one place.</p><div class=\"ctas\"><a class=\"btn\" href=\"#\">Start free</a><a class=\"btn ghost\" href=\"#\">Book a demo</a></div></div>{Svg}</section>\n");
        b.Append("<section class=\"logos\" data-t=\"logos\">"); for (int i = 1; i <= 12; i++) b.Append($"<span>Brand {i}</span>"); b.Append("</section>\n");
        b.Append("<section id=\"features\" data-t=\"features\"><h2>Features</h2><div class=\"grid\" data-t=\"grid\">\n");
        for (int i = 1; i <= 24; i++) b.Append($"<div class=\"card\" data-t=\"f{i}\"><h3>Feature {i}</h3><p>What feature {i} does for the team, in a short line or two of text.</p><a href=\"#\">Learn more</a></div>\n");
        b.Append("</div></section>\n<section data-t=\"quotes\"><h2>Loved by teams</h2><div class=\"quotes\">\n");
        for (int i = 1; i <= 9; i++) b.Append($"<blockquote data-t=\"q{i}x\"><p>Acme changed how we work, quote number {i}.</p><cite>Person {i}</cite></blockquote>\n");
        b.Append("</div></section>\n<section data-t=\"pricing\"><h2>Pricing</h2><div class=\"plans\">\n");
        foreach (var (p, i) in new[] { "Starter", "Team", "Business" }.Select((p, i) => (p, i)))
        {
            b.Append($"<div class=\"plan\" data-t=\"plan{i + 1}\"><h3>{p}</h3><p class=\"price\">${(i + 1) * 12}/mo</p><ul>");
            for (int k = 1; k <= 8; k++) b.Append($"<li>{p} perk {k}</li>");
            b.Append("</ul><button class=\"btn\">Choose</button></div>\n");
        }
        b.Append("</div></section>\n<section data-t=\"faq\"><h2>FAQ</h2><div class=\"faq-list\" data-t=\"faqlist\">\n");
        for (int i = 1; i <= 30; i++) b.Append($"<details data-t=\"q{i}\"><summary>Question number {i}?</summary><p>Answer {i}: a sentence or two that explains it.</p></details>\n");
        b.Append("</div></section>\n<section class=\"news\" data-t=\"news\"><h2 data-t=\"newsh\">Stay in the loop</h2><form onsubmit=\"return false\"><input id=\"email\" data-t=\"email\" type=\"text\" placeholder=\"you@example.com\"><button class=\"btn\">Subscribe</button></form></section>\n<footer data-t=\"footer\">");
        for (int col = 1; col <= 4; col++) { b.Append($"<div><b>Column {col}</b>"); for (int k = 1; k <= 10; k++) b.Append($"<a href=\"#\">Footer link {col}.{k}</a>"); b.Append("</div>"); }
        b.Append("</footer>\n</body></html>");
        return b.ToString();
    }

    [Fact]
    public void A_landing_page_at_scale()
    {
        if (!CanvasMouse.Live) return;
        Scenario("A-landing", Landing(), async c =>
        {
            var m = c.M;
            var count = await m.Js("String(document.body.querySelectorAll('*').length)");
            c.Note($"elements on the page: {count}");
            await m.Shot("A-landing-0-open");

            // 1. one-line save, far from the view: morph cost, write-to-screen time, scroll kept
            var t0 = File.ReadAllText(m.Path);
            await m.Js("scrollTo(0, 1400)"); await Task.Delay(300);
            var sy = await ScrollY(c);
            await Reset(c);
            var ms = await Write(c, t0.Replace("Answer 27: a sentence", "Answer 27: a better sentence"), "String(document.querySelector('[data-t=q27] p').textContent.includes('better'))");
            await Task.Delay(400);
            c.Note($"  one-line save: shown after {ms} ms; morphs {await Morphs(c)}");
            c.Expect(ms > 0 && ms < 600, $"a one-line save shows within 600 ms on a {count}-element page ({ms} ms)");
            var mm = await Nums(c, "String(Math.max(0, ...window.__m8.morphs))");
            c.Expect(mm[0] <= 50, $"a one-line morph takes at most 50 ms on the big page ({mm[0]} ms)");
            c.Expect(await ScrollY(c) == sy, $"the scroll stays where the user was ({sy} → {await ScrollY(c)})");
            c.Expect(await m.Js("String(window.__m8.removed.length)") == "0", "no page part is taken out and put back by a one-line save: " + await m.Js("window.__m8.removed.join(',')"));

            // 2. the user types in the newsletter field (Use mode) while the agent saves twice: one elsewhere, one on the field itself
            await m.Js("document.querySelector('[data-t=news]').scrollIntoView({block:'center'})"); await Task.Delay(200);
            await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200);
            var e = await m.Box("#email");
            await m.Click(e.x + 20, e.y + e.h / 2); await m.Type("ann@exam"); await Task.Delay(100);
            await m.Js("(() => { const i = document.getElementById('email'); i.setSelectionRange(3, 3); return 'ok'; })()");
            var t1 = File.ReadAllText(m.Path);
            await Write(c, t1.Replace("Stay in the loop", "Stay in the loop!"), "String(document.querySelector('[data-t=newsh]').textContent.endsWith('!'))");
            await Task.Delay(300);
            var st = await m.Js("(() => { const i = document.getElementById('email'); return (document.activeElement === i) + '|' + i.value + '|' + i.selectionStart; })()");
            c.Expect(st == "true|ann@exam|3", "a save next to the field the user is typing in keeps focus, the typed value and the caret (focused|value|caret): " + st);
            await m.Type("X");
            var t2 = File.ReadAllText(m.Path);
            await Write(c, t2.Replace("placeholder=\"you@example.com\"", "placeholder=\"Your work email\""), "String(document.getElementById('email').placeholder === 'Your work email')");
            await Task.Delay(300);
            st = await m.Js("(() => { const i = document.getElementById('email'); return (document.activeElement === i) + '|' + i.value + '|' + i.selectionStart; })()");
            c.Expect(st == "true|annX@exam|4", "a save that changes the field's own placeholder keeps focus, value and caret: " + st);
            await m.Shot("A-landing-2-typing-kept");
            await m.Js("document.activeElement.blur()");
            await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200);
            var mode = await m.Js("document.getElementById('__cz_mode').textContent");
            c.Note("   mode pill: " + mode);

            // 3. a card selected with its style panel open, the agent saves the card's own words: selection and panel stay
            await m.Js("document.querySelector('[data-t=f5]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            var f5 = await m.Box("[data-t=f5]");
            await m.Click(f5.x + f5.w - 8, f5.y + 6);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(300);
            var before = await Sel(c);
            var t3 = File.ReadAllText(m.Path);
            await Write(c, t3.Replace("What feature 5 does", "What feature five does"), "String(document.querySelector('[data-t=f5] p').textContent.includes('five'))");
            await Task.Delay(400);
            var after = await Sel(c);
            var insp = await m.Js("(() => { const n = document.getElementById('__cz_insp'); return n && n.isConnected && getComputedStyle(n).display !== 'none' ? 'open' : 'closed'; })()");
            c.Expect(before == "f5" && after == "f5" && insp == "open", $"the agent changing a selected card's words keeps it selected and its style panel open (selected {before} → {after}, panel {insp})");
            await m.Shot("A-landing-3-selected-kept");
            await m.Key("Escape", vk: 27); await m.Key("Escape", vk: 27);

            // 4. a press-drag of a card across the grid: preview cost and where it goes
            await m.Js("document.querySelector('[data-t=f2]').scrollIntoView({block:'start'})"); await Task.Delay(250);
            var f2 = await m.Box("[data-t=f2]"); var f8 = await m.Box("[data-t=f8]");
            // 4a. the card's centre let go in the 16 px gap under Feature 8 (grabbed by its top-right corner, as a hand does)
            var timing = await TimedDrag(c, f2.x + f2.w - 8, f2.y + 6, f8.x + f8.w / 2 + f2.w / 2 - 8, f8.y + f8.h + 8 + 6 - f2.h / 2);
            var prev = await m.Js(PreviewJs);
            var pw = await m.Js("(() => { const n = document.querySelector('[data-cz-pending=move]'); return n ? Math.round(n.getBoundingClientRect().width) + 'px wide (was ' + Math.round(document.querySelector('[data-t=f8]').getBoundingClientRect().width) + ')' : 'none'; })()");
            c.Note($"  drag f2, centre into the gap under f8: {timing}; preview {prev}, {pw}");
            await m.Shot("A-landing-4-gap-drop");
            c.Expect(!prev.Contains("pinned"), $"a card let go in the gap between two rows of a card grid takes a place in the grid, not pinned on top of the other cards: {prev}, {pw}");
            c.Note("   (the first lift of the session: " + MaxMove(timing) + " ms; measured, not asserted: the second lift takes < 16 ms)");
            await Undo(c); await Task.Delay(600);
            c.Note("  after Ctrl+Z: " + await Pending(c) + "; said " + await Said(c));
            // 4b. the card's centre let go on Feature 8's right half
            f2 = await m.Box("[data-t=f2]"); f8 = await m.Box("[data-t=f8]");
            timing = await TimedDrag(c, f2.x + f2.w - 8, f2.y + 6, f8.x + f8.w * 0.75 + f2.w / 2 - 8, f8.y + f8.h / 2 + 6 - f2.h / 2);
            prev = await m.Js(PreviewJs);
            c.Note($"  drag f2, centre on f8's right half: {timing}; preview {prev}");
            await m.Shot("A-landing-4-drag-preview");
            c.Expect(prev == "f2 after f8", "the card dropped on the right half of Feature 8 is previewed right after it: " + prev);
            await Idle(c);
            var fp = await FilePrev(c, "f2");
            c.Expect(fp == prev, $"the file puts it where the preview showed ({fp})");
            c.Expect((await Chips(c)).Contains("spotchip: -") && (await Chips(c)).Contains("again: -"), "no Keep my spot / Not as asked after a faithful agent: " + await Chips(c));
            await SameAsFile(c, "4 after the move", "^(apphead|clock|count|todos)=");
            await m.Shot("A-landing-4b-moved");

            // 5. a burst out of any turn: 5 saves in 2 s (each adds a question and rewrites the headline); one of them in two chunks
            await m.Js("document.querySelector('[data-t=q28]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            sy = await ScrollY(c);
            await Reset(c);
            var cur = File.ReadAllText(m.Path);
            var sw = Stopwatch.StartNew();
            for (int k = 1; k <= 5; k++)
            {
                cur = cur.Replace("</div></section>\n<section class=\"news\"", $"<details data-t=\"nq{k}\"><summary>New question {k}?</summary><p>New answer {k}.</p></details>\n</div></section>\n<section class=\"news\"")
                         .Replace(Regex.Match(cur, "<h1 data-t=\"h1\">[^<]*</h1>").Value, $"<h1 data-t=\"h1\">Ship faster with Acme, take {k}</h1>");
                if (k == 3)
                {
                    using var fs = new FileStream(m.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                    var bytes = Encoding.UTF8.GetBytes(cur);
                    fs.Write(bytes, 0, bytes.Length * 6 / 10); fs.Flush(true); await Task.Delay(120);
                    fs.Write(bytes, bytes.Length * 6 / 10, bytes.Length - bytes.Length * 6 / 10);
                }
                else File.WriteAllText(m.Path, cur);
                await Task.Delay(400);
            }
            await Task.Delay(1200);
            var morphs = await Morphs(c);
            var removed = await m.Js("window.__m8 ? window.__m8.removed.join(',') : '(reloaded)'");
            c.Note($"  burst of 5 saves: morphs {morphs}; parts removed meanwhile: {(removed == "" ? "none" : removed)}");
            await m.Shot("A-landing-5-burst");
            c.Expect(!await Reloaded(c), "a burst of plain saves never reloads the page");
            c.Expect(removed == "", "no page part disappears (flicker) during the burst, not even the footer while a save is half written: " + removed);
            c.Expect(await m.Js("String(document.querySelectorAll('[data-t^=nq]').length)") == "5" && await m.Js("document.querySelector('[data-t=h1]').textContent") == "Ship faster with Acme, take 5",
                "after the burst: 5 new questions (no duplicates) and the last headline: " + await m.Js("document.querySelectorAll('[data-t^=nq]').length + ' / ' + document.querySelector('[data-t=h1]').textContent"));
            c.Expect(Math.Abs(await ScrollY(c) - sy) <= 2, $"the burst doesn't move the user's view ({sy} → {await ScrollY(c)})");
            await SameAsFile(c, "5 after the burst");

            // 6. inside a turn: the user moves a card; the agent saves 4 work-in-progress versions then the result
            c.Steps = 5;
            await m.Js("document.querySelector('[data-t=f10]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            var f10 = await m.Box("[data-t=f10]"); var f12 = await m.Box("[data-t=f12]");
            await PressDrag(c, f10.x + f10.w - 8, f10.y + 6, f12.x + f12.w * 0.75 + f10.w / 2 - 8, f12.y + f12.h / 2 + 6 - f10.h / 2);
            prev = await m.Js(PreviewJs);
            await Reset(c);
            await Idle(c, 1200);
            c.Steps = 1;
            fp = await FilePrev(c, "f10");
            var wip = await m.Js("String(window.__m8 ? window.__m8.removed.filter(x => x === 'wip').length : -1)");
            c.Note($"  move inside a 5-save turn: preview {prev}, file {fp}; morphs {await Morphs(c)}; 'working' paragraph shown and removed: {wip}");
            c.Expect(fp == prev && prev == "f10 after f12", $"the move survives an agent that saves 5 times: preview {prev}, file {fp}");
            c.Expect((await Chips(c)).Contains("spotchip: -") && (await Chips(c)).Contains("again: -"), "no false Keep my spot / Not as asked after a 5-save turn: " + await Chips(c));
            c.Expect(await m.Js("String(document.querySelectorAll('[data-t=wip]').length)") == "0", "no work-in-progress leftover on screen");
            await SameAsFile(c, "6 after the 5-save turn");
            await m.Shot("A-landing-6-after-turn");
        });
    }

    // =====================================================================================================================
    // B. a docs page: sticky header, sticky sidebar with its own scroll
    // =====================================================================================================================

    static string Docs()
    {
        var b = new StringBuilder();
        b.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Docs</title><style id=\"cz-styles\">*{box-sizing:border-box;margin:0;padding:0}\n" +
                 "body{font:15px/1.6 Segoe UI,sans-serif;color:#1f2937}\n.top{position:sticky;top:0;z-index:10;height:56px;display:flex;align-items:center;gap:16px;padding:0 24px;background:#0f172a;color:#fff}\n.top h1{font-size:18px}\n.top a{color:#cbd5e1;font-size:14px;text-decoration:none}\n" +
                 ".layout{display:grid;grid-template-columns:240px 1fr;max-width:1200px;margin:0 auto}\n.side{position:sticky;top:56px;height:calc(100vh - 56px);overflow:auto;border-right:1px solid #e5e7eb;padding:12px 0}\n.side ul{list-style:none}\n.side li{padding:3px 18px;font-size:13px}\n.side li.on{background:#eef2ff}\n.side a{color:#374151;text-decoration:none}\n" +
                 "main{padding:24px 40px;min-width:0}\nmain section{margin-bottom:28px}\nmain h2{font-size:22px;margin:8px 0}\nmain p{margin:6px 0}\npre{background:#f3f4f6;padding:10px;border-radius:6px;font-size:12px;overflow:auto}\n.nb{background:#fef3c7;padding:8px 12px;border-radius:6px}\n</style></head><body>\n");
        b.Append("<header class=\"top\" data-t=\"top\"><h1 data-t=\"brand\">DocsSite</h1><a href=\"#\">Guides</a><a href=\"#\">API</a><a href=\"#\">Blog</a></header>\n<div class=\"layout\" data-t=\"layout\">\n<aside class=\"side\" data-t=\"side\"><ul data-t=\"toc\">\n");
        for (int i = 1; i <= 80; i++) b.Append($"<li data-t=\"s{i}\"><a href=\"#sec{(i - 1) % 30 + 1}\">Topic {i}</a></li>\n");
        b.Append("</ul></aside>\n<main data-t=\"main\">\n");
        for (int i = 1; i <= 30; i++) b.Append($"<section id=\"sec{i}\" data-t=\"sec{i}\"><h2 data-t=\"h{i}\">Section {i}</h2><p data-t=\"p{i}a\">The first paragraph of section {i} explains the idea in plain words, long enough to wrap onto a second line in the column.</p><p data-t=\"p{i}b\">The second paragraph of section {i} gives the details.</p><pre data-t=\"c{i}\">const x{i} = await api.get('/items/{i}');</pre></section>\n");
        b.Append("</main>\n</div>\n<script>\naddEventListener('scroll', () => { const y = scrollY; document.querySelectorAll('.side li').forEach((li, i) => li.classList.toggle('on', i === Math.min(79, Math.floor(y / 300)))); });\n</script>\n</body></html>");
        return b.ToString();
    }

    [Fact]
    public void B_docs_sticky_and_inner_scroll()
    {
        if (!CanvasMouse.Live) return;
        Scenario("B-docs", Docs(), async c =>
        {
            var m = c.M;
            var mode = await m.Js("document.getElementById('__cz_mode').textContent");
            c.Note("mode: " + mode + "; elements " + await m.Js("String(document.body.querySelectorAll('*').length)"));
            // 1. scrolled far down: a click on the sticky header's title selects the title (not the content under it)
            await m.Js("scrollTo(0, 3000)"); await Task.Delay(300);
            var br = await m.Box("[data-t=brand]");
            await m.Click(br.x + 10, br.y + br.h / 2);
            c.Expect(await Sel(c) == "brand", "a click on the sticky header's title selects the title: " + await Sel(c));
            await m.Shot("B-docs-1-sticky-click");
            await m.Key("Escape", vk: 27);

            // 2. the sidebar scrolled on its own; a link row dragged 3 rows down inside it
            await m.Js("document.querySelector('.side').scrollTop = 900"); await Task.Delay(200);
            var sideTop = await m.Js("String(document.querySelector('.side').scrollTop)");
            var s40 = await m.Box("[data-t=s40]"); var s43 = await m.Box("[data-t=s43]");
            c.Note($"  sidebar scrollTop {sideTop}; s40 at {s40.y:0}, s43 at {s43.y:0}");
            var timing = await TimedDrag(c, s40.x + s40.w - 20, s40.y + s40.h / 2, s40.x + s40.w - 20, s43.y + s43.h * 0.85, 16);
            var prev = await m.Js(PreviewJs);
            c.Note($"  drag s40 to s43's lower half: {timing}; preview {prev}");
            await m.Shot("B-docs-2-sidebar-drag");
            c.Expect(c.LastLook == "same", "while dragged, the sidebar row looks as it does in the page (its style comes from `.side li`): " + c.LastLook);
            c.Expect(prev == "s40 after s43", "the sidebar row dropped on Topic 43's lower half is previewed right after it: " + prev);
            await Idle(c);
            var fp = await FilePrev(c, "s40");
            c.Expect(fp == prev, "the file puts it where the preview showed: " + fp);
            var side2 = await m.Js("String(document.querySelector('.side').scrollTop)");
            c.Expect(Math.Abs(double.Parse(side2) - double.Parse(sideTop)) <= 2 && await ScrollY(c) == 3000, $"the sidebar's own scroll and the page's scroll stay through the turn (sidebar {sideTop} → {side2}, page 3000 → {await ScrollY(c)})");
            c.Expect((await Chips(c)).Contains("spotchip: -"), "no Keep my spot: " + await Chips(c));
            await SameAsFile(c, "2 after the sidebar move");

            // 3. a sketch baked between two paragraphs while the page is scrolled under the sticky header
            var pa = await m.Box("[data-t=p12a]"); var pb = await m.Box("[data-t=p12b]");
            if (pa.y < 80 || pb.y > 700) { await m.Js("document.querySelector('[data-t=p12a]').scrollIntoView({block:'center'})"); await Task.Delay(250); pa = await m.Box("[data-t=p12a]"); pb = await m.Box("[data-t=p12b]"); }
            prev = await Bake(c, "nb1", "<p class=\"nb\" data-t=\"nb1\">Note: this needs an API key.</p>", pa.x + 10, (pa.y + pa.h + pb.y) / 2 - 18, 300, 36);
            await m.Shot("B-docs-3-bake-preview");
            c.Expect(prev == "nb1 after p12a", "a note dropped between the two paragraphs of section 12 is previewed there: " + prev);
            await Idle(c);
            fp = await FilePrev(c, "nb1");
            c.Expect(fp == "nb1 after p12a", "the file has it there: " + fp);
            c.Expect((await Chips(c)).Contains("spotchip: -"), "no Keep my spot: " + await Chips(c));

            // 4. a drop right under the sticky header (where the header covers the content): it goes where the user sees it
            var sy = await ScrollY(c);
            var top = await m.Box("[data-t=top]");
            var under = await m.Js($"(() => {{ const n = document.elementsFromPoint(500, {top.h + 30}).find(x => x.closest('main')); return n ? (n.closest('[data-t]') || n).getAttribute('data-t') : 'none'; }})()");
            prev = await Bake(c, "nb2", "<p class=\"nb\" data-t=\"nb2\">Under the header</p>", 420, top.h + 14, 260, 34);
            c.Note($"  dropped just under the header (content there: {under}); preview {prev}");
            await m.Shot("B-docs-4-under-header");
            var nb2 = await m.Js("(() => { const n = document.querySelector('[data-t=nb2]'); if (!n) return 'none'; const r = n.getBoundingClientRect(); return Math.round(r.top) + ''; })()");
            c.Expect(nb2 != "none" && double.Parse(nb2) >= top.h - 4 && double.Parse(nb2) < top.h + 160, $"the preview of a note dropped just under the sticky header is in view under it (top {nb2}, header bottom {top.h})");
            await Idle(c);
            c.Expect(await ScrollY(c) == sy, $"the page didn't jump ({sy} → {await ScrollY(c)})");
            await SameAsFile(c, "4 after the drop under the header");

            // 5. the agent changes the page's script (a reload): the page's scroll and the sidebar's own scroll come back
            await m.Js("document.querySelector('.side').scrollTop = 700"); await Task.Delay(200);
            sy = await ScrollY(c);
            var t = File.ReadAllText(m.Path);
            File.WriteAllText(m.Path, t.Replace("Math.floor(y / 300)", "Math.floor(y / 320)"));
            await Task.Delay(2500); await Rewatch(c);
            var side5 = await m.Js("String(document.querySelector('.side').scrollTop)");
            c.Note($"  after the script change: page {await ScrollY(c)}, sidebar {side5}");
            await m.Shot("B-docs-5-after-reload");
            c.Expect(Math.Abs(await ScrollY(c) - sy) <= 2, $"the page's scroll comes back after a script change ({sy} → {await ScrollY(c)})");
            c.Expect(Math.Abs(double.Parse(side5) - 700) <= 2, $"the sidebar's own scroll comes back after a script change (700 → {side5}): the user's place in a long table of contents is lost");
        });
    }

    // =====================================================================================================================
    // C. a dashboard: canvas chart, SVG chart, big table, filter field, clock
    // =====================================================================================================================

    static string Dash()
    {
        var b = new StringBuilder();
        b.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Dash</title><style id=\"cz-styles\">*{box-sizing:border-box;margin:0;padding:0}\n" +
                 "body{font:14px/1.5 Segoe UI,sans-serif;background:#f1f5f9;color:#0f172a;padding:18px}\n.top{display:flex;gap:14px;align-items:center;margin-bottom:14px}\n.top h1{font-size:20px;flex:1}\n#filter{padding:6px 8px;width:200px}\n" +
                 ".kpis{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-bottom:14px}\n.kpi{background:#fff;border-radius:10px;padding:12px}\n.kpi b{display:block;font-size:22px}\n" +
                 ".charts{display:grid;grid-template-columns:1fr 1fr;gap:12px;margin-bottom:14px}\n.panel{background:#fff;border-radius:10px;padding:12px}\n.panel h3{font-size:14px;margin-bottom:6px}\n" +
                 "table{width:100%;border-collapse:collapse;background:#fff}\nth,td{text-align:left;padding:5px 10px;border-bottom:1px solid #e2e8f0;font-size:13px}\n</style></head><body>\n");
        b.Append("<header class=\"top\" data-t=\"top\"><h1 data-t=\"title\">Sales dashboard</h1><input id=\"filter\" data-t=\"filter\" placeholder=\"Filter rows\"><span id=\"clock\" data-t=\"clock\">--</span></header>\n<section class=\"kpis\" data-t=\"kpis\">");
        string[] labs = { "Revenue", "Deals", "Win rate", "Pipeline" }, vals = { "$12,400", "38", "41%", "$88,000" };
        for (int i = 0; i < 4; i++) b.Append($"<div class=\"kpi\" data-t=\"k{i + 1}\"><span>{labs[i]}</span><b data-t=\"k{i + 1}v\">{vals[i]}</b></div>");
        b.Append("</section>\n<section class=\"charts\" data-t=\"charts\"><div class=\"panel\" data-t=\"pTrend\"><h3>Trend</h3><canvas id=\"chart\" data-t=\"canvas\" width=\"440\" height=\"180\"></canvas></div><div class=\"panel\" data-t=\"pBars\"><h3>By month</h3><svg id=\"bars\" data-t=\"svg\" width=\"440\" height=\"180\" viewBox=\"0 0 440 180\">");
        for (int i = 0; i < 12; i++) b.Append($"<rect data-t=\"bar{i + 1}\" x=\"{10 + i * 36}\" y=\"{180 - (40 + i * 9 % 120)}\" width=\"26\" height=\"{40 + i * 9 % 120}\" fill=\"#6366f1\"></rect>");
        b.Append("</svg></div></section>\n<table data-t=\"table\"><thead><tr><th>Region</th><th>Rep</th><th>Deals</th><th>Revenue</th><th>Status</th></tr></thead><tbody data-t=\"tbody\">\n");
        string[] reg = { "North", "South", "East", "West" };
        for (int i = 1; i <= 60; i++) b.Append($"<tr data-t=\"r{i}\"><td>{reg[i % 4]}</td><td>Rep {i}</td><td>{i % 7 + 1}</td><td data-t=\"r{i}rev\">${i * 130:N0}</td><td>{(i % 3 == 0 ? "Won" : "Open")}</td></tr>\n");
        b.Append("</tbody></table>\n<script>\nwindow.dash = { ticks: 0 };\n" +
                 "function draw() { const c = document.getElementById('chart'), g = c.getContext('2d'); g.clearRect(0, 0, c.width, c.height); g.strokeStyle = '#0ea5e9'; g.lineWidth = 3; g.beginPath(); for (let i = 0; i < 12; i++) g.lineTo(10 + i * 38, 160 - Math.sin(i / 2) * 60 - i * 5); g.stroke(); }\n" +
                 "draw();\nsetInterval(() => { dash.ticks++; document.getElementById('clock').textContent = 'live ' + dash.ticks; }, 500);\n" +
                 "document.getElementById('filter').addEventListener('input', e => { const q = e.target.value.toLowerCase(); document.querySelectorAll('tbody tr').forEach(r => r.style.display = r.textContent.toLowerCase().includes(q) ? '' : 'none'); });\n" +
                 "</script>\n</body></html>");
        return b.ToString();
    }

    const string InkJs = "(() => { const c = document.getElementById('chart'); if (!c) return '0'; const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data; let n = 0; for (let i = 3; i < d.length; i += 4) if (d[i] > 0) n++; return String(n); })()";
    const string ShownRows = "String([...document.querySelectorAll('tbody tr')].filter(r => getComputedStyle(r).display !== 'none' && !r.classList.contains('__cz_gone')).length)";

    [Fact]
    public void C_dashboard_charts_and_table()
    {
        if (!CanvasMouse.Live) return;
        Scenario("C-dash", Dash(), async c =>
        {
            var m = c.M;
            c.Note("mode: " + await m.Js("document.getElementById('__cz_mode').textContent") + "; elements " + await m.Js("String(document.body.querySelectorAll('*').length)"));
            // 1. the user filters the table (Use mode)
            var f = await m.Box("#filter");
            await m.Click(f.x + 30, f.y + f.h / 2); await m.Type("rep 1"); await Task.Delay(200);
            var rows = await m.Js(ShownRows); var ink = await m.Js(InkJs);
            c.Note($"  filtered: {rows} rows shown; chart ink {ink} px");
            await m.Shot("C-dash-1-filtered");

            // 2. the agent changes a KPI value: no reload, the filter, the chart and the clock carry on
            var t = File.ReadAllText(m.Path);
            await Reset(c);
            var ms = await Write(c, t.Replace("$12,400", "$12,950"), "String(document.querySelector('[data-t=k1v]').textContent === '$12,950')");
            await Task.Delay(700);
            c.Note($"  KPI save shown after {ms} ms; morphs {await Morphs(c)}");
            c.Expect(!await Reloaded(c), "a KPI change doesn't reload the dashboard");
            c.Expect(await m.Js("document.getElementById('filter').value") == "rep 1" && await m.Js(ShownRows) == rows, $"the filter text and the filtered rows stay ({rows} → {await m.Js(ShownRows)})");
            c.Expect(await m.Js(InkJs) == ink, $"the chart the script drew stays drawn ({ink} → {await m.Js(InkJs)} px)");
            c.Expect(await m.Js("document.activeElement && document.activeElement.id") == "filter", "the filter field keeps focus");

            // 3. the agent removes a table row the user can't even see: is the dashboard reloaded (filter and focus lost)?
            t = File.ReadAllText(m.Path);
            var row60 = Regex.Match(t, "<tr data-t=\"r60\">.*?</tr>\n").Value;
            await Reset(c);
            File.WriteAllText(m.Path, t.Replace(row60, ""));
            await Task.Delay(1800);
            var reloaded = await Reloaded(c);
            if (reloaded) await Rewatch(c);
            var fv = await m.Js("document.getElementById('filter').value");
            c.Note($"  after removing row 60: reloaded {reloaded}; filter '{fv}', rows shown {await m.Js(ShownRows)}");
            await m.Shot("C-dash-3-row-removed");
            c.Expect(!reloaded && fv == "rep 1", $"the agent removing one table row keeps the dashboard as the user had it (reloaded: {reloaded}; filter '{fv}', was 'rep 1')");
            if (fv != "rep 1") { var f2 = await m.Box("#filter"); await m.Click(f2.x + 30, f2.y + f2.h / 2); await m.Js("(() => { const i = document.getElementById('filter'); i.value = ''; return 'ok'; })()"); await m.Type("rep 1"); await Task.Delay(200); }
            await m.Js("document.activeElement.blur()");

            // 4. Shape mode: a bar of the SVG chart and the canvas chart can be selected on their own
            if (!(await m.Js("document.getElementById('__cz_mode').textContent")).Contains("Shap")) { await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200); }
            var bar = await m.Box("[data-t=bar6]");
            await m.Click(bar.x + bar.w / 2, bar.y + bar.h - 6);
            var sBar = await Sel(c);
            await m.Shot("C-dash-4-bar-clicked");
            var cv = await m.Box("[data-t=canvas]");
            await m.Click(cv.x + cv.w / 2, cv.y + cv.h / 2);
            var sCanvas = await Sel(c);
            await m.Shot("C-dash-4b-canvas-clicked");
            c.Expect(sBar == "bar6" || sBar == "svg", "a click on a bar of the SVG chart selects the bar (or the chart), not the whole panel: " + sBar);
            c.Expect(sCanvas == "canvas", "a click on the canvas chart selects the chart, not the whole panel: " + sCanvas);
            await m.Key("Escape", vk: 27);

            // 5. a cell deep in the table styled: the request lands on that very cell
            await m.Js("document.querySelector('[data-t=r37]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            var shown37 = await m.Js("String(getComputedStyle(document.querySelector('[data-t=r37]')).display !== 'none')");
            if (shown37 != "true") { await m.Js("document.querySelectorAll('tbody tr').forEach(r => r.style.display = '')"); await m.Js("document.querySelector('[data-t=r37]').scrollIntoView({block:'center'})"); await Task.Delay(250); }
            var cell = await m.Box("[data-t=r37rev]");
            await m.Click(cell.x + cell.w - 6, cell.y + cell.h / 2);
            c.Note("  selected: " + await Sel(c));
            await Style(c, "font-size", "18");
            await Idle(c);
            var w37 = await m.Js($"(() => {{ const d = new DOMParser().parseFromString({JsonSerializer.Serialize(File.ReadAllText(m.Path))}, 'text/html'); return [...d.querySelectorAll('td[style*=font-size]')].map(n => n.getAttribute('data-t') || n.parentElement.getAttribute('data-t') + ':' + n.textContent).join(',') || 'none'; }})()");
            c.Expect(w37 == "r37rev", "the bold cell in the file is row 37's revenue cell: " + w37);
            c.Expect((await Chips(c)).Contains("again: -"), "no Not as asked: " + await Chips(c));
            await m.Shot("C-dash-5-cell-bold");

            // 6. a burst of 5 saves in 2 s: KPI and a new row each time
            var reloads = 0;
            var cur = File.ReadAllText(m.Path);
            await Reset(c);
            for (int k = 1; k <= 5; k++)
            {
                cur = Regex.Replace(cur, "<b data-t=\"k2v\">[^<]*</b>", $"<b data-t=\"k2v\">{38 + k}</b>").Replace("</tbody>", $"<tr data-t=\"nr{k}\"><td>North</td><td>New rep {k}</td><td>1</td><td>$100</td><td>Open</td></tr>\n</tbody>");
                File.WriteAllText(m.Path, cur);
                await Task.Delay(400);
                if (await Reloaded(c)) { reloads++; await Rewatch(c); }
            }
            await Task.Delay(1200);
            if (await Reloaded(c)) { reloads++; await Rewatch(c); }
            c.Note($"  burst: reloads {reloads}; morphs {await Morphs(c)}");
            c.Expect(reloads == 0, "5 saves that only add rows and change a number never reload the dashboard: " + reloads);
            c.Expect(await m.Js("String(document.querySelectorAll('[data-t^=nr]').length)") == "5" && await m.Js("document.querySelector('[data-t=k2v]').textContent") == "43", "5 new rows, no duplicates, the last KPI value");
            await SameAsFile(c, "6 after the burst", "^(top|clock)=");
            await m.Shot("C-dash-6-burst");
        }, 1100, 800);
    }

    // =====================================================================================================================
    // D. an app whose script re-renders on a timer
    // =====================================================================================================================

    const string App = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Board</title><style id=\"cz-styles\">*{box-sizing:border-box;margin:0;padding:0}\n" +
        "body{font:15px/1.5 Segoe UI,sans-serif;background:#f8fafc;color:#0f172a}\nheader{display:flex;gap:12px;align-items:center;padding:12px 24px;background:#fff;border-bottom:1px solid #e2e8f0}\nheader h1{font-size:20px;flex:1}\n" +
        "main{display:grid;grid-template-columns:1fr 280px;gap:20px;max-width:960px;margin:20px auto;padding:0 20px}\n#todos{list-style:none}\n.todo{background:#fff;margin:6px 0;padding:10px 14px;border-radius:8px}\naside{background:#fff;padding:14px;border-radius:10px}\naside p{margin:8px 0}\n" +
        ".toast{position:fixed;right:20px;bottom:20px;background:#111;color:#fff;padding:10px 16px;border-radius:8px}\n</style></head><body>\n" +
        "<header data-t=\"apphead\"><h1 data-t=\"title\">Team board</h1><span id=\"clock\" data-t=\"clock\">--</span><button id=\"inc\" data-t=\"inc\">Add one</button><b id=\"count\" data-t=\"count\">0</b></header>\n" +
        "<main data-t=\"main\"><section data-t=\"board\"><p data-t=\"intro\">What the team is doing this week.</p><ul id=\"todos\" data-t=\"todos\"><li>Loading…</li></ul></section>\n" +
        "<aside data-t=\"notes\"><h2 data-t=\"notesh\">Notes</h2><p data-t=\"note1\">First note about the sprint.</p><p data-t=\"note2\">Second note about the release.</p><p data-t=\"note3\">Third note.</p></aside></main>\n" +
        "<script>\nwindow.app = { n: 0, ticks: 0, items: ['Write spec', 'Review PR', 'Ship beta', 'Plan sprint'] };\n" +
        "function render() { document.getElementById('todos').innerHTML = app.items.map((t, i) => '<li class=\"todo\" data-i=\"' + i + '\">' + t + ' <small>' + app.ticks + '</small></li>').join(''); document.getElementById('count').textContent = app.n; document.getElementById('clock').textContent = 'tick ' + app.ticks; }\n" +
        "setInterval(() => { app.ticks++; render(); }, 400);\ndocument.getElementById('inc').onclick = () => { app.n++; render(); };\n" +
        "window.toast = msg => { const d = document.createElement('div'); d.className = 'toast'; d.textContent = msg; document.body.appendChild(d); };\nrender();\n</script>\n</body></html>";

    [Fact]
    public void D_app_rerendering_on_a_timer()
    {
        if (!CanvasMouse.Live) return;
        Scenario("D-app", App, async c =>
        {
            var m = c.M;
            c.Note("mode: " + await m.Js("document.getElementById('__cz_mode').textContent"));
            // 1. the user uses the app: the counter at 3
            var inc = await m.Box("#inc");
            for (int i = 0; i < 3; i++) await m.Click(inc.x + inc.w / 2, inc.y + inc.h / 2);
            c.Note("  app.n = " + await m.Js("String(app.n)"));
            // the agent changes the title
            var t = File.ReadAllText(m.Path);
            await Reset(c);
            var ms = await Write(c, t.Replace("Team board</h1>", "Team board (beta)</h1>"), "String(document.querySelector('[data-t=title]').textContent.includes('beta'))");
            await Task.Delay(600);
            c.Note($"  title save shown after {ms} ms; morphs {await Morphs(c)}");
            c.Expect(!await Reloaded(c) && await m.Js("String(app.n)") == "3", "the agent changing the title keeps the app running as it was (counter 3): reloaded " + await Reloaded(c));
            c.Expect(await m.Js("String(document.querySelectorAll('#todos .todo').length)") == "4", "the list the script draws is still the script's (not the file's 'Loading…')");

            // 2. the app shows a toast (its own element on the body); the agent changes a note: the toast and the state stay
            if (await Reloaded(c)) await Rewatch(c);
            await m.Js("toast('Saved 3 items')"); await Task.Delay(100);
            t = File.ReadAllText(m.Path);
            await Reset(c);
            await Write(c, t.Replace("First note about the sprint.", "First note about the sprint, updated."), "String(document.querySelector('[data-t=note1]') && document.querySelector('[data-t=note1]').textContent.includes('updated'))");
            await Task.Delay(1500);
            var rl = await Reloaded(c);
            var toast = rl ? "(reloaded)" : await m.Js("String(document.querySelectorAll('.toast').length)");
            var n = await m.Js("String(window.app && app.n)");
            c.Note($"  after a note change with the app's toast up: reloaded {rl}, toasts {toast}, counter {n}");
            await m.Shot("D-app-2-toast");
            c.Expect(!rl && n == "3", $"the agent changing a note while the app shows its own toast keeps the app's state (reloaded {rl}, counter {n}, was 3)");
            c.Expect(toast == "1", "the app's own toast (made by its script, not in the file) stays: " + toast);
            if (rl) { await Rewatch(c); inc = await m.Box("#inc"); for (int i = 0; i < 3; i++) await m.Click(inc.x + inc.w / 2, inc.y + inc.h / 2); }

            // 3. a burst of 5 saves in 2 s on a note: no reload, the state stays, the last text shows
            var cur = File.ReadAllText(m.Path);
            await Reset(c);
            int reloads = 0;
            for (int k = 1; k <= 5; k++)
            {
                cur = Regex.Replace(cur, "<p data-t=\"note2\">[^<]*</p>", $"<p data-t=\"note2\">Second note, draft {k}.</p>");
                File.WriteAllText(m.Path, cur); await Task.Delay(400);
                if (await Reloaded(c)) { reloads++; await Rewatch(c); }
            }
            await Task.Delay(1000);
            c.Note($"  burst on note2: reloads {reloads}; morphs {await Morphs(c)}");
            c.Expect(reloads == 0 && await m.Js("String(app.n)") == "3" && await m.Js("document.querySelector('[data-t=note2]').textContent") == "Second note, draft 5.", "a burst of 5 saves keeps the app (no reload, counter 3) and ends on the last text: reloads " + reloads + ", counter " + await m.Js("String(app.n)"));

            // 4. Shape mode: a static note dragged below the next one while the list re-renders every 400 ms
            if (!(await m.Js("document.getElementById('__cz_mode').textContent")).Contains("Shap")) { await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(200); }
            var n1 = await m.Box("[data-t=note1]"); var n2 = await m.Box("[data-t=note2]");
            var timing = await TimedDrag(c, n1.x + n1.w - 10, n1.y + n1.h / 2, n2.x + n2.w - 10, n2.y + n2.h * 0.85, 16);
            var prev = await m.Js(PreviewJs);
            c.Note($"  drag note1 below note2: {timing}; preview {prev}");
            await Task.Delay(900);   // two re-renders of the list
            var prev2 = await m.Js(PreviewJs);
            c.Expect(prev == "note1 after note2" && prev2 == prev, $"the preview is right and stays while the app re-renders ({prev} → {prev2})");
            await Idle(c);
            c.Expect(await FilePrev(c, "note1") == "note1 after note2", "the file has the note moved: " + await FilePrev(c, "note1"));
            c.Expect(await m.Js("String(window.app && app.n)") == "3", "the move's turn keeps the app's state: counter " + await m.Js("String(window.app && app.n)"));
            await SameAsFile(c, "4 after the move", "^(apphead|clock|count|todos)=");

            // 5. a todo the script redraws every 400 ms: styled; what does the user see and what is asked?
            var td = await m.Box("#todos .todo:nth-child(2)");
            await m.Move(td.x + td.w - 10, td.y + td.h / 2); await m.Down(td.x + td.w - 10, td.y + td.h / 2);
            var selDown = await Sel(c);
            await m.Up(td.x + td.w - 10, td.y + td.h / 2);
            var sel0 = await Sel(c);
            c.Note($"  at the press: {selDown} (the element under the pointer: {await m.Js($"(() => {{ const n = document.elementFromPoint({td.x + td.w - 10}, {td.y + td.h / 2}); return n ? n.tagName + '.' + n.className : 'none'; }})()")})"); await Task.Delay(500); var sel = await Sel(c);
            c.Note($"  todo clicked: selected {sel0}, 500 ms later (after a redraw) {sel}");
            await Clear(c);
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            c.Note("  panel after S: " + await m.Js("(() => { const n = document.getElementById('__cz_insp'); return n && n.isConnected && getComputedStyle(n).display !== 'none' ? 'open' : 'closed'; })()"));
            await m.Js("(() => { const n = document.getElementById('__cz_insp'); const i = n && n.shadowRoot.querySelector('[data-prop=\"color\"]'); if (!i) return 'no panel'; i.value = '#dc2626'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; })()");
            await Task.Delay(150); await m.Key("Escape", vk: 27); await Task.Delay(120);
            await Task.Delay(300);
            var shown = await m.Js("String(getComputedStyle(document.querySelector('#todos .todo:nth-child(2)')).color)");
            await m.Shot("D-app-5-styled-redrawn");
            await Idle(c);
            var said = await Said(c);
            var prompt = c.Prompts.LastOrDefault() ?? "";
            c.Note($"  selected {sel}; color shown after a redraw: {shown}; said: {said}\n  last prompt: {prompt}");
            c.Expect(sel == "li" && (shown == "rgb(220, 38, 38)" || said.Contains("redrew") || said.Contains("script")), $"a todo the app redraws stays selected through a redraw and its colour shows or the user is told why not (selected {sel0} then {sel}; colour {shown}; said '{said}')");
            c.Expect(prompt.Contains("Review PR"), "the colour the user gave a todo the app redraws every 400 ms still reaches the agent (asked as a part the script draws); otherwise 'select it again' can never work on such a part. Last request: " + prompt.Split('\n').FirstOrDefault(l => l.StartsWith("1.")));
        });
    }
    static Task Clear(Ctx c) => c.M.Js("window.__m8 ? (window.__m8.said = [], 'ok') : 'none'");

    // =====================================================================================================================
    // E. CSS variables, a media query, a transformed panel
    // =====================================================================================================================

    static string Vars()
    {
        var b = new StringBuilder();
        b.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Vars</title><style id=\"cz-styles\">*{box-sizing:border-box;margin:0;padding:0}\n" +
                 ":root{--brand:#4f46e5;--gap:18px;--radius:12px}\nbody{font:15px/1.5 Segoe UI,sans-serif;background:#f8fafc;color:#0f172a}\n.wrap{max-width:960px;margin:0 auto;padding:24px}\n" +
                 ".grid{display:grid;grid-template-columns:repeat(3,1fr);gap:var(--gap)}\n@media (max-width:760px){.grid{grid-template-columns:1fr}}\n.card{background:#fff;border-radius:var(--radius);padding:16px}\n.card h3{font-size:17px}\n" +
                 ".btn{display:inline-block;margin-top:8px;background:var(--brand);color:#fff;padding:6px 12px;border-radius:8px;text-decoration:none}\n" +
                 ".tilt{margin:36px 0;background:#fff;padding:16px 20px;border-radius:12px;transform:rotate(-3deg) scale(.9);transform-origin:center}\n.tilt li{list-style:none;padding:8px 10px;margin:4px 0;background:#eef2ff;border-radius:6px}\n" +
                 ".nb{background:#fde68a;padding:8px 12px;border-radius:8px}\n</style></head><body>\n<div class=\"wrap\" data-t=\"wrap\">\n<h1 data-t=\"h1\">Plans and notes</h1>\n<div class=\"grid\" data-t=\"grid\">\n");
        for (int i = 1; i <= 6; i++) b.Append($"<div class=\"card\" data-t=\"c{i}\"><h3>Card {i}</h3><p>Text of card {i}.</p><a class=\"btn\" href=\"#\">Open {i}</a></div>\n");
        b.Append("</div>\n<div class=\"tilt\" data-t=\"tilt\"><h2 data-t=\"tilth\">Tilted list</h2><ul data-t=\"tlist\">\n");
        for (int i = 1; i <= 5; i++) b.Append($"<li data-t=\"t{i}\">Tilted item {i}</li>\n");
        b.Append("</ul></div>\n<p data-t=\"end\">The end.</p>\n</div>\n</body></html>");
        return b.ToString();
    }

    [Fact]
    public void E_variables_media_queries_transforms()
    {
        if (!CanvasMouse.Live) return;
        Scenario("E-vars", Vars(), async c =>
        {
            var m = c.M;
            // 1. the agent changes a CSS variable: every button follows at once
            var t = File.ReadAllText(m.Path);
            var ms = await Write(c, t.Replace("--brand:#4f46e5", "--brand:#e11d48"), "String(getComputedStyle(document.querySelector('.btn')).backgroundColor === 'rgb(225, 29, 72)')");
            c.Expect(ms > 0, $"the agent changing --brand restyles the buttons ({ms} ms)");
            // the style panel on a button whose colour comes from the variable: the user sets one button's colour
            var b3 = await m.Box("[data-t=c3] .btn");
            await m.Click(b3.x + 4, b3.y + 4);
            c.Note("  selected " + await m.Js("(document.querySelector('.__cz_sel') || {}).outerHTML || 'none'"));
            await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
            await m.Js("(() => { const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"background-color\"]'); i.value = '#16a34a'; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; })()");
            await Task.Delay(150); await m.Key("Escape", vk: 27); await Task.Delay(120);
            await Idle(c);
            c.Expect((await Chips(c)).Contains("again: -"), "a colour set on a button styled by a variable is applied and checked (no Not as asked): " + await Chips(c));
            c.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=c3] .btn')).backgroundColor") == "rgb(22, 163, 74)" && await m.Js("getComputedStyle(document.querySelector('[data-t=c2] .btn')).backgroundColor") == "rgb(225, 29, 72)", "only that button is green");

            // 2. a card dragged at 3 columns, the window narrowed to 1 column before the agent answers
            c.Gate = new TaskCompletionSource();
            var c1 = await m.Box("[data-t=c1]"); var c5 = await m.Box("[data-t=c5]");
            await PressDrag(c, c1.x + c1.w - 8, c1.y + 6, c5.x + c5.w * 0.75 + c1.w / 2 - 8, c5.y + c5.h / 2 + 6 - c1.h / 2);
            var prev = await m.Js(PreviewJs);
            c.Note("  drag c1 onto c5's right half: preview " + prev);
            await Task.Delay(1800);
            m.W.Width = 700; await Task.Delay(900);
            c.Gate.SetResult(); c.Gate = null;
            await Idle(c, 1200);
            var fp = await FilePrev(c, "c1");
            await m.Shot("E-vars-2-narrowed");
            c.Expect(prev == "c1 after c5" && fp == prev, $"the card goes where it was previewed ({prev}; file {fp})");
            c.Expect((await Chips(c)).Contains("spotchip: -"), "no Keep my spot after the window crossed the breakpoint: " + await Chips(c));
            await SameAsFile(c, "2 after the narrowed turn");

            // 3. at one column: a sketch dropped between Card 2 and Card 3, the window widened back before the answer
            await m.Js("document.querySelector('[data-t=c2]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            var c2 = await m.Box("[data-t=c2]"); var c3 = await m.Box("[data-t=c3]");
            c.Gate = new TaskCompletionSource();
            prev = await Bake(c, "nb1", "<p class=\"nb\" data-t=\"nb1\">Between two and three</p>", c2.x + 10, (c2.y + c2.h + c3.y) / 2 - 18, 260, 36);
            await Task.Delay(1800);
            m.W.Width = 1000; await Task.Delay(900);
            c.Gate.SetResult(); c.Gate = null;
            await Idle(c, 1200);
            fp = await FilePrev(c, "nb1");
            await m.Shot("E-vars-3-widened");
            c.Expect(prev == "nb1 after c2" && fp == prev, $"the note goes between Card 2 and Card 3 ({prev}; file {fp})");
            c.Expect((await Chips(c)).Contains("spotchip: -"), "no Keep my spot after the window widened back to 3 columns: " + await Chips(c));

            // 4. the rotated, scaled panel: a click selects the item under the pointer; a drag moves it where it shows
            await m.Js("document.querySelector('[data-t=tilt]').scrollIntoView({block:'center'})"); await Task.Delay(250);
            var t3 = await m.Box("[data-t=t3]");
            await m.Click(t3.x + t3.w / 2, t3.y + t3.h / 2);
            c.Expect(await Sel(c) == "t3", "a click on a rotated item selects it: " + await Sel(c));
            await m.Key("Escape", vk: 27);
            var t1 = await m.Box("[data-t=t1]"); var t4 = await m.Box("[data-t=t4]");
            double px = t1.x + t1.w / 2, py = t1.y + t1.h / 2, ty = t4.y + t4.h * 0.75;
            await m.Move(px, py); await m.Down(px, py);
            for (int i = 1; i <= 12; i++) { await m.Move(px, py + (ty - py) * i / 12, pressed: true); await Task.Delay(16); }
            var tlook = await m.Js(LookJs);
            var lifted = await m.Js("(() => { const n = document.querySelector('#__cz_layer > [data-cz-of]'); const o = document.querySelector('[data-t=t1].__cz_ghost'); if (!n || !o) return 'none'; const a = n.getBoundingClientRect(), b = o.getBoundingClientRect(); return Math.round(a.width) + 'x' + Math.round(a.height) + ' vs ' + Math.round(o.offsetWidth * .9) + 'x' + Math.round(o.offsetHeight * .9) + ' (the item as shown, unrotated); text ' + getComputedStyle(n).fontSize; })()");
            await m.Shot("E-vars-4-tilted-drag");
            await m.Up(px, ty, "ctrl"); await Task.Delay(250);
            prev = await m.Js(PreviewJs);
            c.Note($"  lifted copy {lifted}; look {tlook}; preview {prev}");
            c.Expect(prev == "t1 after t3" || prev == "t1 after t4", "a tilted item dropped on item 4 is previewed next to it: " + prev);
            c.Expect(tlook == "same" || tlook == "transform none -> none", "while dragged, the tilted item looks as it does in the page (its style comes from `.tilt li`): " + tlook);
            var lw = Regex.Match(lifted, @"^(\d+)x(\d+) vs (\d+)x(\d+)");
            c.Expect(lw.Success && Math.Abs(int.Parse(lw.Groups[1].Value) - int.Parse(lw.Groups[3].Value)) <= 12, "the lifted copy of a scaled item is the item's size as shown: " + lifted);
            await Idle(c);
            c.Expect(await FilePrev(c, "t1") == prev, "the file has it there: " + await FilePrev(c, "t1"));
            await SameAsFile(c, "4 after the tilted move");
        });
    }
}
