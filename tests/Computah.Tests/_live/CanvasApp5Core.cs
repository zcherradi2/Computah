using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// App canvas, round 5 (scorer): ONE AFTERNOON on an Angular ERP. A stand-in `ng serve` for a project shaped like a real
/// ERP: a shell (header with a ticking clock, nav), routes behind a login (/login, /dashboard, /sites), a shared
/// page-header component every page uses inside Bootstrap-like containers, KPI cards from a .ts data file, a list of lots
/// newest first (Lot 12 … Lot 1) with a "Nouveau lot" button that adds one on top (live data), a 300-row table, global
/// SCSS with $vars. It rebuilds BuildMs after a source change (the last good build served meanwhile), reloads the page
/// after a good build, shows an error overlay on a broken build, and can be stopped and started (a restart). Uses
/// App1.Session and its hand helpers. Audits: the project's bytes between steps, Restore's exactness, what the user
/// reads (sampled), and endurance (CDP metrics, the layer's cost, the image/commit files, the host's memory).
/// COMPUTAH_LIVE=1 only. Shots in %COMPUTAH_SHOTS%.
internal static class App5
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    public const string Ph = "src/app/layout/page-header.component.html";
    public const string Header = "src/app/layout/header.component.html";
    public const string Dash = "src/app/dashboard/dashboard.component.html";
    public const string DashTs = "src/app/dashboard/dashboard.component.ts";
    public const string KpiHtml = "src/app/kpi-card/kpi-card.component.html";
    public const string Sites = "src/app/sites/sites.component.html";
    public const string SitesTs = "src/app/sites/sites.component.ts";
    public const string Styles = "src/styles.scss";
    public const string Spec = "src/app/dashboard/dashboard.component.spec.ts";

    public static readonly Dictionary<string, string> Files = new()
    {
        [Header] = "<header class=\"topbar\">\r\n  <b class=\"brand\">58ELEC ERP</b>\r\n  <nav><a href=\"/dashboard\" data-link>Tableau de bord</a> <a href=\"/sites\" data-link>Chantiers</a></nav>\r\n  <span class=\"clock\">0</span>\r\n</header>\r\n",
        [Ph] = "<header class=\"ph\">\r\n  <h2 class=\"page-title\">{{title}}</h2>\r\n  <p class=\"page-sub\">{{sub}}</p>\r\n</header>\r\n",
        [Dash] =
            "<div class=\"page\"><div class=\"container\">\r\n" +
            "  <section class=\"row\"><app-page-header title=\"Tableau de bord\" sub=\"Vue d'ensemble de l'activité\"></app-page-header></section>\r\n" +
            "  <section class=\"intro\">\r\n    <p class=\"note\">Données consolidées chaque nuit.</p>\r\n    <p class=\"note\">Les montants sont HT.</p>\r\n  </section>\r\n" +
            "  <div class=\"actions\"><button class=\"btn export\">Exporter</button> <button class=\"btn refresh\">Actualiser</button> <span class=\"msg\"></span></div>\r\n" +
            "  <div class=\"kpis\"></div>\r\n" +
            "</div></div>\r\n",
        [DashTs] =
            "import { Component } from '@angular/core';\r\n\r\nexport const KPIS = [\r\n  { label: 'Coût moyen / jour', value: '412 €' },\r\n  { label: 'Heures saisies', value: '1 284 h' },\r\n  { label: 'Chantiers actifs', value: '17' },\r\n  { label: 'Alertes', value: '3' },\r\n];\r\n\r\n" +
            "@Component({ selector: 'app-dashboard', templateUrl: './dashboard.component.html', styleUrls: ['./dashboard.component.scss'] })\r\nexport class DashboardComponent { kpis = KPIS; }\r\n",
        [KpiHtml] = "<div class=\"kpi\">\r\n  <span class=\"kpi__label\">{{label}}</span>\r\n  <b class=\"kpi__value\">{{value}}</b>\r\n</div>\r\n",
        [Sites] =
            "<div class=\"page\"><div class=\"container\">\r\n" +
            "  <section class=\"row\"><app-page-header title=\"Chantiers\" sub=\"Lyon Part-Dieu\"></app-page-header></section>\r\n" +
            "  <section class=\"intro\">\r\n    <p class=\"note\">Les lots se mettent à jour en direct.</p>\r\n  </section>\r\n" +
            "  <div class=\"actions\"><button class=\"btn prepend\">Nouveau lot</button></div>\r\n" +
            "  <ul class=\"lots\"></ul>\r\n  <table class=\"postes\"><tbody></tbody></table>\r\n" +
            "</div></div>\r\n",
        [SitesTs] =
            "export const LOTS = [\r\n" + string.Concat(Enumerable.Range(1, 12).Reverse().Select(i => $"  'Lot {i}',\r\n")) + "];\r\n",
        [Styles] =
            "$brand: #1d4ed8;\r\n$muted: #6b7280;\r\nbody { margin: 0; font: 14px 'Segoe UI', sans-serif; background: #f6f7fb; color: #111827; }\r\n" +
            ".topbar { display: flex; gap: 16px; align-items: center; padding: 8px 24px; background: $brand; color: #fff; }\r\n.topbar a { color: #fff; }\r\n" +
            ".page { padding: 12px 24px; }\r\n.page-title { margin: 0; font-size: 22px; }\r\n.page-sub { margin: 2px 0 8px; color: $muted; }\r\n.note { margin: 2px 0; color: $muted; }\r\n" +
            ".btn { background: $brand; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n" +
            ".kpi { display: inline-block; width: 150px; margin: 6px; padding: 12px; background: #fff; border: 1px solid #e5e7eb; border-radius: 8px; vertical-align: top; }\r\n" +
            ".kpi__label { display: block; color: $muted; }\r\n.kpi__value { font-size: 20px; }\r\n" +
            ".lots { columns: 4; margin: 8px 0; }\r\n.postes td { padding: 1px 8px; border-bottom: 1px solid #eee; }\r\n",
        [Spec] = "import { DashboardComponent } from './dashboard.component';\r\n\r\ndescribe('DashboardComponent', () => {\r\n  it('creates', () => expect(new DashboardComponent()).toBeTruthy());\r\n});\r\n",
        ["package.json"] = "{ \"name\": \"58elec-erp\", \"private\": true, \"scripts\": { \"start\": \"ng serve\" } }\r\n",
        ["angular.json"] = "{ \"version\": 1, \"projects\": { \"erp\": { \"root\": \"\" } } }\r\n",
    };

    public static string MakeProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "czapp5-" + Path.GetRandomFileName().Replace(".", ""));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        foreach (var (rel, text) in Files) Write(root, rel, text);
        return root;
    }
    public static string P(string root, string rel) => Path.Combine(root, rel.Replace('/', '\\'));
    public static string Read(string root, string rel) => File.ReadAllText(P(root, rel));
    public static void Write(string root, string rel, string text) { var p = P(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
    public static void Edit(string root, string rel, string find, string with)
    {
        var t = Read(root, rel);
        if (!t.Contains(find)) throw new Exception($"stand-in agent: '{find}' not in {rel}");
        Write(root, rel, t.Replace(find, with));
    }

    /// every file of the project (not .git): path -> sha256 of its bytes
    public static Dictionary<string, string> Print(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("\\.git\\") && !f.EndsWith(".cz-tmp"))
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), f => { for (int i = 0; ; i++) try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))[..12]; } catch when (i < 10) { Thread.Sleep(30); } });
    public static string Diff(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var d = new List<string>();
        foreach (var k in a.Keys.Union(b.Keys).OrderBy(x => x))
        {
            a.TryGetValue(k, out var x); b.TryGetValue(k, out var y);
            if (x != y) d.Add(x == null ? "+" + k : y == null ? "-" + k : "~" + k);
        }
        return string.Join(" ", d);
    }

    // ---------- the dev server ----------

    public sealed class Dev : IDisposable
    {
        HttpListener http = new();
        readonly FileSystemWatcher fsw;
        public readonly string Root; public readonly int Port;
        public int BuildMs = 600, Version = 1, ErrV = 0, Loads;
        public string? Err;
        public bool Up = true;
        /// the CSS the overlay's shadow root starts with (Vite's own is ~3 kB: :host, .backdrop, .window, .message…)
        public string OverlayCss = "";
        string bundle = "";
        CancellationTokenSource? building;
        public readonly List<string> Events = new();
        public string Url => $"http://127.0.0.1:{Port}";
        public Dev(string root)
        {
            Root = root;
            for (int i = 0; ; i++)
            {
                Port = 44000 + Random.Shared.Next(2500);
                try { http.Prefixes.Clear(); http.Prefixes.Add(Url + "/"); http.Start(); break; } catch when (i < 20) { http = new HttpListener(); }
            }
            bundle = Build();
            fsw = new FileSystemWatcher(P(root, "src")) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler h = (_, e) => { if (Directory.Exists(e.FullPath) || e.FullPath.EndsWith(".cz-tmp")) return; lock (Events) Events.Add($"{DateTime.Now:HH:mm:ss.fff} {e.ChangeType} {e.Name}"); Rebuild(); };
            fsw.Changed += h; fsw.Created += h; fsw.Deleted += h; fsw.Renamed += (_, e) => h(null!, e);
            fsw.EnableRaisingEvents = true;
            _ = Loop(http);
        }
        /// ng serve stopped (a restart): nothing answers
        public void Stop() { Up = false; try { http.Stop(); http.Close(); } catch { } }
        /// and started again: a fresh build of what's on disk
        public void Start()
        {
            http = new HttpListener(); http.Prefixes.Add(Url + "/"); http.Start(); Up = true;
            try { bundle = Build(); Err = null; } catch (Exception ex) { Err = ex.Message; }
            Interlocked.Increment(ref Version);
            _ = Loop(http);
        }
        void Rebuild()
        {
            building?.Cancel();
            var cts = building = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(BuildMs, cts.Token); } catch { return; }
                try { bundle = Build(); Err = null; Interlocked.Increment(ref Version); lock (Events) Events.Add($"{DateTime.Now:HH:mm:ss.fff} BUILT v{Version}"); }
                catch (Exception ex) { Err = ex.Message; Interlocked.Increment(ref ErrV); lock (Events) Events.Add($"{DateTime.Now:HH:mm:ss.fff} BUILD ERROR {ex.Message}"); }
            });
        }
        string Build()
        {
            string R(string rel) { for (int i = 0; ; i++) try { return File.ReadAllText(P(Root, rel)); } catch when (i < 10) { Thread.Sleep(50); } }
            var tpl = new Dictionary<string, string> { ["header"] = R(Header), ["ph"] = R(Ph), ["dashboard"] = R(Dash), ["kpi"] = R(KpiHtml), ["sites"] = R(Sites) };
            foreach (var (k, v) in tpl)
                if (Regex.Matches(v, @"\{\{").Count != Regex.Matches(v, @"\}\}").Count || Regex.Matches(v, "<div").Count != Regex.Matches(v, "</div>").Count)
                    throw new Exception($"✘ [ERROR] NG5002: Parser Error: Unexpected closing tag or unterminated interpolation in src/app/{k}.component.html");
            var ts = R(DashTs);
            var km = Regex.Match(ts, @"KPIS\s*=\s*\[(.*?)\];", RegexOptions.Singleline);
            if (!km.Success) throw new Exception("✘ [ERROR] TS1005: ']' expected. [plugin angular-compiler] " + DashTs);
            var kpis = Regex.Matches(km.Groups[1].Value, @"\{\s*label:\s*'([^']*)',\s*value:\s*'([^']*)'\s*\}").Select(m => new { label = m.Groups[1].Value, value = m.Groups[2].Value }).ToList();
            var lm = Regex.Match(R(SitesTs), @"LOTS\s*=\s*\[(.*?)\];", RegexOptions.Singleline);
            if (!lm.Success) throw new Exception("✘ [ERROR] TS1005: ']' expected. " + SitesTs);
            var lots = Regex.Matches(lm.Groups[1].Value, @"'([^']*)'").Select(m => m.Groups[1].Value).ToList();
            var g = R(Styles);
            var vars = new Dictionary<string, string>();
            foreach (Match m in Regex.Matches(g, @"^\s*\$([\w-]+)\s*:\s*([^;]+);", RegexOptions.Multiline)) vars[m.Groups[1].Value] = m.Groups[2].Value.Trim();
            var css = Regex.Replace(Regex.Replace(g, @"^\s*\$[\w-]+\s*:[^;]+;\s*$", "", RegexOptions.Multiline), @"\$([\w-]+)", m => vars.GetValueOrDefault(m.Groups[1].Value, m.Value));
            return "window.__BUNDLE = " + JsonSerializer.Serialize(new { tpl, kpis, lots, css }) + ";";
        }
        async Task Loop(HttpListener l)
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch { return; }
                try
                {
                    var p = c.Request.Url!.AbsolutePath;
                    string body, type = "text/html; charset=utf-8";
                    if (p == "/__v") { body = Version + "|" + ErrV; type = "text/plain"; }
                    else if (p == "/__err") { body = Err ?? ""; type = "text/plain; charset=utf-8"; }
                    else if (p == "/main.js") { body = bundle; type = "text/javascript; charset=utf-8"; }
                    else if (p == "/favicon.ico") { c.Response.StatusCode = 404; c.Response.Close(); continue; }
                    else { Interlocked.Increment(ref Loads); lock (Events) Events.Add($"{DateTime.Now:HH:mm:ss.fff} LOAD {p} v{Version}"); body = Shell.Replace("{{V}}", Version.ToString()).Replace("{{E}}", ErrV.ToString()).Replace("\"{{ERR}}\"", JsonSerializer.Serialize(Err ?? "")).Replace("{{OCSS}}", JsonSerializer.Serialize(OverlayCss)); }
                    var b = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = type; c.Response.Headers["Cache-Control"] = "no-store";
                    await c.Response.OutputStream.WriteAsync(b);
                }
                catch { try { c.Response.StatusCode = 500; } catch { } }
                try { c.Response.Close(); } catch { }
            }
        }
        public void Dispose() { try { fsw.Dispose(); http.Stop(); http.Close(); } catch { } }
    }

    // src/index.html as ng serve gives it, and the app's runtime: components with _nghost/_ngcontent, ng.getOwningComponent,
    // a router with a login guard, a clock ticking (change detection), live reload, the error overlay
    const string Shell = """
        <!doctype html><html lang="fr"><head><meta charset="utf-8"><title>58ELEC ERP</title><script src="/main.js"></script></head>
        <body><app-root></app-root>
        <script>
        const B = window.__BUNDLE, V = '{{V}}'; let E = '{{E}}';
        const st = document.createElement('style'); st.textContent = B.css; document.head.appendChild(st);
        const ids = {}; let k = 0;
        const pascal = n => n.split('-').map(w => w[0].toUpperCase() + w.slice(1)).join('') + 'Component';
        function comp(tag, name, ctx) {
          const id = ids[name] || (ids[name] = ++k);
          const host = document.createElement(tag); host.setAttribute('_nghost-ng-c' + id, '');
          host.innerHTML = B.tpl[name].replace(/\{\{\s*(\w+)\s*\}\}/g, (_, x) => (ctx || {})[x] ?? '');
          host.querySelectorAll('*').forEach(n => n.setAttribute('_ngcontent-ng-c' + id, ''));
          host.__ngComp = { constructor: { name: pascal(name === 'ph' ? 'page-header' : name === 'kpi' ? 'kpi-card' : name) } };
          // a child component in the template: <app-page-header title=… sub=…>
          host.querySelectorAll('app-page-header').forEach(p => { const n = comp('app-page-header', 'ph', { title: p.getAttribute('title'), sub: p.getAttribute('sub') }); p.replaceWith(n); });
          return host;
        }
        window.ng = { getOwningComponent(el) { for (let n = el && el.parentElement; n; n = n.parentElement) if (n.__ngComp) return n.__ngComp; return null; } };
        const rootEl = document.querySelector('app-root');
        const shell = document.createElement('div'); shell.className = 'shell';
        const header = comp('app-header', 'header'); const view = document.createElement('main'); shell.append(header, view); rootEl.append(shell);
        let tick = 0; setInterval(() => { const c = document.querySelector('.clock'); if (c) c.textContent = ++tick; }, 500);
        function dashboard() {
          const d = comp('app-dashboard', 'dashboard');
          const box = d.querySelector('.kpis'); for (const x of B.kpis) box.appendChild(comp('app-kpi-card', 'kpi', x));
          return d;
        }
        function sites() {
          const s = comp('app-sites', 'sites');
          const ul = s.querySelector('.lots'); for (const x of B.lots) { const li = document.createElement('li'); li.className = 'lot'; li.textContent = x; ul.appendChild(li); }
          const tb = s.querySelector('.postes tbody');
          let h = ''; for (let i = 1; i <= 300; i++) h += '<tr><td>Poste ' + i + '</td><td>' + (i % 3 ? 'Électricien' : 'Chef d\'équipe') + '</td><td>' + (i * 7 % 40) + ' h</td></tr>';
          tb.innerHTML = h;
          return s;
        }
        function route() {
          const tok = localStorage.getItem('tok');
          view.innerHTML = '';
          if (location.pathname === '/login' || !tok) {
            if (location.pathname !== '/login') history.replaceState(null, '', '/login');
            const f = document.createElement('app-login'); f.__ngComp = { constructor: { name: 'LoginComponent' } };
            f.innerHTML = '<form class="login" style="display:grid;gap:8px;width:260px;margin:40px auto"><h2>Connexion</h2><input name="email" placeholder="E-mail"><input name="pw" type="password" placeholder="Mot de passe"><button class="btn go">Se connecter</button></form>';
            f.querySelector('form').addEventListener('submit', e => { e.preventDefault(); if (f.querySelector('[name=email]').value) { localStorage.setItem('tok', 'ok'); history.pushState(null, '', '/dashboard'); route(); } });
            view.appendChild(f); return;
          }
          if (location.pathname === '/sites') { view.appendChild(sites()); return; }
          if (location.pathname !== '/dashboard') history.replaceState(null, '', '/dashboard');
          view.appendChild(dashboard());
        }
        document.addEventListener('click', e => {
          const a = e.target.closest('a[data-link]'); if (a) { e.preventDefault(); history.pushState(null, '', a.getAttribute('href')); route(); }
          if (e.target.closest('.refresh')) { const d = document.querySelector('app-dashboard'); if (d) d.replaceWith(dashboard()); }
          if (e.target.closest('.export')) { const m = document.querySelector('.msg'); if (m) m.textContent = 'Exporté ✓'; }
          if (e.target.closest('.prepend')) { const u = document.querySelector('.lots'); const n = u.querySelectorAll('.lot').length + 1; const li = document.createElement('li'); li.className = 'lot'; li.textContent = 'Lot ' + n; u.prepend(li); }
        });
        addEventListener('popstate', route);
        route();
        function overlay(msg) {
          let o = document.querySelector('vite-error-overlay');
          if (!msg) { if (o) o.remove(); return; }
          if (!o) { o = document.createElement('vite-error-overlay'); o.attachShadow({ mode: 'open' }); document.body.appendChild(o); }
          o.shadowRoot.innerHTML = '<style>' + {{OCSS}} + '.bg{position:fixed;inset:0;z-index:99999;background:#000a;display:grid;place-items:center}.box{background:#181818;color:#ff5555;font:14px monospace;padding:24px;max-width:760px;border-top:6px solid #ff5555}</style><div class="bg"><div class="box"><pre></pre></div></div>';
          o.shadowRoot.querySelector('pre').textContent = msg;
        }
        overlay("{{ERR}}");
        setInterval(async () => { try { const [v, e] = (await (await fetch('/__v', { cache: 'no-store' })).text()).split('|'); if (v !== V) { location.reload(); return; } if (e !== E) { E = e; overlay(await (await fetch('/__err', { cache: 'no-store' })).text()); } } catch (x) {} }, 400);
        </script></body></html>
        """;

    // ---------- the session ----------

    public sealed class Ctx
    {
        public required App1.Session S;
        public required Dev Dev;
        public required string Root, Stage;
        public required CanvasRef Ref;
        public required Func<Task> Reopen;
        public Func<Task>? Close;
        public readonly List<(double t, string what)> Seen = new();
        public readonly DateTime T0 = DateTime.UtcNow;
        public double Now => (DateTime.UtcNow - T0).TotalSeconds;
        public bool Sampling = true;
        public int Actions;
        public readonly List<string> Verdicts = new(), Endurance = new();
        /// the project as the last turn (or restore) left it: anything else changing it is a bug
        public Dictionary<string, string> Known = new();
        public void Act(string what) { Actions++; S.Note($"[{Now,6:0.0}s] #{Actions} {what}"); }
        public void Verdict(string step, string said, bool truth, string why)
        {
            var line = $"{step}: canvas said «{said}» → {(truth ? "TRUE" : "FALSE")} ({why})";
            Verdicts.Add(line); S.Note("VERDICT " + line);
            S.Expect(truth, "the canvas's verdict is true at " + step + ": " + said + " — " + why);
        }
    }

    public static void Run(string name, Func<Ctx, Task> body, int buildMs = 600, int timeoutS = 420, int width = 1150, int height = 800, Action<Dev>? setup = null)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Directory.CreateDirectory(Dir);
        var root = MakeProject();
        using var dev = new Dev(root) { BuildMs = buildMs };
        setup?.Invoke(dev);
        var stage = Path.Combine(Path.GetTempPath(), "czapp5-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = false;   // (these suites' stand-in agent makes every edit)
        App1.Session? s = null; Ctx? cx = null;
        var early = new List<string>();
        var rf = new CanvasRef { Id = "app-r5", Title = "58ELEC ERP", Path = stage, Url = dev.Url + "/", Root = root };
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async Task Open()
            {
                var w = new CanvasWindow(rf) { Left = -4000, Top = -4000, Width = width, Height = height, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                if (s == null) s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage }; else s.W = w;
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
            }
            async void Go()
            {
                try
                {
                    await Open();
                    cx = new Ctx { S = s!, Dev = dev, Root = root, Stage = stage, Ref = rf, Known = Print(root), Reopen = async () => { try { s!.W.Close(); } catch { } await Task.Delay(800); await Open(); } };
                    cx.Close = async () => { try { s!.W.Close(); } catch { } await Task.Delay(300); };
                    _ = Sample(cx);
                    await body(cx);
                }
                catch (Exception ex) { s?.Fails.Add("TEST ERROR " + ex); }
                finally
                {
                    if (cx != null) cx.Sampling = false;
                    try { s?.W.Close(); } catch { }
                    await Task.Delay(300);
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(timeoutS * 1000)) early.Add("TIMEOUT: the session didn't finish in " + timeoutS + " s");
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        var seen = cx == null ? "" : string.Join("\n", cx.Seen.Select(x => $"{x.t,6:0.0}s  {x.what}"));
        var verdicts = cx == null ? "" : string.Join("\n", cx.Verdicts);
        var endu = cx == null ? "" : string.Join("\n", cx.Endurance);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", log) + "\n\nVERDICTS:\n" + verdicts + "\n\nENDURANCE:\n" + endu + "\n\nDEV SERVER:\n" + string.Join("\n", dev.Events.TakeLast(200)) + "\n\nWHAT THE USER READ:\n" + seen + "\n\nFAILS:\n" + string.Join("\n", fails));
        try { Directory.Delete(root, true); File.Delete(stage); File.Delete(Path.ChangeExtension(stage, ".commit.json")); } catch { }
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }

    static async Task Sample(Ctx c)
    {
        string last = "";
        while (c.Sampling)
        {
            string now;
            try { now = (await c.S.Status()).Replace("\n", " | ") + "  ||  BAR: " + (await c.S.BarText()).Replace("\n", " | "); } catch { now = "(no page)"; }
            if (now != last) { last = now; c.Seen.Add((c.Now, now)); }
            await Task.Delay(200);
        }
    }

    // ---------- hands and eyes ----------

    public const string Title = "document.querySelector('.page-title')";
    public const string Sub = "document.querySelector('.page-sub')";
    public static string Note(int i) => $"document.querySelectorAll('.note')[{i}]";
    public static string Kpi(int i) => $"document.querySelectorAll('.kpi')[{i}]";
    public static string KpiValue(int i) => $"document.querySelectorAll('.kpi__value')[{i}]";
    public const string Export = "document.querySelector('.export')";
    public const string Refresh = "document.querySelector('.refresh')";
    public static string Lot(string words) => $"[...document.querySelectorAll('.lot')].find(n => n.textContent.trim() === {JsonSerializer.Serialize(words)})";

    public static Task<int> Chips(App1.Session s) => App3.Chips(s);
    public static Task<string> ChipLabels(App1.Session s) => s.Js($"({App1.Bar}) ? [...{App1.Bar}.querySelectorAll('.chip > span')].map(x => x.textContent).join(' | ') : ''");
    public static async Task<int> Count(App1.Session s) { var b = await s.BarText(); var m = Regex.Match(b, @"Commit(?: to the project)? \((\d+)\)"); return m.Success ? int.Parse(m.Groups[1].Value) : 0; }
    public static Task Retype(App1.Session s, string elJs, string to) => App4.Retype(s, elJs, to);
    public static Task<int> Time(App1.Session s, Func<Task<bool>> ok, int ms = 20000) => App4.Time(s, ok, ms);
    public static Task<string> Text(App1.Session s, string elJs) => s.Js($"(() => {{ const n = {elJs}; return n ? n.textContent.trim() : '(none)'; }})()");
    public static Task<string> Shown(App1.Session s, string elJs) => s.Js($"(() => {{ const n = {elJs}; return n ? (getComputedStyle(n).display === 'none' ? 'hidden' : 'shown') : '(none)'; }})()");
    public static Task<string> Lots(App1.Session s) => s.Js("[...document.querySelectorAll('.lot')].filter(n => getComputedStyle(n).display !== 'none').map(n => n.textContent.trim()).join(' | ')");
    public static Task<string> KpiLabels(App1.Session s) => s.Js("[...document.querySelectorAll('.kpi')].filter(k => k.getClientRects().length).map(k => k.querySelector('.kpi__label').textContent.trim()).join(' | ')");

    public static async Task LogIn(App1.Session s)
    {
        await s.ClickBox("document.querySelector('[name=email]')"); await s.Type("zak@58elec.fr");
        await s.ClickBox("document.querySelector('.login button')");
        await s.Until(async () => await s.Js("document.querySelectorAll('.kpi').length") != "0", 6000);
        await Task.Delay(300);
    }

    /// in Use mode, follow the app's own nav link
    public static async Task Go(App1.Session s, string href)
    {
        var shaping = await s.Js("document.body.classList.contains('__cz_use') ? 'n' : 'y'") == "y";
        if (shaping) await s.Shape(false);
        await s.ClickBox($"document.querySelector('a[href=\"{href}\"]')");
        await s.Until(async () => await s.Js("location.pathname") == href, 4000);
        await Task.Delay(500);
        if (shaping) await s.Shape(true);
    }

    /// Commit and wait for the canvas's verdict (the bar no longer rebuilding, Keep or Commit offered); returns what the
    /// user reads then (note || bar)
    public static async Task<string> CommitAndWait(Ctx c, int ms = 60000)
    {
        var s = c.S;
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
        return await Verdict(c, ms);
    }
    public static async Task<string> Verdict(Ctx c, int ms = 60000)
    {
        var s = c.S;
        await Task.Delay(1200);
        await s.Until(async () => { var b = await s.BarText(); return !b.Contains("Committing") && !b.Contains("rebuilds") && await s.Js($"({App1.Bar}) && ({App1.Bar}).querySelector('[data-cz-do=keep]:not([disabled]),[data-cz-do=commit]:not([disabled])') ? 'y' : ''") == "y"; }, ms);
        await Task.Delay(400);
        return (await s.Status()).Replace("\n", " | ") + " || " + (await s.BarText()).Replace("\n", " | ");
    }

    /// nothing but a turn (or a restore) may change the project: compared with what the last one left
    public static void Guard(Ctx c, string step)
    {
        var now = Print(c.Root);
        var d = Diff(c.Known, now);
        c.S.Expect(d.Length == 0, $"the project didn't change outside a commit ({step}): {d}");
        c.Known = now;
    }
    public static void Settled(Ctx c) => c.Known = Print(c.Root);

    // ---------- endurance ----------

    public static async Task<string> Metrics(Ctx c, string at)
    {
        var s = c.S;
        string m = "";
        try
        {
            await s.Cdp("Performance.enable", new { });
            var raw = await s.Cdp("Performance.getMetrics", new { });
            var d = JsonDocument.Parse(raw).RootElement.GetProperty("metrics").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("value").GetDouble());
            m = $"nodes {d.GetValueOrDefault("Nodes")}, listeners {d.GetValueOrDefault("JSEventListeners")}, docs {d.GetValueOrDefault("Documents")}, frames {d.GetValueOrDefault("Frames")}, heap {d.GetValueOrDefault("JSHeapUsedSize") / 1048576:0.0} MB, layouts {d.GetValueOrDefault("LayoutCount")}";
        }
        catch (Exception ex) { m = "metrics: " + ex.Message; }
        // the layer's cost: one app mutation → its sync (in the MutationObserver's microtask)
        var cost = await Await(s, "(async () => { const n = document.querySelector('.clock') || document.body; const t = []; for (let i = 0; i < 12; i++) { const a = performance.now(); n.firstChild ? (n.firstChild.nodeValue = 'r5-' + i) : (n.textContent = 'r5-' + i); await null; t.push(performance.now() - a); } t.sort((a, b) => a - b); return t[6].toFixed(2) + ' ms (max ' + t[11].toFixed(2) + ')'; })()");
        var cz = await s.Js("String(document.querySelectorAll('[data-cz-made],#__cz_app,#__cz_app_css,#__cz_app_pos,#__cz_layer').length) + ' cz nodes, ' + String(document.querySelectorAll('#__cz_app').length) + ' hosts, ' + String(document.querySelectorAll('#__cz_app_css').length) + ' css'");
        var st = File.Exists(c.Stage) ? new FileInfo(c.Stage).Length : -1; var cm = Path.ChangeExtension(c.Stage, ".commit.json"); var cmL = File.Exists(cm) ? new FileInfo(cm).Length : -1;
        var p = Process.GetCurrentProcess(); p.Refresh();
        string Cnt(string f) { try { var v = typeof(CanvasWindow).GetField(f, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(s.W); return v?.GetType().GetProperty("Count")?.GetValue(v)?.ToString() ?? "null"; } catch { return "?"; } }
        var line = $"[{c.Now,6:0.0}s] {at} (#{c.Actions} actions): page {m}; layer sync per app mutation {cost}; {cz}; image file {st} B, commit file {cmL} B; host managed {GC.GetTotalMemory(false) / 1048576} MB, working set {p.WorkingSet64 / 1048576} MB; projCache {Cnt("projCache")}, ourWrites {Cnt("ourWrites")}, appDropped {Cnt("appDropped")}, droppedIds {Cnt("droppedIds")}";
        c.Endurance.Add(line); s.Note("ENDURANCE " + line);
        return line;
    }

    /// a script whose promise is awaited (CDP Runtime.evaluate)
    public static async Task<string> Await(App1.Session s, string js)
    {
        try
        {
            var raw = await s.Cdp("Runtime.evaluate", new { expression = js, awaitPromise = true, returnByValue = true });
            var r = JsonDocument.Parse(raw).RootElement.GetProperty("result");
            return r.TryGetProperty("value", out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ToString()) : "";
        }
        catch (Exception ex) { return "eval: " + ex.Message; }
    }

    // ---------- private parts (reflection): the chat turn, as CanvasWindow's chat Send does it ----------

    public static object? Call(CanvasWindow w, string m, params object?[] a) => typeof(CanvasWindow).GetMethod(m, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(w, a);
    public static T? Field<T>(CanvasWindow w, string f) => (T?)typeof(CanvasWindow).GetField(f, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(w);

    /// A chat message (Alt), as CanvasWindow sends it: TurnStarts, the agent (it may write the image file and/or the
    /// project), then DirectEdits(TurnEnds()), LoadStage, PushStage. Returns the context head the agent got.
    public static async Task<string> Chat(Ctx c, Func<string, Task> agent)
    {
        var w = c.S.W;
        var head = (string)Call(w, "AppContextHead")!;
        Call(w, "TurnStarts");
        await Task.Run(() => agent(head));
        await Task.Delay(400);
        var files = Call(w, "TurnEnds");
        Call(w, "DirectEdits", files);
        Call(w, "LoadStage"); Call(w, "PushStage", new object?[] { null });
        return head;
    }
}
