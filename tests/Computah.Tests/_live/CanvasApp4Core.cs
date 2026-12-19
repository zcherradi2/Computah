using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// App canvas, round 4 (scorer): THE EXPERIENCE. A small generic stand-in dev server whose page is a parameter (a light
/// or a dark app, an RTL page, many alike parts, a login): the template is rendered by a tiny runtime (Angular-style
/// _nghost/_ngcontent attributes, ng.getOwningComponent), rebuilt BuildMs after a source change (the last good build is
/// served meanwhile), and the page reloads itself after a good build. The project has a .git folder (the watch root is
/// the project). A recorder (CDP addScriptToEvaluateOnNewDocument) writes, every frame, the words and colour of the
/// parts asked for, across reloads, to see flicker. Uses App1.Session and its hand helpers. COMPUTAH_LIVE=1 only.
internal static class App4
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    public const string Tpl = "src/app/app.component.html";
    public const string Css = "src/styles.css";
    public const string Attrs = "src/index.attrs";   // the <html> attributes of src/index.html (lang, dir)

    public sealed record Page(string Template, string Styles, string HtmlAttrs = "lang=\"fr\"", bool Login = false);

    public static readonly Page Light = new(
        "<header class=\"top\"><b class=\"brand\">58ELEC Suivi</b> <nav><a href=\"#\">Tableau de bord</a> <a href=\"#\">Chantiers</a></nav></header>\r\n" +
        "<section class=\"home\">\r\n  <h2 class=\"title\">Chantiers en cours</h2>\r\n  <p class=\"lead\">Suivi des chantiers de la semaine</p>\r\n" +
        "  <div class=\"actions\"><button class=\"btn export\">Exporter</button> <button class=\"btn refresh\">Actualiser</button> <span class=\"msg\"></span></div>\r\n" +
        "  <ul class=\"items\">\r\n" + string.Concat(Enumerable.Range(1, 15).Select(i => $"    <li class=\"item\">Chantier n°{Word(i)}</li>\r\n")) + "  </ul>\r\n</section>\r\n",
        "body { margin: 0; font: 15px 'Segoe UI', sans-serif; background: #f6f7fb; color: #111827; }\r\n.top { display: flex; gap: 16px; padding: 10px 24px; background: #1d4ed8; color: #fff; }\r\n.top a { color: #fff; }\r\n" +
        ".home { padding: 16px 24px; }\r\n.title { margin: 0 0 6px; font-size: 22px; }\r\n.lead { color: #6b7280; margin: 0 0 10px; }\r\n.btn { background: #1d4ed8; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n" +
        ".items { columns: 3; margin: 12px 0; }\r\n.item { padding: 3px 0; }\r\n");

    public static readonly Page Dark = new(
        Light.Template,
        "body { margin: 0; font: 15px 'Segoe UI', sans-serif; background: #0b0f17; color: #e5e7eb; }\r\n.top { display: flex; gap: 16px; padding: 10px 24px; background: #111827; color: #f9fafb; }\r\n.top a { color: #93c5fd; }\r\n" +
        ".home { padding: 16px 24px; }\r\n.title { margin: 0 0 6px; font-size: 22px; }\r\n.lead { color: #9ca3af; margin: 0 0 10px; }\r\n.btn { background: #374151; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n" +
        ".items { columns: 3; margin: 12px 0; }\r\n.item { padding: 3px 0; }\r\n");

    public static readonly Page Rtl = new(
        "<header class=\"top\"><b class=\"brand\">متابعة الورشات</b> <nav><a href=\"#\">لوحة القيادة</a> <a href=\"#\">الورشات</a></nav></header>\r\n" +
        "<section class=\"home\">\r\n  <h2 class=\"title\">الورشات الجارية</h2>\r\n  <p class=\"lead\">متابعة ورشات هذا الأسبوع</p>\r\n" +
        "  <div class=\"actions\"><button class=\"btn export\">تصدير</button> <span class=\"msg\"></span></div>\r\n" +
        "  <ul class=\"items\">\r\n    <li class=\"item\">ورشة الدار البيضاء</li>\r\n    <li class=\"item\">ورشة الرباط</li>\r\n    <li class=\"item\">ورشة طنجة</li>\r\n  </ul>\r\n</section>\r\n",
        "body { margin: 0; font: 16px 'Segoe UI', Tahoma, sans-serif; background: #fff; color: #111827; }\r\n.top { display: flex; gap: 16px; padding: 10px 24px; background: #0f766e; color: #fff; }\r\n.top a { color: #fff; }\r\n" +
        ".home { padding: 16px 24px; }\r\n.title { margin: 0 0 6px; font-size: 22px; }\r\n.lead { color: #6b7280; }\r\n.btn { background: #0f766e; color: #fff; border: 0; padding: 6px 12px; border-radius: 6px; }\r\n",
        "lang=\"ar\" dir=\"rtl\"");

    /// a list of lots told apart by their numbers only (Lot 1…Lot 5), and a button that adds a lot at the top (live data)
    public static readonly Page Lots = new(
        "<section class=\"home\">\r\n  <h2 class=\"title\">Lots du chantier</h2>\r\n  <button class=\"btn prepend\">Nouveau lot</button>\r\n  <ul class=\"items\">\r\n" +
        string.Concat(Enumerable.Range(1, 5).Select(i => $"    <li class=\"item\">Lot {i}</li>\r\n")) + "  </ul>\r\n</section>\r\n",
        Light.Styles);

    static string Word(int i) => new[] { "", "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf", "dix", "onze", "douze", "treize", "quatorze", "quinze" }[i];

    public static string P(string root, string rel) => Path.Combine(root, rel.Replace('/', '\\'));
    public static string Read(string root, string rel) => File.ReadAllText(P(root, rel));
    public static void Write(string root, string rel, string text) { var p = P(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
    public static void Edit(string root, string rel, string find, string with)
    {
        var t = Read(root, rel);
        if (!t.Contains(find)) throw new Exception($"stand-in agent: '{find}' not in {rel}");
        Write(root, rel, t.Replace(find, with));
    }

    public sealed class Dev : IDisposable
    {
        readonly HttpListener http = new();
        readonly FileSystemWatcher fsw;
        public readonly string Root; public readonly int Port;
        public int BuildMs = 600, Version = 1, Loads;
        public bool Login;
        public readonly List<string> Events = new();
        string bundle = "", attrs = "";
        CancellationTokenSource? building;
        public string Url => $"http://127.0.0.1:{Port}";
        public Dev(string root, bool login)
        {
            Root = root; Login = login;
            for (int i = 0; ; i++)
            {
                Port = 41000 + Random.Shared.Next(1900);
                try { http.Prefixes.Clear(); http.Prefixes.Add(Url + "/"); http.Start(); break; } catch when (i < 20) { }
            }
            Build();
            fsw = new FileSystemWatcher(P(root, "src")) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            fsw.Changed += (_, e) => { if (Directory.Exists(e.FullPath)) return; Events.Add($"{DateTime.Now:HH:mm:ss.fff} {e.ChangeType} {e.Name}"); Rebuild(); }; fsw.Created += (_, e) => { Events.Add($"{DateTime.Now:HH:mm:ss.fff} {e.ChangeType} {e.Name}"); Rebuild(); }; fsw.Renamed += (_, _) => Rebuild(); fsw.Deleted += (_, _) => Rebuild();
            fsw.EnableRaisingEvents = true;
            _ = Loop();
        }
        void Rebuild()
        {
            building?.Cancel();
            var cts = building = new CancellationTokenSource();
            _ = Task.Run(async () => { try { await Task.Delay(BuildMs, cts.Token); } catch { return; } try { Build(); Interlocked.Increment(ref Version); } catch { } });
        }
        void Build()
        {
            string R(string rel) { for (int i = 0; ; i++) try { return File.ReadAllText(P(Root, rel)); } catch when (i < 10) { Thread.Sleep(50); } }
            attrs = R(Attrs).Trim();
            bundle = "window.__BUNDLE = " + JsonSerializer.Serialize(new { tpl = R(Tpl), css = R(Css), login = Login }) + ";";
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
                    else { if (p != "/favicon.ico") Interlocked.Increment(ref Loads); lock (Events) Events.Add($"{DateTime.Now:HH:mm:ss.fff} LOAD {p} v{Version}"); body = Shell.Replace("{{V}}", Version.ToString()).Replace("{{ATTRS}}", attrs); }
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

    // index.html as the dev server serves it, and the app's tiny runtime (a login when asked, buttons that do things,
    // a re-render on "Actualiser", live reload)
    const string Shell = """
        <!doctype html><html {{ATTRS}}><head><meta charset="utf-8"><title>58ELEC</title><script src="/main.js"></script></head>
        <body><app-root></app-root>
        <script>
        const B = window.__BUNDLE, V = '{{V}}';
        const st = document.createElement('style'); st.textContent = B.css; document.head.appendChild(st);
        window.ng = { getOwningComponent(el) { for (let n = el && el.parentElement; n; n = n.parentElement) if (n.__ngComp) return n.__ngComp; return null; } };
        const root = document.querySelector('app-root');
        function comp(html) { const h = document.createElement('app-home'); h.setAttribute('_nghost-ng-c1', ''); h.innerHTML = html; h.querySelectorAll('*').forEach(n => n.setAttribute('_ngcontent-ng-c1', '')); h.__ngComp = { constructor: { name: 'HomeComponent' } }; return h; }
        function render() {
          root.innerHTML = '';
          if (B.login && !sessionStorage.getItem('tok')) {
            const f = document.createElement('app-login'); f.__ngComp = { constructor: { name: 'LoginComponent' } };
            f.innerHTML = '<form class="login" style="display:grid;gap:8px;width:260px;margin:40px auto"><h2>Connexion</h2><input name="email" placeholder="E-mail"><input name="pw" type="password" placeholder="Mot de passe"><button class="btn go">Se connecter</button></form>';
            f.querySelector('form').addEventListener('submit', e => { e.preventDefault(); if (f.querySelector('[name=email]').value) { sessionStorage.setItem('tok', 'ok'); render(); } });
            root.appendChild(f); return;
          }
          root.appendChild(comp(B.tpl));
        }
        document.addEventListener('click', e => {
          if (e.target.closest('.export')) { const m = document.querySelector('.msg'); if (m) m.textContent = 'Exporté ✓'; }
          if (e.target.closest('.refresh')) render();
          if (e.target.closest('.prepend')) { const u = document.querySelector('.items'); const li = document.createElement('li'); li.className = 'item'; li.setAttribute('_ngcontent-ng-c1', ''); li.textContent = 'Lot 0'; u.prepend(li); }
        });
        render();
        setInterval(async () => { try { const v = await (await fetch('/__v', { cache: 'no-store' })).text(); if (v !== V) location.reload(); } catch (e) {} }, 400);
        </script></body></html>
        """;

    // ---------- the session ----------

    public sealed class Ctx
    {
        public required App1.Session S;
        public required Dev Dev;
        public required string Root;
        public required CanvasRef Ref;
        public readonly List<(double t, string what)> Seen = new();   // every distinct note/bar the user reads, with its time
        public DateTime T0 = DateTime.UtcNow;
        public double Now => (DateTime.UtcNow - T0).TotalSeconds;
        public bool Sampling = true;
    }

    public static string MakeProject(Page page)
    {
        var root = Path.Combine(Path.GetTempPath(), "czapp4-" + Path.GetRandomFileName().Replace(".", ""));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Write(root, Tpl, page.Template); Write(root, Css, page.Styles); Write(root, Attrs, page.HtmlAttrs);
        Write(root, "package.json", "{ \"name\": \"web\", \"private\": true }\r\n");
        return root;
    }

    public static void Run(string name, Page page, Func<Ctx, Task> body, int buildMs = 600, int width = 1100, int height = 760, int timeoutS = 300, string[]? record = null)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Directory.CreateDirectory(Dir);
        var root = MakeProject(page);
        using var dev = new Dev(root, page.Login) { BuildMs = buildMs };
        var stage = Path.Combine(Path.GetTempPath(), "czapp4-" + Path.GetRandomFileName().Replace(".", "") + ".stage.json");
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = false;   // (these suites' stand-in agent makes every edit)
        App1.Session? s = null; Ctx? cx = null;
        var early = new List<string>();
        var rf = new CanvasRef { Id = "app-r4", Title = "58ELEC web", Path = stage, Url = dev.Url + "/", Root = root };
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(rf) { Left = -4000, Top = -4000, Width = width, Height = height, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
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
                    // the recorder, in every document from the first: what each part shows, frame by frame
                    if (record != null)
                    {
                        for (int i = 0; i < 100 && w.Core == null; i++) await Task.Delay(50);
                        if (w.Core != null) { await s.Cdp("Page.enable", new { }); await s.Cdp("Page.addScriptToEvaluateOnNewDocument", new { source = Recorder(record) }); }
                    }
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject", 15000);
                    await s.Until(async () => await s.Js("document.querySelector('app-root') && document.querySelector('app-root').children.length ? 'y' : ''") == "y", 8000);
                    await Task.Delay(600);
                    if (record != null) await s.Js(Recorder(record));
                    cx = new Ctx { S = s, Dev = dev, Root = root, Ref = rf };
                    _ = Sample(cx);
                    await body(cx);
                }
                catch (Exception ex) { s?.Fails.Add("TEST ERROR " + ex); }
                finally
                {
                    if (cx != null) cx.Sampling = false;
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
        var seen = cx == null ? "" : string.Join("\n", cx.Seen.Select(x => $"{x.t,6:0.0}s  {x.what}"));
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", log) + "\n\nWHAT THE USER READ:\n" + seen + "\n\nFAILS:\n" + string.Join("\n", fails));
        try { Directory.Delete(root, true); File.Delete(stage); File.Delete(Path.ChangeExtension(stage, ".commit.json")); } catch { }
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }

    // what the user reads (the status note above the bar, and the bar), sampled every 150 ms; each change logged
    static async Task Sample(Ctx c)
    {
        string last = "";
        while (c.Sampling)
        {
            string now;
            try { now = (await c.S.Status()).Replace("\n", " | ") + "  ||  BAR: " + (await c.S.BarText()).Replace("\n", " | "); } catch { now = "(no page)"; }
            if (now != last) { last = now; c.Seen.Add((c.Now, now)); }
            await Task.Delay(150);
        }
    }

    /// the recorder: per animation frame, each part's words and colour, kept across reloads (sessionStorage)
    static string Recorder(string[] sels) => """
        (() => {
          if (window.top !== window || window.__r4on) return; window.__r4on = true;
          const sels = SELS;
          let last = '';
          const f = () => {
            try {
              const v = JSON.stringify(sels.map(s => { if (s === '#bar') { const h = document.getElementById('__cz_app'); const b = h && h.shadowRoot && h.shadowRoot.querySelector('.bar'); return b ? [b.innerText.slice(0, 40), '', 'bar'] : null; } const n = document.querySelector(s); if (!n) return null; const cs = getComputedStyle(n); return [n.textContent.trim().slice(0, 40), cs.color, cs.display]; }));
              if (v !== last) { last = v; const log = JSON.parse(sessionStorage.getItem('__r4') || '[]'); log.push([Math.round(performance.timeOrigin + performance.now()), v]); sessionStorage.setItem('__r4', JSON.stringify(log)); }
            } catch (e) {}
          };
          // the state at the end of every task that changed the page (a paint can come after any of them)
          const go = () => { new MutationObserver(f).observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true }); f(); setInterval(f, 30); };
          if (document.documentElement) go(); else document.addEventListener('readystatechange', go, { once: true });
        })();
        """.Replace("SELS", JsonSerializer.Serialize(sels));

    /// the frames recorded since `since` (unix ms): [time, [[words, colour, display] per part]]
    public static async Task<List<(long t, List<string?> words)>> Frames(App1.Session s, long since = 0)
    {
        var raw = await s.Js("sessionStorage.getItem('__r4') || '[]'");
        var res = new List<(long, List<string?>)>();
        foreach (var e in JsonDocument.Parse(raw).RootElement.EnumerateArray())
        {
            var t = e[0].GetInt64(); if (t < since) continue;
            var parts = JsonDocument.Parse(e[1].GetString()!).RootElement.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Null ? null : p[0].GetString() + "|" + p[1].GetString() + "|" + p[2].GetString()).ToList();
            res.Add((t, parts));
        }
        return res;
    }
    /// how long (ms) part i showed words w after `since`, and how many times it came back to them
    public static (int ms, int times) Showed(List<(long t, List<string?> words)> fr, int i, string? w, long end)
    {
        int ms = 0, times = 0;
        for (int k = 0; k < fr.Count; k++)
        {
            var now = fr[k].words.Count > i ? fr[k].words[i]?.Split('|')[0] : null;
            var prev = k > 0 && fr[k - 1].words.Count > i ? fr[k - 1].words[i]?.Split('|')[0] : "";
            if (now == w) { ms += (int)((k + 1 < fr.Count ? fr[k + 1].t : end) - fr[k].t); if (prev != w) times++; }
        }
        return (ms, times);
    }
    public static string Seq(List<(long t, List<string?> words)> fr, int i)
    {
        var sb = new StringBuilder(); string? last = ""; long t0 = fr.Count > 0 ? fr[0].t : 0;
        foreach (var f in fr) { var w = f.words.Count > i ? f.words[i]?.Split('|')[0] : null; if (w != last) { sb.Append($" → [{f.t - t0} ms] {w ?? "(none)"}"); last = w; } }
        return sb.ToString();
    }
    public static long UnixMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // ---------- shared steps ----------

    public static Task<int> Chips(App1.Session s) => App3.Chips(s);
    /// double-click the words, wait until they can be typed in (as a person would), select them, type, Enter
    public static async Task Retype(App1.Session s, string elJs, string to)
    {
        var b = await s.Box(elJs);
        await s.DoubleClick(b![0] + Math.Min(8, b[2] / 3), b[1] + b[3] / 2);
        await s.Until(async () => await s.Js($"{elJs}.isContentEditable") == "true", 2000);
        await Task.Delay(250);
        await s.Js($"(() => {{ const e = {elJs}; const r = document.createRange(); r.selectNodeContents(e); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await s.Type(to); await Task.Delay(150); await s.Enter();
    }
    /// the bar's box in the page, and the viewport
    public static async Task<(double top, double h, double w, double vw, double vh)> BarBox(App1.Session s)
    {
        var r = await s.Js($"(() => {{ const b = ({App1.Bar}) && {App1.Bar}.querySelector('.bar'); if (!b) return ''; const r = b.getBoundingClientRect(); return [r.top, r.height, r.width, innerWidth, innerHeight].join(','); }})()");
        if (r.Length == 0) return (0, 0, 0, 0, 0);
        var a = r.Split(',').Select(double.Parse).ToArray();
        return (a[0], a[1], a[2], a[3], a[4]);
    }
    /// ms until ok (or -1)
    public static async Task<int> Time(App1.Session s, Func<Task<bool>> ok, int ms = 20000)
    {
        var t0 = DateTime.UtcNow;
        while ((DateTime.UtcNow - t0).TotalMilliseconds < ms) { if (await ok()) return (int)(DateTime.UtcNow - t0).TotalMilliseconds; await Task.Delay(50); }
        return -1;
    }
}
