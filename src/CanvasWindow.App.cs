using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// An app canvas: the user's project running from its dev server, shown as itself (no copy, no frame), shaped with the
/// canvas's tools. What the user changes is mapped by the agent to the project's source and STAGED (a preview on the
/// running app, with ↶ on each); Commit writes the staged edits into the project exactly, the app rebuilds and reloads,
/// and the user keeps the result or restores the files as they were.
public sealed partial class CanvasWindow
{
    bool App => Ref.Url != null;
    string AppRoot => Ref.Root ?? "";
    string CommitPath => Path.ChangeExtension(Page, ".commit.json");   // x.stage.json → x.stage.commit.json
    string appAt = "";                    // the app's address now (its route)
    StageFile appStage = new();
    string? stageError;                   // the stage file doesn't parse: the last good list stays
    StageCommit? appCommit;               // written into the project, not yet kept or restored
    readonly List<StageChange> appDropped = new();   // taken back by the user: Ctrl+Y brings the last one back
    readonly HashSet<string> droppedIds = new(StringComparer.Ordinal);   // the agent's next write mustn't resurrect them
    string appPhase = "";                 // "rebuilding": committed, waiting for the app to show it
    FileSystemWatcher? stageWatcher;
    System.Windows.Threading.DispatcherTimer? stageTimer;

    // ---------- the project's files (kept byte-faithful: encoding marks, protected paths) ----------

