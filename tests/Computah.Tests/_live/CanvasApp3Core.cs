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

/// App canvas, round 3 (scorer): real life around the loop. A monorepo under a path with spaces and non-ASCII letters
/// ("czapp3 58elec Monorepo é-…\apps\web" + "libs\ui"), a stand-in dev server in the Vite/Angular 17+ manner: it rebuilds
/// on a source change (BuildMs; the last good bundle is served meanwhile), a page that reloads itself after a good build,
/// and on a broken build an error overlay (<vite-error-overlay>, shadow root) over the last good app; it can be stopped
/// and started again. The page has live words (an "il y a N s" that ticks). Uses App1.Session and its hand helpers.
/// COMPUTAH_LIVE=1 only. Shots in %COMPUTAH_SHOTS%.
internal static class App3
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    public const string Header = "apps/web/src/app/header.component.html";
    public const string Home = "apps/web/src/app/home.component.html";
    public const string Items = "apps/web/src/app/items.ts";
    public const string Css = "apps/web/src/styles.css";
    public const string Button = "libs/ui/src/button.component.html";

    public static readonly Dictionary<string, string> Files = new()
    {
        [Header] = "<header class=\"topbar\">\r\n  <h1 class=\"brand\">58ELEC Suivi</h1>\r\n  <span class=\"ago\">il y a 0 s</span>\r\n</header>\r\n",
        [Home] = "<section class=\"home\">\r\n  <h2 class=\"home__title\">Chantiers en cours</h2>\r\n  <p class=\"home__lead\">Suivi des chantiers de la semaine</p>\r\n  <ul class=\"items\"></ul>\r\n  <ui-button></ui-button>\r\n</section>\r\n",
        [Items] = "export const ITEMS = [\r\n  'Lyon Part-Dieu',\r\n  'Grenoble Europole',\r\n  'Annecy Gare',\r\n];\r\n",
        [Css] = "body { margin: 0; font: 15px 'Segoe UI', sans-serif; background: #f6f7fb; color: #111827; }\r\n.topbar { display: flex; gap: 16px; align-items: center; padding: 10px 24px; background: #1d4ed8; color: #fff; }\r\n.brand { font-size: 18px; margin: 0; }\r\n.ago { color: #c7d2fe; }\r\n.home { padding: 24px; }\r\n.item { padding: 6px 0; }\r\n.ui-btn { background: #1d4ed8; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n",
        [Button] = "<button class=\"ui-btn\">Exporter</button>\r\n",
        ["package.json"] = "{ \"name\": \"58elec-monorepo\", \"private\": true }\r\n",
    };

    public static string MakeMono()
    {
        var mono = Path.Combine(Path.GetTempPath(), "czapp3 58elec Monorepo é-" + Path.GetRandomFileName().Replace(".", ""));
        foreach (var (rel, text) in Files) Write(mono, rel, text);
        return mono;
    }
    public static string P(string mono, string rel) => Path.Combine(mono, rel.Replace('/', '\\'));
    public static string Read(string mono, string rel) => File.ReadAllText(P(mono, rel));
    public static void Write(string mono, string rel, string text) { var p = P(mono, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
    public static void Edit(string mono, string rel, string find, string with)
    {
        var t = Read(mono, rel);
        if (!t.Contains(find)) throw new Exception($"stand-in agent: '{find}' not in {rel}");
        Write(mono, rel, t.Replace(find, with));
    }

    /// The stand-in dev server (Vite / Angular 17+ manner).
    public sealed class Dev : IDisposable
    {
        readonly HttpListener http = new();
        readonly FileSystemWatcher fsw;
        public readonly string Mono; public readonly int Port;
        public int BuildMs = 300;
        public int Version = 1, ErrV = 0, Loads;
        public string? Err;
        string bundle = "";
        CancellationTokenSource? building;
        public string Url => $"http://127.0.0.1:{Port}";
        public Dev(string mono)
        {
            Mono = mono;
            for (int i = 0; ; i++)
            {
                Port = 47000 + Random.Shared.Next(2500);
                try { http.Prefixes.Clear(); http.Prefixes.Add(Url + "/"); http.Start(); break; } catch when (i < 20) { }
            }
            bundle = Build();
            fsw = new FileSystemWatcher(mono) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler h = (_, e) => { if (e.FullPath.Contains("\\src\\")) Rebuild(); };
            fsw.Changed += h; fsw.Created += h; fsw.Deleted += h; fsw.Renamed += (_, e) => h(null!, e);
            fsw.EnableRaisingEvents = true;
            _ = Loop();
        }
        public void Stop() { try { http.Stop(); } catch { } }
        public void Start() { http.Start(); _ = Loop(); }
        void Rebuild()
        {
            building?.Cancel();
            var cts = building = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(BuildMs, cts.Token); } catch { return; }
                try { bundle = Build(); Err = null; Interlocked.Increment(ref Version); }
                catch (Exception ex) { Err = ex.Message; Interlocked.Increment(ref ErrV); }
            });
        }
        string Build()
        {
            string R(string rel) { for (int i = 0; ; i++) try { return File.ReadAllText(P(Mono, rel)); } catch when (i < 10) { Thread.Sleep(50); } }
            var tpl = new Dictionary<string, string> { ["header"] = R(Header), ["home"] = R(Home), ["button"] = R(Button) };
            foreach (var (k, v) in tpl)
                if (Regex.Matches(v, @"\{\{").Count != Regex.Matches(v, @"\}\}").Count)
                    throw new Exception($"✘ [ERROR] NG5002: Parser Error: Unterminated interpolation in {(k == "button" ? Button : k == "header" ? Header : Home)}");
            var ts = R(Items);
            var m = Regex.Match(ts, @"ITEMS\s*=\s*\[(.*?)\];", RegexOptions.Singleline);
            if (!m.Success) throw new Exception($"✘ [ERROR] TS1005: ']' expected. [plugin angular-compiler] {Items}");
            var items = Regex.Matches(m.Groups[1].Value, @"'([^']*)'").Select(x => x.Groups[1].Value).ToList();
            return "window.__BUNDLE = " + JsonSerializer.Serialize(new { tpl, items, css = R(Css) }) + ";";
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
                    if (p == "/__v") { body = Version + "|" + ErrV; type = "text/plain"; }
                    else if (p == "/__err") { body = Err ?? ""; type = "text/plain; charset=utf-8"; }
                    else if (p == "/main.js") { body = bundle; type = "text/javascript; charset=utf-8"; }
                    else { Interlocked.Increment(ref Loads); body = Shell.Replace("{{V}}", Version.ToString()).Replace("{{E}}", ErrV.ToString()).Replace("\"{{ERR}}\"", JsonSerializer.Serialize(Err ?? "")); }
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

    const string Shell = """
        <!doctype html><html><head><meta charset="utf-8"><title>58ELEC</title><script src="/main.js"></script></head>
        <body><app-root></app-root>
        <script>
        const B = window.__BUNDLE, V = '{{V}}'; let E = '{{E}}';
        const st = document.createElement('style'); st.textContent = B.css; document.head.appendChild(st);
        let k = 0;
        function comp(name, html) {
          const i = ++k, host = document.createElement((name === 'button' ? 'ui-' : 'app-') + name); host.setAttribute('_nghost-ng-c' + i, '');
          host.innerHTML = html; host.querySelectorAll('*').forEach(n => n.setAttribute('_ngcontent-ng-c' + i, ''));
          host.__ngComp = { constructor: { name: name[0].toUpperCase() + name.slice(1) + 'Component' } };
          return host;
        }
        window.ng = { getOwningComponent(el) { for (let n = el && el.parentElement; n; n = n.parentElement) if (n.__ngComp) return n.__ngComp; return null; } };
        const root = document.querySelector('app-root');
        const main = document.createElement('main');
        root.append(comp('header', B.tpl.header), main);
        function render() {
          main.innerHTML = '';
          const h = comp('home', B.tpl.home); main.appendChild(h);
          const ul = h.querySelector('.items'); for (const it of B.items) { const li = document.createElement('li'); li.className = 'item'; li.textContent = it; ul.appendChild(li); }
          const slot = h.querySelector('ui-button'); if (slot) slot.replaceWith(comp('button', B.tpl.button));
        }
        render();
        const t0 = Date.now(); setInterval(() => { const a = document.querySelector('.ago'); if (a) a.textContent = 'il y a ' + Math.round((Date.now() - t0) / 1000) + ' s'; }, 1000);   // live words
        function overlay(msg) {
          let o = document.querySelector('vite-error-overlay');
          if (!msg) { if (o) o.remove(); return; }
          if (!o) { o = document.createElement('vite-error-overlay'); o.attachShadow({ mode: 'open' }); document.body.appendChild(o); }
          o.shadowRoot.innerHTML = '<style>.bg{position:fixed;inset:0;z-index:99999;background:#000a;display:grid;place-items:center}.box{background:#181818;color:#ff5555;font:14px monospace;padding:24px;max-width:760px;border-top:6px solid #ff5555}</style><div class="bg"><div class="box"><pre></pre><p style="color:#ccc">Click outside, press Esc key, or fix the code to dismiss.</p></div></div>';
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
        public required string Mono, AppDir;
        public required CanvasRef Ref;
        public required Func<bool, Task> Reopen;   // (wait for the app)
        public Func<Task>? CloseIt;
    }

    public static void Run(string name, Func<Ctx, Task> body, int buildMs = 300, bool rootIsApp = false, Action<string>? seed = null, bool startDown = false, int timeoutS = 330)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Directory.CreateDirectory(Dir);
        var mono = MakeMono();
        seed?.Invoke(mono);
        using var dev = new Dev(mono) { BuildMs = buildMs };
        if (startDown) dev.Stop();
        var appDir = P(mono, "apps/web");
        var stage = Path.Combine(Path.GetTempPath(), "czapp3-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = false;   // (these suites' stand-in agent makes every edit)
        App1.Session? s = null;
        var early = new List<string>();
        var rf = new CanvasRef { Id = "app-r3", Title = "58ELEC web", Path = stage, Url = dev.Url + "/", Root = rootIsApp ? appDir : mono };
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async Task Open(bool wait)
            {
                var w = new CanvasWindow(rf) { Left = -4000, Top = -4000, Width = 1100, Height = 760, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                if (s == null) s = new App1.Session { W = w, Dev = null!, Root = rf.Root!, Stage = stage }; else s.W = w;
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
                if (!wait) return;
                await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject", 15000);
                await s.Until(async () => await s.Js("document.querySelectorAll('.item').length ? 'y' : ''") == "y", 8000);
                await Task.Delay(600);
            }
            async void Go()
            {
                try
                {
                    await Open(!startDown);
                    var ctx = new Ctx
                    {
                        S = s!, Dev = dev, Mono = mono, AppDir = appDir, Ref = rf,
                        Reopen = async wait => { try { s!.W.Close(); } catch { } await Task.Delay(500); await Open(wait); }
                    };
                    ctx.CloseIt = async () => { try { s!.W.Close(); } catch { } await Task.Delay(300); };
                    await body(ctx);
                }
                catch (Exception ex) { s?.Fails.Add("TEST ERROR " + ex); }
                finally
                {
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
        t.Join(timeoutS * 1000);
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        try { Directory.Delete(mono, true); File.Delete(stage); File.Delete(Path.ChangeExtension(stage, ".commit.json")); } catch { }
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }

    // ---------- shared steps ----------

    public static async Task<int> Chips(App1.Session s) => int.TryParse(await s.Js($"({App1.Bar}) ? String({App1.Bar}.querySelectorAll('.chip').length) : '0'"), out var n) ? n : -1;
    public static async Task Settle(App1.Session s, int chips) { await s.Until(async () => await Chips(s) >= chips, 6000); await Task.Delay(300); }
    public static Task<string> HasBtn(App1.Session s, string what) => s.Js($"{App1.BarBtn(what)} ? 'y' : ''");
    /// what the user reads (status note + bar), sampled until ok or ms: every distinct reading is logged with its time
    public static async Task<List<string>> Watch(App1.Session s, Func<string, bool> done, int ms)
    {
        var seen = new List<string>(); var t0 = DateTime.UtcNow; string last = "";
        while ((DateTime.UtcNow - t0).TotalMilliseconds < ms)
        {
            string now;
            try { now = (await s.Status()).Replace("\n", " | ") + " || BAR: " + (await s.BarText()).Replace("\n", " | "); } catch { now = "(no page)"; }
            if (now != last) { last = now; var line = $"{(DateTime.UtcNow - t0).TotalSeconds:0.0}s {now}"; seen.Add(line); s.Note(line); }
            if (done(now)) break;
            await Task.Delay(400);
        }
        return seen;
    }
}
