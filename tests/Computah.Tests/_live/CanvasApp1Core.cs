using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// App canvas, round 1 (scorer): the core loop on an Angular-like project, as the owner would use it. A stand-in
/// `ng serve`: component templates, SCSS compiled with Angular's _ngcontent scoping, data in a .ts file, a router with a
/// login guard, change detection ticking, live reload after a (possibly slow) rebuild that serves the last good bundle
/// meanwhile. Stand-in agents that are faithful or imperfect. COMPUTAH_LIVE=1 only. Shots in %COMPUTAH_SHOTS%.
internal static class App1
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    // ---------- the project ----------

    public static readonly Dictionary<string, string> Files = new()
    {
        ["src/app/header/header.component.html"] =
            "<header class=\"topbar\">\r\n  <h1 class=\"brand\">58ELEC Suivi</h1>\r\n  <nav><a href=\"/dashboard\" data-link>Tableau de bord</a> <a href=\"/sites\" data-link>Chantiers</a></nav>\r\n  <span class=\"clock\">0</span>\r\n</header>\r\n",
        ["src/app/header/header.component.scss"] =
            ".topbar { display: flex; gap: 16px; align-items: center; padding: 10px 24px; background: $brand; color: #fff; }\r\n.topbar a { color: #fff; }\r\n.brand { font-size: 18px; margin: 0; }\r\n",
        ["src/app/dashboard/dashboard.component.html"] =
            "<section class=\"dash\">\r\n  <h2 class=\"dash__title\">Tableau de bord</h2>\r\n  <p class=\"dash__updated\">Dernière mise à jour : aujourd'hui</p>\r\n  <div class=\"dash__actions\"><button class=\"btn\" data-do=\"export\">Exporter</button> <button class=\"btn\" id=\"refresh\">Actualiser</button> <span class=\"dash__msg\"></span></div>\r\n  <div class=\"dash__kpis\"></div>\r\n</section>\r\n",
        ["src/app/dashboard/dashboard.component.scss"] =
            ".dash { padding: 24px; }\r\n.dash__title { color: #111827; font-size: 22px; margin: 0 0 8px; }\r\n.dash__updated { color: #6b7280; margin: 0 0 12px; }\r\n.btn { background: $brand; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n",
        ["src/app/dashboard/dashboard.component.ts"] =
            "import { Component } from '@angular/core';\r\n\r\nexport const KPIS = [\r\n  { label: 'Coût moyen / jour', value: '412 €' },\r\n  { label: 'Heures saisies', value: '1 284 h' },\r\n  { label: 'Chantiers actifs', value: '17' },\r\n  { label: 'Alertes', value: '3' },\r\n];\r\n\r\n@Component({ selector: 'app-dashboard', templateUrl: './dashboard.component.html', styleUrls: ['./dashboard.component.scss'] })\r\nexport class DashboardComponent { kpis = KPIS; }\r\n",
        ["src/app/kpi-card/kpi-card.component.html"] =
            "<div class=\"kpi\">\r\n  <span class=\"kpi__label\">{{label}}</span>\r\n  <b class=\"kpi__value\">{{value}}</b>\r\n</div>\r\n",
        ["src/app/kpi-card/kpi-card.component.scss"] =
            ".kpi { display: inline-block; width: 170px; margin: 8px; padding: 16px; background: #fff; border: 1px solid #e5e7eb; border-radius: 8px; vertical-align: top; }\r\n.kpi__label { display: block; color: #6b7280; }\r\n.kpi__value { font-size: 22px; }\r\n",
        ["src/app/login/login.component.html"] =
            "<form class=\"login\">\r\n  <h2>Connexion</h2>\r\n  <input name=\"email\" placeholder=\"E-mail\">\r\n  <input name=\"password\" type=\"password\" placeholder=\"Mot de passe\">\r\n  <button class=\"btn\" type=\"submit\">Se connecter</button>\r\n  <a class=\"sso\" href=\"{{sso}}\">Connexion SSO (Microsoft)</a>\r\n</form>\r\n",
        ["src/app/login/login.component.scss"] = ".login { display: grid; gap: 8px; width: 260px; margin: 40px auto; }\r\n",
        ["src/app/sites/sites.component.html"] = "<section class=\"sites\">\r\n  <h2 class=\"sites__title\">Chantiers</h2>\r\n  <ul><li>Lyon Part-Dieu</li><li>Grenoble Europole</li></ul>\r\n</section>\r\n",
        ["src/app/sites/sites.component.scss"] = ".sites { padding: 24px; }\r\n",
        ["src/styles.scss"] = "$brand: #1d4ed8;\r\nbody { margin: 0; font: 15px 'Segoe UI', sans-serif; background: #f6f7fb; color: #111827; }\r\n",
    };

    public static string MakeProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "czapp1-" + Path.GetRandomFileName());
        foreach (var (rel, text) in Files)
        {
            var p = Path.Combine(root, rel.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        return root;
    }

    public static string Read(string root, string rel) => File.ReadAllText(Path.Combine(root, rel.Replace('/', '\\')));
    public static void WriteP(string root, string rel, string text) => File.WriteAllText(Path.Combine(root, rel.Replace('/', '\\')), text);

    /// A stand-in `ng serve`: builds a bundle from the sources (templates, the .ts data, SCSS with $vars and
    /// _ngcontent scoping), rebuilds when a source changes (BuildMs; the last good bundle is served meanwhile), and the
    /// page reloads itself when the build is done (live reload).
    public sealed class NgServe : IDisposable
    {
        readonly HttpListener http = new();
        readonly FileSystemWatcher fsw;
        public readonly string Root; public readonly int Port;
        public int BuildMs = 300;
        public int Version = 1;
        string bundle;
        CancellationTokenSource? building;
        public string Url => $"http://127.0.0.1:{Port}";
        public string SsoUrl = "";
        public NgServe(string root)
        {
            Root = root;
            for (int i = 0; ; i++)
            {
                Port = 45000 + Random.Shared.Next(3000);
                try { http.Prefixes.Clear(); http.Prefixes.Add(Url + "/"); http.Start(); break; } catch when (i < 20) { }
            }
            bundle = Build();
            fsw = new FileSystemWatcher(Path.Combine(root, "src")) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            fsw.Changed += (_, _) => Rebuild(); fsw.Created += (_, _) => Rebuild(); fsw.Renamed += (_, _) => Rebuild(); fsw.Deleted += (_, _) => Rebuild();
            fsw.EnableRaisingEvents = true;
            _ = Loop();
        }
        void Rebuild()
        {
            building?.Cancel();
            var cts = building = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(BuildMs, cts.Token); } catch { return; }
                try { bundle = Build(); Interlocked.Increment(ref Version); } catch { }
            });
        }
        static readonly string[] Comps = { "header", "dashboard", "kpi-card", "login", "sites" };
        string Build()
        {
            string R(string rel) { for (int i = 0; ; i++) try { return File.ReadAllText(Path.Combine(Root, rel.Replace('/', '\\'))); } catch when (i < 10) { Thread.Sleep(50); } }
            var vars = new Dictionary<string, string>();
            var globals = R("src/styles.scss");
            foreach (Match m in Regex.Matches(globals, @"^\s*\$([\w-]+)\s*:\s*([^;]+);", RegexOptions.Multiline)) vars[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            string Scss(string s) => Regex.Replace(Regex.Replace(s, @"^\s*\$[\w-]+\s*:[^;]+;\s*$", "", RegexOptions.Multiline), @"\$([\w-]+)", m => vars.GetValueOrDefault(m.Groups[1].Value, m.Value));
            var css = new StringBuilder(Scss(globals));
            var templates = new Dictionary<string, string>();
            int k = 0;
            foreach (var c in Comps)
            {
                k++;
                templates[c] = R($"src/app/{c}/{c}.component.html");
                var scss = Scss(R($"src/app/{c}/{c}.component.scss"));
                // Angular's emulated encapsulation: each selector gets the component's attribute
                css.Append(Regex.Replace(scss, @"(^|\})\s*([^{}]+)\{", m => m.Groups[1].Value + "\n" + string.Join(", ", m.Groups[2].Value.Split(',').Select(s => Regex.Replace(s.Trim(), @"(:[\w-]+(\(.*?\))?)?$", a => $"[_ngcontent-ng-c{k}]" + a.Value, RegexOptions.None, TimeSpan.FromSeconds(1)))) + " {"));
                css.Append('\n');
            }
            var ts = R("src/app/dashboard/dashboard.component.ts");
            var kpis = Regex.Matches(ts, @"\{\s*label:\s*'([^']*)',\s*value:\s*'([^']*)'\s*\}").Select(m => new { label = m.Groups[1].Value, value = m.Groups[2].Value }).ToList();
            return "window.__BUNDLE = " + JsonSerializer.Serialize(new { templates, kpis, css = css.ToString(), comps = Comps }) + ";";
        }
        async Task Loop()
        {
            while (http.IsListening)
            {
                HttpListenerContext c;
                try { c = await http.GetContextAsync(); } catch { return; }
                try
                {
                    var p = c.Request.Url!.AbsolutePath;
                    string body, type = "text/html; charset=utf-8";
                    if (p == "/__v") { body = Version.ToString(); type = "text/plain"; }
                    else if (p == "/main.js") { body = bundle; type = "text/javascript; charset=utf-8"; }
                    else body = Shell.Replace("{{V}}", Version.ToString()).Replace("{{SSO}}", SsoUrl);
                    var b = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = type; c.Response.Headers["Cache-Control"] = "no-store";
                    await c.Response.OutputStream.WriteAsync(b);
                }
                catch { c.Response.StatusCode = 500; }
                c.Response.Close();
            }
        }
        public void Dispose() { try { fsw.Dispose(); http.Stop(); http.Close(); } catch { } }
    }

    /// A stand-in identity provider on another origin (an OAuth login page): it sends the user back with a token.
    public sealed class Idp : IDisposable
    {
        readonly HttpListener http = new();
        public readonly int Port; public int Hits;
        public string Url => $"http://127.0.0.1:{Port}";
        public Idp(string back)
        {
            for (int i = 0; ; i++)
            {
                Port = 43000 + Random.Shared.Next(1500);
                try { http.Prefixes.Clear(); http.Prefixes.Add(Url + "/"); http.Start(); break; } catch when (i < 20) { }
            }
            _ = Task.Run(async () =>
            {
                while (http.IsListening)
                {
                    HttpListenerContext c; try { c = await http.GetContextAsync(); } catch { return; }
                    Interlocked.Increment(ref Hits);
                    c.Response.StatusCode = 302; c.Response.RedirectLocation = back + "/dashboard?token=sso-ok"; c.Response.Close();
                }
            });
        }
        public void Dispose() { try { http.Stop(); http.Close(); } catch { } }
    }

    // the app's shell (src/index.html as the dev server serves it) and its tiny runtime: components with _nghost /
    // _ngcontent attributes, ng.getOwningComponent, a router with a login guard, change detection, live reload
    const string Shell = """
        <!doctype html><html><head><meta charset="utf-8"><title>58ELEC</title><script src="/main.js"></script></head>
        <body><app-root></app-root>
        <script>
        const B = window.__BUNDLE, V = '{{V}}';
        const st = document.createElement('style'); st.textContent = B.css; document.head.appendChild(st);
        const cid = n => 'c' + (B.comps.indexOf(n) + 1);
        const pascal = n => n.split('-').map(w => w[0].toUpperCase() + w.slice(1)).join('') + 'Component';
        function comp(name, ctx) {
          const host = document.createElement('app-' + name); host.setAttribute('_nghost-ng-' + cid(name), '');
          host.innerHTML = B.templates[name].replace(/\{\{\s*(\w+)\s*\}\}/g, (_, k) => (ctx || {})[k] ?? '');
          host.querySelectorAll('*').forEach(n => n.setAttribute('_ngcontent-ng-' + cid(name), ''));
          host.__ngComp = { constructor: { name: pascal(name) } };
          return host;
        }
        window.ng = { getOwningComponent(el) { for (let n = el && el.parentElement; n; n = n.parentElement) if (n.__ngComp) return n.__ngComp; return null; } };
        const rootEl = document.querySelector('app-root');
        const header = comp('header'); const view = document.createElement('main'); rootEl.append(header, view);
        let tick = 0; const clock = header.querySelector('.clock'); setInterval(() => { clock.textContent = ++tick; }, 500);   // change detection
        function kpis(d) { const box = d.querySelector('.dash__kpis'); box.innerHTML = ''; for (const k of B.kpis) box.appendChild(comp('kpi-card', k)); }
        function route() {
          const q = new URLSearchParams(location.search).get('token'); if (q) { localStorage.setItem('token', q); history.replaceState(null, '', location.pathname); }
          const tok = localStorage.getItem('token');
          view.innerHTML = '';
          if (location.pathname === '/login' || !tok) {
            if (location.pathname !== '/login') history.replaceState(null, '', '/login');
            const l = comp('login', { sso: '{{SSO}}' }); view.appendChild(l);
            l.querySelector('form').addEventListener('submit', e => { e.preventDefault(); if (l.querySelector('[name=email]').value) { localStorage.setItem('token', 'pw-ok'); history.pushState(null, '', '/dashboard'); route(); } });
            return;
          }
          if (location.pathname === '/sites') { view.appendChild(comp('sites')); return; }
          const d = comp('dashboard'); view.appendChild(d); kpis(d);
        }
        document.addEventListener('click', e => {
          const a = e.target.closest('a[data-link]'); if (a) { e.preventDefault(); history.pushState(null, '', a.getAttribute('href')); route(); }
          if (e.target.id === 'refresh') { const d = document.querySelector('app-dashboard'); if (d) { const n = comp('dashboard'); d.replaceWith(n); kpis(n); } }
          if (e.target.closest('[data-do=export]')) document.querySelector('.dash__msg').textContent = 'Exporté ✓';
        });
        addEventListener('popstate', route);
        route();
        setInterval(async () => { try { const v = await (await fetch('/__v', { cache: 'no-store' })).text(); if (v !== V) location.reload(); } catch (e) {} }, 400);   // live reload
        </script></body></html>
        """;

    // ---------- the session ----------

    public sealed class Session
    {
        public required CanvasWindow W;
        public required NgServe Dev;
        public required string Root, Stage;
        public readonly List<string> Log = new(), Fails = new(), Prompts = new();
        public int Replies;
        /// what the agent does with the next request: (prompt) => reply (it writes the stage file or the project)
        public Func<string, Task<string>>? Agent;
        public void Expect(bool ok, string what) { Log.Add((ok ? "ok: " : "BUG: ") + what); if (!ok) Fails.Add(what); }
        public void Note(string s) => Log.Add("   " + s);

        public Task<string> Cdp(string method, object args) => W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
        public async Task Move(double x, double y) => await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
        public async Task Click(double x, double y)
        {
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
            await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 1 });
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 1 });
            await Task.Delay(120);
        }
        public async Task DoubleClick(double x, double y)
        {
            await Click(x, y);
            await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 2 });
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = 2 });
            await Task.Delay(150);
        }
        public async Task Key(string key, string code, int vk, int mods = 0)
        {
            await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code, modifiers = mods, windowsVirtualKeyCode = vk });
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code, modifiers = mods, windowsVirtualKeyCode = vk });
            await Task.Delay(90);
        }
        public async Task Enter()
        {
            await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13, text = "\r" });
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13 });
            await Task.Delay(80);
        }
        public Task Type(string text) => Cdp("Input.insertText", new { text });
        public async Task<string> Js(string script) { var raw = await W.Eval(script); return raw == null ? "" : raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw)! : raw; }
        public async Task<double[]?> Box(string js)
        {
            var s = await Js($"(() => {{ const n = {js}; if (!n) return ''; const r = n.getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
            return s.Length == 0 ? null : s.Split(',').Select(double.Parse).ToArray();
        }
        public async Task<bool> ClickBox(string js) { var b = await Box(js); if (b == null) return false; await Click(b[0] + b[2] / 2, b[1] + b[3] / 2); return true; }
        public async Task Shot(string name)
        {
            await Task.Delay(200);
            try { using var fs = File.Create(Path.Combine(Dir, name + ".png")); await W.Core!.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs); } catch { }
        }
        public async Task Until(Func<Task<bool>> ok, int ms = 9000) { for (int t = 0; t < ms && !await ok(); t += 150) await Task.Delay(150); }
        public Task<string> Status() => Js("(() => { const t = document.getElementById('__cz_status'); return t && t.isConnected ? t.textContent : ''; })()");
        public Task<string> BarText() => Js($"({Bar}) ? {Bar}.querySelector('.bar') ? {Bar}.querySelector('.bar').innerText : '' : ''");
        public Task<string> Marks() => Js($"({Bar}) ? String({Bar}.querySelectorAll('.mark').length) : '0'");
        public async Task Shape(bool on)
        {
            var use = await Js("document.body.classList.contains('__cz_use') ? 'y' : 'n'") == "y";
            if (use == on) { await Key("e", "KeyE", 69, 2); await Task.Delay(300); }
        }
        /// one request: the user's action, then the agent's turn to its end
        public async Task Turn(Func<Task> act, string what, int ms = 15000)
        {
            int before = Replies, p = Prompts.Count;
            await act();
            await Until(async () => Replies > before, ms);
            await Task.Delay(700);
            Expect(Prompts.Count > p, what + ": the change went to the agent");
            if (Prompts.Count > p) Note("PROMPT " + what + ": " + Prompts[^1]);
            Note("status after " + what + ": " + (await Status()).Replace("\n", " | "));
        }
        public StageFile StageNow() => CanvasStage.Parse(File.ReadAllText(Stage)).stage ?? new StageFile();
        public void Stage1(StageChange c) { var s = StageNow(); s.Changes.RemoveAll(x => x.Id == c.Id); s.Changes.Add(c); File.WriteAllText(Stage, CanvasStage.Write(s)); }
    }

    public const string Bar = "document.getElementById('__cz_app') && document.getElementById('__cz_app').shadowRoot";
    public static string BarBtn(string what) => $"({Bar}) && {Bar}.querySelector('[data-cz-do={what}]')";

    /// the selector the request names (Describe's "selector …")
    public static string? SelectorIn(string prompt) { var at = prompt.IndexOf("\n1. "); return at < 0 ? null : Regex.Match(prompt[at..], @"selector (.+?)(?: from ""|, line| \(it was|\. In the app|\.\s|$)", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value.Trim() : null; }

    public static void Run(string name, string startPath, Func<Session, Task> body, int buildMs = 300, Action<NgServe>? setup = null, int timeoutS = 330)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Directory.CreateDirectory(Dir);
        var root = MakeProject();
        using var dev = new NgServe(root) { BuildMs = buildMs };
        setup?.Invoke(dev);
        var stage = Path.Combine(Path.GetTempPath(), Path.GetFileName(root) + ".stage.json");
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = false;   // (these suites' stand-in agent makes every edit)
        Session? s = null;
        var early = new List<string>();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "app-r1", Title = "58ELEC", Path = stage, Url = dev.Url + startPath, Root = root })
                    { Left = -4000, Top = -4000, Width = 1100, Height = 760, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new Session { W = w, Dev = dev, Root = root, Stage = stage };
                    var ss = s;
                    w.ChatSend += (win, id, ctx, text, imgs, reply) =>
                    {
                        ss.Prompts.Add(ctx);
                        var a = ss.Agent;
                        _ = Task.Run(async () =>
                        {
                            string r;
                            try { await Task.Delay(400); r = a == null ? "I didn't change anything." : await a(ctx); }
                            catch (Exception ex) { r = "agent error"; ss.Fails.Add("AGENT ERROR " + ex.Message); }
                            await Task.Delay(200);
                            reply(r);
                            Interlocked.Increment(ref ss.Replies);
                        });
                    };
                    w.Show();
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject", 15000);
                    await s.Until(async () => await s.Js("document.querySelector('app-root main') && document.querySelector('app-root main').children.length ? 'y' : ''") == "y", 8000);
                    await Task.Delay(600);
                    await body(s);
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
        t.Join(timeoutS * 1000);
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        try { Directory.Delete(root, true); File.Delete(stage); File.Delete(Path.ChangeExtension(stage, ".commit.json")); } catch { }
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }

    // ---------- the user's hand on the app ----------

    public static async Task Retype(Session s, string elJs, string to)
    {
        var b = await s.Box(elJs);
        await s.DoubleClick(b![0] + Math.Min(8, b[2] / 3), b[1] + b[3] / 2);
        await s.Js($"(() => {{ const e = {elJs}; const r = document.createRange(); r.selectNodeContents(e); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await s.Type(to); await s.Enter();
    }

    public static async Task Pick(Session s, string elJs, bool corner = false)
    {
        var b = await s.Box(elJs);
        if (corner) await s.Click(b![0] + 4, b[1] + 4); else await s.Click(b![0] + Math.Min(10, b[2] / 3), b[1] + b[3] / 2);
        await Task.Delay(200);
    }

    public static async Task PanelColor(Session s, string prop, string value)
    {
        if (await s.Js("!!document.getElementById('__cz_insp')") != "true") { await s.Key("s", "KeyS", 83); await Task.Delay(300); }
        var r = await s.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); if (!i) return 'none'; i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return i.type; }})()");
        s.Note("panel field " + prop + " = " + r);
        await Task.Delay(200);
        await s.Key("Escape", "Escape", 27);
    }
}