    // A project file as its exact bytes (one Latin-1 char per byte): whatever its encoding or BOM, what's put back is
    // byte for byte what was there.
    static string? ReadProject(string path)
    {
        try { return File.Exists(path) ? System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)) : null; }
        catch { return null; }
    }

    void WriteProject(string path, string text)
    {
        if (BuiltinSession.Protected(Path.GetFullPath(path))) throw new UnauthorizedAccessException("a protected file: " + path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".cz-tmp";
        File.WriteAllBytes(tmp, System.Text.Encoding.Latin1.GetBytes(text));
        File.Move(tmp, path, overwrite: true);
        lock (projCache) { ourWrites[path] = text; }
    }
    readonly Dictionary<string, string> ourWrites = new(StringComparer.OrdinalIgnoreCase);   // a commit's or restore's own writes

    // ---------- the stage file ----------

    void LoadStage()
    {
        string text;
        try { text = File.Exists(Page) ? ReadShared(Page) : ""; } catch { return; }
        var (s, err) = CanvasStage.Parse(text);
        stageError = err;
        if (s != null)
        {
            // a change the user took back stays gone (the agent may write the file from an older read)
            s.Changes.RemoveAll(c => droppedIds.Contains(c.Id) && appDropped.Any(d => d.Id == c.Id && Same(d, c)));
            bool stamped = false;
            foreach (var c in s.Changes) if (c.Intent == null && c.Route == null && !c.Id.StartsWith("agent-edit-")) { c.Route = RouteNow; stamped = true; }
            appStage = s;
            if (stamped) SaveStage();
        }
        if (appCommit == null && File.Exists(CommitPath))
            try
            {
                appCommit = CanvasStage.ReadCommit(File.ReadAllText(CommitPath));
                if (appCommit != null)
                {
                    // a canvas opened again: a commit never checked is checked first; one checked keeps what it found
                    missing = appCommit.Changes.Where(x => appCommit.Missing.Contains(x.Id)).ToList();
                    uncheckedIds = appCommit.Unchecked.ToHashSet();
                    if (!appCommit.Checked)
                    {
                        appPhase = "rebuilding"; commitAt = DateTime.UtcNow; verifyTries = 0; reloadsForCommit = 1; rawBefore = null; reopenedCommit = true;
                        if (ready) Dispatcher.BeginInvoke(() => { if (!closedFlag && appPhase == "rebuilding") _ = VerifyCommit(); });
                    }
                }
            }
            catch { }
    }

    // the stage read again, these changes as they are in memory (measured since)
    void LoadStageKeep(List<StageChange> mine)
    {
        LoadStage();
        for (int i = 0; i < appStage.Changes.Count; i++)
            if (mine.FirstOrDefault(m => m.Id == appStage.Changes[i].Id) is { } m) appStage.Changes[i] = m;
    }

    HashSet<string> uncheckedIds = new();   // committed changes on pages not looked at since (checked when the user goes there)
    string RouteNow => Uri.TryCreate(appAt.Length > 0 ? appAt : Ref.Url!, UriKind.Absolute, out var u) ? u.AbsolutePath : "/";
    bool Here(StageChange c) => c.Route == null || string.Equals(c.Route.TrimEnd('/'), RouteNow.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // the check's findings, kept with the commit (a canvas opened again knows them)
    void Judged()
    {
        if (appCommit == null) return;
        appCommit.Checked = true; appCommit.Missing = missing.Select(m => m.Id).ToList(); appCommit.Unchecked = uncheckedIds.ToList();
        SaveCommit();
    }

    static bool Same(StageChange a, StageChange b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    void SaveStage()
    {
        try { CanvasBoard.WriteFile(Page, CanvasStage.Write(appStage)); } catch (Exception ex) { Paths.Log("app canvas stage: " + ex.Message); }
    }

    void SaveCommit()
    {
        try
        {
            if (appCommit == null) { if (File.Exists(CommitPath)) File.Delete(CommitPath); }
            else CanvasBoard.WriteFile(CommitPath, CanvasStage.WriteCommit(appCommit));
        }
        catch (Exception ex) { Paths.Log("app canvas commit file: " + ex.Message); }
    }

    string? ProblemOf(StageChange c) => AppRoot.Length == 0 ? "the canvas has no project folder" : Problems().GetValueOrDefault(c.Id) ?? CanvasStage.Problem(AppRoot, c, ReadProject);
    Dictionary<string, string?> Problems()
    {
        if (AppRoot.Length == 0) return appStage.Changes.ToDictionary(c => c.Id, c => (string?)"the canvas has no project folder");
        var ps = CanvasStage.Problems(AppRoot, appStage.Changes, ReadProject);
        var d = new Dictionary<string, string?>();
        for (int i = 0; i < appStage.Changes.Count; i++) d[appStage.Changes[i].Id] = ps[i];
        return d;
    }
    // a change made in the image's source (the helper's, the agent's) has no preview of its own: its part's mark is where its ↶ goes
    static object PreviewsOf(StageChange c) => (c.Previews.Count == 0 && c.Mark != null ? new List<StagePreview> { new() { Selector = $"[{CanvasMirror.Attr}=\"{c.Mark}\"]" } } : c.Previews).Select(p => new { selector = p.Selector, text = p.Text, addClass = p.AddClass, removeClass = p.RemoveClass, style = p.Style, attr = p.Attr, hide = p.Hide, before = p.Before, after = p.After, into = p.Into, insert = p.Insert, words = p.Words, refWords = p.RefWords, checkOnly = p.CheckOnly, check = p.Check, @base = p.Base, others = p.Others });

    /// The staged changes, the commit and what's going on, for the page's layer.
    void PushStage(string? then = null)
    {
        if (!ready || web.CoreWebView2 == null) { if (then != null) Run(then); return; }
        var state = new
        {
            changes = appStage.Changes.Select(c => new
            {
                id = c.Id, label = c.Label, css = c.Css, route = c.Route,
                previews = PreviewsOf(c),
                files = c.Edits.Select(e => e.File).Distinct().ToList(),
                problem = (string?)null, mine = c.Intent != null
            }),
            committed = appCommit == null ? null : new
            {
                labels = appCommit.Changes.Select(c => c.Label).ToList(),
                files = appCommit.Files.Select(f => Path.GetRelativePath(AppRoot.Length > 0 ? AppRoot : Path.GetDirectoryName(f.Path)!, f.Path).Replace('\\', '/')).ToList(),
                changes = appCommit.Changes.Select(c => new { id = c.Id, label = c.Label, css = c.Css, route = c.Route, previews = PreviewsOf(c) })
            },
            phase = appPhase,
            missing = missing.Select(m => m.Label).ToList(),
            elsewhere = appCommit == null ? 0 : uncheckedIds.Count,
            error = stageError,
            busy = inFlight || committing,
            clash = clashes.Select(c => Path.GetFileName(c)).ToList(),
            committing,
            canRedo = appDropped.Count > 0,
            noRoot = AppRoot.Length == 0 || !Directory.Exists(AppRoot)
        };
        var js = J(state);
        Run($"window.__czApp && __czApp.state({js})" + (then != null ? ";" + then : ""));
        _ = KeepStateForNextPage(js);
    }

    // the image, given to every page as it's created: a reload (the dev server's) shows it from the first frame
    string? stateScriptId; string? stateScriptJs;
    async Task KeepStateForNextPage(string js)
    {
        if (js == stateScriptJs || web.CoreWebView2 == null) return;
        stateScriptJs = js;
        try
        {
            var old = stateScriptId; stateScriptId = null;
            if (old != null) web.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(old);
            var id = await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync($"window.__czAppState = {js};");
            if (stateScriptJs == js) stateScriptId = id; else web.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(id);
        }
        catch { }
    }

    void WatchStage()
    {
        try
        {
            if (!File.Exists(Page)) CanvasBoard.WriteFile(Page, CanvasStage.Empty);
            LoadStage();
            WatchProject();
            stageWatcher?.Dispose();
            stageWatcher = new FileSystemWatcher(Path.GetDirectoryName(Page)!, Path.GetFileName(Page))
            { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            void Poke() => Dispatcher.BeginInvoke(() =>
            {
                if (closedFlag) return;
                stageTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                stageTimer.Tick -= StageTick; stageTimer.Tick += StageTick;
                stageTimer.Stop(); stageTimer.Start();
            });
            stageWatcher.Changed += (_, _) => Poke(); stageWatcher.Created += (_, _) => Poke(); stageWatcher.Renamed += (_, _) => Poke();
            stageWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Paths.Log("app canvas watch: " + ex.Message); }
    }

    void StageTick(object? s, EventArgs e) { stageTimer?.Stop(); LoadStage(); PushStage(); }

    // ---------- the project's files during a turn: an agent that writes them itself (instead of staging) ----------
    // Text files of the project are known as they were before each turn, so whatever the agent writes into the project
    // during a canvas turn becomes a pending commit: shown, kept, or restored exactly.

    readonly Dictionary<string, string> projCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string?> turnTouched = new(StringComparer.OrdinalIgnoreCase);   // path -> before (null: new)
    bool turnOpen, cacheReady;
    FileSystemWatcher? projWatcher;
    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", "dist", "build", "out", "bin", "obj", ".angular", ".next", ".nuxt", ".svelte-kit", "coverage", ".cache", ".vite", ".turbo", "target", "vendor" };
    static readonly HashSet<string> TextExt = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte", ".astro", ".css", ".scss", ".sass", ".less", ".json", ".md", ".cshtml", ".razor", ".xml", ".xlf", ".yml", ".yaml", ".txt", ".svg", ".php", ".py", ".rb", ".erb", ".cs", ".go",
        ".xaml", ".axaml", ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".resx", ".settings", ".config", ".dart", ".kt", ".java", ".swift" };
    readonly HashSet<string> projPaths = new(StringComparer.OrdinalIgnoreCase);   // every tracked file there is (known before a turn)
    string? watchRoot;
    // the repository the app is in: its git root, else the highest workspace above the app's folder (a monorepo with
    // its package.json, nx.json, a .sln…), up to 4 levels up and never the user's own folder or a drive; else the app's
    string WatchRoot()
    {
        if (watchRoot != null) return watchRoot;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        string? best = null;
        var d = AppRoot;
        for (int i = 0; i < 5 && d != null && Path.GetDirectoryName(d) != null && !string.Equals(d.TrimEnd('\\'), home, StringComparison.OrdinalIgnoreCase); i++, d = Path.GetDirectoryName(d))
        {
            if (Directory.Exists(Path.Combine(d, ".git")) || File.Exists(Path.Combine(d, ".git"))) return watchRoot = d;
            try
            {
                if (new[] { "package.json", "nx.json", "angular.json", "pnpm-workspace.yaml", "lerna.json", "turbo.json", "go.mod", "pyproject.toml" }.Any(m => File.Exists(Path.Combine(d, m))) ||
                    Directory.EnumerateFiles(d, "*.sln").Any()) best = d;
            }
            catch { }
        }
        return watchRoot = best ?? AppRoot;
    }
    bool Tracked(string path)
    {
        if (!TextExt.Contains(Path.GetExtension(path))) return false;
        var rel = Path.GetRelativePath(WatchRoot(), path);
        if (rel.StartsWith("..")) return false;
        return !rel.Split(Path.DirectorySeparatorChar).SkipLast(1).Any(SkipDirs.Contains);
    }

    void WatchProject()
    {
        if (AppRoot.Length == 0 || !Directory.Exists(AppRoot) || projWatcher != null) return;
        var root = WatchRoot();
        Task.Run(() =>
        {
            // every tracked path is known; the text of as many as memory allows (the app's own folder first)
            int n = 0; long bytes = 0;
            var stack = new Stack<string>(); stack.Push(root); if (!string.Equals(root, AppRoot, StringComparison.OrdinalIgnoreCase)) stack.Push(AppRoot);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (stack.Count > 0 && n < 200_000)
            {
                var d = stack.Pop();
                if (!seen.Add(d)) continue;
                try
                {
                    foreach (var sd in Directory.EnumerateDirectories(d)) if (!SkipDirs.Contains(Path.GetFileName(sd))) stack.Push(sd);
                    foreach (var f in Directory.EnumerateFiles(d))
                    {
                        if (!TextExt.Contains(Path.GetExtension(f))) continue;
                        n++;
                        lock (projCache) projPaths.Add(f);
                        try { var len = new FileInfo(f).Length; if (len > 4_000_000 || bytes + len > 400_000_000) continue; bytes += len; } catch { continue; }
                        var t = ReadProject(f);
                        if (t != null) lock (projCache) projCache.TryAdd(f, t);
                    }
                }
                catch { }
            }
            lock (projCache) cacheReady = true;
        });
        try
        {
            projWatcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            projWatcher.Changed += (_, e) => Touched(e.FullPath); projWatcher.Created += (_, e) => Touched(e.FullPath);
            projWatcher.Deleted += (_, e) => Touched(e.FullPath);
            projWatcher.Renamed += (_, e) => { Touched(e.OldFullPath); Touched(e.FullPath); };
            projWatcher.InternalBufferSize = 64 * 1024;
            // too many changes at once (a big pull): some events lost; the whole project looked at again
            projWatcher.Error += (_, _) => Dispatcher.BeginInvoke(() => { if (!closedFlag) MirrorResync(); });
            projWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Paths.Log("app canvas project watch: " + ex.Message); }
    }

    void Touched(string path)
    {
        if (path.EndsWith(".cz-tmp", StringComparison.OrdinalIgnoreCase) || !Tracked(path)) return;
        lock (projCache)
        {
            if (ourWrites.TryGetValue(path, out var mine) && ReadProject(path) == mine) { projCache[path] = mine; return; }
            // during a turn: what it was (its text, or that it existed without Computah knowing its text, or that it's new)
            if (turnOpen) { if (!turnTouched.ContainsKey(path)) turnTouched[path] = projCache.TryGetValue(path, out var b) ? b : projPaths.Contains(path) ? Unknown : null; return; }
            if (mirror != null) MirrorFollow(path);
            var t = ReadProject(path);
            if (t == null) { projCache.Remove(path); projPaths.Remove(path); } else { projCache[path] = t; projPaths.Add(path); }
        }
    }

    static readonly string Unknown = new('\0', 1);   // (a marker: compared by reference)
    void TurnStarts() { lock (projCache) { turnOpen = true; turnTouched.Clear(); } }

    /// The turn is over: the project files it changed (not through the stage), as they were and are.
    List<StageFileState> TurnEnds()
    {
        var res = new List<StageFileState>();
        lock (projCache)
        {
            turnOpen = false;
            foreach (var (path, before) in turnTouched)
            {
                var now = ReadProject(path);
                if (now == null) { projCache.Remove(path); projPaths.Remove(path); } else { projCache[path] = now; projPaths.Add(path); }
                if (now == before || before == null && !cacheReady) continue;
                if (now == null && before == null) continue;
                if (ReferenceEquals(before, Unknown)) { res.Add(new StageFileState { Path = path, Before = null, After = now ?? "", Unknown = true }); continue; }
                res.Add(new StageFileState { Path = path, Before = before, After = now ?? "", Deleted = now == null ? true : null });
            }
            turnTouched.Clear();
        }
        return res;
    }

    /// What the agent wrote into the project itself becomes a commit waiting for the user: Keep or Restore.
    void DirectEdits(List<StageFileState> files)
    {
        if (files.Count == 0) return;
        var names = string.Join(", ", files.Select(f => Path.GetRelativePath(AppRoot, f.Path).Replace('\\', '/')));
        var c = new StageChange { Id = "agent-edit-" + DateTime.UtcNow.Ticks, Label = "The agent's own edit of " + names };
        if (appCommit == null) appCommit = new StageCommit { At = DateTime.UtcNow };
        appCommit.Changes.Add(c);
        foreach (var f in files)
        {
            var had = appCommit.Files.FirstOrDefault(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase));
            if (had != null) { had.After = f.After; had.Deleted = f.Deleted; } else appCommit.Files.Add(f);
        }
        SaveCommit();
        AppSay("The agent wrote into the project itself (" + names + ") instead of staging: it's in the project now. Keep it, or Restore puts the files back as they were.", 20000);
    }

    // ---------- the running app ----------

    static bool SameOrigin(string a, string b)
    {
        try { var x = new Uri(a); var y = new Uri(b); return x.Scheme == y.Scheme && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port; }
        catch { return false; }
    }

    void NavigateApp()
    {
        if (web.CoreWebView2 == null) return;
        if (MirrorFirst()) return;
        if (mirror == null && Ref.Url?.StartsWith(CanvasBoard.ProjectUrl) == true)
        {
            // a project folder Computah would serve, but no image of it could be made
            downShown = true;
            var style = "<style>body{margin:0;display:grid;place-items:center;height:100vh;background:#1C1D24;color:#E5E7EB;font:15px Segoe UI,sans-serif}div{max-width:520px;padding:24px;line-height:1.5}button{margin-top:12px;font:600 13px Segoe UI,sans-serif;border:0;border-radius:6px;padding:7px 14px;background:#4F46E5;color:#fff;cursor:pointer}</style>";
            web.CoreWebView2.NavigateToString("<!doctype html><html><head><meta charset=\"utf-8\">" + style + "</head><body><div><b>This project can't open on the canvas yet</b><br>"
                + System.Net.WebUtility.HtmlEncode(mirrorWhy ?? "Computah couldn't make its working copy")
                + (firstBuildFailed != null
                    ? (firstBuildFailed.StartsWith("It didn't build") ? "<br><br>It's a desktop app that doesn't build as it is." : "<br><br>It's a desktop app that stops as soon as it starts.") + " Your agent can fix it in the project; the canvas opens it again after.<br><button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'fixFirstBuild'}))\">Ask the agent to fix it</button> <button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'prototypeAgain'}))\" style=\"background:#374151\">Try again</button>"
                    : agentWayOffer != null
                    ? "<br><br>Its dev server didn't start (the Server tab has its output). If it's an error in the project, fix it and open the canvas again; if it's the way Computah runs it, your agent can find another way (it's tried, and kept for this project).<br><button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'agentWay'}))\">Let my agent find another way</button> <button style=\"background:#374151\" onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'prototypeAgain'}))\">Try again</button>"
                    : noPrototype
                    ? "<br><br>Computah doesn't know how to run this kind of project yet; your agent can work it out (it's tried, then kept). The Server tab shows every step.<br><button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'prototypeAgain'}))\">Ask the agent again</button>"
                    : "<br><br>The canvas needs the project under git (it works on a copy and merges your changes back). Ask in the chat to set up git for it, then open it again.")
                + "<br><br><a href=\"#\" style=\"color:#A5B4FC\" onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'showServer'}));return false\">See why</a> <small style=\"color:#9CA3AF\">(every step and the dev server's own output)</small>"
                + "</div></body></html>");
            return;
        }
        ready = false;
        var to = Served(appAt.Length > 0 ? appAt : Ref.Url!);
        navTo = to;
        web.CoreWebView2.Navigate(to);
    }

    /// The agent opened the canvas again at another address of the app.
    public void AppGo(string url)
    {
        if (!App) return;
        appAt = url;
        NavigateApp();
    }

    /// A navigation the app starts: its own pages (a full load, a login) are fine; another site isn't the project.
    bool AppNavigation(string u)
    {
        if (navTo != null && u.Equals(navTo, StringComparison.OrdinalIgnoreCase)) { navTo = null; ready = false; return true; }
        if (u.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || u.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return downShown;   // the "isn't answering" page
        if (SameOrigin(u, AppOrigin)) { appAt = u; ready = false; return true; }
        // another site (a sign-in page, an identity provider): the app sends the user there and back
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { ready = false; return true; }
        if (ready) Dispatcher.BeginInvoke(() => Run($"__czApi.status({J("That link doesn't open in the canvas.")}, false, 5000)"));
        return false;
    }

    // a note that must outlive a reload the app does by itself (its live reload after the agent wrote a file)
    (string text, DateTime until)? sticky;
    void AppSay(string text, int ms)
    {
        sticky = (text, DateTime.UtcNow.AddMilliseconds(ms));
        Run($"__czApi.status({J(text)}, false, {ms}, 0, true)");
    }

    void AppReady()
    {
        ready = true;
        if (sticky is { } sn && sn.until > DateTime.UtcNow) Run($"__czApi.status({J(sn.text)}, false, {(int)(sn.until - DateTime.UtcNow).TotalMilliseconds}, 0, true)");
        _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.sketch({LoadSketch()})");
        if (chat != null) _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.pointing(true, {points.Count})");
        _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.hintsSeen({J(HintsSeen)})");
        string here = ""; try { here = web.CoreWebView2.Source; } catch { }
        if (here.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !SameOrigin(here, AppOrigin))
            Run($"__czApi.status({J("Outside the app (" + new Uri(here).Authority + "), to sign in or follow a link: the canvas follows the app when it comes back. Changes made here aren't staged.")}, false, 10000)");
        else if (here.StartsWith("http", StringComparison.OrdinalIgnoreCase)) appAt = here;
        RouteSeen();
        PushStage();   // the bar at once (a commit being checked says so while it is)
        if (appPhase == "rebuilding") _ = VerifyCommit();
        else
        {
            // "not in the app yet" was said, and the page loaded again (the build came later): looked at once more
            if (appCommit != null && (missing.Count > 0 || uncheckedIds.Count > 0) && buildError == null) _ = Recheck(appCommit);
        }
        if (inFlight || queue.Count > 0) ShowWork();
        foreach (var s in pending.ToList()) _ = web.CoreWebView2.ExecuteScriptAsync(s);
        pending.Clear();
        BridgesOnReady();
        SurfaceOnReady();
    }

    // ---------- the image: what the user does changes it at once (no agent); Commit reflects it back ----------
    // Mirror(repo) = image0; the user's actions make image1 (shown at once, kept through the app's re-renders); Commit
    // sends image1 − image0 to the agent as one "diff prompt", it makes the same effect in the project, the app rebuilds
    // (a new mirror), and the canvas checks the mirror against the image.

    // what the agent writes when a chat message asks to change something: the change shown on the canvas only
    internal const string ImageFormat =
        "{\"changes\": [{\"id\": \"short-id\", \"label\": \"what it does, in a few words\", \"note\": \"the source change it will need at commit (file and what changes)\", " +
        "\"previews\": [{\"selector\": \"CSS selector of the element in the running page\", \"text\": \"new words\", \"addClass\": \"…\", \"removeClass\": \"…\", \"style\": {\"background\": \"#f3eefe\"}, \"attr\": {\"placeholder\": \"…\"}, \"hide\": true, " +
        "\"before\": \"selector it now goes just before (a move; or after, into)\", \"insert\": \"HTML of a new element (with before/after/into)\"}], " +
        "\"css\": \"CSS rules as the browser gets them (compiled, not SCSS) that show it\", " +
        "\"edits\": [{\"file\": \"project file\", \"find\": \"text in it exactly once\", \"replace\": \"what it becomes\"}] (the source change, written as it is at commit: exactly what the previews show)}]}";

    static string Hints(System.Text.Json.Nodes.JsonNode? loc)
    {
        if (loc?["src"] is not System.Text.Json.Nodes.JsonObject s) return "";
        var bits = new List<string>();
        if (s["names"] is System.Text.Json.Nodes.JsonArray n && n.Count > 0) bits.Add("component " + string.Join(" in ", n.Select(Str).Where(x => x != null)));
        if (s["comps"] is System.Text.Json.Nodes.JsonArray c && c.Count > 0) bits.Add("inside <" + string.Join("> in <", c.Select(Str).Where(x => x != null)) + ">");
        if (Str(s["file"]) is { Length: > 0 } f) bits.Add("source " + f);
        return bits.Count > 0 ? " (" + string.Join("; ", bits) + ")" : "";
    }

    static string? Sel(System.Text.Json.Nodes.JsonNode? loc) => Str(loc?["sel"]) is { Length: > 0 } s ? s : null;
    static string? Words(System.Text.Json.Nodes.JsonNode? loc) => Str(loc?["text"]) is { Length: > 0 } t ? t : null;

    internal static (List<StagePreview> previews, string? css)? PreviewOf(System.Text.Json.Nodes.JsonObject it)
    {
        var r = PreviewBare(it);
        if (r == null) return null;
        foreach (var p in r.Value.previews)
        {
            if (p.Insert == null && p.CheckOnly != true) p.Words ??= Words(it["loc"]);
            if (p.Before != null || p.After != null || p.Into != null)
                p.RefWords ??= Words(it["like"] ?? (p.Into != null ? null : it["where"]?["ref"]));
        }
        return r;
    }

    /// How the canvas shows one action of the user on the running app (kept through re-renders): computed by Computah,
    /// no agent. Null: it can't be said with a selector (the editor's own preview stays until the page reloads).
    static (List<StagePreview> previews, string? css)? PreviewBare(System.Text.Json.Nodes.JsonObject it)
    {
        var sel = Sel(it["loc"]);
        var kind = Str(it["kind"]);
        var list = new List<StagePreview>();
        switch (kind)
        {
            case "text":
                if (sel == null) return null;
                list.Add(new StagePreview { Selector = sel, Text = Str(it["to"]) ?? "" });
                return (list, null);
            case "attr":
                if (sel == null || Str(it["attr"]) is not { Length: > 0 } an) return null;
                list.Add(new StagePreview { Selector = sel, Attr = new() { [an] = Str(it["to"]) ?? "" } });
                return (list, null);
            case "remove":
                if (sel == null) return null;
                list.Add(new StagePreview { Selector = sel, Hide = true });
                return (list, null);
            case "style":
            {
                var prop = Str(it["prop"]); var v = Str(it["value"]) ?? "";
                if (prop == null) return null;
                var all = it["all"] is System.Text.Json.Nodes.JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
                if (all && Str(it["rule"]?["sel"]) is { Length: > 0 } rs)
                {
                    if (v.Length > 0) list.Add(new StagePreview { Selector = rs, CheckOnly = true, Check = new() { [prop] = v } });
                    return (list, v.Length > 0 ? $"{rs} {{ {prop}: {v} !important; }}" : null);
                }
                if (sel == null) return null;
                var spare = it["rule"]?["count"] is System.Text.Json.Nodes.JsonValue cv && cv.TryGetValue<int>(out var rc) && rc > 1 && it["inline"] == null ? Str(it["rule"]?["sel"]) : null;
                list.Add(new StagePreview { Selector = sel, Style = new() { [prop] = v }, Spare = spare });
                return (list, null);
            }
            case "move":
            {
                if (sel == null) return null;
                var p = new StagePreview { Selector = sel };
                var changes = it["changes"] is System.Text.Json.Nodes.JsonArray ca ? ca.Select(x => Str(x) ?? "").ToList() : new();
                var rs = changes.Select(c => System.Text.RegularExpressions.Regex.Match(c, @"^resized: \d+×\d+ → (\d+)×(\d+)")).FirstOrDefault(m => m.Success);
                if (rs != null) p.Style = new() { ["width"] = rs.Groups[1].Value + "px", ["max-width"] = "100%", ["min-height"] = rs.Groups[2].Value + "px" };
                if (!InPlace(it))
                {
                    var w = it["where"];
                    if (Sel(w?["ref"]) is { } rf) { if (w?["after"] is System.Text.Json.Nodes.JsonValue a && a.TryGetValue<bool>(out var after) && after) p.After = rf; else p.Before = rf; }
                    else if (Sel(w?["parent"]) is { } par) p.Into = par;
                    else if (rs == null) return null;
                }
                list.Add(p);
                return (list, null);
            }
            case "add":
            {
                var html = Str(it["html"]); if (string.IsNullOrWhiteSpace(html)) return null;
                var p = new StagePreview { Selector = "", Insert = html };
                if (it["like"] is { } like && Sel(like) is { } ls) p.After = ls;
                else
                {
                    var w = it["where"];
                    if (Sel(w?["ref"]) is { } rf) { if (w?["after"] is System.Text.Json.Nodes.JsonValue a && a.TryGetValue<bool>(out var after) && after) p.After = rf; else p.Before = rf; }
                    else if (Sel(w?["parent"]) is { } par) p.Into = par;
                    else p.Into = "body";
                }
                list.Add(p);
                return (list, null);
            }
        }
        return null;
    }

    /// A change's name on the bar: what it is now (the new words, the new value), short.
    internal static string AppLabel(System.Text.Json.Nodes.JsonObject it)
    {
        static string Cut(string? s, int n = 32) { s = System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim(); return s.Length > n ? s[..(n - 1)] + "…" : s; }
        var words = Cut(Str(it["loc"]?["text"]), 24);
        var what = words.Length > 0 ? $"“{words}”" : "<" + (Str(it["loc"]?["tag"]) ?? "part") + ">";
        switch (Str(it["kind"]))
        {
            case "text": return $"“{Cut(Str(it["to"]))}”" + (Str(it["from"]) is { Length: > 0 } f ? $" (was “{Cut(f, 20)}”)" : "");
            case "style": return $"{Str(it["prop"])}: {Cut(Str(it["value"]), 22)} on {what}" + (it["all"] != null ? " (all alike)" : "");
            case "attr": return $"{Str(it["attr"])}: “{Cut(Str(it["to"]))}” on {what}";
            case "remove": return $"Remove {what}";
            case "move": return (InPlace(it) ? "Resize " : "Move ") + what;
            case "add":
                var t = System.Text.RegularExpressions.Regex.Replace(Str(it["html"]) ?? "", "<[^>]+>", " ");
                return "Add " + (Cut(System.Net.WebUtility.HtmlDecode(t), 26) is { Length: > 0 } aw ? $"“{aw}”" : "an element");
            default: return Summary(new[] { it });
        }
    }

    // one entry per part and thing changed: retyping a part twice keeps one change, from what the app had to the latest
    static string KeyOf(System.Text.Json.Nodes.JsonObject it) => Str(it["kind"]) switch
    {
        "text" => "text|" + Sel(it["loc"]),
        "style" => "style|" + (it["all"] != null ? Str(it["rule"]?["sel"]) : Sel(it["loc"])) + "|" + Str(it["prop"]),
        "attr" => "attr|" + Sel(it["loc"]) + "|" + Str(it["attr"]),
        "move" => "move|" + Sel(it["loc"]),
        "remove" => "remove|" + Sel(it["loc"]),
        _ => Str(it["kind"]) + "|" + Guid.NewGuid()
    };

    /// The user's actions (after the short pause): each becomes a change of the image at once. Nothing goes to the agent.
    async void FlushApp()
    {
        if (committing) { _ = Task.Delay(600).ContinueWith(_ => Dispatcher.BeginInvoke(FlushApp)); return; }   // (after the commit: never into its list)
        if (mirror != null) { FlushMirror(); return; }
        var items = queue.ToList(); queue.Clear();
        LoadStage();
        var shown = new List<int>(); var kept = new List<string>(); var fresh = new List<StageChange>();
        foreach (var raw in items)
        {
            var it = (System.Text.Json.Nodes.JsonObject)raw.DeepClone();
            var src = it["loc"]?["src"] as System.Text.Json.Nodes.JsonObject;
            // its words as the app had them (the image may show others by now)
            if (Str(src?["words0"]) is { } w0 && it["loc"] is System.Text.Json.Nodes.JsonObject lo) lo["text"] = w0;
            // a part the image added (a copy, a baked sketch): the change is to that addition, never to the original
            if (src?["made"] is System.Text.Json.Nodes.JsonObject mr && mr["rid"] is System.Text.Json.Nodes.JsonValue rv && rv.TryGetValue<int>(out var arid) && arid > 0 &&
                appStage.Changes.FirstOrDefault(c => c.Intent != null && Str(c.Intent["kind"]) == "add" && Rid(c.Intent) == arid) is { } addP && addP.Previews.Count > 0)
            {
                if (Str(it["kind"]) == "remove") { appStage.Changes.Remove(addP); kept.Add(addP.Label); }
                else if ((await MadeHtml(null, arid) ?? FoldText(addP.Previews[0].Insert, it)) is { Length: > 0 } nh2) { addP.Previews[0].Insert = nh2; addP.Intent!["html"] = nh2; addP.Label = AppLabel(addP.Intent); }
                if (Rid(raw) is int r1) shown.Add(r1);
                continue;
            }
            if (src?["made"] is System.Text.Json.Nodes.JsonObject mk && Str(mk["key"]) is { } key0 && appStage.Changes.FirstOrDefault(c => key0.StartsWith(c.Id + ":")) is { } add)
            {
                int i0 = int.TryParse(key0[(key0.LastIndexOf(':') + 1)..], out var ii) ? ii : 0;
                if (i0 < add.Previews.Count)
                {
                    if (Str(it["kind"]) == "remove") { appStage.Changes.Remove(add); kept.Add(add.Label); }
                    else if ((await MadeHtml(key0, 0) ?? FoldText(add.Previews[i0].Insert, it)) is { Length: > 0 } nh)
                    {
                        add.Previews[i0].Insert = nh;
                        if (add.Intent != null) add.Intent["html"] = nh;
                        add.Label = add.Intent != null ? AppLabel(add.Intent) : add.Label;
                    }
                    if (Rid(raw) is int r0) shown.Add(r0);
                    continue;
                }
            }
            src?.Remove("staged"); src?.Remove("made"); src?.Remove("words0");
            var pv = PreviewOf(it);
            var key = KeyOf(it);
            var had = appStage.Changes.FirstOrDefault(c => c.Key == key && c.Intent != null);
            if (had != null)
            {
                // the same part changed again: one change, from what the app had to the newest
                if (Str(it["kind"]) == "text" && had.Intent!["from"] != null) it["from"] = had.Intent["from"]!.DeepClone();
                if (Str(it["kind"]) == "style" && had.Intent!["was"] != null) it["was"] = had.Intent["was"]!.DeepClone();
                if (Str(it["kind"]) == "attr" && had.Intent!["from"] != null) it["from"] = had.Intent["from"]!.DeepClone();
                if (had.Intent!["loc"]?["text"] != null && it["loc"] is System.Text.Json.Nodes.JsonObject l2) l2["text"] = had.Intent["loc"]!["text"]!.DeepClone();
                pv = PreviewOf(it);
                appStage.Changes.Remove(had);
            }
            var c = new StageChange
            {
                Id = "c" + DateTime.UtcNow.Ticks.ToString()[^9..] + appStage.Changes.Count, Label = AppLabel(it), Key = key, Intent = it,
                Previews = pv?.previews ?? new(), Css = pv?.css, At = DateTime.UtcNow, Route = RouteNow, Trail = had?.Trail ?? TrailOf(journal, RouteNow)
            };
            // a text set back to what the app had: no change at all
            if (Str(it["kind"]) == "text" && Str(it["from"]) == Str(it["to"])) { kept.Add(c.Label); }
            else { appStage.Changes.Add(c); fresh.Add(c); }
            if (pv != null && Rid(raw) is int r) shown.Add(r);
        }
        SaveStage();
        // the canvas's own preview gives way to the image's (it lasts through the app's re-renders)
        PushStage(shown.Count > 0 ? $"__czApi.unpreview(x => {J(shown)}.includes(x), null, true, true)" : null);
        // what the check needs later: how many parts share the new words' old ones, how many like a new part there are
        try
        {
            await Task.Delay(60);
            foreach (var c in fresh)
            {
                if (closedFlag) return;
                var raw = await Eval($"JSON.stringify(window.__czApp ? __czApp.measure({J(PreviewsOf(c))}) : [])");
                var arr = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"[]\"") ?? "[]") as System.Text.Json.Nodes.JsonArray;
                for (int i = 0; arr != null && i < arr.Count && i < c.Previews.Count; i++)
                {
                    if (arr[i]?["base"] is System.Text.Json.Nodes.JsonValue bv && bv.TryGetValue<int>(out var b)) c.Previews[i].Base = b;
                    if (arr[i]?["others"] is System.Text.Json.Nodes.JsonValue ov && ov.TryGetValue<int>(out var o) && o > 0) c.Previews[i].Others = o;
                }
            }
            if (fresh.Count > 0) { LoadStageKeep(fresh); SaveStage(); PushStage(); }
        }
        catch (Exception ex) { Paths.Log("app canvas measure: " + ex.Message); }
        if (!saidCanvasOnly && !inFlight) { saidCanvasOnly = true; Run($"__czApi.status({J("On the canvas only: Commit sends it to the project.")}, false, 3500)"); }
    }

    async Task<string?> MadeHtml(string? key, int rid)
    {
        try { var raw = await Eval($"JSON.stringify(window.__czApp ? __czApp.madeHtml({J(key)}, {rid}) : null)"); var s = JsonSerializer.Deserialize<string>(raw ?? "\"null\""); return s == null || s == "null" ? null : JsonSerializer.Deserialize<string>(s); }
        catch { return null; }
    }
    // the new words written into an added part's HTML (when it can't be read from the page)
    static string? FoldText(string? html, System.Text.Json.Nodes.JsonObject it)
    {
        if (html == null || Str(it["kind"]) != "text" || Str(it["from"]) is not { Length: > 0 } f) return null;
        var enc = System.Net.WebUtility.HtmlEncode(f);
        var at = html.IndexOf(">" + f, StringComparison.Ordinal) is int i and >= 0 ? i + 1 : html.IndexOf(">" + enc, StringComparison.Ordinal) is int j and >= 0 ? j + 1 : -1;
        if (at < 0) return null;
        var len = html.AsSpan(at).StartsWith(f) ? f.Length : enc.Length;
        return html[..at] + System.Net.WebUtility.HtmlEncode(Str(it["to"]) ?? "") + html[(at + len)..];
    }

    // ---------- where each change is in the source: found by Computah in the project's known files, so the agent edits
    // in place instead of searching (the image mirrors the repo: a change of a part is, most of the time, the same edit there) ----------

    static readonly HashSet<string> MarkupExt = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".vue", ".svelte", ".astro", ".tsx", ".jsx", ".ts", ".js", ".cshtml", ".razor", ".php", ".erb", ".json", ".xlf", ".xml", ".yml", ".yaml" };
    static readonly HashSet<string> StyleExt = new(StringComparer.OrdinalIgnoreCase) { ".css", ".scss", ".sass", ".less", ".vue", ".svelte", ".astro" };

    static bool Searchable(string path, string text) =>
        text.Length < 1_500_000 && !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"(\.spec\.|\.test\.|\.stories\.|^package(-lock)?\.json$|\.min\.|\.map$|^tsconfig|^angular\.json$|^nx\.json$|^project\.json$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // the project's files are kept as their bytes (Latin-1, one char per byte): words are looked for as UTF-8 bytes
    // (most files), and as themselves (a Latin-1 file)
    internal static string Bytes(string s) => System.Text.Encoding.Latin1.GetString(System.Text.Encoding.UTF8.GetBytes(s));
    static IEnumerable<string> Forms(string s) { var u = Bytes(s); yield return u; if (u != s && s.All(ch => ch <= 0xFF)) yield return s; }

    internal record Hit(string File, int Line, int At, string Needle);

    // every place a needle is, across the files of these kinds; stops past `max`
    static List<Hit> Find(IReadOnlyDictionary<string, string> files, string needle, HashSet<string> exts, int max = 4, Func<string, string, int, bool>? ok = null)
    {
        var hits = new List<Hit>();
        if (needle.Length < 2) return hits;
        foreach (var form in Forms(needle))
            foreach (var (f, t) in files)
            {
                if (!exts.Contains(Path.GetExtension(f)) || !Searchable(f, t)) continue;
                for (int i = t.IndexOf(form, StringComparison.Ordinal); i >= 0; i = t.IndexOf(form, i + form.Length, StringComparison.Ordinal))
                {
                    if (ok != null && !ok(f, t, i)) continue;
                    hits.Add(new Hit(f, 1 + t.AsSpan(0, i).Count('\n'), i, form));
                    if (hits.Count > max) return hits;
                }
            }
        return hits;
    }

    static string Rel(string root, string f) { var r = Path.GetRelativePath(root, f); return (r.StartsWith("..") ? f : r).Replace('\\', '/'); }
    static string At(string root, List<Hit> h) => string.Join(", ", h.Select(x => $"{Rel(root, x.File)}:{x.Line}"));

    // the words as a template has them (whole: not inside a longer word)
    static List<Hit> FindWords(IReadOnlyDictionary<string, string> files, string words)
    {
        static bool Whole(string t, int i, int n) => (i == 0 || !char.IsLetterOrDigit(t[i - 1])) && (i + n >= t.Length || !char.IsLetterOrDigit(t[i + n]));
        var h = Find(files, words, MarkupExt, 4, (_, t, i) => Whole(t, i, Bytes(words).Length) || Whole(t, i, words.Length));
        var enc = System.Net.WebUtility.HtmlEncode(words);
        if (h.Count == 0 && enc != words) h = Find(files, enc, MarkupExt, 4, (_, t, i) => Whole(t, i, Bytes(enc).Length) || Whole(t, i, enc.Length));
        return h;
    }

    // ---------- the edits Computah makes itself: when the image's change is, for certain, one edit in the source ----------
    // The words (or the attribute) are in the project once, as a template's text or a translation's value, and the page
    // shows them once: the same words, replaced there, are the commit. Anything less certain goes to the agent.

    static readonly HashSet<string> TemplateExt = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".vue", ".svelte", ".astro", ".cshtml", ".razor", ".erb" };
    static bool Translation(string f) => Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase) &&
        System.Text.RegularExpressions.Regex.IsMatch(f.Replace('\\', '/'), @"/(i18n|l10n|locales?|lang|langs|translations?|messages)/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // in a template: in the text between tags, never in a tag, a binding ({{ }}) or a script/style block
    static bool InText(string t, int i)
    {
        int lt = t.LastIndexOf('<', i), gt = t.LastIndexOf('>', i);
        if (lt > gt) return false;
        int open = t.LastIndexOf("{{", i, StringComparison.Ordinal), close = t.LastIndexOf("}}", i, StringComparison.Ordinal);
        if (open > close) return false;
        var before = t.AsSpan(0, i);
        return before.LastIndexOf("<script", StringComparison.OrdinalIgnoreCase) <= before.LastIndexOf("</script", StringComparison.OrdinalIgnoreCase) &&
               before.LastIndexOf("<style", StringComparison.OrdinalIgnoreCase) <= before.LastIndexOf("</style", StringComparison.OrdinalIgnoreCase);
    }
    // of a few places with the words, the one in the part's nearest component (its file named after it), if just one is
    static Hit? OwnOf(List<Hit> h, System.Text.Json.Nodes.JsonObject it)
    {
        var names = it["loc"]?["src"]?["names"] is System.Text.Json.Nodes.JsonArray n ? n.Select(Str).Where(x => x != null).Select(x => x!).ToList() : new();
        foreach (var nm in names)
        {
            var bare = System.Text.RegularExpressions.Regex.Replace(nm.TrimStart('_'), "Component$", "");   // (Angular's dev build: _Dashboard)
            var kebab = System.Text.RegularExpressions.Regex.Replace(bare, "(?<=[a-z0-9])([A-Z])", "-$1").ToLowerInvariant();
            var mine = h.Where(x => Path.GetFileName(x.File).Split('.')[0] is var stem && (stem.Equals(bare, StringComparison.OrdinalIgnoreCase) || stem.Equals(kebab, StringComparison.OrdinalIgnoreCase))).ToList();
            if (mine.Count == 1) return mine[0];
            if (mine.Count > 1) return null;
        }
        return null;
    }
    // a component's own markup in a code file: an Angular inline template (template: `…`) or JSX text (>words<)
    static bool InlineText(string f, string t, int i, int n)
    {
        var ext = Path.GetExtension(f).ToLowerInvariant();
        if (ext is ".ts" or ".js")
        {
            var tp = t.LastIndexOf("template:", i, StringComparison.Ordinal);
            if (tp < 0) return false;
            var open = t.IndexOf('`', tp);
            return open >= 0 && open < i && t.IndexOf('`', open + 1, i - open - 1) < 0 && InText(t, i);
        }
        if (ext is ".tsx" or ".jsx")
        {
            int a = i - 1; while (a >= 0 && char.IsWhiteSpace(t[a])) a--;
            int z = i + n; while (z < t.Length && char.IsWhiteSpace(t[z])) z++;
            return a >= 0 && z < t.Length && t[a] == '>' && t[z] == '<';
        }
        return false;
    }
    // in a translation: a whole string value ("KEY": "words")
    static bool AsValue(string t, int i, int n) =>
        i > 0 && t[i - 1] == '"' && i + n < t.Length && t[i + n] == '"' && System.Text.RegularExpressions.Regex.IsMatch(t[Math.Max(0, i - 200)..(i - 1)], @":\s*$");

    /// The changes Computah writes into the project itself, and the files as they'd be. What isn't certain stays out.
    internal static (Dictionary<string, string> files, List<StageChange> done) Direct(IReadOnlyList<StageChange> changes, IReadOnlyDictionary<string, string> known, string? root = null)
    {
        var now = new Dictionary<string, string>(known, StringComparer.OrdinalIgnoreCase);
        var wrote = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var done = new List<StageChange>();
        static bool Plain(string s) => s.IndexOfAny(new[] { '<', '>', '&', '"', '\\', '{', '}', '\n' }) < 0;
        foreach (var c in changes)
        {
            // the edits the change came with (the helper's, the agent's from the chat): written as they are, all or none
            if (c.Edits.Count > 0 && root != null && !(c.Previews.Any(p => p.Spare != null) && c.Edits.All(e => StyleExt.Contains(Path.GetExtension(e.File)) && !TemplateExt.Contains(Path.GetExtension(e.File)))))
            {
                var trial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                bool all = true;
                foreach (var e in c.Edits)
                {
                    var path = Path.GetFullPath(Path.IsPathRooted(e.File) ? e.File : Path.Combine(root, e.File.Replace('/', '\\')));
                    if (!trial.TryGetValue(path, out var text) && !now.TryGetValue(path, out text)) { all = false; break; }
                    var hits = Forms(e.Find).Select(f => (f, n: Count(text, f))).FirstOrDefault(x => x.n > 0);
                    if (hits.n != 1) { all = false; break; }
                    var at = text.IndexOf(hits.f, StringComparison.Ordinal);
                    trial[path] = text[..at] + (hits.f == e.Find && Bytes(e.Find) != e.Find ? e.Replace : Bytes(e.Replace)) + text[(at + hits.f.Length)..];
                }
                if (all) { foreach (var (p, t) in trial) now[p] = wrote[p] = t; done.Add(c); }
                continue;
            }
            if (c.Intent is not { } it || Str(it["again"]) != null) continue;
            // the same words elsewhere on the page: only when they come from another file than this part's own
            var shared = c.Previews.Any(p => p.Others > 0);
            var kind = Str(it["kind"]);
            string? from = Str(it["from"]), to = Str(it["to"]);
            // the words the user changed are one text run of the part (beside an icon, a badge): that run is the edit
            if (Str(it["fromRun"]) is { } fr0 && Str(it["toRun"]) is { } tr0 && fr0.Trim().Length > 1 && !fr0.Contains('\n')) { from = fr0.Trim(); to = tr0.Trim(); }
            if (from is not { Length: > 1 } || to is not { Length: > 0 } || !Plain(from) || !Plain(to) || from == to) continue;
            List<Hit> h; Func<Hit, string> becomes;
            if (kind == "text" && it["br"] == null && (it["html"] == null || it["fromRun"] != null))
            {
                h = Find(now, from, MarkupExt, 2, (f, t, i) =>
                {
                    var n = t.IndexOf(Bytes(from), i, StringComparison.Ordinal) == i ? Bytes(from).Length : from.Length;
                    bool whole = (i == 0 || !char.IsLetterOrDigit(t[i - 1])) && (i + n >= t.Length || !char.IsLetterOrDigit(t[i + n]));
                    return whole && (TemplateExt.Contains(Path.GetExtension(f)) ? InText(t, i) : Translation(f) ? AsValue(t, i, n) : true);
                });
                // anywhere else (a component's code, a data file) it may be logic: the agent's
                if (h.Count > 1 && h.Count <= 3 && OwnOf(h, it) is { } own1) { h = new() { own1 }; shared = false; }
                if (shared) continue;
                if (h.Count != 1 || !(TemplateExt.Contains(Path.GetExtension(h[0].File)) || Translation(h[0].File) || InlineText(h[0].File, now[h[0].File], h[0].At, h[0].Needle.Length))) continue;
                // a translation's value: the page must show exactly it (not words around it)
                becomes = x => x.Needle == from ? to : Bytes(to);
            }
            else if (!shared && kind == "attr" && Str(it["attr"]) is { Length: > 0 } an && System.Text.RegularExpressions.Regex.IsMatch(an, @"^(alt|title|placeholder|aria-label)$"))
            {
                h = Find(now, $"{an}=\"{from}\"", TemplateExt, 2);
                if (h.Count != 1 || Find(now, $"{an}=\"{from}\"", MarkupExt, 2).Count != 1) continue;
                becomes = x => x.Needle == $"{an}=\"{from}\"" ? $"{an}=\"{to}\"" : Bytes($"{an}=\"{to}\"");
            }
            else continue;
            var hit = h[0];
            var t0 = now[hit.File];
            now[hit.File] = wrote[hit.File] = t0[..hit.At] + becomes(hit) + t0[(hit.At + hit.Needle.Length)..];
            done.Add(c);
        }
        return (wrote, done);
    }

    /// For each change, where its part is in the source (Computah's own search of the project's files, no agent): one
    /// place, said as the edit; a few, said as candidates; none (data from a server, words the code builds), nothing.
    internal static Dictionary<string, string> Places(IReadOnlyList<StageChange> changes, IReadOnlyDictionary<string, string> files, string root)
    {
        var r = new Dictionary<string, string>();
        foreach (var c in changes)
        {
            if (c.Intent is not { } it) continue;
            string? say = null;
            var kind = Str(it["kind"]);
            List<Hit> h;
            string Many(List<Hit> x) => x.Count > 4 ? "" : $" The source has them at {At(root, x)}: the one {(Hints(it["loc"]).Length > 0 ? "in this part's component" : "of this part")}.";
            switch (kind)
            {
                case "text" when Str(it["from"]) is { Length: > 1 } from:
                    h = FindWords(files, from);
                    say = h.Count == 1 ? $" Source: {At(root, h)} has \"{from}\": that's the edit{(Path.GetExtension(h[0].File).Equals(".json", StringComparison.OrdinalIgnoreCase) ? " (a translation or data string: change its value there)" : "")}." : h.Count > 1 ? Many(h) : null;
                    break;
                case "attr" when Str(it["attr"]) is { Length: > 0 } an && Str(it["from"]) is { Length: > 1 } af:
                    h = Find(files, $"{an}=\"{af}\"", MarkupExt);
                    if (h.Count == 0) h = FindWords(files, af);
                    say = h.Count == 1 ? $" Source: {At(root, h)}." : h.Count > 1 ? Many(h) : null;
                    break;
                case "style":
                    // the rule the running page has it from, in the project's stylesheets (its last class: SCSS may nest the rest)
                    var rsel = Str(it["rule"]?["sel"]);
                    var cls = rsel != null ? System.Text.RegularExpressions.Regex.Matches(rsel, @"\.([A-Za-z_][\w-]*)").Select(m => m.Groups[1].Value).LastOrDefault() : null;
                    cls ??= (Str(it["loc"]?["cls"]) ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(x => !x.StartsWith("ng-") && !x.StartsWith("cz"));
                    if (cls == null) break;
                    h = Find(files, "." + cls, StyleExt, 4, (_, t, i) => i + cls.Length + 1 >= t.Length || !(char.IsLetterOrDigit(t[i + cls.Length + 1]) || t[i + cls.Length + 1] is '-' or '_'));
                    if (h.Count == 0 && cls.Contains("__")) { var tail = "&" + cls[cls.IndexOf("__")..]; h = Find(files, tail, StyleExt); }
                    say = h.Count is >= 1 and <= 3 ? $" Its rule .{cls}: {At(root, h)}." : null;
                    break;
                case "remove" when Str(it["loc"]?["text"]) is { Length: > 1 } rw:
                    h = FindWords(files, rw);
                    say = h.Count == 1 ? $" Source: {At(root, h)}." : h.Count > 1 ? Many(h) : null;
                    break;
                case "add" or "move" when Str((it["like"] ?? it["where"]?["ref"] ?? it["loc"])?["text"]) is { Length: > 1 } nw:
                    h = FindWords(files, nw);
                    say = h.Count == 1 ? $" Next to \"{Cut(nw, 40)}\": {At(root, h)}." : null;
                    break;
            }
            if (!string.IsNullOrEmpty(say)) r[c.Id] = say;
        }
        return r;
    }

    // the project's files as Computah knows them now (a snapshot; empty before the first read is done)
    Dictionary<string, string> KnownFiles() { lock (projCache) return new Dictionary<string, string>(projCache, StringComparer.OrdinalIgnoreCase); }
    async Task<Dictionary<string, string>> PlacesNow(IReadOnlyList<StageChange> changes)
    {
        try { var files = KnownFiles(); var root = WatchRoot(); return await Task.Run(() => Places(changes, files, root)); }
        catch (Exception ex) { Paths.Log("app canvas places: " + ex.Message); return new(); }
    }

    /// The diff prompt: every change of the image, as the user made it (and the agent's own previews from the chat).
    internal static string CommitPrompt(string title, string at, string root, IReadOnlyList<StageChange> changes, string? again = null, string? path = null, IReadOnlyDictionary<string, string>? places = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[Computah] Commit from app canvas \"{title}\": the user shaped their running app at {at} on the canvas (project folder {root}). ");
        if (!string.IsNullOrEmpty(path)) sb.Append($"They went through {path}. ");
        if (again != null) sb.Append(again).Append(' ');
        else sb.Append("The canvas shows the result, but none of it is in the project yet. ");
        sb.Append("Make the identical effect in the project's source now: the canvas is an image of that source, so each change below is, most of the time, the same small edit there. ");
        sb.Append("Make it in place, with your file tools, where it says the source has it.The styles, classes, variables and components the canvas uses are already in the project: reuse them. ");
        sb.Append("Don't explore the project: read further only when no place is given or the place doesn't match. Change nothing else. ");
        sb.Append("Selectors are of the running page. If one can't be done, skip it and say why. (This commit means the project's files: don't make a git commit.)\n");
        int k = 0;
        foreach (var c in changes)
        {
            sb.Append(++k).Append(". ");
            if (c.Intent is { } it)
            {
                sb.Append(Line(it, ""));
                var h = Hints(it["loc"] ?? it["where"]?["parent"]);
                if (h.Length > 0) sb.Append(" In the app it is").Append(h).Append('.');
                if (places != null && places.TryGetValue(c.Id, out var pl)) sb.Append(pl);
                if (c.Route != null) sb.Append($" On {c.Route}" + (c.Trail is { Count: > 0 } tr ? ", reached by: " + string.Join(" → ", tr) : "") + ".");
                if (c.Previews.FirstOrDefault(p => p.Others > 0) is { } sp)
                    sb.Append($" The same words show in {sp.Others} other place{(sp.Others == 1 ? "" : "s")} on this page (another card of the same list, a link, a shared translation): change only this one, so those keep theirs; if they come from one shared source (a template all the cards use, a translation key), give this one its own.");
            }
            else
            {
                sb.Append($"{c.Label}" + (string.IsNullOrWhiteSpace(c.Note) ? "" : $": {c.Note}") + ".");
                if (c.Route != null) sb.Append($" On {c.Route}" + (c.Trail is { Count: > 0 } tr2 ? ", reached by: " + string.Join(" → ", tr2) : "") + ".");
                if (c.Previews.FirstOrDefault(p => p.Spare != null) is { } sp2)
                    sb.Append($" Only the part pointed at ({sp2.Selector}): the others matching {sp2.Spare} keep their look. Their shared rule must not change; give this one its own class (or prop) and style that.");
                sb.Append(" The canvas shows it as ");
                sb.Append(JsonSerializer.Serialize(new { previews = c.Previews, css = c.Css }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                sb.Append('.');
            }
            sb.Append('\n');
        }
        sb.Append("Then reply in one or two short sentences: what you changed, and anything you couldn't.");
        return sb.ToString();
    }

    string AppContextHead()
    {
        if (mirror != null) return MirrorHead() + "Questions: just answer.\n";
        var at = appAt.Length > 0 ? appAt : Ref.Url!;
        return $"[Computah] Message from app canvas \"{Ref.Title}\" (canvas id \"{Ref.Id}\"), which shows the user's running app at {at}, from the project folder {AppRoot}. " +
               "The user shapes the app on the canvas and commits the result to the project later; what they changed so far is only on the canvas. " +
               $"If they ask you to change how something looks or reads, don't edit the project: show it on the canvas by adding a change to {Page} (JSON; keep the changes already there):\n{ImageFormat}\n" +
               "It shows at once (keep the selectors to the running page, the CSS compiled), and goes to the project with the rest when they commit. " +
               "Questions: just answer. A bug to fix or anything that isn't how the app looks: do it in the project as usual (the canvas offers to keep or restore it).\n";
    }

    // ---------- the user's buttons: take back, commit, keep, restore, ask again ----------

    void AppAction(string? what, string? id)
    {
        switch (what)
        {
            case "drop": if (id != null) Drop(id); break;
            case "commit": AppCommitNow(); break;
            case "keep": AppKeep(); break;
            case "restore": AppRestore(); break;
            case "redo": AppRedo(); break;
            case "again": AppAskAgain(); break;
            case "merge": MirrorMergeClashes(); break;
            case "fixBuild": MirrorFixBuild(); break;
            case "undoLast": { LoadStage(); if (appStage.Changes.LastOrDefault() is { } last) Drop(last.Id); else AppSay("There's no change on the canvas to take back: it stopped by itself (the Server tab shows why).", 7000); break; }
            case "restartApp": if (!RestartServer()) { restartAfterBusy = mirrorBusy; AppSay(mirrorBusy ? "The changes are being written into the project: it starts again right after." : "It's starting already.", 5000); } break;
            case "fixFirstBuild": FixFirstBuild(); break;
            case "showServer": ShowServer(true); break;
            case "leaveFix": LeaveFirstFix(); break;
            case "retry": if (downShown) { downShown = false; NavigateApp(); } break;
            case "restartServer": if (downShown) { downShown = false; if (!RestartServer()) { restartAfterBusy = true; AppSay("The changes are being written into the project: it starts again right after.", 5000); } } break;
            case "stopPrototype": StopPrototype(); break;
            case "prototypeAgain": if (mirrorState == "off") PrototypeAgain(); break;
            case "agentWay": if (mirrorState == "off" && agentWayOffer != null) { agentWay = agentWayOffer; agentWayOffer = null; PrototypeAgain(); } break;
        }
    }

    void Drop(string id)
    {
        if (committing) { AppSay("Wait a moment: the changes are being written into the project.", 4000); return; }
        LoadStage();
        var c = appStage.Changes.FirstOrDefault(x => x.Id == id);
        if (c == null) return;
        if (c.Writes != null && mirror != null && !MirrorUndo(c)) return;
        appStage.Changes.Remove(c);
        appDropped.Add(c); droppedIds.Add(c.Id);
        SaveStage(); PushStage();
        Run($"__czApi.status({J("Taken back: " + c.Label + " (Ctrl+Y brings it back).")}, false, 4000)");
    }

    void AppRedo()
    {
        if (appDropped.Count == 0) return;
        if (committing) { AppSay("Wait a moment: the changes are being written into the project.", 4000); return; }
        var c = appDropped[^1];
        if (c.Writes != null && mirror != null && !MirrorUndo(c, redo: true)) return;
        appDropped.RemoveAt(appDropped.Count - 1); droppedIds.Remove(c.Id);
        LoadStage();
        if (!appStage.Changes.Any(x => x.Id == c.Id)) appStage.Changes.Add(c);
        SaveStage(); PushStage();
        Run($"__czApi.status({J("Back: " + c.Label + ".")}, false, 3000)");
    }

    /// Ctrl+Z: a commit waiting for the user's OK is restored; else the last change of the image is taken back.
    void AppUndo()
    {
        LoadStage();
        // the user's own last action first: a change made since the commit (the commit itself is the Restore button's)
        if (appCommit != null && appStage.Changes.Count == 0) { AppRestore(); return; }   // (the commit took every change there was)
        if (appStage.Changes.Count > 0) Drop(appStage.Changes[^1].Id);
        else Run($"__czApi.status({J("Nothing on the canvas to take back.")}, false, 2500)");
    }

    List<StageChange> missing = new();   // changes the rebuilt app doesn't show (Ask again sends them again)

    /// Commit: the diff prompt goes to the agent; what it writes in the project during that turn is the commit (kept or
    /// restored exactly); then the app rebuilds and the canvas checks it against the image.
    void AppCommitNow()
    {
        if (inFlight || queue.Count > 0) { Run($"__czApi.status({J(inFlight ? "The agent is still working: commit once it's done." : "One moment: your last change is still being taken.")}, false, 5000)"); if (!inFlight && queue.Count > 0) Flush(); return; }
        if (mirror != null) { if (appCommit != null) AppKeep(quiet: true); _ = MirrorCommit(); return; }
        if (appCommit != null)
        {
            if (missing.Count > 0 || appPhase == "rebuilding") { AppSay(appPhase == "rebuilding" ? "The app is still rebuilding with the last commit: one moment." : "The last commit isn't all in the app: Ask again, Keep or Restore it first.", 6000); return; }
            AppKeep(quiet: true);   // checked and shown: going on keeps it
        }
        if (AppRoot.Length == 0 || !Directory.Exists(AppRoot)) { Run($"__czApi.status({J("This canvas has no project folder, so nothing can be committed.")}, false, 6000)"); return; }
        if (ChatSend == null) { Run($"__czApi.status({J("No agent is connected to this canvas.")}, false, 5000)"); return; }
        LoadStage();
        var changes = appStage.Changes.ToList();
        if (changes.Count == 0) { Run($"__czApi.status({J("Nothing to commit: change the app on the canvas first.")}, false, 4000)"); return; }
        _ = CommitStart(changes);
    }
    string? rawBefore;
    async Task CommitStart(List<StageChange> changes)
    {
        try { var raw = await Eval("JSON.stringify(window.__czApp ? __czApp.rawText() : null)"); rawBefore = JsonSerializer.Deserialize<string>(raw ?? "\"null\""); } catch { rawBefore = null; }
        // what is certainly one edit in the source, Computah writes itself; the rest goes to the agent, told where it is
        var (pre, rest) = await WriteDirect(changes);
        var places = await PlacesNow(rest);
        if (closedFlag || inFlight) return;
        var summary = $"Commit {changes.Count} change{(changes.Count == 1 ? "" : "s")}";
        if (rest.Count == 0) { Landed(changes, pre, "", byComputah: true); return; }
        CommitTurn(rest, CommitPrompt(Ref.Title, appAt.Length > 0 ? appAt : Ref.Url!, AppRoot, rest, null, PathOf(journal), places), summary, pre, changes);
    }

    /// Computah writes what is certainly one edit itself (off: everything goes to the agent, as the older stand-in suites expect).
    internal static bool WriteDirectly = true;

    /// Computah's own edits for a commit: written now, before the agent's turn, and part of the same commit (kept or restored).
    async Task<(List<StageFileState> files, List<StageChange> rest)> WriteDirect(List<StageChange> changes)
    {
        if (!WriteDirectly) return (new(), changes);
        bool ready; lock (projCache) ready = cacheReady;
        if (!ready || AppRoot.Length == 0) return (new(), changes);
        try
        {
            var known = KnownFiles();
            var root = AppRoot;
            var (files, done) = await Task.Run(() => Direct(changes, known, root));
            var res = new List<StageFileState>();
            foreach (var (path, text) in files)
            {
                if (ReadProject(path) != known[path]) { res.ForEach(f => WriteProject(f.Path, f.Before!)); return (new(), changes); }   // changed meanwhile: none of it
                WriteProject(path, text);
                res.Add(new StageFileState { Path = path, Before = known[path], After = text });
            }
            if (res.Count > 0) Paths.Log($"app canvas: {done.Count} change(s) written by Computah into {res.Count} file(s)");
            return (res, changes.Where(c => !done.Contains(c)).ToList());
        }
        catch (Exception ex) { Paths.Log("app canvas direct edits: " + ex.Message); return (new(), changes); }
    }

    void CommitTurn(List<StageChange> changes, string prompt, string summary, List<StageFileState>? pre = null, List<StageChange>? all = null)
    {
        inFlight = true; myTurnSeq = ++turnSeq;
        InFlightPaths[Page] = InFlightPaths.GetValueOrDefault(Page) + 1;
        flightSummary = summary; workLine = summary + ": the agent is making it in the project…";
        TurnStarts();
        ShowWork(); PushStage();
        ChatSend!(this, null, prompt, summary, new(), reply => Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(400);   // the project watcher's last events
            inFlight = false; workLine = null; InFlightEnd(Page);
            var files = TurnEnds();
            // Computah's own edits first: a file both touched keeps what it was before either
            if (pre is { Count: > 0 })
            {
                var merged = pre.ToList();
                foreach (var f in files) { var p0 = merged.FirstOrDefault(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase)); if (p0 != null) { p0.After = f.After; p0.Deleted = f.Deleted; } else merged.Add(f); }
                files = merged;
            }
            Landed(all ?? changes, files, reply.Trim(), byComputah: false);
        }));
    }

    /// A commit's turn is over (or Computah made it all itself): what changed in the project is the commit.
    void Landed(List<StageChange> changes, List<StageFileState> files, string said, bool byComputah)
    {
            if (closedFlag)
            {
                if (files.Count > 0)
                {
                    LoadStage();
                    if (appCommit == null) appCommit = new StageCommit { At = DateTime.UtcNow };
                    foreach (var c in changes) if (!appCommit.Changes.Any(x => x.Id == c.Id)) appCommit.Changes.Add(c);
                    foreach (var f in files) { var had = appCommit.Files.FirstOrDefault(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase)); if (had != null) { had.After = f.After; had.Deleted = f.Deleted; } else appCommit.Files.Add(f); }
                    appStage.Changes.RemoveAll(c => changes.Any(x => x.Id == c.Id)); SaveStage(); SaveCommit();
                }
                projWatcher?.Dispose(); projWatcher = null;
                return;
            }
            if (queue.Count > 0) Flush();
            if (files.Count == 0)
            {
                ShowWork(); PushStage();
                AppSay("The agent didn't change the project" + (said.Length > 0 ? ": " + said : ".") + "\nYour changes are still on the canvas: Commit again, or say more in the chat (Alt).", 20000);
                return;
            }
            LoadStage();
            if (appCommit == null) appCommit = new StageCommit { At = DateTime.UtcNow };
            foreach (var c in changes) if (!appCommit.Changes.Any(x => x.Id == c.Id)) appCommit.Changes.Add(c);
            foreach (var f in files)
            {
                var had = appCommit.Files.FirstOrDefault(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase));
                if (had != null) { had.After = f.After; had.Deleted = f.Deleted; } else appCommit.Files.Add(f);
            }
            appStage.Changes.RemoveAll(c => changes.Any(x => x.Id == c.Id)); SaveStage();
            journal.Clear(); RouteSeen(); miniLog.Clear(); BriefAfterCommit();
            appCommit.At = DateTime.UtcNow; SaveCommit();
            appPhase = "rebuilding"; missing = new();
            commitAt = DateTime.UtcNow; verifyTries = 0; reloadsForCommit = 0; reopenedCommit = false;
            _ = WatchInPlace(appCommit.At);
            ShowWork(); PushStage();
            if (queue.Count > 0) Flush();
            AppSay((byComputah ? "Written into the project directly (" + files.Count + " file" + (files.Count == 1 ? "" : "s") + ", no agent needed)."
                              : "The agent changed " + files.Count + " file" + (files.Count == 1 ? "" : "s") + (said.Length > 0 ? ": " + said : ".")) +
                   "\nThe app rebuilds; the canvas checks it against what you made.", 9000);
    }

    /// Some changes aren't in the rebuilt app: they go to the agent again (what it writes joins the same commit).
    void AppAskAgain()
    {
        if (appCommit == null || missing.Count == 0 || inFlight || ChatSend == null) return;
        var again = missing.ToList();
        var why = buildError != null ? $"You made these in the project, but the app doesn't build now. The dev server says: {buildError}\nFix that first, then make sure each change below shows." :
                  "You made a commit of these before, but the rebuilt app doesn't show them yet: read the files again and finish them.";
        buildError = null;
        _ = AskAgain(again, why);
    }
    async Task AskAgain(List<StageChange> again, string why)
    {
        inFlight = true;   // (held while the places are found)
        var places = await PlacesNow(again);
        inFlight = false;
        if (!closedFlag) CommitTurn(again, CommitPrompt(Ref.Title, appAt.Length > 0 ? appAt : Ref.Url!, AppRoot, again, why, null, places), "Ask again");
    }

    /// After a commit: the dev server rebuilds and usually reloads the page itself; if it hasn't within a few seconds,
    /// the canvas reloads it (once the server answers).
    async Task ReloadWhenBuilt(DateTime at)
    {
        await Task.Delay(AppReloadDelay);
        if (closedFlag || appPhase != "rebuilding" || appCommit?.At != at || reloadsForCommit > 0) return;
        reloadsForCommit++;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var r = await http.GetAsync(appAt.Length > 0 ? appAt : Ref.Url);
                if ((int)r.StatusCode < 500) break;
            }
            catch { }
            await Task.Delay(1000);
        }
        if (closedFlag || appPhase != "rebuilding") return;
        NavigateApp();
    }
    internal static int AppReloadDelay = 2500;

    /// Right after a commit: the app may show it without a reload (hot replacement): looked at in place first.
    async Task WatchInPlace(DateTime at)
    {
        await Task.Delay(700);
        if (!closedFlag && appPhase == "rebuilding" && appCommit?.At == at && ready) await VerifyCommit();
    }
    DateTime commitAt; int verifyTries;

    /// The page loaded while the app rebuilds after a commit: does it show the image yet (checked on the app as it is,
    /// before any preview)? All of it: the user is asked to keep it. Part of it, the build being there: what's missing is
    /// named, with Ask again. None yet (the dev server still serves the last build): the previews show it as it will be,
    /// and the page is loaded again in a moment, until the build is there or it's clearly not coming.
    int verifyGen;
    string? buildError;   // the dev server's error after the commit (Ask again sends it)
    async Task VerifyCommit()
    {
        var c = appCommit; if (c == null) { appPhase = ""; PushStage(); return; }
        int gen = ++verifyGen;   // one look at a time: a newer one (a reload) ends this one
        var mine = c.Changes.Where(x => !x.Id.StartsWith("agent-edit-")).ToList();
        var real = mine.Where(Here).ToList();               // made on this page: checked here
        var away = mine.Where(x => !Here(x)).ToList();      // made on other pages: checked when the user goes there
        var changes = J(real.Select(x => new { id = x.Id, previews = PreviewsOf(x) }));
        int can = 0, ok = 0; var miss = new List<string>();
        for (int i = 0; i < (reopenedCommit ? 5 : 14) && !closedFlag; i++)   // the app renders after the page is ready (a commit found on opening: built long ago)
        {
            await Task.Delay(i == 0 ? 150 : 300);
            if (!ready || appCommit != c || gen != verifyGen) return;
            try
            {
                var raw = await Eval($"JSON.stringify(window.__czApp ? __czApp.showsRaw({changes}) : null)");
                using var d = JsonDocument.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"null\"") ?? "null");
                if (d.RootElement.ValueKind != JsonValueKind.Object) continue;
                can = d.RootElement.GetProperty("can").GetInt32(); ok = d.RootElement.GetProperty("ok").GetInt32();
                miss = d.RootElement.GetProperty("missing").EnumerateArray().Select(x => x.GetString()!).ToList();
                if (can > 0 && ok == can) break;
            }
            catch { }
        }
        if (closedFlag || appCommit != c) return;
        var waited = (DateTime.UtcNow - commitAt).TotalSeconds;
        // the app the page shows now: the rebuilt one (its words differ from before the commit), or still the old one
        bool rebuilt = false;
        if (can > 0 && ok < can && rawBefore != null)
            try { var raw = await Eval("JSON.stringify(window.__czApp ? __czApp.rawText() : null)"); rebuilt = JsonSerializer.Deserialize<string>(raw ?? "\"null\"") is { } now && now != "null" && now != rawBefore; } catch { }
        if (closedFlag || appCommit != c || gen != verifyGen) return;
        bool all = can > 0 ? ok == can : waited * 1000 > AppReloadDelay + 1500 || real.Count == 0 && away.Count > 0;   // only CSS: can't be told apart
        // a build error on the page: said at once, with the error (Ask again sends it)
        string? err = null;
        if (!(can > 0 ? ok == can : false)) try { var raw = await Eval("JSON.stringify(window.__czApp ? __czApp.buildError() : null)"); var s0 = JsonSerializer.Deserialize<string>(raw ?? "\"null\""); err = s0 == null || s0 == "null" ? null : JsonSerializer.Deserialize<string>(s0); } catch { }
        if (closedFlag || appCommit != c || gen != verifyGen) return;
        if (err != null)
        {
            appPhase = ""; missing = mine; buildError = err; uncheckedIds = new(); Judged(); PushStage();
            AppSay("The app doesn't build after the commit: " + (err.Length > 300 ? err[..300] + "…" : err) + "\nAsk again sends the error to the agent; Restore puts the files back.", 30000);
            return;
        }
        bool part = can > 0 && ok < can && (reopenedCommit || rebuilt && verifyTries >= 2 || ok > 0 && verifyTries >= 2 || waited > 40 && reloadsForCommit > 0);   // the build came, without some of it (seen twice)
        if (all || part)
        {
            appPhase = ""; missing = part ? real.Where(x => miss.Contains(x.Id)).ToList() : new();
            uncheckedIds = away.Select(x => x.Id).ToHashSet();
            Judged(); PushStage();
            var elsewhere = away.Count == 0 ? "" : $"\n{away.Count} of the changes {(away.Count == 1 ? "is" : "are")} on {string.Join(", ", away.Select(x => x.Route).Distinct())}: they're checked when you go there.";
            if (all) AppSay((can > 0 ? "The rebuilt app shows what you made" + (away.Count > 0 ? " here" : "") + ". Is it as you wanted? Keep it, or Restore puts the files back." : real.Count == 0 ? "The app rebuilt after the commit." : "The app reloaded after the commit. Is it as you wanted? Keep it, or Restore puts the files back.") + elsewhere, 12000);
            else AppSay("The rebuilt app doesn't show " + string.Join(", ", missing.Select(m => m.Label)) + " yet. Ask again sends " + (missing.Count == 1 ? "it" : "them") + " to the agent; Keep keeps the rest (" + (missing.Count == 1 ? "it goes" : "they go") + " back on the canvas); Restore puts the files back." + elsewhere, 20000);
            // the keyboard on Keep, when it was nowhere in particular
            Run("(() => { const a = document.activeElement; if (!a || a === document.body || a.id === '__cz_app') window.__czApp && __czApp.focusBar(); })()");
            return;
        }
        PushStage();   // shown as it will be while the build comes
        if (++verifyTries > 24 || waited > 90)
        {
            appPhase = ""; missing = real.Where(x => miss.Contains(x.Id)).ToList(); uncheckedIds = away.Select(x => x.Id).ToHashSet(); Judged(); PushStage();
            AppSay("The app still doesn't show the commit after " + (int)waited + " s: its build may have failed (look at the dev server's output). It's in the project: Ask again, Keep it, or Restore puts the files back.", 20000);
            return;
        }
        // the dev server reloads the page itself (or replaces modules in place): look again in place for a while, and
        // load the page only every few looks (each load loses what the user had open in the app)
        await Task.Delay(1500);
        if (closedFlag || appPhase != "rebuilding" || appCommit != c || !ready || gen != verifyGen) return;
        if (verifyTries % 2 == 0 && reloadsForCommit < 6) { reloadsForCommit++; NavigateApp(); }
        else _ = VerifyCommit();
    }
    int reloadsForCommit, recheckGen;
    bool reopenedCommit;   // a commit found when the canvas opened: its build is long done, the first look judges it

    // What the user did in the app since the last commit, as meaning: the pages they went to, what they clicked that
    // opens or switches something, the fields they filled (by their label, never what they typed). Each change keeps the
    // few steps that led to it on its page; the diff prompt carries those and the path through the pages; a commit resets it.
    internal sealed record Act(string Route, string Kind, string What);
    readonly List<Act> journal = new();

    internal static void Log(List<Act> j, Act a)
    {
        if (j.Count > 0 && j[^1] == a) return;   // the same step twice
        if (a.Kind == "route" && j.Count > 0 && j[^1].Kind == "route") j.RemoveAt(j.Count - 1);   // went through a page without doing anything there
        if (a.Kind == "field" && j.Count > 0 && j[^1].Kind == "field" && j[^1].What == a.What) return;
        j.Add(a);
        if (j.Count > 80) j.RemoveRange(0, j.Count - 80);
    }

    void AppAct(string? kind, string? what)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(what)) return;
        what = System.Text.RegularExpressions.Regex.Replace(what, @"\s+", " ").Trim();
        if (what.Length > 40) what = what[..39] + "…";
        Log(journal, new Act(RouteNow, kind!, what));
    }

    void RouteSeen()
    {
        var r = RouteNow;
        if (journal.LastOrDefault(a => a.Kind == "route") is { } last && string.Equals(last.Route, r, StringComparison.OrdinalIgnoreCase) && journal[^1].Route == r) return;
        Log(journal, new Act(r, "route", r));
    }

    /// The steps on this page that led to a change: the last few since the user came to the page.
    internal static List<string>? TrailOf(List<Act> j, string route)
    {
        int from = j.FindLastIndex(a => a.Kind == "route" && string.Equals(a.Route, route, StringComparison.OrdinalIgnoreCase));
        var steps = j.Skip(from + 1).Where(a => (a.Kind is "open" or "tab" or "click") && string.Equals(a.Route, route, StringComparison.OrdinalIgnoreCase)).TakeLast(3)
                     .Select(a => a.Kind switch { "tab" => $"tab “{a.What}”", "link" => $"followed “{a.What}”", "field" => $"filled “{a.What}”", "open" => $"opened “{a.What}”", _ => $"clicked “{a.What}”" }).ToList();
        return steps.Count > 0 ? steps : null;
    }

    /// The pages the user went through since the last commit, in order (for the diff prompt's first line).
    internal static string PathOf(List<Act> j)
    {
        var r = new List<string>();
        foreach (var a in j) if (a.Kind == "route" && (r.Count == 0 || r[^1] != a.Route)) r.Add(a.Route);
        return r.Count > 1 ? string.Join(" → ", r.TakeLast(8)) : "";
    }

    /// The user went to another page of the app (or it loaded again): the commit's changes made there are looked at.
    void AppRoute()
    {
        RouteSeen();
        if (appCommit == null || appPhase == "rebuilding" || buildError != null) { PushStage(); return; }
        if (missing.Count > 0 || uncheckedIds.Count > 0) _ = Recheck(appCommit);
    }

    async Task Recheck(StageCommit c)
    {
        var real = c.Changes.Where(x => (missing.Contains(x) || uncheckedIds.Contains(x.Id)) && Here(x)).ToList();
        if (real.Count == 0) return;
        int gen = ++recheckGen;
        for (int i = 0; i < 10 && !closedFlag; i++)
        {
            await Task.Delay(400);
            if (!ready || appCommit != c || gen != recheckGen) return;
            if (i == 9)
            {
                // looked at long enough: what this page doesn't show is missing (it was only unchecked)
                var raw9 = await Eval($"JSON.stringify(window.__czApp ? __czApp.showsRaw({J(real.Select(x => new { id = x.Id, previews = PreviewsOf(x) }))}) : null)");
                try
                {
                    using var d9 = JsonDocument.Parse(JsonSerializer.Deserialize<string>(raw9 ?? "\"null\"") ?? "null");
                    if (d9.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var miss9 = d9.RootElement.GetProperty("missing").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
                        foreach (var x in real) { uncheckedIds.Remove(x.Id); if (miss9.Contains(x.Id) && !missing.Contains(x)) missing.Add(x); if (!miss9.Contains(x.Id)) missing.Remove(x); }
                        Judged(); PushStage();
                        if (miss9.Count > 0) AppSay("This page doesn't show " + string.Join(", ", real.Where(x => miss9.Contains(x.Id)).Select(x => x.Label)) + " (committed from here). Ask again, Keep, or Restore.", 14000);
                    }
                }
                catch { }
                return;
            }
            try
            {
                var raw = await Eval($"JSON.stringify(window.__czApp ? __czApp.showsRaw({J(real.Select(x => new { id = x.Id, previews = PreviewsOf(x) }))}) : null)");
                using var d = JsonDocument.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"null\"") ?? "null");
                if (d.RootElement.ValueKind != JsonValueKind.Object) continue;
                var miss = d.RootElement.GetProperty("missing").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
                var seen = real.Where(x => !miss.Contains(x.Id)).ToList();
                if (seen.Count > 0)
                {
                    foreach (var x in seen) { missing.Remove(x); uncheckedIds.Remove(x.Id); }
                    real = real.Except(seen).ToList();
                    Judged(); PushStage();
                    if (missing.Count == 0) AppSay(uncheckedIds.Count == 0 ? "The app shows it all now. Is it as you wanted? Keep it, or Restore puts the files back." : $"This page shows its changes. {c.Changes.Count(x => uncheckedIds.Contains(x.Id) && !Here(x))} more on other pages.", 9000);
                    if (real.Count == 0) return;
                }
            }
            catch { }
        }
    }

    bool saidCanvasOnly;

    /// Keep: the commit stays in the project; what the rebuilt app didn't show goes back on the canvas (to commit again
    /// or take back), never dropped.
    void AppKeep(bool quiet = false)
    {
        if (appCommit == null) return;
        var back = missing.ToList();
        var labels = string.Join(", ", appCommit.Changes.Where(c => !back.Contains(c)).Select(c => c.Label));
        appCommit = null; appPhase = ""; missing = new(); uncheckedIds = new(); SaveCommit();
        if (back.Count > 0) { LoadStage(); appStage.Changes.InsertRange(0, back.Where(b => b.Intent != null || b.Previews.Count > 0).Where(b => !appStage.Changes.Any(x => x.Id == b.Id))); SaveStage(); }
        PushStage();
        sticky = null;
        if (quiet) return;
        AppSay(back.Count > 0 ? $"Kept. {string.Join(", ", back.Select(b => b.Label))} {(back.Count == 1 ? "isn't" : "aren't")} in the app: back on the canvas, to commit again or take back." : "Kept in the project" + (labels.Length > 0 ? ": " + labels : "") + ".", back.Count > 0 ? 9000 : 4000);
    }

    async void AppRestore()
    {
        if (appCommit == null) return;
        if (inFlight) { Run($"__czApi.status({J("The agent is still working: restore once it's done.")}, false, 5000)"); return; }
        var c0 = appCommit;
        var moved = c0.Files.Where(f => ReadProject(f.Path) != (f.Deleted == true ? null : f.After)).Select(f => f.Path).ToList();
        var unknown = c0.Files.Where(f => f.Unknown == true).Select(f => Path.GetFileName(f.Path)).ToList();
        if (moved.Count > 0)
        {
            AppSay("Not restored: " + string.Join(", ", moved.Select(p => Path.GetFileName(p))) + " changed since the commit (by you or the agent), so putting it back would lose that. Keep it, or undo those edits first.", 14000);
            return;
        }
        LoadStage();
        appStage.Changes.InsertRange(0, c0.Changes.Where(c => !c.Id.StartsWith("agent-edit-") && !appStage.Changes.Any(x => x.Id == c.Id)));
        SaveStage();
        appCommit = null; appPhase = ""; missing = new(); SaveCommit();
        var inImage = mirror != null && c0.MirrorBase != null;
        if (inImage)
        {
            mirrorBusy = true;
            var m1 = mirror!;
            lock (m1) m1.SetBase(c0.Files.Select(f => (Path.GetRelativePath(m1.Repo, f.Path).Replace('\\', '/'), f.Before)), "Computah: restored from the canvas");
            _ = Task.Delay(2000).ContinueWith(_ => Dispatcher.BeginInvoke(() => { mirrorBusy = false; AfterBusy(); }));
        }
        sticky = null;
        PushStage();
        if (stateScriptJs != null) { for (int i = 0; i < 20 && stateScriptId == null; i++) await Task.Delay(25); }   // the next page knows the image
        foreach (var f in c0.Files)
        {
            if (f.Unknown == true) continue;   // there before, but not known: never deleted, never guessed
            try { if (f.Before == null) File.Delete(f.Path); else WriteProject(f.Path, f.Before); } catch (Exception ex) { Paths.Log("app canvas restore: " + ex.Message); }
        }
        if (unknown.Count > 0) AppSay("Restored, except " + string.Join(", ", unknown) + ": the project is too big for Computah to have kept how it was before the commit, so it's left as the agent wrote it (git can put it back). Your changes are on the canvas again.", 16000);
        else AppSay("Restored: the project files are as they were; your changes are on the canvas again.", 6000);
        PushStage();
        if (inImage) return;   // (the image didn't change)
        _ = Task.Delay(AppReloadDelay).ContinueWith(_ => Dispatcher.BeginInvoke(() => { if (!closedFlag) NavigateApp(); }));
    }

    /// The dev server doesn't answer: a page that says so and tries again by itself.
    DateTime crashRestartAt;
    void AppDown(string why)
    {
        if (closedFlag || web.CoreWebView2 == null) return;
        // the canvas's own server stopped (it crashed): started again once by itself; after that, why, and a button
        if (mirror is { Prototype.IsWindow: true }) return;   // (a desktop app's page is Computah's own: it says when the app stopped)
        if (mirror is { } cm && mirrorState == "on" && !cm.Running)
        {
            var stopped = cm.StoppedWhy;
            if (DateTime.UtcNow - crashRestartAt > TimeSpan.FromMinutes(2) && !inFlight)
            {
                crashRestartAt = DateTime.UtcNow;
                ServerStep("The app's server stopped (" + stopped + "): starting it again");   // (said in the Server tab; the canvas stays)
                if (RestartServer()) return;
            }
            var page = "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(Ref.Title) + "</title><style>body{margin:0;display:grid;place-items:center;height:100vh;background:#1C1D24;color:#E5E7EB;font:15px Segoe UI,sans-serif}div{max-width:560px;padding:24px;line-height:1.5}small{color:#9CA3AF}button{margin-top:12px;font:600 13px Segoe UI,sans-serif;border:0;border-radius:6px;padding:7px 14px;background:#4F46E5;color:#fff;cursor:pointer}</style></head><body><div>" +
                       "<b>The app stopped</b><br>" + System.Net.WebUtility.HtmlEncode(stopped) + "<br><small>Fix it on the canvas or ask the agent. <a href=\"#\" style=\"color:#A5B4FC\" onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'showServer'}));return false\">See why</a></small>" +
                       "<br><button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'restartServer'}))\">Start it again</button></div></body></html>";
            downShown = true;
            web.CoreWebView2.NavigateToString(page);
            return;
        }
        var at = appAt.Length > 0 ? appAt : Ref.Url!;
        var html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(Ref.Title) + "</title><style>body{margin:0;display:grid;place-items:center;height:100vh;background:#1C1D24;color:#E5E7EB;font:15px Segoe UI,sans-serif}div{max-width:520px;padding:24px;line-height:1.5}code{color:#A5B4FC}button{margin-top:12px;font:600 13px Segoe UI,sans-serif;border:0;border-radius:6px;padding:7px 14px;background:#4F46E5;color:#fff;cursor:pointer}</style></head><body><div>" +
                   (mirror != null ? "<b>The app isn't answering yet</b><br>Its server is still running; this canvas tries again every few seconds (the Server tab shows its output)."
                                   : $"<b>The app isn't answering at <code>{System.Net.WebUtility.HtmlEncode(at)}</code></b><br>Start its dev server (or ask the agent to); this canvas tries again every few seconds.") +
                   "<br><button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'retry'}))\">Try now</button></div>" +
                   "<script>setTimeout(()=>chrome.webview.postMessage(JSON.stringify({t:'stage',do:'retry'})),4000)</script></body></html>";
        downShown = true;
        web.CoreWebView2.NavigateToString(html);
    }
    bool downShown;

    // The layer on the running app: staged previews (kept through the app's re-renders), ↶ on each changed part, and the
    // bar with the staged changes, Commit, and after a commit Keep / Restore. Also the source hints of a part (which
    // component makes it), from what the framework's dev build leaves on its nodes.
    const string AppLayer = """
        (() => {
          if (window.top !== window || window.__czApp) return;
          const post = m => { try { chrome.webview.postMessage(JSON.stringify(m)); } catch (e) {} };
          let st = window.__czAppState || { changes: [], committed: null, phase: '', busy: false };
          let host = null, root = null, drawn = '', css = null;
          const all = sel => { try { return [...document.querySelectorAll(sel)].filter(n => !n.closest('#__cz_layer,#__cz_app')); } catch (e) { return []; } };
          // the changes previewed now: the staged ones, and while the app rebuilds after a commit, the committed ones
          const here = c => !c.route || c.route.replace(/\/+$/, '').toLowerCase() === location.pathname.replace(/\/+$/, '').toLowerCase();
          const active = () => bare ? [] : st.changes.concat(st.phase === 'rebuilding' && st.committed ? st.committed.changes || [] : []).filter(here);
          // the words of a part: its first run of text when it holds an icon or a box
          const runOf = el => el.children.length ? [...el.childNodes].find(n => n.nodeType === 3 && n.textContent.trim()) : null;
          const wordsOf = el => { const r = runOf(el); return (r ? r.textContent : el.children.length ? null : el.textContent); };
          // A part is found by what it is, not only where it is: its selector names its kind and place, its words (as the
          // app had them) pick the one meant, so deleting or moving another part never shifts a change onto a neighbour.
          const norm = s => String(s || '').replace(/\s+/g, ' ').trim().toLowerCase();
          const normLive = s => norm(s).replace(/\d+([.,:/]\d+)*/g, '#');   // a time, a count, a price: the same part as they change
          const origWords = new WeakMap();   // a part whose words the image changed: its words as the app had them
          const firstOf = el => { const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT); for (let n = w.nextNode(); n; n = w.nextNode()) { if (n.parentElement.closest('script,style,#__cz_app,#__cz_layer')) continue; const t = n.nodeValue.trim(); if (t) return t; } return ''; };
          const wordsNow = (el, raw) => !raw && origWords.has(el) ? origWords.get(el) : firstOf(el);
          const loose = sel => String(sel).replace(/:nth-of-type\(\d+\)/g, '');
          function targets(p, raw) {
            const exact = all(p.selector);
            if (!p.words) return exact;
            const kind = all(loose(p.selector)).filter(n => !n.dataset.czMade);
            // its very words first ("Lot 3" is never "Lot 4"); a time or a count that moved on: the same words, numbers aside
            // the whole of its words ("Lot 1" is never "Lot 13"; words cut at 60 characters: their start)
            const cut = String(p.words).length >= 60;
            const eq = (a, b) => cut ? a.startsWith(b.slice(0, 50)) : a === b;
            const w0 = norm(p.words);
            let same = kind.filter(n => eq(norm(wordsNow(n, raw)), w0));
            if (!same.length && raw && renamed.has(w0)) same = kind.filter(n => norm(wordsNow(n, raw)) === renamed.get(w0));   // retyped in the same commit
            if (same.length === 1) return same;
            if (same.length > 1) { const e = exact.filter(n => same.includes(n)); return e.length ? e : [same[0]]; }
            // a time or a count that moved on: the same words, numbers aside, and only when that leaves just one
            const w = normLive(p.words);
            const by = kind.filter(n => eq(normLive(wordsNow(n, raw)), w));
            return by.length === 1 ? by : [];
          }
          const refOf = (p, raw) => targets({ selector: p.before || p.after || p.into, words: p.refWords }, raw).find(Boolean);
          let bare = false;   // the page as the app makes it (no image): to check a rebuilt app against the image
          let renamed = new Map();   // while checking a commit: words it changes (old → new), to find the parts it renamed

          // What every part should look like: the changes in order, the later one winning on the same part and property
          // (two changes of one part never fight). What a part had before is kept once, to put it back exactly.
          const made = new Map();   // change:preview -> the element it adds
          const orig = new Map();   // element -> { text: [node, old], style: {k: old}, attr: {k: old}, add: Set, rem: Set, hide: old, place: [parent, next] }
          function want() {
            const w = new Map();
            for (const c of active()) for (const p of c.previews || []) for (const el of p.insert != null || p.checkOnly ? [] : targets(p)) {
              if (el.isContentEditable) continue;   // being typed in
              const o = w.get(el) || { style: {}, attr: {}, add: new Set(), rem: new Set() }; w.set(el, o);
              if (p.text != null) o.text = String(p.text);
              for (const k of String(p.addClass || '').split(/\s+/).filter(Boolean)) { o.add.add(k); o.rem.delete(k); }
              for (const k of String(p.removeClass || '').split(/\s+/).filter(Boolean)) { o.rem.add(k); o.add.delete(k); }
              Object.assign(o.style, p.style || {}); Object.assign(o.attr, p.attr || {});
              if (p.hide) o.hide = true;
              if (p.before || p.after || p.into) o.place = { p, after: !p.before && !p.into, into: !!p.into };
            }
            return w;
          }
          function rec(el) { let r = orig.get(el); if (!r) { r = { style: {}, attr: {}, add: new Set(), rem: new Set() }; orig.set(el, r); } return r; }
          function putBack(el, r, keep) {
            const k = keep || { style: {}, attr: {}, add: new Set(), rem: new Set() };
            if (r.text && k.text == null) { try { r.text[0].textContent = r.text[1]; } catch (e) {} delete r.text; origWords.delete(el); }
            for (const p of Object.keys(r.style)) if (!(p in k.style)) { el.style.setProperty(p, r.style[p]); delete r.style[p]; }
            for (const a of Object.keys(r.attr)) if (!(a in k.attr)) { if (r.attr[a] == null) el.removeAttribute(a); else el.setAttribute(a, r.attr[a]); delete r.attr[a]; }
            for (const c of [...r.add]) if (!k.add.has(c)) { el.classList.remove(c); r.add.delete(c); }
            for (const c of [...r.rem]) if (!k.rem.has(c)) { el.classList.add(c); r.rem.delete(c); }
            if ('hide' in r && !k.hide) { el.style.display = r.hide; delete r.hide; }
            if (r.place && !k.place) { const [par, next] = r.place; try { if (par.isConnected) par.insertBefore(el, next && next.parentNode === par ? next : null); } catch (e) {} delete r.place; }
          }
          function sync() {
            const w = want();
            for (const [el, r] of [...orig]) { if (!el.isConnected) { orig.delete(el); continue; } if (el.isContentEditable) continue; if (!w.has(el)) { putBack(el, r); orig.delete(el); } else putBack(el, r, w.get(el)); }
            for (const [el, o] of w) {
              const r = rec(el);
              if (o.text != null) {
                if (!origWords.has(el)) origWords.set(el, firstOf(el));
                const run = runOf(el);
                if (run) { if (run.textContent.trim() !== o.text) { if (!r.text) r.text = [run, run.textContent]; run.textContent = o.text; } }
                else if (!el.children.length && el.textContent !== o.text) { if (!r.text) r.text = [el, el.textContent]; el.textContent = o.text; }
              }
              for (const [k, v] of Object.entries(o.style)) if (el.style.getPropertyValue(k) !== String(v)) { if (!(k in r.style)) r.style[k] = el.style.getPropertyValue(k); el.style.setProperty(k, String(v)); }
              for (const [k, v] of Object.entries(o.attr)) if (el.getAttribute(k) !== String(v)) { if (!(k in r.attr)) r.attr[k] = el.getAttribute(k); el.setAttribute(k, String(v)); }
              for (const c of o.add) if (!el.classList.contains(c)) { el.classList.add(c); r.add.add(c); }
              for (const c of o.rem) if (el.classList.contains(c)) { el.classList.remove(c); r.rem.add(c); }
              if (o.hide && el.style.display !== 'none') { if (!('hide' in r)) r.hide = el.style.display; el.style.display = 'none'; }
              if (o.place) {
                const t = [refOf(o.place.p)].find(n => n && n !== el && !el.contains(n));
                if (t && o.place.into ? el.parentElement !== t || el.nextElementSibling : t && (o.place.after ? t.nextElementSibling !== el : el.nextElementSibling !== t)) {
                  if (!r.place) r.place = [el.parentNode, el.nextSibling];
                  if (o.place.into) t.appendChild(el); else t.parentNode.insertBefore(el, o.place.after ? t.nextSibling : t);
                }
              }
            }
            // new elements the user added (a baked sketch, a copy): made from their HTML, put where they go, again after a re-render
            const keys = new Set();
            for (const c of active()) (c.previews || []).forEach((p, i) => {
              if (p.insert == null) return;
              const key = c.id + ':' + i; keys.add(key);
              const t = p.before || p.after || p.into ? refOf(p) : document.body; if (!t) return;
              let n = made.get(key);
              if (n && n.__src !== p.insert) { n.remove(); made.delete(key); n = null; }   // the user changed it since (its words, its style)
              if (!n) { const tp = document.createElement('template'); tp.innerHTML = String(p.insert).trim(); n = tp.content.firstElementChild; if (!n) return; n.dataset.czMade = key; n.__src = p.insert; made.set(key, n); }
              const at = p.into || (!p.before && !p.after) ? n.parentElement === t : p.before ? n.nextElementSibling === t : t.nextElementSibling === n;
              if (!at || !n.isConnected) { if (p.before) t.parentNode.insertBefore(n, t); else if (p.after) t.parentNode.insertBefore(n, t.nextSibling); else t.appendChild(n); }
            });
            for (const [key, n] of [...made]) if (!keys.has(key)) { n.remove(); made.delete(key); }
            const text = active().map(c => c.css || '').join('\n');
            if (!css || !css.isConnected) { css = document.createElement('style'); css.id = '__cz_app_css'; document.documentElement.appendChild(css); }
            if (css.textContent !== text) css.textContent = text;
          }
          const esc = s => String(s == null ? '' : s).replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
          // where a part's ↶ goes: the end of its words (a full-width block's mark sits by its text, not the window's edge)
          function spot(el) {
            let r = el.getBoundingClientRect();
            try { const g = document.createRange(); g.selectNodeContents(el); const t = g.getBoundingClientRect(); if (t.width && t.height) r = { left: r.left, top: Math.max(r.top, t.top), right: Math.min(r.right, t.right + 14) }; } catch (e) {}
            return r;
          }
          function render() {
            if (!document.body) return;
            if (!host || !host.isConnected) {
              host = document.createElement('div'); host.id = '__cz_app';
              host.style.cssText = 'position:fixed;inset:0;pointer-events:none;z-index:2147483600';
              root = host.attachShadow({ mode: 'open' }); drawn = '';
              // first in the document: Tab reaches the bar before the app's own long tab order
              document.documentElement.insertBefore(host, document.documentElement.firstChild);
            }
            const marks = [];
            for (const c of st.changes) {
              // a hidden part: its ↶ by the part before it (else only on its chip)
              let el = null;
              for (const [i, p] of (c.previews || []).entries()) {
                const n = p.insert != null ? made.get(c.id + ':' + i) : p.checkOnly ? null : targets(p)[0]; if (!n || !n.isConnected) continue;
                el = n;
                if (p.hide) for (let k = n; k && k !== document.body; ) { k = k.previousElementSibling || k.parentElement; if (k && k.getBoundingClientRect().width) { el = k; break; } }
                break;
              }
              if (!el) continue;
              // inside the part's own top-right corner (never over a neighbour, where a click meant for it would take this back);
              // a part too small for it: just above its corner
              const b = el.getBoundingClientRect();
              const small = b.width < 44 || b.height < 22;
              if (b.width && b.bottom > 0 && b.top < innerHeight) marks.push([c.id, Math.round(Math.min(b.right, innerWidth) - 19), Math.round(Math.max(small ? b.top - 19 : b.top + 1, 1))]);
            }
            const narrow = innerWidth < 760;
            const key = JSON.stringify([st, marks, listOpen, narrow]);
            if (key === drawn) return;
            drawn = key;
            // the keyboard's place survives a redraw
            const fa = root.activeElement, fk = fa && fa.dataset ? (fa.dataset.czDo || '') + '|' + (fa.dataset.id || '') : null;
            let h = '<style>:host{all:initial}button{pointer-events:auto;font:600 12px Segoe UI,sans-serif;border:0;border-radius:6px;padding:6px 12px;cursor:pointer;background:#E5E7EB;color:#1F2937}' +
              'button:disabled{opacity:.5;cursor:default}button:focus-visible{outline:2px solid #0284C7;outline-offset:2px}.go{background:#047857;color:#fff}.no{background:#B91C1C;color:#fff}' +
              '.mark{position:fixed;width:18px;height:18px;padding:0;border-radius:50%;background:#C2410C;color:#fff;font-size:12px;line-height:18px;box-shadow:0 1px 4px #0005;opacity:.6;transition:opacity .12s}.mark:hover,.mark:focus-visible{opacity:1}' +
              // one line, whatever the number of changes: up to three named, more behind a count that opens their list
              '.bar{position:fixed;left:50%;bottom:' + (narrow ? 52 : 14) + 'px;transform:translateX(-50%);display:flex;gap:8px;align-items:center;flex-wrap:nowrap;width:max-content;max-width:' + (narrow ? 'calc(100vw - 24px)' : 'calc(100vw - 440px)') + ';box-sizing:border-box;padding:7px 10px;border-radius:10px;background:#111827;color:#F3F4F6;box-shadow:0 6px 24px #0006;font:13px Segoe UI,sans-serif;pointer-events:auto;direction:ltr;text-align:left}' +
              '.what{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;flex:1 1 auto}.bar>button{flex:none}' +
              '.chip{display:inline-flex;gap:6px;align-items:center;background:#374151;border-radius:6px;padding:2px 2px 2px 9px;max-width:240px;min-width:0;unicode-bidi:isolate}.chip span{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.chip button{padding:3px 8px;background:#4B5563;color:#fff}' +
              '.err{color:#FCA5A5;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0}.list{display:flex;gap:6px;min-width:0;overflow:hidden}.dim{color:#9CA3AF}.sep{width:1px;align-self:stretch;background:#374151}' +
              '.away{opacity:.6}.count{background:#374151;color:#F3F4F6}.pop{position:absolute;left:0;bottom:calc(100% + 8px);min-width:100%;max-width:calc(100vw - 24px);max-height:45vh;overflow:auto;box-sizing:border-box;display:flex;flex-direction:column;gap:6px;padding:8px;border-radius:10px;background:#111827;box-shadow:0 6px 24px #0006}.pop .chip{max-width:none}</style>';
            const chips = cs => cs.map(c => '<span class="chip' + (here(c) ? '' : ' away') + '" dir="auto" title="' + esc(c.label + (here(c) ? '' : '\n(on ' + c.route + ')')) + '"><span>' + esc(c.label) + (here(c) ? '' : ' · ' + esc(c.route)) + '</span><button data-cz-do="drop" data-id="' + esc(c.id) + '" aria-label="Take back: ' + esc(c.label) + '">↶</button></span>').join('');
            let bar = '';
            if (st.noRoot) bar += '<span class="err">This canvas has no project folder: changes can\'t be written.</span>';
                if (st.error) bar += '<span class="err">A file of the canvas can\'t be read (' + esc(st.error) + ').</span>';
            if (st.clash && st.clash.length) bar += '<span class="err" title="' + esc(st.clash.join('\n')) + '">You also changed ' + esc(st.clash.length <= 2 ? st.clash.join(', ') : st.clash.length + ' files') + ' in the project, on the same lines</span><button data-cz-do="merge" title="The agent brings the project\'s change into the canvas, keeping the canvas\'s"' + (st.busy ? ' disabled' : '') + '>Merge them</button>';
            const m = st.missing || [];
            if (st.committed) {
              const L = st.committed.labels, F = st.committed.files;
              const what = L.length <= 3 ? L.join(', ') : L.length + ' changes';
              const files = F.length <= 4 ? F.join(', ') : F.slice(0, 3).join(', ') + ' +' + (F.length - 3);
              bar += '<span class="what" dir="auto" title="' + esc(L.join('\n') + '\n\n' + F.join('\n')) + '">' +
                     (st.phase === 'rebuilding' ? 'Committed: ' + esc(what) + ' · the app rebuilds…'
                      : (m.length ? 'In the project: ' : '✓ In the project: ') + esc(what) + ' <span class="dim">(' + esc(files) + ')</span>' + (m.length ? '' : st.elsewhere ? ' · ' + st.elsewhere + ' to check on other pages' : ' · as you wanted?')) + '</span>';
              if (m.length && st.phase !== 'rebuilding') bar += '<span class="err" dir="auto" title="' + esc(m.join('\n')) + '">Not in the app yet: ' + esc(m.length <= 2 ? m.join(', ') : m.length + ' changes') + '</span><button data-cz-do="again" title="Send what\'s missing to the agent again"' + (st.busy ? ' disabled' : '') + '>Ask again</button>';
              bar += '<button class="go" data-cz-do="keep"' + (st.busy || st.phase === 'rebuilding' ? ' disabled title="Once the canvas has checked the rebuilt app"' : '') + '>Keep</button><button class="no" data-cz-do="restore"' + (st.busy ? ' disabled' : '') + ' title="Put the files back as they were">Restore</button>';
            }
            if (st.changes.length) {
              const cs = st.changes;
              if (st.committed) bar += '<span class="sep"></span>';
              if (cs.length <= 3) bar += '<span class="list">' + chips(cs) + '</span>';
              else bar += '<button class="count" data-cz-do="list" aria-expanded="' + listOpen + '" title="' + esc(cs.map(c => c.label).join('\n')) + '">' + cs.length + ' changes on the canvas ' + (listOpen ? '▾' : '▴') + '</button>' +
                          (listOpen ? '<div class="pop" role="list">' + chips(cs) + '</div>' : '<span class="list" hidden>' + chips(cs) + '</span>');
              const blocked = st.busy || (st.committed && (m.length || st.phase === 'rebuilding'));
              bar += '<button class="go" data-cz-do="commit"' + (blocked ? ' disabled' : '') + ' title="' + (st.committing ? 'Writing the canvas changes into the project…' : st.busy ? 'The agent is working' : 'Writes these changes into the project (not a git commit); the app rebuilds and the canvas checks it') + '">' +
                     (st.committing ? 'Committing…' : st.busy ? 'Agent working…' : (st.committed ? 'Commit (' : 'Commit to the project (') + cs.length + ')') + '</button>';
            }
            if (bar) h += '<div class="bar" role="region" aria-label="Changes on the canvas">' + bar + '</div>';
            for (const [id, x, y] of marks) {
              const c = st.changes.find(k => k.id === id);
              h += '<button class="mark" data-cz-do="drop" data-id="' + esc(id) + '" style="left:' + x + 'px;top:' + y + 'px" title="Take back: ' + esc(c.label) + '" aria-label="Take back: ' + esc(c.label) + '" tabindex="-1">↶</button>';
            }
            root.innerHTML = h;
            if (fk) { const back = [...root.querySelectorAll('[data-cz-do]')].find(b => (b.dataset.czDo || '') + '|' + (b.dataset.id || '') === fk); if (back) back.focus(); }
            lift();
          }
          // only Computah's own buttons (inside its layer): the app's own data-* attributes are the app's
          function onClick(e) {
            const path = e.composedPath();
            if (!host || !path.includes(host)) return;
            const b = path.find(n => n instanceof Element && n.dataset && n.dataset.czDo);
            if (!b || b.disabled) return;
            e.preventDefault(); e.stopPropagation();
            if (b.dataset.czDo === 'list') { listOpen = !listOpen; drawn = ''; render(); return; }
            post({ t: 'stage', do: b.dataset.czDo, id: b.dataset.id || null });
          }
          let listOpen = false;
          // using the app: what opens or switches something, and the fields filled (their name only, never their value)
          const sayOf = el => String(el.getAttribute('aria-label') || (el.innerText || '').split('\n').find(x => x.trim()) || el.getAttribute('title') || el.getAttribute('placeholder') || el.getAttribute('name') || el.tagName.toLowerCase()).trim().slice(0, 60);
          const fieldOf = el => { try { const l = el.labels && el.labels[0]; return String(el.getAttribute('aria-label') || (l && l.innerText) || el.getAttribute('placeholder') || el.getAttribute('name') || el.id || el.type).trim().slice(0, 60); } catch (e) { return 'a field'; } };
          const using = () => document.body && document.body.classList.contains('__cz_use');
          addEventListener('click', e => {
            if (!using() || (host && e.composedPath().includes(host))) return;
            const t = e.target instanceof Element ? e.target.closest('a[href],button,[role=tab],[role=menuitem],[role=button],[role=option],[role=link],summary,label,select,input[type=checkbox],input[type=radio],[onclick]') : null;
            if (!t || t.closest('#__cz_layer,[id^=__cz_]')) return;
            const role = t.getAttribute('role');
            post({ t: 'act', k: role === 'tab' ? 'tab' : t.tagName === 'A' || role === 'link' ? 'link' : t.tagName === 'SUMMARY' || t.getAttribute('aria-haspopup') || t.getAttribute('aria-expanded') != null ? 'open' : 'click', what: sayOf(t) });
          }, true);
          addEventListener('change', e => {
            const t = e.target;
            if (!using() || !(t instanceof Element) || !t.matches('input,select,textarea') || /^(checkbox|radio)$/.test(t.type)) return;
            post({ t: 'act', k: 'field', what: fieldOf(t) });
          }, true);
          addEventListener('keydown', e => { if (e.key === 'F6' && !e.ctrlKey && !e.altKey) { if (focusBar()) { e.preventDefault(); e.stopImmediatePropagation(); } } }, true);
          // F6: to the bar (Keep after a commit, else Commit), from anywhere, shaping or using
          function focusBar() {
            const b = root && (root.querySelector('.bar [data-cz-do=keep]:not([disabled])') || root.querySelector('.bar [data-cz-do=commit]:not([disabled])') || root.querySelector('.bar button'));
            if (b) { b.focus(); return true; }
            return false;
          }
          let busyTick = false;
          function tick() { if (busyTick) return; busyTick = true; try { sync(); render(); } catch (e) {} busyTick = false; }
          let queued = false;
          const soon = () => { if (queued) return; queued = true; requestAnimationFrame(() => { queued = false; tick(); }); };
          // a CSS value as the browser computes it (#f3eefe and rgb(243, 238, 254) are the same colour)
          const probe = (prop, v, tag) => { try { const n = document.createElement(tag || 'div'); n.style.setProperty(prop, v); n.style.position = 'absolute'; n.style.visibility = 'hidden'; document.body.appendChild(n); const c = getComputedStyle(n).getPropertyValue(prop); n.remove(); return c || v; } catch (e) { return v; } };
          const sameCss = (el, prop, v) => { const now = getComputedStyle(el).getPropertyValue(prop); return now === v || now === probe(prop, v, el.tagName); };
          // how many parts of the page show these words (a whole run of text), the part itself aside
          const wordsCount = w => { const x = norm(w); if (!x) return 0; let n = 0; for (const e of document.body.querySelectorAll('*')) { if (e.closest('#__cz_app,#__cz_layer,script,style') || e.dataset.czMade) continue; const own = [...e.childNodes].filter(k => k.nodeType === 3).map(k => k.nodeValue).join(' '); if (norm(own) === x) n++; } return n; };
          const insertOf = p => { const tp = document.createElement('template'); tp.innerHTML = String(p.insert).trim(); return tp.content.firstElementChild; };
          const insertCount = p => { const w = insertOf(p); if (!w) return 0; const words = norm(w.textContent).slice(0, 30); return [...document.body.querySelectorAll(w.tagName)].filter(n => !n.dataset.czMade && !n.closest('#__cz_app,#__cz_layer') && (!words || norm(n.textContent).includes(words))).length; };
          // does the page itself (no image on it) show these changes? Words, classes, attributes, styles (as computed), a
          // hidden or removed part, an order, a new part; and words shared with other places stay there when only one
          // place was changed.
          function shows(changes) {
            let can = 0, ok = 0; const missing = new Set();
            renamed = new Map();
            for (const c of changes || []) for (const p of c.previews || []) if (p.text != null && p.words) renamed.set(norm(p.words), norm(p.text));
            for (const c of changes || []) for (const p of c.previews || []) {
              const miss = () => missing.add(c.id);
              if (p.insert != null) {
                can++;
                if (insertCount(p) > (p.base || 0)) ok++; else miss();
                continue;
              }
              if (p.checkOnly) {
                const els = all(p.selector); if (!els.length || !p.check) continue;
                can++;
                if (els.every(n => Object.entries(p.check).every(([k, v]) => sameCss(n, k, v)))) ok++; else miss();
                continue;
              }
              if (p.hide) { can++; if (targets(p, true).every(n => getComputedStyle(n).display === 'none')) ok++; else miss(); continue; }
              let good = true, any = false;
              if (p.text != null) {
                any = true;
                // the new words where the part is (the old words are gone from it), and the places sharing its old words untouched
                const cand = all(loose(p.selector));
                if (!cand.some(n => norm(wordsOf(n) != null ? wordsOf(n) : firstOf(n)) === norm(p.text))) good = false;
                if (p.others != null && p.words && wordsCount(p.words) < p.others) good = false;
              }
              const els = p.text != null ? all(loose(p.selector)).filter(n => norm(firstOf(n)) === norm(p.text)) : targets(p, true);
              const checks = [];
              for (const k of String(p.addClass || '').split(/\s+/).filter(Boolean)) checks.push(n => n.classList.contains(k));
              for (const k of String(p.removeClass || '').split(/\s+/).filter(Boolean)) checks.push(n => !n.classList.contains(k));
              for (const [k, v] of Object.entries(p.attr || {})) checks.push(n => n.getAttribute(k) === String(v));
              for (const [k, v] of Object.entries(p.style || {})) if (v !== '') checks.push(n => sameCss(n, k, String(v)));
              if (p.before || p.after) checks.push(n => { const x = refOf(p, true); return !!x && (p.before ? n.nextElementSibling === x : x.nextElementSibling === n); });
              if (p.into) checks.push(n => { const x = refOf(p, true); return !!x && n.parentElement === x; });
              if (checks.length) { any = true; if (!els.length || !els.some(n => checks.every(f => f(n)))) good = false; }
              if (p.spare && p.style && good) {
                let rest = []; try { rest = all(p.spare).filter(n => !els.some(e => e === n || e.contains(n) || n.contains(e))); } catch (e) {}
                const own = Object.entries(p.style).filter(([k, v]) => v !== '');
                if (own.length && rest.some(n => own.every(([k, v]) => sameCss(n, k, String(v))))) good = false;   // all of them changed, not this one
              }
              if (!any) continue;
              can++;
              if (good) ok++; else miss();
            }
            return { can, ok, missing: [...missing] };
          }
          // the same, on the app as the project makes it: the image taken off for the check and put back at once (one
          // script, nothing painted in between), so the app is checked in place (a live reload, hot replacement)
          function showsRaw(changes) { bare = true; try { sync(); return shows(changes); } finally { bare = false; sync(); render(); } }
          // what a new change needs to be checked later: how many other parts share its words, how many like it exist
          function measure(previews) {
            return (previews || []).map(p => p.insert != null ? { base: insertCount(p) } : p.text != null && p.words ? { others: wordsCount(p.words) } : {});   // (the part shows its new words by now)
          }
          // a status note sits above the bar, not over its buttons
          function lift() {
            const b = root && root.querySelector('.bar');
            let s = document.getElementById('__cz_app_pos');
            if (!s) { s = document.createElement('style'); s.id = '__cz_app_pos'; document.documentElement.appendChild(s); }
            const t = b ? '#__cz_status{bottom:' + Math.round(b.getBoundingClientRect().height + 24) + 'px!important}' : '';
            if (s.textContent !== t) s.textContent = t;
          }
          window.__czApp = {
            state(s) { st = s || st; tick(); },
            shows, showsRaw, measure,
            // a helper's previews pinned like a hand-made change: on the part the user means, found by its words
            pin(previews, id, sel, words) {
              const pointed = id ? document.querySelector('[data-cz-id="' + CSS.escape(id) + '"]') : null;
              const out = [];
              for (const p0 of previews || []) {
                const p = Object.assign({}, p0);
                if (p.insert != null) {
                  if (!p.before && !p.after && !p.into) { if (sel) p.after = sel; else p.into = 'body'; }
                  const anchor = p.before || p.after || p.into;
                  const t = all(anchor); if (t.length === 1 && !p.refWords) p.refWords = firstOf(t[0]) || undefined;
                  if (pointed && sel && anchor === sel) p.refWords = words || firstOf(pointed) || undefined;
                  out.push(p); continue;
                }
                const els = all(p.selector);
                if (!els.length && !(pointed && sel)) continue;   // matches nothing on this page: not a change of it
                if (pointed && sel && (!els.length || els.length > 1 && els.some(n => n === pointed || n.contains(pointed) || pointed.contains(n)))) { if (els.length > 1 && (p.style || p.addClass)) p.spare = p0.selector; p.selector = sel; p.words = words || firstOf(pointed) || undefined; }
                else if (els.length === 1 && !p.words) p.words = firstOf(els[0]) || undefined;
                out.push(p);
              }
              return out;
            },
            focusBar,
            // an added part's HTML as it is now (the user's words and look in it), clean of the canvas's marks
            madeHtml(key, rid) {
              const m = key ? document.querySelector('[data-cz-made="' + CSS.escape(key) + '"]') : document.querySelector('[data-cz-pending=add][data-cz-rid="' + rid + '"]');
              if (!m) return null;
              const c = m.cloneNode(true);
              for (const n of [c, ...c.querySelectorAll('*')]) { [...n.classList].filter(k => k.startsWith('__cz')).forEach(k => n.classList.remove(k)); if (!n.classList.length) n.removeAttribute('class'); for (const a of [...n.attributes]) if (/^data-cz-|^contenteditable$|^spellcheck$/.test(a.name)) n.removeAttribute(a.name); }
              if (!key) { c.removeAttribute('style'); if (m.dataset.czStyle) c.setAttribute('style', m.dataset.czStyle); }   // a copy still floating: its page style
              return c.outerHTML;
            },
            // the page's words as the project makes it (to tell a rebuilt app from the old one)
            rawText() { bare = true; try { sync(); return document.body.innerText.replace(/\d+([.,:/]\d+)*/g, '#'); } finally { bare = false; sync(); render(); } },
            // the dev server's error overlay (the build broke): its text
            buildError() {
              try {
                const v = document.querySelector('vite-error-overlay');
                if (v) { const r = v.shadowRoot || v; const m = r.querySelector('.message-body, .message, pre, .window'); const t = m ? m.innerText || m.textContent : [...r.childNodes].filter(k => k.nodeName !== 'STYLE').map(k => k.innerText || k.textContent || '').join(' '); return String(t).replace(/\s+/g, ' ').trim().slice(0, 1200) || 'the dev server shows a build error'; }
                const w = document.getElementById('webpack-dev-server-client-overlay'); if (w) { try { return w.contentDocument.body.innerText.slice(0, 1200); } catch (e) { return 'the dev server shows a build error'; } }
                const n = document.querySelector('nextjs-portal'); if (n && n.shadowRoot && /error/i.test(n.shadowRoot.textContent)) return n.shadowRoot.textContent.replace(/\s+/g, ' ').trim().slice(0, 1200);
                const g = document.querySelector('[id*="error-overlay" i],[class*="error-overlay" i]'); if (g && g.getClientRects().length) return g.textContent.replace(/\s+/g, ' ').trim().slice(0, 1200);
              } catch (e) {}
              return null;
            },
            // the staged changes whose previews show nothing on this page
            unseen(ids) { return st.changes.filter(c => ids.includes(c.id) && (c.previews || []).length && (c.previews || []).every(p => p.insert == null && !p.checkOnly && !targets(p).length)).map(c => c.id); },
            // which component makes a part (dev builds leave it on the nodes), and the staged changes already on it
            hint(el) {
              const comps = [], names = []; let file = null;
              try { for (let n = el; n && n !== document.documentElement && comps.length < 3; n = n.parentElement) if (n.tagName.includes('-') && !/^__CZ/i.test(n.id || '')) comps.push(n.tagName.toLowerCase()); } catch (e) {}
              try { if (window.ng && ng.getOwningComponent) { const c = ng.getOwningComponent(el); if (c && c.constructor && c.constructor.name) names.push(c.constructor.name); } } catch (e) {}
              try { let c = el.__vueParentComponent; for (let i = 0; c && i < 3; i++, c = c.parent) { const t = c.type || {}; if (t.__file && !file) file = t.__file; const nm = t.__name || t.name; if (nm && names.length < 3) names.push(nm); } } catch (e) {}
              try {
                const k = Object.keys(el).find(k => k.startsWith('__reactFiber$'));
                for (let f = k && el[k], i = 0; f && i < 40; f = f.return, i++) {
                  if (f._debugSource && !file) file = f._debugSource.fileName + ':' + f._debugSource.lineNumber;
                  if (typeof f.type === 'function' && f.type.name && names.length < 3 && !names.includes(f.type.name)) names.push(f.type.name);
                }
              } catch (e) {}
              try { for (let n = el; n && !file; n = n.parentElement) if (n.__svelte_meta && n.__svelte_meta.loc) file = n.__svelte_meta.loc.file + ':' + n.__svelte_meta.loc.line; } catch (e) {}
              // a part the image added (a copy, a baked sketch): its change, and its HTML as it is now (the user's words in it)
              const m = el.closest('[data-cz-made]') || el.closest('[data-cz-pending=add]');
              const made = m ? (m.dataset.czMade ? { key: m.dataset.czMade } : { rid: +(m.dataset.czRid || 0) }) : undefined;
              let at = null, own = false;
              try { const a = el.closest('[data-cz-src]'); if (a) { at = a.getAttribute('data-cz-src'); own = a === el; } } catch (e) {}
              return comps.length || names.length || file || made || at || origWords.has(el) ? { comps, names, file, made, at: at || undefined, own: own || undefined, words0: origWords.has(el) ? origWords.get(el) : undefined } : undefined;
            }
          };
          const start = () => {
            addEventListener('click', onClick, true);
            new MutationObserver(ms => { if (ms.some(m => !(m.target instanceof Element && m.target.closest('#__cz_app,#__cz_layer')))) { try { sync(); } catch (e) {} soon(); } }).observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['class', 'style'] });
            addEventListener('scroll', soon, true); addEventListener('resize', soon);
            setInterval(tick, 700);
            tick();
          };
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();
        })();
        """;
}
