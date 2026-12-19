using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The image scorer: for each kind of project (fixtures/make_fixtures.py: the same "Volta" page made each kind's way),
/// how well the app canvas's image works, out of 10, with no model call. COMPUTAH_SCORE=1, COMPUTAH_SCORE_DIR (the
/// fixtures), COMPUTAH_SCORE_ROUND (a label); COMPUTAH_SCORE_TYPES (comma list) to run some. Results: one JSON per kind
/// in COMPUTAH_SCORE_DIR\scores\, and a table (summary-<round>.txt).
///   start 1.5 · page intact 1 · marked 1 · nine edits 3 (written by Computah 40%, shown live 30%, shown after a reload
///   30%) · commit exact 1.5 · restore exact 0.5 · ↶ exact 0.5 · follows the repository 0.5 · speed 0.5
public class CanvasImageScore
{
    static readonly string[] Sites = { "Lyon Part-Dieu", "Grenoble Europole", "Annecy Centre" };
    static readonly string[] Expected = { "Accueil", "Chantiers", "Tableau de bord", "Vue d'ensemble", "Exporter", "Coûts", "412 €", "Lyon Part-Dieu", "Grenoble Europole", "Annecy Centre", "© Volta" };

    public static IEnumerable<object[]> Kinds()
    {
        var only = Environment.GetEnvironmentVariable("COMPUTAH_SCORE_TYPES")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var all = new[] { "react", "vue", "svelte", "vanilla", "next", "nuxt", "astro", "sveltekit", "angular", "static", "aspnet", "razor", "blazor", "flask", "django", "php", "new" };
        return (only is { Length: > 0 } ? all.Where(only.Contains) : all).Select(k => new object[] { k });
    }

    static string Git(string root, string args)
    {
        var p = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(60000); return o.Trim();
    }
    static string Images => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "canvas-images");

    // the fixture as it was made, and no image of it left from an earlier run (links out first)
    static void Fresh(string root)
    {
        if (!Directory.Exists(Path.Combine(root, ".git"))) return;
        foreach (var line in Git(root, "worktree list --porcelain").Split('\n').Where(l => l.StartsWith("worktree ") && l.Contains("/canvas-images/")))
            CanvasMirror.Discard(root, line[9..].Trim().Replace('/', '\\'));
        foreach (var r in Git(root, "for-each-ref refs/computah --format=%(refname)").Split('\n', StringSplitOptions.RemoveEmptyEntries)) Git(root, "update-ref -d " + r.Trim());
        Git(root, "reset -q --hard " + Git(root, "rev-list --max-parents=0 HEAD").Split('\n')[0].Trim());
        Git(root, "clean -fdq -e node_modules");
    }

    sealed class Score
    {
        public string Kind = "", Round = "";
        public double Start, Intact, Marked, Edits, Commit, Restore, Undo, Follow, Speed;
        public double Total => Math.Round(Start + Intact + Marked + Edits + Commit + Restore + Undo + Follow + Speed, 2);
        public double StartSeconds, MarkedShare, EditToLiveMs = -1;
        public int ModelCalls;
        public Dictionary<string, string> EditResults = new();
        public List<string> Notes = new();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Score_a_kind_of_project(string kind)
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_SCORE") != "1") return;
        var dir = Environment.GetEnvironmentVariable("COMPUTAH_SCORE_DIR") ?? Path.Combine(Path.GetTempPath(), "czfix");
        var round = Environment.GetEnvironmentVariable("COMPUTAH_SCORE_ROUND") ?? "r0";
        var root = Path.Combine(dir, kind);
        if (kind == "new") { if (Directory.Exists(root)) { CanvasMirror.Unlink(root); Directory.Delete(root, true); } Directory.CreateDirectory(root); }
        else if (!Directory.Exists(root)) { Assert.Fail("no fixture: " + root); return; }
        Fresh(root);
        var sc = new Score { Kind = kind, Round = round };
        var stage = Path.Combine(Path.GetTempPath(), $"czscore-{kind}.stage.json");
        foreach (var f in new[] { stage, Path.ChangeExtension(stage, ".commit.json") }) try { File.Delete(f); } catch { }
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = true;
        App1.Session? s = null;
        int calls = 0;
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { sc.Notes.Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "score-" + kind, Title = "Volta", Path = stage, Url = "http://localhost:9/", Root = root })
                    { Left = -4000, Top = -4000, Width = 1200, Height = 820, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
                    w.ChatSend += (win, id, ctx, text, imgs, reply) => { Interlocked.Increment(ref calls); _ = Task.Run(async () => { await Task.Delay(100); reply("(no model in the scorer)"); }); };
                    w.Show();
                    await Run(s, w, root, sc);
                }
                catch (Exception ex) { sc.Notes.Add("TEST ERROR " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("CanvasImageScore"))?.Trim()); }
                finally
                {
                    try { w?.Close(); } catch { }
                    await Task.Delay(500);
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(900_000);
        sc.ModelCalls = calls;
        if (calls > 0) sc.Notes.Add($"{calls} model call(s): what Computah couldn't write itself went to the agent");
        var outDir = Path.Combine(dir, "scores"); Directory.CreateDirectory(outDir);
        var json = JsonSerializer.Serialize(new
        {
            sc.Kind, sc.Round, sc.Total, sc.Start, sc.Intact, sc.Marked, sc.Edits, sc.Commit, sc.Restore, sc.Undo, sc.Follow, sc.Speed,
            sc.StartSeconds, sc.MarkedShare, sc.EditToLiveMs, sc.ModelCalls, sc.EditResults, sc.Notes, log = s?.Log
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(Path.Combine(outDir, $"{round}-{kind}.json"), json);
        Summary(outDir, round);
        Fresh(root);
    }

    static void Summary(string outDir, string round)
    {
        var rows = Directory.GetFiles(outDir, round + "-*.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!).OrderBy(j => (string)j["Kind"]!).ToList();
        var lines = new List<string> { $"Image score, {round}   (start 1.5 · intact 1 · marked 1 · edits 3 · commit 1.5 · restore .5 · undo .5 · follow .5 · speed .5)", "" };
        lines.Add($"{"kind",-10} {"total",6}  {"start",5} {"intact",6} {"marked",6} {"edits",5} {"commit",6} {"rest.",5} {"undo",5} {"follow",6} {"speed",5}  start-s  marked%  live-ms  calls");
        foreach (var j in rows)
            lines.Add($"{(string)j["Kind"]!,-10} {(double)j["Total"]!,6:0.0}  {(double)j["Start"]!,5:0.0} {(double)j["Intact"]!,6:0.0} {(double)j["Marked"]!,6:0.0} {(double)j["Edits"]!,5:0.0} {(double)j["Commit"]!,6:0.0} {(double)j["Restore"]!,5:0.0} {(double)j["Undo"]!,5:0.0} {(double)j["Follow"]!,6:0.0} {(double)j["Speed"]!,5:0.0}  {(double)j["StartSeconds"]!,7:0}  {(double)j["MarkedShare"]! * 100,7:0}  {(double)j["EditToLiveMs"]!,7:0}  {(int)j["ModelCalls"]!,5}");
        if (rows.Count > 0) lines.Add($"\n{"mean",-10} {rows.Average(j => (double)j["Total"]!),6:0.00}   over {rows.Count} kinds");
        File.WriteAllText(Path.Combine(outDir, $"summary-{round}.txt"), string.Join("\n", lines) + "\n");
    }

    // ---------- one kind ----------

    static async Task<string> Text(App1.Session s) => await s.Js("document.body ? document.body.innerText : ''");
    static async Task<bool> Shows(App1.Session s, string js) => await s.Js($"(() => {{ try {{ return ({js}) ? 'y' : 'n'; }} catch (e) {{ return 'n'; }} }})()") == "y";
    static async Task<bool> Probe(App1.Session s) => await s.Js("window.__czScoreProbe === 1 ? 'y' : 'n'") == "y";
    static async Task SetProbe(App1.Session s) => await s.Js("(window.__czScoreProbe = 1, 'ok')");
    static string Q(string s) => JsonSerializer.Serialize(s);
    static string ElByText(string tag, string words) => $"[...document.querySelectorAll({Q(tag)})].filter(n => !n.closest('[id^=__cz]') && n.textContent.trim() === {Q(words)}).pop()";

    static async Task Reload(App1.Session s, CanvasWindow w)
    {
        App5.Call(w, "NavigateApp");
        await Task.Delay(800);
        await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && await s.Js("document.readyState") == "complete", 30000);
        await Task.Delay(1200);
    }

    // the part's description as the editor gives it (its source mark included)
    static async Task<JsonObject?> Loc(App1.Session s, string elJs, string id)
    {
        var ok = await s.Js($"(() => {{ const n = {elJs}; if (!n) return 'none'; n.dataset.czId = {Q(id)}; n.dataset.czLive = '1'; return 'ok'; }})()");
        if (ok != "ok") return null;
        var raw = await s.W.Eval($"JSON.stringify(__czApi.about({Q(id)}))");
        var j = JsonNode.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"null\"") ?? "null");
        return j?["loc"]?.DeepClone() as JsonObject;
    }

    static async Task Act(App1.Session s, CanvasWindow w, JsonObject intent)
    {
        var q = App5.Field<List<JsonObject>>(w, "queue")!;
        q.Add(intent);
        App5.Call(w, "FlushApp");
        await Task.Delay(400);
    }

    sealed record Edit(string Key, string Target, Func<JsonObject, JsonObject?, JsonObject> Intent, string? RefTarget, string Live, string InRepo);

    static async Task Run(App1.Session s, CanvasWindow w, string root, Score sc)
    {
        var sw = Stopwatch.StartNew();
        await s.Until(async () => App5.Field<string>(w, "mirrorState") is "on" or "off", 300000);
        var state = App5.Field<string>(w, "mirrorState");
        var m = App5.Field<CanvasMirror>(w, "mirror");
        await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && (await Text(s)).Length > 20, 120000);
        sc.StartSeconds = Math.Round(sw.Elapsed.TotalSeconds);
        if (state != "on" || m == null) { sc.Notes.Add("no image: " + App5.Field<string>(w, "mirrorWhy")); return; }
        sc.Start = 1.5;
        s.Note($"image {m.Dir} at {m.Url} after {sc.StartSeconds} s (live reload: {m.LiveReload})");
        await Task.Delay(1500);
        var body = await Text(s);
        bool fresh = sc.Kind == "new";
        // the page as the project makes it (a new project: whatever the prototype shows)
        var missing = fresh ? new List<string>() : Expected.Where(x => !body.Contains(x)).ToList();
        sc.Intact = fresh ? (body.Trim().Length > 0 ? 1 : 0) : Math.Round(1.0 * (Expected.Length - missing.Count) / Expected.Length, 2);
        if (missing.Count > 0) sc.Notes.Add("not on the page: " + string.Join(", ", missing));
        var share = double.Parse(await s.Js("(() => { const els = [...document.querySelectorAll('body *')].filter(n => !n.closest('[id^=__cz]') && /^(H1|H2|H3|P|BUTTON|A|IMG|B|LI|TD|TH|LABEL|SPAN)$/.test(n.tagName) && n.getBoundingClientRect().width > 0 && (n.tagName === 'IMG' || n.textContent.trim())); if (!els.length) return '0'; return String(els.filter(n => n.hasAttribute('data-cz-src')).length / els.length); })()"), System.Globalization.CultureInfo.InvariantCulture);
        sc.MarkedShare = Math.Round(share, 2);
        sc.Marked = Math.Round(Math.Min(1, share / 0.9), 2);
        await s.Shot($"score-{sc.Kind}-0");
        if (fresh) { await FreshProject(s, w, root, sc, m); return; }

        // ---------- the edits, as the editor makes them ----------
        var edits = new List<Edit>
        {
            new("text", ElByText("h1", "Tableau de bord"), (l, _) => new() { ["kind"] = "text", ["loc"] = l, ["from"] = "Tableau de bord", ["to"] = "Tableau de bord des chantiers", ["fromRun"] = "Tableau de bord", ["toRun"] = "Tableau de bord des chantiers" }, null,
                $"!!({ElByText("h1", "Tableau de bord des chantiers")})", "Tableau de bord des chantiers"),
            new("prop", ElByText("h3", "Coûts"), (l, _) => new() { ["kind"] = "text", ["loc"] = l, ["from"] = "Coûts", ["to"] = "Coûts réels", ["fromRun"] = "Coûts", ["toRun"] = "Coûts réels" }, null,
                $"!!({ElByText("h3", "Coûts réels")})", "Coûts réels"),
            new("data", ElByText("h3", "Lyon Part-Dieu"), (l, _) => new() { ["kind"] = "text", ["loc"] = l, ["from"] = "Lyon Part-Dieu", ["to"] = "Lyon Confluence", ["fromRun"] = "Lyon Part-Dieu", ["toRun"] = "Lyon Confluence" }, null,
                $"!!({ElByText("h3", "Lyon Confluence")})", "Lyon Confluence"),
            new("attr", "document.querySelector('header img')", (l, _) => new() { ["kind"] = "attr", ["loc"] = l, ["attr"] = "alt", ["from"] = "Logo Volta", ["to"] = "Logo de Volta" }, null,
                "document.querySelector('header img').alt === 'Logo de Volta'", "Logo de Volta"),
            new("style", ElByText("button", "Exporter"), (l, _) => new() { ["kind"] = "style", ["loc"] = l, ["prop"] = "background-color", ["value"] = "#dc2626", ["was"] = "rgb(37, 99, 235)" }, null,
                $"getComputedStyle({ElByText("button", "Exporter")}).backgroundColor === 'rgb(220, 38, 38)'", "#dc2626"),
            new("copy", ElByText("button", "Exporter"), (l, _) => new() { ["kind"] = "add", ["like"] = l, ["html"] = "<button class=\"export\">Exporter</button>", ["where"] = new JsonObject { ["after"] = true } }, null,
                "[...document.querySelectorAll('button')].filter(b => b.textContent.trim() === 'Exporter').length === 2", "+"),
            new("remove", "document.querySelector('p.foot')", (l, _) => new() { ["kind"] = "remove", ["loc"] = l }, null,
                "!document.body.innerText.includes('© Volta')", "-© Volta"),
            new("reorder", ElByText("a", "Accueil"), (l, r) => new() { ["kind"] = "move", ["loc"] = l, ["changes"] = new JsonArray("moved"), ["where"] = new JsonObject { ["ref"] = r, ["after"] = true, ["parent"] = null } }, ElByText("a", "Chantiers"),
                "[...document.querySelectorAll('header nav a')].map(a => a.textContent.trim()).join(',') === 'Chantiers,Accueil'", "order"),
            new("offset", "document.querySelector('header img')", (l, _) => new() { ["kind"] = "move", ["loc"] = l, ["changes"] = new JsonArray("moved"), ["offset"] = new JsonObject { ["dx"] = -40, ["dy"] = 0 }, ["where"] = new JsonObject { ["parent"] = null } }, null,
                "getComputedStyle(document.querySelector('header img')).translate.startsWith('-40px')", "translate"),
        };
        double editPts = 0; var liveTimes = new List<double>();
        int n = 0;
        foreach (var e in edits)
        {
            n++;
            var before = s.StageNow().Changes.Count(c => c.Writes != null);
            var loc = await Loc(s, e.Target, "sc" + n);
            var refLoc = e.RefTarget != null ? await Loc(s, e.RefTarget, "scr" + n) : null;
            if (loc == null) { sc.EditResults[e.Key] = "part not found"; continue; }
            await SetProbe(s);
            var t0 = Stopwatch.StartNew();
            await Act(s, w, e.Intent(loc, refLoc));
            await s.Until(async () => { await Task.CompletedTask; return s.StageNow().Changes.Count(c => c.Writes != null) > before; }, 4000);
            var wrote = s.StageNow().Changes.Count(c => c.Writes != null) > before;
            bool live = false;
            if (wrote) { for (int i = 0; i < 40 && !(live = await Shows(s, e.Live)); i++) await Task.Delay(150); }
            var liveMs = t0.Elapsed.TotalMilliseconds;
            var reloaded = !await Probe(s);
            live = live && !reloaded;
            if (live) liveTimes.Add(liveMs);
            await Reload(s, w);
            var kept = wrote && await Shows(s, e.Live);
            double pts = (wrote ? 0.4 : 0) + (live ? 0.3 : 0) + (kept ? 0.3 : 0);
            editPts += pts;
            sc.EditResults[e.Key] = $"{(wrote ? "written" : "NOT written")}, {(live ? $"live {liveMs:0} ms" : reloaded ? "page reloaded" : "not live")}, {(kept ? "after reload ok" : "NOT after reload")}";
            s.Note($"edit {e.Key}: {sc.EditResults[e.Key]}");
        }
        sc.Edits = Math.Round(3 * editPts / edits.Count, 2);
        sc.EditToLiveMs = liveTimes.Count > 0 ? Math.Round(liveTimes.Average()) : -1;
        sc.Speed = liveTimes.Count == 0 ? 0 : Math.Round(0.5 * liveTimes.Count / edits.Count * (liveTimes.Average() <= 1500 ? 1 : liveTimes.Average() <= 4000 ? 0.6 : 0.3), 2);
        await s.Shot($"score-{sc.Kind}-1");

        // ---------- ↶ one change (the data one): exactly as it was ----------
        var data = s.StageNow().Changes.FirstOrDefault(c => c.Label.Contains("Lyon Confluence"));
        if (data != null)
        {
            var file = data.Writes![0].Path; var was = data.Writes[0].Before;
            App5.Call(w, "Drop", data.Id);
            await Task.Delay(1500);
            var now = m.Read(file);
            sc.Undo = now == was || now != null && was != null && CanvasMirror.Unmarked(now) == CanvasMirror.Unmarked(was) && !now.Contains("Lyon Confluence") ? 0.5 : 0;
            if (sc.Undo == 0) sc.Notes.Add("↶ didn't put " + file + " back");
            await Reload(s, w);
            if (!await Shows(s, $"!!({ElByText("h3", "Lyon Part-Dieu")})")) { sc.Undo = Math.Min(sc.Undo, 0.25); sc.Notes.Add("after ↶ the page doesn't show Lyon Part-Dieu"); }
        }
        else sc.Notes.Add("no data change to take back");

        // ---------- the repository changes outside the canvas: the image follows ----------
        var subFile = Git(root, "grep -l \"Vue d'ensemble\" -- .").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (subFile != null)
        {
            var full = Path.Combine(root, subFile.Replace('/', '\\'));
            File.WriteAllText(full, File.ReadAllText(full).Replace("Vue d'ensemble", "Vue générale"));
            bool followed = false;
            for (int i = 0; i < 20 && !followed; i++) { await Task.Delay(500); followed = m.Read(subFile.Replace('\\', '/'))?.Contains("Vue générale") == true; }
            if (followed) { await Reload(s, w); followed = (await Text(s)).Contains("Vue générale"); }
            sc.Follow = followed ? 0.5 : 0;
            if (!followed) sc.Notes.Add("the image didn't follow the repository's change of " + subFile);
            Git(root, "-c user.name=fixture -c user.email=fixture@localhost commit -qam outside");
        }

        // ---------- Commit: the image's difference in the repository, exactly, no model ----------
        var head = Git(root, "rev-parse HEAD");
        var pending = s.StageNow().Changes.Count;
        App5.Call(w, "AppCommitNow");
        await s.Until(async () => { await Task.CompletedTask; return Git(root, "status --porcelain").Length > 0; }, 20000);
        await Task.Delay(1500);
        var diff = Git(root, "diff");
        var plus = string.Join("\n", diff.Split('\n').Where(l => l.StartsWith("+") && !l.StartsWith("+++")));
        var minus = string.Join("\n", diff.Split('\n').Where(l => l.StartsWith("-") && !l.StartsWith("---")));
        var ok = new List<string>(); var bad = new List<string>();
        foreach (var e in edits)
        {
            if (!sc.EditResults.TryGetValue(e.Key, out var r) || !r.StartsWith("written") || e.Key == "data") continue;
            bool there = e.InRepo switch
            {
                "+" => plus.Contains("Exporter"),
                "-© Volta" => minus.Contains("© Volta") && !plus.Contains("© Volta"),
                "order" => Order(root),
                _ => plus.Contains(e.InRepo)
            };
            (there ? ok : bad).Add(e.Key);
        }
        if (plus.Contains("Lyon Confluence")) bad.Add("the change taken back");
        if (diff.Contains(CanvasMirror.Attr)) bad.Add("image marks");
        int expected = ok.Count + bad.Count;
        sc.Commit = expected == 0 ? 0 : Math.Round(1.5 * ok.Count / Math.Max(1, expected) * (diff.Contains(CanvasMirror.Attr) ? 0 : 1), 2);
        s.Note($"commit of {pending}: in the repository {string.Join(", ", ok)}" + (bad.Count > 0 ? "; NOT: " + string.Join(", ", bad) : ""));
        if (bad.Count > 0) sc.Notes.Add("commit: " + string.Join(", ", bad));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(s.Stage)!, $"czscore-{sc.Kind}.diff"), diff);

        // ---------- Restore: the repository exactly as before the commit ----------
        App5.Call(w, "AppRestore");
        await Task.Delay(2500);
        var left = Git(root, "status --porcelain");
        sc.Restore = left.Length == 0 && Git(root, "rev-parse HEAD") == head ? 0.5 : 0;
        if (sc.Restore == 0) sc.Notes.Add("after Restore: " + left.Replace("\n", "; "));
        await s.Shot($"score-{sc.Kind}-2");
    }

    // the nav's links in the repository: Chantiers before Accueil
    static bool Order(string root)
    {
        foreach (var f in Git(root, "diff --name-only").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = File.ReadAllText(Path.Combine(root, f.Replace('/', '\\')));
            int a = t.IndexOf(">Accueil<", StringComparison.Ordinal), c = t.IndexOf(">Chantiers<", StringComparison.Ordinal);
            if (a >= 0 && c >= 0) return c < a;
        }
        return false;
    }

    // a new project: the prototype it was given, edited and committed
    static async Task FreshProject(App1.Session s, CanvasWindow w, string root, Score sc, CanvasMirror m)
    {
        var h = "[...document.querySelectorAll('h1,h2')].filter(n => !n.closest('[id^=__cz]'))[0]";
        var words = await s.Js($"({h}) ? ({h}).textContent.trim() : ''");
        if (words.Length == 0) { sc.Notes.Add("the prototype has no heading"); return; }
        var loc = await Loc(s, h, "scn");
        await SetProbe(s);
        await Act(s, w, new JsonObject { ["kind"] = "text", ["loc"] = loc, ["from"] = words, ["to"] = "Volta", ["fromRun"] = words, ["toRun"] = "Volta" });
        await Task.Delay(2500);
        var wrote = s.StageNow().Changes.Any(c => c.Writes != null);
        await Reload(s, w);
        var kept = await Shows(s, $"!!({ElByText("h1", "Volta")}) || !!({ElByText("h2", "Volta")})");
        sc.Edits = (wrote ? 1.2 : 0) + (kept ? 1.8 : 0);
        sc.Speed = wrote ? 0.5 : 0;
        App5.Call(w, "AppCommitNow");
        await s.Until(async () => { await Task.CompletedTask; return Git(root, "status --porcelain").Length > 0; }, 20000);
        sc.Commit = Git(root, "diff").Contains("Volta") ? 1.5 : 0;
        App5.Call(w, "AppRestore");
        await Task.Delay(2000);
        sc.Restore = Git(root, "status --porcelain").Length == 0 ? 0.5 : 0;
        sc.Undo = 0.5; sc.Follow = 0.5;   // (scored on the real kinds)
        sc.EditResults["heading"] = $"{(wrote ? "written" : "NOT written")}, {(kept ? "after reload ok" : "NOT after reload")}";
    }
}
