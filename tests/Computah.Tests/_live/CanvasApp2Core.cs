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

/// App canvas, round 2 (scorer): does the IMAGE authentically show what the repo would become, and does the REFLECT
/// step (one diff prompt to the agent, VerifyCommit) produce and judge it? A stand-in `ng serve` like App1's, with what
/// round 2 probes: an i18n translation file (`{{ 'KEY' | translate }}`, one key used in two places), a *ngFor card whose
/// template has its own static words (one card vs all cards), SCSS variables used by several rules, a form (the app's
/// own state), and a count of page loads. Uses App1.Session and App1's hand helpers. COMPUTAH_LIVE=1 only.
internal static class App2
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    public static readonly Dictionary<string, string> Files = new()
    {
        ["src/assets/i18n/fr.json"] =
            "{\r\n  \"APP\": { \"TITLE\": \"58ELEC Suivi\" },\r\n  \"NAV\": { \"DASHBOARD\": \"Tableau de bord\", \"SITES\": \"Chantiers\" }\r\n}\r\n",
        ["src/app/header/header.component.html"] =
            "<header class=\"topbar\">\r\n  <h1 class=\"brand\">{{ 'APP.TITLE' | translate }}</h1>\r\n  <nav><a class=\"nav__dash\" href=\"/dashboard\" data-link>{{ 'NAV.DASHBOARD' | translate }}</a> <a class=\"nav__sites\" href=\"/sites\" data-link>{{ 'NAV.SITES' | translate }}</a></nav>\r\n  <span class=\"clock\">0</span>\r\n</header>\r\n",
        ["src/app/header/header.component.scss"] =
            ".topbar { display: flex; gap: 16px; align-items: center; padding: 10px 24px; background: $brand; color: #fff; }\r\n.topbar a { color: #fff; }\r\n.brand { font-size: 18px; margin: 0; }\r\n",
        ["src/app/dashboard/dashboard.component.html"] =
            "<section class=\"dash\">\r\n  <h2 class=\"dash__title\">{{ 'NAV.DASHBOARD' | translate }}</h2>\r\n  <p class=\"dash__updated\">Dernière mise à jour : aujourd'hui</p>\r\n  <div class=\"dash__actions\"><button class=\"btn\" data-do=\"export\">Exporter</button> <button class=\"btn\" id=\"refresh\">Actualiser</button> <span class=\"dash__msg\"></span></div>\r\n  <div class=\"dash__kpis\"></div>\r\n  <form class=\"note\"><input name=\"note\" placeholder=\"Note du jour\"></form>\r\n</section>\r\n",
        ["src/app/dashboard/dashboard.component.scss"] =
            ".dash { padding: 24px; }\r\n.dash__title { color: #111827; font-size: 22px; margin: 0 0 8px; }\r\n.dash__updated { color: #6b7280; margin: 0 0 12px; }\r\n.btn { background: $brand; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n.note input { width: 300px; padding: 6px; }\r\n",
        ["src/app/dashboard/dashboard.component.ts"] =
            "import { Component } from '@angular/core';\r\n\r\nexport const KPIS = [\r\n  { label: 'Coût moyen / jour', value: '412 €' },\r\n  { label: 'Heures saisies', value: '1 284 h' },\r\n  { label: 'Chantiers actifs', value: '17' },\r\n  { label: 'Alertes', value: '3' },\r\n];\r\n\r\n@Component({ selector: 'app-dashboard', templateUrl: './dashboard.component.html', styleUrls: ['./dashboard.component.scss'] })\r\nexport class DashboardComponent { kpis = KPIS; }\r\n",
        ["src/app/kpi-card/kpi-card.component.html"] =
            "<div class=\"kpi\">\r\n  <span class=\"kpi__label\">{{label}}</span>\r\n  <b class=\"kpi__value\">{{value}}</b>\r\n  <a class=\"kpi__more\">Détails</a>\r\n</div>\r\n",
        ["src/app/kpi-card/kpi-card.component.scss"] =
            ".kpi { display: inline-block; width: 170px; margin: 8px; padding: 16px; background: #fff; border: 1px solid #e5e7eb; border-radius: 8px; vertical-align: top; }\r\n.kpi__label { display: block; color: #6b7280; }\r\n.kpi__value { display: block; font-size: 22px; color: $accent; }\r\n.kpi__more { color: $brand; font-size: 12px; }\r\n",
        ["src/app/login/login.component.html"] =
            "<form class=\"login\">\r\n  <h2>Connexion</h2>\r\n  <input name=\"email\" placeholder=\"E-mail\">\r\n  <input name=\"password\" type=\"password\" placeholder=\"Mot de passe\">\r\n  <button class=\"btn\" type=\"submit\">Se connecter</button>\r\n</form>\r\n",
        ["src/app/login/login.component.scss"] = ".login { display: grid; gap: 8px; width: 260px; margin: 40px auto; }\r\n",
        ["src/app/sites/sites.component.html"] = "<section class=\"sites\">\r\n  <h2 class=\"sites__title\">{{ 'NAV.SITES' | translate }}</h2>\r\n  <ul><li>Lyon Part-Dieu</li><li>Grenoble Europole</li></ul>\r\n</section>\r\n",
        ["src/app/sites/sites.component.scss"] = ".sites { padding: 24px; }\r\n",
        ["src/styles.scss"] = "$brand: #1d4ed8;\r\n$accent: #0f766e;\r\nbody { margin: 0; font: 15px 'Segoe UI', sans-serif; background: #f6f7fb; color: #111827; }\r\n",
        ["README.md"] = "# 58ELEC\r\n",
    };

    public static string MakeProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "czapp2-" + Path.GetRandomFileName());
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
    public static void Edit(string root, string rel, string find, string with)
    {
        var t = Read(root, rel);
        if (!t.Contains(find)) throw new Exception($"stand-in agent: '{find}' not in {rel}");
        WriteP(root, rel, t.Replace(find, with));
    }

    /// The stand-in `ng serve` (as App1's), plus a translate pipe from src/assets/i18n/fr.json and a page-load count.
    public sealed class Ng : IDisposable
    {
        readonly HttpListener http = new();
        readonly FileSystemWatcher fsw;
        public readonly string Root; public readonly int Port;
        public int BuildMs = 300;
        public int Version = 1, Loads;
        string bundle;
        CancellationTokenSource? building;
        public string Url => $"http://127.0.0.1:{Port}";
        public Ng(string root)
        {
            Root = root;
            for (int i = 0; ; i++)
            {
                Port = 41000 + Random.Shared.Next(3000);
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
                css.Append(Regex.Replace(scss, @"(^|\})\s*([^{}]+)\{", m => m.Groups[1].Value + "\n" + string.Join(", ", m.Groups[2].Value.Split(',').Select(s => Regex.Replace(s.Trim(), @"(:[\w-]+(\(.*?\))?)?$", a => $"[_ngcontent-ng-c{k}]" + a.Value, RegexOptions.None, TimeSpan.FromSeconds(1)))) + " {"));
                css.Append('\n');
            }
            var ts = R("src/app/dashboard/dashboard.component.ts");
            var kpis = Regex.Matches(ts, @"\{\s*label:\s*'([^']*)',\s*value:\s*'([^']*)'\s*\}").Select(m => new { label = m.Groups[1].Value, value = m.Groups[2].Value }).ToList();
            var i18n = new Dictionary<string, string>();
            void Flat(JsonElement e, string pre) { foreach (var p in e.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.Object) Flat(p.Value, pre + p.Name + "."); else i18n[pre + p.Name] = p.Value.GetString() ?? ""; }
            using (var d = JsonDocument.Parse(R("src/assets/i18n/fr.json"))) Flat(d.RootElement, "");
            return "window.__BUNDLE = " + JsonSerializer.Serialize(new { templates, kpis, i18n, css = css.ToString(), comps = Comps }) + ";";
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
                    else { body = Shell.Replace("{{V}}", Version.ToString()); if (c.Request.HttpMethod == "GET" && c.Request.UserAgent?.Contains("Mozilla") == true) Interlocked.Increment(ref Loads); }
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
          host.innerHTML = B.templates[name].replace(/\{\{\s*'([\w.]+)'\s*\|\s*translate\s*\}\}/g, (_, k) => B.i18n[k] ?? k).replace(/\{\{\s*(\w+)\s*\}\}/g, (_, k) => (ctx || {})[k] ?? '');
          host.querySelectorAll('*').forEach(n => n.setAttribute('_ngcontent-ng-' + cid(name), ''));
          host.__ngComp = { constructor: { name: pascal(name) } };
          return host;
        }
        window.ng = { getOwningComponent(el) { for (let n = el && el.parentElement; n; n = n.parentElement) if (n.__ngComp) return n.__ngComp; return null; } };
        const rootEl = document.querySelector('app-root');
        const header = comp('header'); const view = document.createElement('main'); rootEl.append(header, view);
        let tick = 0; const clock = header.querySelector('.clock'); setInterval(() => { clock.textContent = ++tick; }, 500);
        function kpis(d) { const box = d.querySelector('.dash__kpis'); box.innerHTML = ''; for (const k of B.kpis) box.appendChild(comp('kpi-card', k)); }
        function route() {
          const tok = localStorage.getItem('token');
          view.innerHTML = '';
          if (location.pathname === '/login' || !tok) {
            if (location.pathname !== '/login') history.replaceState(null, '', '/login');
            const l = comp('login'); view.appendChild(l);
            l.querySelector('form').addEventListener('submit', e => { e.preventDefault(); if (l.querySelector('[name=email]').value) { localStorage.setItem('token', 'pw-ok'); history.pushState(null, '', '/dashboard'); route(); } });
            return;
          }
          if (location.pathname === '/sites') { view.appendChild(comp('sites')); return; }
          const d = comp('dashboard'); view.appendChild(d); kpis(d);
        }
        document.addEventListener('click', e => {
          const a = e.target.closest('a[data-link]'); if (a) { e.preventDefault(); history.pushState(null, '', a.getAttribute('href')); route(); }
          if (e.target.id === 'refresh') { const d = document.querySelector('app-dashboard'); if (d) { const n = comp('dashboard'); d.replaceWith(n); kpis(n); } }
        });
        addEventListener('popstate', route);
        route();
        setInterval(async () => { try { const v = await (await fetch('/__v', { cache: 'no-store' })).text(); if (v !== V) location.reload(); } catch (e) {} }, 400);
        </script></body></html>
        """;

    /// What the user sees of the app (no Computah layer, no clock): every visible part with words, its colours, in order.
    public const string SnapJs = """
        (() => {
          const out = [];
          for (const n of document.querySelectorAll('app-root *')) {
            if (n.closest('#__cz_app,#__cz_layer') || n.classList.contains('clock')) continue;
            const own = [...n.childNodes].filter(c => c.nodeType === 3).map(c => c.textContent).join('').replace(/\s+/g, ' ').trim();
            if (!own && !/^(INPUT|BUTTON)$/.test(n.tagName)) continue;
            if (!n.getClientRects().length || getComputedStyle(n).visibility === 'hidden') continue;
            const cs = getComputedStyle(n);
            out.push(n.tagName.toLowerCase() + '.' + [...n.classList].filter(c => !c.startsWith('__cz')).join('.') + ' "' + (own || n.value || n.placeholder || '') + '" ' + cs.color + ' / ' + cs.backgroundColor);
          }
          return out.join('\n');
        })()
        """;

    public static string Diff(string a, string b)
    {
        var x = a.Split('\n'); var y = b.Split('\n');
        var only1 = x.Except(y).ToList(); var only2 = y.Except(x).ToList();
        return only1.Count + only2.Count == 0 ? "" : "IMAGE ONLY:\n  " + string.Join("\n  ", only1) + "\nRESULT ONLY:\n  " + string.Join("\n  ", only2);
    }

    public static void Run(string name, string startPath, Func<App1.Session, Ng, Task> body, int buildMs = 300, int timeoutS = 300)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Directory.CreateDirectory(Dir);
        var root = MakeProject();
        using var dev = new Ng(root) { BuildMs = buildMs };
        var stage = Path.Combine(Path.GetTempPath(), Path.GetFileName(root) + ".stage.json");
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = false;   // (these suites' stand-in agent makes every edit)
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
                    w = new CanvasWindow(new CanvasRef { Id = "app-r2", Title = "58ELEC", Path = stage, Url = dev.Url + startPath, Root = root })
                    { Left = -4000, Top = -4000, Width = 1100, Height = 780, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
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
                    await body(s, dev);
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

    // ---------- shared steps ----------

    public static async Task LogIn(App1.Session s)
    {
        await s.ClickBox("document.querySelector('[name=email]')"); await s.Type("zak@58elec.fr");
        await s.ClickBox("document.querySelector('.login button')");
        await s.Until(async () => await s.Js("document.querySelectorAll('.kpi').length") == "4", 5000);
        await Task.Delay(300);
    }
    public static async Task<int> Chips(App1.Session s) => int.TryParse(await s.Js($"({App1.Bar}) ? String({App1.Bar}.querySelectorAll('.chip').length) : '0'"), out var n) ? n : -1;
    public static async Task<string> ChipLabels(App1.Session s) => await s.Js($"({App1.Bar}) ? [...{App1.Bar}.querySelectorAll('.chip > span')].map(x => x.textContent).join(' | ') : ''");
    public static Task<string> Snap(App1.Session s) => s.Js(SnapJs);
    /// the stage settled: the queue flushed into the image (chips)
    public static async Task Settle(App1.Session s, int chips) { await s.Until(async () => await Chips(s) >= chips, 6000); await Task.Delay(300); }
    /// Commit and wait until the canvas has judged the rebuilt app (Keep shows, not rebuilding)
    public static async Task Commit(App1.Session s, int ms = 40000)
    {
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
        await s.Until(async () => await s.Js($"{App1.BarBtn("keep")} && !({App1.Bar}).textContent.includes('rebuilds') ? 'y' : ''") == "y", ms);
        await Task.Delay(500);
    }
    /// count DOM mutations of the app (not Computah's layer) over ms: previews that fight show as a steady stream
    public static async Task<int> Churn(App1.Session s, int ms = 2000)
    {
        await s.Js("window.__churn = 0; window.__mo && __mo.disconnect(); window.__mo = new MutationObserver(ms => { for (const m of ms) { const t = m.target instanceof Element ? m.target : m.target.parentElement; if (t && !t.closest('#__cz_app,#__cz_layer') && !(t.classList && t.classList.contains('clock'))) __churn++; } }); __mo.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true }); 'ok'");
        await Task.Delay(ms);
        var n = await s.Js("String(window.__churn)");
        await s.Js("window.__mo && __mo.disconnect(); 'ok'");
        return int.TryParse(n, out var k) ? k : -1;
    }
    public static Task<string> Labels(App1.Session s) => s.Js("[...document.querySelectorAll('.kpi')].filter(k => k.getClientRects().length).map(k => k.querySelector('.kpi__label').textContent).join(' | ')");
}
