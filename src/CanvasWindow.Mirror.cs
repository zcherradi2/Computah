using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Assist;

/// The app canvas on an image of the project (CanvasMirror): a git worktree of its repository, every element marked by
/// where it is in the source, served by the project's own dev server. What the user does is written into the image's
/// source at the marked place (shown by the dev server at once); what can't be said for certain goes to the helper or
/// the agent, who edit the image too. Commit merges the image's difference into the repository (git's 3-way merge);
/// Restore takes it back out and the changes are pending in the image again.
public sealed partial class CanvasWindow
{
    CanvasMirror? mirror;
    string mirrorState = "";   // "", "starting", "on", "off" (the canvas shows the dev server itself, as before)
    string? mirrorWhy;
    bool noPrototype;          // it's off because no prototype runs the project (the page offers to ask the agent again)
    (string why, CanvasPrototype? made)? agentWayOffer;   // the start failed: what the "another way" button gives the agent
    (string why, CanvasPrototype? made)? agentWay;        // the user pressed it: the next start asks the agent
    bool mirrorBusy;           // a commit or restore writing the repository: not something to follow into the image
    /// The canvas works on an image of the project when it's in a git repository (COMPUTAH_APP_MIRROR=0: never).
    public static bool MirrorEnabled = Environment.GetEnvironmentVariable("COMPUTAH_APP_MIRROR") != "0";
    internal static string MirrorHome => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "canvas-images");

    string AppOrigin => mirror?.Url ?? Ref.Url!;
    // an address of the app, on the image's server
    string Served(string url)
    {
        if (mirror?.Url is not { } m) return url;
        try { var u = new Uri(url); var b = new Uri(m); return SameOrigin(url, m) ? url : new UriBuilder(u) { Scheme = b.Scheme, Host = b.Host, Port = b.Port }.Uri.ToString(); }
        catch { return url; }
    }

    /// Before the first page: the image is made (or found) and its server started. True while that's going on.
    bool MirrorFirst()
    {
        if (!MirrorEnabled || mirrorState is "on" or "off") return false;
        if (mirrorState == "starting") return true;
        // a new project (an empty folder): a prototype to start from, in a repository of its own
        if (AppRoot.Length > 0 && CanvasMirror.IsNew(AppRoot))
            try { CanvasMirror.Starter(AppRoot, Ref.Title); Paths.Log("app canvas: a prototype made in " + AppRoot); }
            catch (Exception ex) { Paths.Log("app canvas prototype: " + ex.Message); }
        // not a repository: the canvas shows the dev server itself at once (no image to prepare)
        if (AppRoot.Length == 0 || !Directory.Exists(AppRoot) || CanvasMirror.RepoOf(AppRoot) == null)
        { mirrorState = "off"; mirrorWhy = "the project isn't a git repository"; return false; }
        mirrorState = "starting";
        if (web.CoreWebView2 != null)
        {
            downShown = true;
            web.CoreWebView2.NavigateToString("<!doctype html><html><head><meta charset=\"utf-8\"><style>body{margin:0;display:grid;place-items:center;height:100vh;background:#1C1D24;color:#E5E7EB;font:15px Segoe UI,sans-serif}div{max-width:560px;padding:24px;line-height:1.5}#st{margin-top:14px;color:#5CE1FF;font-size:13px;min-height:2.6em}small{color:#9CA3AF;font-size:12px}@keyframes p{50%{opacity:.35}}b{animation:p 1.6s infinite}</style></head><body><div><b>Preparing the canvas…</b><br>A working copy of the project with its own server: your changes go there first, and into the project when you commit.<div id=\"st\">" + System.Net.WebUtility.HtmlEncode(serverSteps.LastOrDefault().text ?? "Starting") + "</div><small>The Server tab above shows every step and the dev server's own output.</small></div></body></html>");
        }
        _ = StartMirror();
        return true;
    }

    async Task StartMirror()
    {
        try
        {
            var root = AppRoot; var id = Ref.Id;
            if (root.Length == 0 || !Directory.Exists(root)) throw new InvalidOperationException("no project folder");
            if (CanvasMirror.RepoOf(root) == null) throw new InvalidOperationException("the project isn't a git repository");
            agentWayOffer = null; firstBuildFailed = null;   // (a failure of this start, not an earlier one's)
            ServerStep("Opening " + root);
            var m = await Task.Run(() => CanvasMirror.Open(root, id, MirrorHome, ServerStep));
            serverOf = m;
            // no prototype fits it: the user's agent writes one, Computah tries it and keeps it
            // the user asked their agent for another way to run it (after a start that failed)
            if (agentWay is { } asked)
            {
                agentWay = null;
                m.Stop();
                var fix = asked.made is { BuiltIn: false } ? asked.made : null;
                m.Prototype = null;
                // one the user's agents made for this kind of project, not tried here yet: tried first (no agent turn)
                if (fix == null && CanvasPrototype.Mine().FirstOrDefault(p => p.Fits(m.AppDir) && !p.TriedOn.Contains(CanvasPrototype.KeyOf(m.App))) is { } saved)
                    m.Prototype = saved;
                else if (!await MakePrototype(m, fix, asked.why)) throw new NoPrototypeException(prototypeWhy);
            }
            if (!await EnsurePrototype(m)) throw new NoPrototypeException(prototypeWhy);
            try { await m.Serve(step: ServerStep); }
            catch (Exception ex) when (m.Prototype is { } made && ex is not NoPrototypeException && ex is not OperationCanceledException && !closedFlag)
            {
                // it didn't start (a compile error, packages not installed, or a way of running it that's wrong for it):
                // said as it is; the page offers the agent to find another way (never a turn the user didn't ask for)
                agentWayOffer = ((made.BuiltIn ? $"{made.Name}: " : "") + ex.Message + "\n" + TailOf(m.ServerLog, 1800), made);
                firstBuildFailed = made.IsWindow ? m.StoppedWhy : null;
                throw;
            }
            mirror = m; mirrorState = "on";
            if (m.Clashed.Count > 0) { clashes = m.Clashed.ToList(); AppSay("While the canvas was closed you changed " + string.Join(", ", m.Clashed.Select(Path.GetFileName)) + " on lines the canvas also changed: Merge them (in the bar) brings yours in.", 10000); }
            // the image's pages, never from the browser's cache (a server may cache its scripts and styles)
            await Dispatcher.InvokeAsync(async () => { try { await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.enable", "{}"); await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.setCacheDisabled", "{\"cacheDisabled\":true}"); } catch { } }).Task.Unwrap();
            Paths.Log($"app canvas image: {m.Dir} on {m.Url}");
            if (!m.LiveReload) await Dispatcher.InvokeAsync(() => WatchImage(m));
            await Dispatcher.InvokeAsync(async () => { StartSurface(m); try { if (web.CoreWebView2 != null) await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(HoldJs); } catch { } }).Task.Unwrap();
        }
        catch (Exception ex) { mirrorState = "off"; mirrorWhy = ex.Message; if (ex is NoPrototypeException or OperationCanceledException) agentWayOffer = null; noPrototype = ex is NoPrototypeException; Paths.Log("app canvas image: " + ex.Message); ServerStep("Failed: " + ex.Message, failed: true); }
        if (mirrorState == "on") { noPrototype = false; ServerStep("Ready", ok: true); }
        await Dispatcher.InvokeAsync(() =>
        {
            if (closedFlag) { mirror?.Stop(); serverOf?.Stop(); return; }
            downShown = false;
            NavigateApp();
            if (mirrorState == "off" && agentWayOffer != null && Ref.Url?.StartsWith(CanvasBoard.ProjectUrl) != true)
                AppSay("Its dev server didn't start (" + mirrorWhy + "). The Server tab has its output; right-click the canvas to let your agent find another way to run it.", 12000);
            else if (mirrorState == "off" && !noPrototype) AppSay("The canvas shows your dev server directly (" + mirrorWhy + "): changes stay on the canvas until you commit.", 9000);
        });
    }

    // ---------- a server without live reload: the page follows the image's files by itself ----------
    // (static pages, Flask, Django, PHP, ASP.NET: their server doesn't tell the page that a file changed; a stylesheet
    // is swapped in place, the old one kept until the new one has loaded; anything else, the page again once the
    // server answers, as a live-reload server would)
    FileSystemWatcher? imageWatch;
    System.Threading.Timer? imageDebounce;
    bool imageCss, imageOther, imageCode;
    readonly HashSet<string> imagePaths = new(StringComparer.OrdinalIgnoreCase);   // the files changed since the page last followed

    void WatchImage(CanvasMirror m)
    {
        try
        {
            imageWatch?.Dispose();
            imageWatch = new FileSystemWatcher(m.AppDir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            void On(string path)
            {
                var rel = path.Replace('\\', '/');
                // a tool's own output (an agent's prototype for a compiled UI: Flutter's build/): never a change of the source
                if (m.Prototype is { BuiltIn: false, Watch.Count: > 0 } && System.Text.RegularExpressions.Regex.IsMatch(rel, @"/(build|dist|target|out)/")) return;
                if (System.Text.RegularExpressions.Regex.IsMatch(rel, @"/(node_modules|\.git|__pycache__|bin|obj|\.vs|\.idea|\.dart_tool|\.angular|\.next|\.nuxt|\.svelte-kit|\.gradle)/") || rel.EndsWith(".log") || rel.EndsWith("~")) return;
                var ext = Path.GetExtension(path).ToLowerInvariant();
                // Computah's own write: the page shows it already (patched), or Computah reloads it itself; but an app that
                // shows a change only once rebuilt (a desktop window, Flutter) gets its rebuild for it too
                var rebuilds = m.Prototype is { Rebuild: { } rb } && rb != "reload" && m.Prototype.Watch.Any(w => string.Equals(w.StartsWith('.') ? w : "." + w, ext, StringComparison.OrdinalIgnoreCase));
                var followed = m.Followed.TryGetValue(Path.GetFullPath(path), out var fat) && DateTime.UtcNow - fat < TimeSpan.FromSeconds(3);
                if (!rebuilds && !followed && m.Wrote.TryGetValue(Path.GetFullPath(path), out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(2)) return;
                if (ext is ".css") imageCss = true;
                // what the project's prototype says needs its rebuild (Flutter's .dart)
                else if (m.Prototype?.Watch.Any(w => string.Equals(w.StartsWith('.') ? w : "." + w, ext, StringComparison.OrdinalIgnoreCase)) == true) { imageOther = true; imageCode = true; }
                else if (ext is ".html" or ".htm" or ".jinja" or ".j2" or ".jinja2" or ".php" or ".py" or ".cshtml" or ".razor" or ".cs" or ".js" or ".mjs" or ".ts" or ".json" or ".hbs" or ".njk" or ".erb" or ".svg" or ".png" or ".jpg" or ".webp") { imageOther = true; if (ext is ".py" or ".cs") imageCode = true; }
                else return;
                lock (imagePaths) imagePaths.Add(path);
                imageDebounce?.Dispose();
                // (an app that restarts to show a change: once the user pauses, not for each edit)
                var pause = m.Prototype is { Rebuild: "restart" } ? 1500 : 250;
                imageDebounce = new System.Threading.Timer(_ => Dispatcher.BeginInvoke(ImageChanged), null, pause, System.Threading.Timeout.Infinite);
            }
            imageWatch.Changed += (_, e) => On(e.FullPath); imageWatch.Created += (_, e) => On(e.FullPath);
            imageWatch.Renamed += (_, e) => On(e.FullPath); imageWatch.Deleted += (_, e) => On(e.FullPath);
            imageWatch.EnableRaisingEvents = true;
            Closed += (_, _) => { imageWatch?.Dispose(); imageDebounce?.Dispose(); };
        }
        catch (Exception ex) { Paths.Log("app canvas image watch: " + ex.Message); }
    }

    async void ImageChanged()
    {
        if (closedFlag || mirror == null) return;
        if (inFlight) return;   // (the agent is working: once, when it's done)
        if (mirrorBusy) { imageDebounce?.Dispose(); imageDebounce = new System.Threading.Timer(_ => Dispatcher.BeginInvoke(ImageChanged), null, 1000, System.Threading.Timeout.Infinite); return; }
        var other = imageOther; var css = imageCss; var code = imageCode; imageOther = imageCss = imageCode = false;
        List<string> paths; lock (imagePaths) { paths = imagePaths.ToList(); imagePaths.Clear(); }
        // every change already on the page (the surface showed it exactly): the page isn't loaded again (it keeps its
        // state); the changes stay on it until it is
        if (other && !code && paths.Count > 0 && SurfaceCovers(paths)) other = false;
        if (other)
        {
            // its server may be restarting (Flask, Django and dotnet watch do after a code change): the page when it answers
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            // the prototype's own rebuild (keys typed into its server, a restart): then its build's end, then the page
            if (code && mirror.Prototype?.Rebuild is { } how && how != "reload")
            {
                var from = new FileInfo(mirror.ServerLog) is { Exists: true } fi ? fi.Length : 0;
                await mirror.Rebuild();
                for (var i = 0; i < 120 && !closedFlag && how.StartsWith("keys:"); i++)
                {
                    await Task.Delay(250);
                    if (i >= 4 && new FileInfo(mirror.ServerLog).Length > from && BuildDone(mirror, from)) break;
                }
                code = false;
            }
            // its code changed: the server restarts (Flask, Django, dotnet watch), and until it goes down the old one still
            // answers with the old code: first its going down (a few seconds at most), then its answer
            if (code)
                for (var i = 0; i < 16 && !closedFlag; i++)
                {
                    try { await http.GetAsync(mirror.Url); } catch { break; }
                    await Task.Delay(250);
                }
            for (var i = 0; i < 80 && !closedFlag; i++)
            {
                try { var r = await http.GetAsync(mirror.Url); if ((int)r.StatusCode < 500) break; } catch { }
                await Task.Delay(250);
            }
            if (!closedFlag && ready) NavigateApp();
            return;
        }
        if (css)
            Run("document.querySelectorAll('link[rel=stylesheet]').forEach(l => { let u; try { u = new URL(l.href); } catch { return; } if (u.origin !== location.origin) return; " +
                "u.searchParams.set('cz', Date.now()); const n = l.cloneNode(); n.href = u.href; n.onload = n.onerror = () => l.remove(); l.after(n); })");
    }

    // ---------- the user's actions: written into the image's source, where the part is ----------

    static bool Jsx(string rel) => Path.GetExtension(rel).ToLowerInvariant() is ".tsx" or ".jsx";

    /// One action as an exact edit of the image's file (null: it can't be said for certain).
    internal static (string rel, string before, string after)? MirrorEdit(CanvasMirror m, JsonObject it)
    {
        var at = Str(it["loc"]?["src"]?["at"]);
        var own = it["loc"]?["src"]?["own"] is JsonValue ov && ov.TryGetValue<bool>(out var o) && o;
        var kind = Str(it["kind"]);
        if (kind == "add") { at = Str(it["like"]?["src"]?["at"]); own = it["like"]?["src"]?["own"] is JsonValue lv && lv.TryGetValue<bool>(out var lo) && lo; }
        // words the code gives the part (a prop, a data field): where that string is, if it's there once
        if (kind == "text" && it["br"] == null && Str(it["from"]) is { } lf && Str(it["to"]) is { } lt && (at == null || !own || m.Read(CanvasMirror.FileOf(at)) is { } ft && CanvasMirror.Find(CanvasMirror.FileOf(at), ft, at) is { } fe && CanvasMirror.SetText(ft, fe, lf, lt) == null))
            if (m.SetLiteral(lf.Trim(), lt.Trim()) is { } lit) return lit;
        if (at == null || !own) return null;
        var rel = CanvasMirror.FileOf(at);
        var t = m.Read(rel);
        if (t == null || CanvasMirror.Find(rel, t, at) is not { } e) return null;
        string? next = null;
        if (CanvasMirror.IsXaml(rel))
        {
            switch (kind)
            {
                case "attr": return null;   // (a page's attribute isn't a XAML property)
                case "style" when it["all"] == null && Str(it["prop"]) is { Length: > 0 } xp:
                    if (CanvasMirror.XamlStyle(xp, Str(it["value"]) ?? "") is not { } xs || !CanvasMirror.XamlTakes(e.Name, xs.name)) return null;
                    next = CanvasMirror.SetAttr(t, e, xs.name, xs.value, false);
                    return (next == null || next == t) ? null : (rel, t, CanvasMirror.Marked(rel, next));
                case "style": return null;
                case "move" when (it["offset"] != null || it["where"]?["abs"] != null): return null;   // (dropped in free space: the layout's to say)
                // a copy, or a move, only among a panel's children (into a control that holds one child it doesn't build:
                // the agent rearranges it)
                case "add" when !CanvasMirror.XamlPanels.Contains(CanvasMirror.ParentTag(t, e.Start) ?? ""): return null;
                case "move" when (Str(it["where"]?["ref"]?["src"]?["at"]) is { } refAt2 && (CanvasMirror.Find(rel, t, refAt2) is not { } re2 || !CanvasMirror.XamlPanels.Contains(CanvasMirror.ParentTag(t, re2.Start) ?? ""))): return null;
                case "move" when (it["where"]?["ref"] == null && Str(it["where"]?["parent"]?["src"]?["at"]) is { } into && (CanvasMirror.Find(rel, t, into) is not { } pe || !CanvasMirror.XamlPanels.Contains(pe.Name))): return null;
                // a part the app's code names: taken out, the code doesn't build (the agent takes it out of both)
                case "remove" when m.NameInCode(t, e) != null: return null;
            }
        }
        switch (kind)
        {
            case "text" when it["br"] == null:
                string? from = Str(it["from"]), to = Str(it["to"]);
                if (Str(it["fromRun"]) is { } fr && Str(it["toRun"]) is { } tr && fr.Trim().Length > 0) { from = fr.Trim(); to = tr.Trim(); }
                if (from != null && to != null) next = CanvasMirror.SetText(t, e, from, to);
                break;
            case "attr" when Str(it["attr"]) is { Length: > 0 } an:
                next = CanvasMirror.SetAttr(t, e, an, Str(it["to"]) ?? "", Jsx(rel));
                break;
            case "style" when it["all"] == null && Str(it["prop"]) is { Length: > 0 } prop:
                next = CanvasMirror.SetStyle(t, e, prop, Str(it["value"]) ?? "", Jsx(rel));
                break;
            case "remove":
                next = CanvasMirror.Remove(t, e);
                break;
            case "add" when it["like"] != null:
                next = CanvasMirror.Duplicate(t, e);
                break;
            case "move":
            {
                var w = it["where"];
                if (it["offset"] is JsonObject off && off["dx"] is JsonValue dxv && off["dy"] is JsonValue dyv)
                {
                    // dropped where the layout has no place: it stays where it is in the source, offset by exactly what the
                    // user dragged (it keeps its container: a sticky header, a card); "translate" adds to what it has
                    var dx = double.Parse(dxv.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture); var dy = double.Parse(dyv.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
                    next = CanvasMirror.SetStyle(t, e, "translate", $"{Math.Round(dx)}px {Math.Round(dy)}px", Jsx(rel));
                }
                else if (w?["abs"] is JsonObject abs)
                {
                    next = CanvasMirror.SetStyle(t, e, "left", abs["left"] + "px", Jsx(rel));
                    if (next != null) { var e2 = CanvasMirror.Find(rel, next, at)!; next = CanvasMirror.SetStyle(next, e2, "top", abs["top"] + "px", Jsx(rel)); }
                }
                else if (InPlace(it)) break;
                else if (w?["pin"] == null && Str(w?["ref"]?["src"]?["at"]) is { } refAt)
                    next = CanvasMirror.MoveTo(rel, t, e, refAt, w?["after"] is JsonValue av && av.TryGetValue<bool>(out var aft) && aft, false);
                else if (w?["pin"] == null && Str(w?["parent"]?["src"]?["at"]) is { } parAt)
                    next = CanvasMirror.MoveTo(rel, t, e, parAt, false, true);
                break;
            }
        }
        if (next == null || next == t) return null;
        return (rel, t, CanvasMirror.Marked(rel, next));
    }

    /// The user's actions (after the short pause): each written into the image at once, or (what can't be said for
    /// certain) given to the agent to make in the image.
    async void FlushMirror() => await FlushMirrorAsync();

    // the canvas closing with actions not written yet: written first, while its page can still count and show them
    bool closeFlushed;
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closeFlushed || !App || mirror == null || queue.Count == 0) return;
        e.Cancel = true; closeFlushed = true;
        sendTimer?.Stop();
        Dispatcher.BeginInvoke(async () => { try { await FlushMirrorAsync(); } catch (Exception ex) { Paths.Log("app canvas close flush: " + ex.Message); } Close(); });
    }

    async Task FlushMirrorAsync()
    {
        var items = queue.ToList(); queue.Clear();
        var shown = new List<int>(); var toAgent = new List<JsonObject>(); var its = new List<JsonObject>(); var reshape = false;
        var rids = new Dictionary<JsonObject, int>();
        foreach (var raw in items)
        {
            var it = (JsonObject)raw.DeepClone();
            if (Rid(raw) is int r) rids[it] = r;
            // dropped in free space: how far from where it was (its ghost), so the source offsets it exactly
            if (Str(it["kind"]) == "move" && it["where"]?["pin"] is JsonObject pin0 && pin0["fx"] != null && pin0["fy"] != null)
                // where it was, measured at the drop (before its ghost was hidden): the offset is exactly the drag
                it["offset"] = new JsonObject { ["dx"] = Num(pin0["px"]) - Num(pin0["fx"]), ["dy"] = Num(pin0["py"]) - Num(pin0["fy"]) };
            else if (Str(it["kind"]) == "move" && it["where"]?["pin"] is JsonObject pin && Str(it["loc"]?["src"]?["at"]) is { } pat)
            {
                try
                {
                    var raw2 = await Eval($"(() => {{ const g = [...document.querySelectorAll('[{CanvasMirror.Attr}=\"' + {J(pat)} + '\"]')].find(n => n.dataset.czGone || n.classList.contains('__cz_gone') || n.classList.contains('__cz_ghost')); if (!g) return null; const r = g.getBoundingClientRect(); return JSON.stringify([r.left + scrollX, r.top + scrollY]); }})()");
                    if (JsonSerializer.Deserialize<string?>(raw2 ?? "null") is { } xy && JsonSerializer.Deserialize<double[]>(xy) is { Length: 2 } g0)
                        it["offset"] = new JsonObject { ["dx"] = pin["px"]!.GetValue<double>() - g0[0], ["dy"] = pin["py"]!.GetValue<double>() - g0[1] };
                }
                catch (Exception ex) { Paths.Log("app canvas image move: " + ex.Message); }
            }
            its.Add(it);
        }
        if (mirror == null) return;
        var closing = closedFlag;   // (the canvas closing: what the user did last is still written; its page is gone)
        // how many of each part the page has now: a part its template makes several times (a loop's items) can't be
        // copied, moved, removed or restyled by its template's line (every copy would): that's the agent's
        var counts = closing ? new Dictionary<string, int>() : await LiveCounts(its.Select(MarkOf).Concat(its.Select(PlaceMarkOf)).OfType<string>().Distinct().ToList());
        var catchUp = new List<(int rid, string kind, string mark, int before)>();
        var inPlace = new List<int>();
        LoadStage();
        foreach (var it in its)
        {
            if (Str(it["kind"]) is "move" or "remove" or "add") reshape = true;
            var kind = Str(it["kind"]) ?? "";
            var mk = MarkOf(it);
            if (mk != null && counts.GetValueOrDefault(mk) > 1 && kind is "add" or "remove" or "move" or "style") { it["repeated"] = counts[mk]; toAgent.Add(it); continue; }
            // put beside (or into) a part a loop makes: beside its template's line is inside the loop (one for each item
            // on the page: it doubles); outside the loop is the agent's to find
            if (kind == "move" && PlaceMarkOf(it) is { } pm && counts.GetValueOrDefault(pm) > 1) { it["placeRepeated"] = counts[pm]; toAgent.Add(it); continue; }
            (string rel, string before, string after)? ed = null;
            try { ed = MirrorEdit(mirror!, it); } catch (Exception ex) { Paths.Log("app canvas image edit: " + ex.Message); }
            if (ed is not { } w) { toAgent.Add(it); continue; }
            // its preview: a copy or a move stays until the page shows it from the source (a rebuild can take seconds);
            // the rest (words, looks, a removal) the page keeps as the patch made it
            if (rids.TryGetValue(it, out var rid0))
            {
                if (kind is "add" or "move" && it["offset"] == null && mk != null) catchUp.Add((rid0, kind, mk, counts.GetValueOrDefault(mk)));
                else if (kind == "move" && it["offset"] != null) inPlace.Add(rid0);
                else shown.Add(rid0);
            }
            mirror!.Write(w.rel, w.after);
            OwnWriteInTurn(w.rel, w.before, w.after);
            if (PagePatch(it) is { } pp) Run(pp);   // the page shows what the source now says, whatever its server does
            // a removal on a page no framework draws again (a server without live reload): taken out of the page too,
            // as the source now has it (on a framework's page its own render does that, and its nodes aren't ours to take)
            if (kind == "remove" && mirror is { LiveReload: false } && mk != null)
                Run($"document.querySelectorAll({J($"[{CanvasMirror.Attr}=\"{mk}\"]")}).forEach(n => n.remove())");
            var key = KeyOf(it);
            var had = appStage.Changes.FirstOrDefault(c => c.Key == key && c.Writes is { Count: 1 } hw && hw[0].Path == w.rel && hw[0].After == w.before);
            if (had != null)
            {
                // the same part changed again: one change, from what the image had to the newest
                if (Str(it["kind"]) == "text" && had.Intent?["from"] != null) it["from"] = had.Intent["from"]!.DeepClone();
                had.Intent = it; had.Label = AppLabel(it); had.Writes![0].After = w.after; had.At = DateTime.UtcNow;
                continue;
            }
            var mark = Str((Str(it["kind"]) == "add" ? it["like"] : it["loc"])?["src"]?["at"]);
            appStage.Changes.Add(new StageChange
            {
                Id = "m" + DateTime.UtcNow.Ticks.ToString()[^9..] + appStage.Changes.Count, Label = AppLabel(it), Key = key, Intent = it,
                Mark = mark, Previews = mark != null ? new() { new StagePreview { Selector = $"[{CanvasMirror.Attr}=\"{mark}\"]" } } : new(),
                Writes = new() { new StageFileState { Path = w.rel, Before = w.before, After = w.after } },
                At = DateTime.UtcNow, Route = RouteNow, Trail = TrailOf(journal, RouteNow),
            });
        }
        SaveStage(); PushStage();
        // dropped in free space: the source keeps it where the layout has it, offset by the drag, and so does the page,
        // at once: the part back in its own place (not the canvas's pinned copy), offset exactly
        if (inPlace.Count > 0)
        {
            Run($"(() => {{ const s = {J(inPlace)}; document.querySelectorAll('[data-cz-pending=move]').forEach(n => {{ const rs = (n.dataset.czRids || n.dataset.czRid || '').split(',').map(Number); if (rs.some(x => s.includes(x))) n.dataset.czInPlace = '1'; }}); __czApi.unpreview(x => s.includes(x), null, true, true, true); }})()");
            foreach (var it in its.Where(i => i["offset"] is JsonObject && Str(i["loc"]?["src"]?["at"]) != null))
                Run($"document.querySelectorAll('[{CanvasMirror.Attr}=\"' + {J(Str(it["loc"]!["src"]!["at"]))} + '\"]').forEach(n => n.style.translate = {J($"{Math.Round(Num(it["offset"]!["dx"]))}px {Math.Round(Num(it["offset"]!["dy"]))}px")})");
        }
        // the canvas's own preview gives way once the dev server shows the source
        // (what the user typed is what the source says now: the preview's state goes, the page keeps its words)
        // (a window's picture shows it only once the app is rebuilt: its preview stays until the page comes again)
        if (shown.Count > 0 && mirror is not { Prototype.IsWindow: true }) _ = Task.Delay(1500).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            if (closedFlag) return;
            Run($"(() => {{ const s = {J(shown)}; document.querySelectorAll('[data-cz-pending]').forEach(n => {{ const rs = (n.dataset.czRids || n.dataset.czRid || '').split(',').map(Number); if (rs.some(x => s.includes(x)) && !/^(add|move)$/.test(n.dataset.czPending)) delete n.__before; }}); __czApi.unpreview(x => s.includes(x), null, true, true, true); }})()");
            // a part dropped in free space: the page shows it where the source now puts it (its offset), at once
            foreach (var it in its.Where(i => i["offset"] is JsonObject && Str(i["loc"]?["src"]?["at"]) != null))
                Run($"document.querySelectorAll('[{CanvasMirror.Attr}=\"' + {J(Str(it["loc"]!["src"]!["at"]))} + '\"]').forEach(n => n.style.translate = {J($"{Math.Round(Num(it["offset"]!["dx"]))}px {Math.Round(Num(it["offset"]!["dy"]))}px")})");
        }));
        // a server that doesn't show source changes by itself: the page again (the layout changed), which shows the source
        // (only a copy or a move it can't show otherwise: words, looks, a removal and a drop in free space it shows already;
        // what went to the agent isn't in the source yet)
        if (catchUp.Count > 0 && mirror is { LiveReload: false }) _ = Task.Delay(400).ContinueWith(_ => Dispatcher.BeginInvoke(() => { if (!closedFlag) NavigateApp(); }));
        if (catchUp.Count > 0) _ = CatchUp(catchUp);
        // the agent works on one turn at a time: what needs it meanwhile waits for its turn's end (then it's flushed again)
        if (toAgent.Count > 0 && inFlight && !closing) { foreach (var it in toAgent) queue.Add(it); toAgent.Clear(); }
        if (toAgent.Count > 0)
        {
            // the agent's: its previews stay while it works, and until the page shows its source
            var agentRids = toAgent.Where(rids.ContainsKey).Select(i => (rid: rids[i], kind: Str(i["kind"]) ?? "", mark: MarkOf(i) ?? "", before: MarkOf(i) is { } m2 ? counts.GetValueOrDefault(m2) : 0)).ToList();
            // watched from now: the page may show the agent's part before its turn has ended (its write rebuilds it)
            var watch = agentRids.Where(a => a.kind is "add" or "move" && a.mark.Length > 0).ToList();
            if (watch.Count > 0) _ = CatchUp(watch, 600_000);
            MirrorAgent(toAgent, () =>
            {
                var keep = watch;
                var rest = agentRids.Except(keep).Select(a => a.rid).ToList();
                if (rest.Count > 0) Run($"(() => {{ const s = {J(rest)}; document.querySelectorAll('[data-cz-pending]').forEach(n => {{ const rs = (n.dataset.czRids || n.dataset.czRid || '').split(',').map(Number); if (rs.some(x => s.includes(x)) && !/^(add|move)$/.test(n.dataset.czPending)) delete n.__before; }}); __czApi.unpreview(x => s.includes(x), null, true, true, true); }})()");
                if (keep.Count > 0) _ = CatchUp(keep);
            });
        }
    }

    static string? MarkOf(JsonObject it) => Str((Str(it["kind"]) == "add" ? it["like"] : it["loc"])?["src"]?["at"]);
    /// Where a move puts it: the part it was dropped beside, or into (its mark; null: dropped in free space).
    static string? PlaceMarkOf(JsonObject it) =>
        Str(it["kind"]) != "move" || it["offset"] != null || it["where"]?["pin"] != null || it["where"]?["abs"] != null ? null
        : Str(it["where"]?["ref"]?["src"]?["at"]) ?? Str(it["where"]?["parent"]?["src"]?["at"]);

    // the page's own elements of each mark (not the canvas's previews, ghosts or what's inside them)
    const string LiveJs = "const live = sel => [...document.querySelectorAll(sel)].filter(n => !n.dataset.czPending && !n.dataset.czGone && !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost') && !n.closest('[data-cz-pending]')).length;";
    async Task<Dictionary<string, int>> LiveCounts(List<string> marks)
    {
        var d = new Dictionary<string, int>();
        if (marks.Count == 0) return d;
        var raw = await Eval($"(() => {{ {LiveJs} return JSON.stringify({J(marks)}.map(m => live('[{CanvasMirror.Attr}=\"' + m + '\"]'))); }})()");
        try
        {
            if (raw != null && JsonSerializer.Deserialize<string>(raw) is { } js && JsonSerializer.Deserialize<int[]>(js) is { } n)
                for (var i = 0; i < marks.Count && i < n.Length; i++) d[marks[i]] = n[i];
        }
        catch { }
        return d;
    }

    /// Copies and moves made in the source: their previews stay until the page shows them by itself (one more of the part
    /// from its server, or the page made again from the source: the preview's nodes gone), 30 s at most. Watched in the
    /// page as it changes (a MutationObserver runs before the next paint): the preview goes in the same frame the
    /// page's own part comes, never both at once, never neither.
    Task CatchUp(List<(int rid, string kind, string mark, int before)> entries, int maxMs = 30_000)
    {
        var e = J(entries.Select(x => new { x.rid, x.kind, sel = $"[{CanvasMirror.Attr}=\"{x.mark}\"]", x.before }));
        Run($"(() => {{ {LiveJs} const E = {e}; " +
            "const has = r => [...document.querySelectorAll('[data-cz-pending],[data-cz-gone]')].some(n => (n.dataset.czRids || n.dataset.czRid || '').split(',').map(Number).includes(r)); " +
            "let mo = null, to = 0; " +
            "const go = xs => { xs.forEach(x => x.done = true); window.__czApi.unpreview(r => xs.some(x => x.rid === r), null, true, true, true); }; " +
            "const check = () => { const now = E.filter(x => !x.done && (!has(x.rid) || x.kind === 'add' && live(x.sel) >= x.before + 1)); if (now.length) go(now); if (E.every(x => x.done)) { mo && mo.disconnect(); clearTimeout(to); } }; " +
            "mo = new MutationObserver(check); mo.observe(document.documentElement, { childList: true, subtree: true }); " +
            $"to = setTimeout(() => {{ mo.disconnect(); go(E.filter(x => !x.done)); }}, {maxMs}); " +
            "check(); })()");
        return Task.CompletedTask;
    }

    /// The same edit made on the page, at the marked part (what its source now makes): the page shows it at once on any
    /// server (one that reloads or replaces it shows the same). Null: a change of the page's shape (a reload shows it).
    static double Num(JsonNode? n) => n == null ? 0 : double.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
    internal static string? PagePatch(JsonObject it)
    {
        var at = Str(it["loc"]?["src"]?["at"]);
        if (at == null) return null;
        var sel = $"[{CanvasMirror.Attr}=\"{at}\"]";
        var each = $"document.querySelectorAll({J(sel)}).forEach(n => {{ BODY }})";
        switch (Str(it["kind"]))
        {
            case "text" when it["br"] == null:
                string? from = Str(it["from"]), to = Str(it["to"]);
                if (Str(it["fromRun"]) is { } fr && Str(it["toRun"]) is { } tr && fr.Trim().Length > 0) { from = fr.Trim(); to = tr.Trim(); }
                if (from == null || to == null) return null;
                // its own words (a text node saying them), not a child's
                return each.Replace("BODY", $"if (n.textContent.includes({J(to)}) && !n.textContent.includes({J(from)})) return; for (const t of n.childNodes) if (t.nodeType === 3 && t.textContent.includes({J(from)})) {{ t.textContent = t.textContent.replace({J(from)}, {J(to)}); return; }} if (n.children.length === 0) n.textContent = {J(to)};");
            case "attr" when Str(it["attr"]) is { Length: > 0 } an:
                return each.Replace("BODY", $"n.setAttribute({J(an)}, {J(Str(it["to"]) ?? "")});");
            case "style" when it["all"] == null && Str(it["prop"]) is { Length: > 0 } prop:
            {
                var v = Str(it["value"]) ?? "";
                var imp = System.Text.RegularExpressions.Regex.IsMatch(v, @"\s*!important\s*$");
                if (imp) v = System.Text.RegularExpressions.Regex.Replace(v, @"\s*!important\s*$", "");
                return each.Replace("BODY", $"n.style.setProperty({J(prop)}, {J(v)}, {J(imp ? "important" : "")});");
            }
            case "move" when it["offset"] is JsonObject off:
                return each.Replace("BODY", $"n.style.translate = {J($"{Math.Round(Num(off["dx"]))}px {Math.Round(Num(off["dy"]))}px")};");
        }
        return null;
    }

    // ---------- the agent (or the helper's parent) works in the image ----------

    string MirrorHead() =>
        $"[Computah] App canvas \"{Ref.Title}\": the canvas shows an IMAGE of the project, a git worktree at {mirror!.AppDir}, served by its own dev server. " +
        $"Edit only the image's files (under {mirror.Dir}), never the project folder {AppRoot}: Computah merges the image into the project when the user commits. " +
        $"The elements of its templates carry {CanvasMirror.Attr}=\"file:n\" marks (where each is): leave them as they are (an element you copy: drop its mark). " +
        "Make the smallest edit, in the project's own conventions; the dev server shows it at once. " +
        "Where the user put a part on the canvas (they dragged it there) is where it goes: \"stick it here\", \"keep it there\" mean that place, exactly; never argue them out of it.\n" +
        "A change of LOOK (colour, size, spacing, hiding…): show it on the canvas FIRST: the canvas-style tag is the very first thing you do, before any other words, thinking aloud, search, read or edit (it shows at once; the dev server takes a while to rebuild). " +
        $"With the {BuiltinSession.CanvasToolName} tool, send it through the tool: its result tells you if a selector matches nothing on the page, so you fix it before editing the source. " +
        $"Write the tag canvas-style with canvas=\"{Ref.Id}\" and, as its body, real CSS rules for the page as it is now, whose selectors pick exactly the parts meant (a part the user pointed at: its [{CanvasMirror.Attr}=\"…\"] mark, or its id/classes). " +
        "Then make the change in the source so the page gives EXACTLY that look: the canvas keeps your look until the rebuilt page gives the same, and tells you if it doesn't " +
        "(mind scoped styles: an Angular or Vue component's styles reach only its own template; put the rule in the stylesheet of the component whose template has the element, or a global one).\n" +
        (appStage.Changes.Count > 0 ? "Already in the image (not in the project yet), each with what it changed:\n" + string.Join("\n", appStage.Changes.Select(c => "- " + c.Label + EditsOf(c))) + "\n" +
            "To take a look back that you showed with canvas-style, send it empty: the canvas's looks go.\n" : "");

    // a change's edits in a line or two: the file and the lines as they are now (marks taken out)
    static string EditsOf(StageChange c)
    {
        if (c.Writes == null || c.Writes.Count == 0) return "";
        var parts = new List<string>();
        foreach (var w in c.Writes.Take(3))
        {
            var a = CanvasMirror.Unmarked(w.Before ?? "").Split('\n'); var b = CanvasMirror.Unmarked(w.After ?? "").Split('\n');
            var changed = b.Where(l => !a.Contains(l)).Select(l => l.Trim()).Where(l => l.Length > 0).Take(2).Select(l => l.Length > 160 ? l[..160] + "…" : l);
            var gone = a.Where(l => !b.Contains(l)).Select(l => l.Trim()).Where(l => l.Length > 0).Take(1).Select(l => l.Length > 120 ? l[..120] + "…" : l);
            parts.Add(Path.GetFileName(w.Path) + ": " + string.Join(" | ", changed.Select(x => "now " + x).Concat(changed.Any() ? Array.Empty<string>() : gone.Select(x => "removed " + x))));
        }
        return " (" + string.Join("; ", parts) + ")";
    }

    // the image's text files the agent may write (its app folder's sources and styles)
    Dictionary<string, string?> MirrorSnapshot() => MirrorSnapshot(mirror!);
    static Dictionary<string, string?> MirrorSnapshot(CanvasMirror mirror)
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var appRel = Path.GetRelativePath(mirror.Repo, mirror.App).Replace('\\', '/');
        var all = CanvasMirror.Git(mirror.Dir, "ls-files -z --cached --others --exclude-standard").output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rel in all)
        {
            if (appRel != "." && !rel.StartsWith(appRel + "/", StringComparison.OrdinalIgnoreCase) && rel.Contains('/')) continue;
            if (!TextExt.Contains(Path.GetExtension(rel)) || rel.EndsWith("package-lock.json", StringComparison.OrdinalIgnoreCase) || CanvasMirror.BuildOutput(rel)) continue;
            d[rel] = mirror.Read(rel);
        }
        return d;
    }
    List<StageFileState> MirrorWrites(Dictionary<string, string?> before) => MirrorWrites(mirror!, before);
    static List<StageFileState> MirrorWrites(CanvasMirror mirror, Dictionary<string, string?> before)
    {
        var after = MirrorSnapshot(mirror);
        var res = new List<StageFileState>();
        foreach (var rel in before.Keys.Union(after.Keys))
        {
            var b = before.GetValueOrDefault(rel); var a = after.GetValueOrDefault(rel);
            if (b == a) continue;
            if (a != null && mirror.MarkableFiles().Contains(rel)) { mirror.Mark(rel); a = mirror.Read(rel); }
            res.Add(new StageFileState { Path = rel, Before = b, After = a ?? "", Deleted = a == null ? true : null });
        }
        return res;
    }

    /// What the user did that can't be written for certain: the agent makes it in the image (one turn).
    void MirrorAgent(List<JsonObject> its, Action? done = null)
    {
        if (ChatSend == null) { AppSay("This change needs the agent, and none is connected to the canvas.", 6000); return; }
        var sb = new System.Text.StringBuilder(MirrorHead());
        sb.Append("The user changed the app on the canvas by hand; make the same in the image's source:\n");
        int k = 0;
        foreach (var it in its)
        {
            var at = Str((Str(it["kind"]) == "add" ? it["like"] : it["loc"])?["src"]?["at"]);
            sb.Append(++k).Append(". ").Append(Line(it, ""));
            if (it["repeated"] is JsonValue rv) sb.Append($" The page shows this part {rv} times: its template makes one for each item (a loop), so the change is for this one item only: change the data it comes from, or this item alone, never the line every item shares.");
            if (it["placeRepeated"] is JsonValue pv) sb.Append($" Where it goes, the page shows that part {pv} times: a loop makes it for each item. Put this part outside that loop (right before the loop for a place before its first item, right after the loop's end for one after its last), never inside the loop's template, or it shows once for each item.");
            sb.Append(at != null ? $" It is the element marked {CanvasMirror.Attr}=\"{at}\" in {Path.Combine(mirror!.Dir, CanvasMirror.FileOf(at).Replace('/', '\\'))}." : Hints(it["loc"]) is { Length: > 0 } h ? " In the app it is" + h + "." : "");
            sb.Append(" On ").Append(RouteNow).Append(".\n");
        }
        sb.Append("Reply in one short sentence.");
        var label = its.Count == 1 ? AppLabel(its[0]) : its.Count + " changes";
        MirrorTurn(sb.ToString(), label, its.Count == 1 ? its[0] : null, done == null ? null : _ => done(), small: true);
    }

    // the files as the agent's turn found them: the user's own writes meanwhile are added to it (they aren't the agent's)
    Dictionary<string, string?>? turnBefore;
    Dictionary<string, string?>? ownAtEnd;   // the user's writes while a turn's end is read: the file as it was before them
    void OwnWriteInTurn(string rel, string? before, string? after)
    {
        if (ownAtEnd != null) { ownAtEnd.TryAdd(rel, before); return; }
        if (ownDuringSnapshot != null) { ownDuringSnapshot.Add(rel); return; }
        if (!inFlight || turnBefore == null) return;
        var had = turnBefore.GetValueOrDefault(rel);
        turnBefore[rel] = had == before ? after : had != null && before != null && after != null ? CanvasMirror.Replay(had, before, after) ?? had : had;
    }

    /// One agent turn on the image: what it writes there becomes one change (↶, committed with the rest).
    // the agent's turns on the image, one at a time (a chat request while one is out waits for it)
    readonly System.Threading.SemaphoreSlim turnGate = new(1, 1);
    List<string>? ownDuringSnapshot;   // the user's own writes while the turn's start is read (read again once it's done)

    // the canvas's requests as a branch of its session (CanvasBranch): made on the first simple request; it merges when
    // the canvas commits or closes
    CanvasBranch? branch;
    bool branchTried;
    /// The session this canvas belongs to (its id and title): set where the session's canvases are opened.
    internal string? SessionId; internal string SessionTitle = "";

    async void MirrorTurn(string prompt, string label, JsonObject? intent, Action<string>? replied, string? mark = null, List<string>? images = null, Action<long>? started = null, Action<StageChange?>? ended = null, bool small = false)
    {
        var m = mirror;
        if (m == null) return;
        if (turnGate.CurrentCount == 0) AppSay("Next, once the agent's current work is done: " + label, 5000);
        await turnGate.WaitAsync();
        try
        {
            if (closedFlag && intent == null && replied != null) return;   // (a chat question for a canvas that's gone)
            inFlight = true; myTurnSeq = ++turnSeq;
            Run("window.__czAgentHold && window.__czAgentHold(true)");   // (its dev server's updates wait for the end)
            workLine = label + ": the agent is working on it…";
            ShowWork(); PushStage();
            // the files as the agent finds them (every text file read: off the UI thread); a write of the user's meanwhile
            // is read again here, before the agent starts (it's the user's, not the agent's)
            ownDuringSnapshot = new();
            var before = await Task.Run(() => MirrorSnapshot(m));
            foreach (var rel in ownDuringSnapshot) before[rel] = m.Read(rel);
            ownDuringSnapshot = null;
            turnBefore = before;
            var seq = myTurnSeq;
            started?.Invoke(seq);
            var done = new TaskCompletionSource<string>();
            // a simple request: the canvas's branch of the session (forked from its trunk, not the session's whole
            // conversation); the session's agent when it can't run
            // a branch of an agent no longer chosen: dropped (never a call on another agent), made again for the new one
            if (branch != null && branch.AgentId != AgentCall.Chosen()?.Id) { branch.Drop(); branch = null; branchTried = false; }
            if (small && !branchTried) { branchTried = true; branch = CanvasBranch.ForChosen(SessionId, SessionTitle, Ref.Id, Ref.Title); }
            string? quick = null;
            if (small && branch != null)
                quick = await branch.Ask(prompt +"\n\nThe user, in the canvas: " + label, images ?? new(), m.Dir,
                                             css => Dispatcher.BeginInvoke(() => { if (closedFlag) return; if (css.Length == 0) DropAllBridges(); else Bridge(css); }));
            if (quick != null)
            {
                // in the session's chat as it happens (the session's chat agent took no part: it's this canvas's branch)
                SessionContext.Said(SessionId, $"canvas \"{Ref.Title}\"", label, quick, branch?.BranchDir is { } bd ? System.IO.Path.Combine(bd, "transcript.md") : null);
                done.TrySetResult(quick);
            }
            else
            {
                try { ChatSend!(this, null, prompt, label, images ?? new(), reply => done.TrySetResult(reply ?? "")); }
                catch (Exception ex) { done.TrySetResult("(couldn't ask: " + ex.Message + ")"); }
            }
            var reply = await done.Task;
            await Dispatcher.InvokeAsync(() => { });   // (back on the UI thread)
            await Task.Delay(300);
            var start = new Dictionary<string, string?>(before, StringComparer.OrdinalIgnoreCase);   // (a copy: the UI thread may still add to it)
            ownAtEnd = new(StringComparer.OrdinalIgnoreCase);
            var writes = await Task.Run(() => MirrorWrites(m, start));
            // the user's own writes while that was read: theirs, not the agent's (the agent's text is what the file had)
            foreach (var (rel, prior) in ownAtEnd)
                if (writes.FirstOrDefault(w => string.Equals(w.Path, rel, StringComparison.OrdinalIgnoreCase)) is { } w)
                { if (prior == w.Before) writes.Remove(w); else w.After = prior ?? ""; }
            ownAtEnd = null;
            turnBefore = null;
            BridgesWritten(seq);
            replied?.Invoke(reply);
            if (writes.Count == 0) { if (!closedFlag && replied == null) AppSay("The agent didn't change anything" + (reply.Trim().Length > 0 ? ": " + reply.Trim() : "."), 9000); ended?.Invoke(null); return; }
            LoadStage();
            StageChange made;
            appStage.Changes.Add(made = new StageChange
            {
                Id = "a" + DateTime.UtcNow.Ticks.ToString()[^9..], Label = label, Intent = intent, Key = intent != null ? KeyOf(intent) : null, Mark = mark ?? (intent != null ? MarkOf(intent) : null),
                Writes = writes, At = DateTime.UtcNow, Route = RouteNow, Trail = TrailOf(journal, RouteNow), Note = reply.Trim(),
            });
            SaveStage();
            ended?.Invoke(made);
            if (!closedFlag && m is { LiveReload: false }) { imageOther = true; ImageChanged(); }   // (its server doesn't show source changes by itself: the page when it answers)
        }
        catch (Exception ex) { Paths.Log("app canvas agent turn: " + ex.Message); }
        finally
        {
            // whatever happened: the canvas is never left "working"; what waited for the agent goes now
            inFlight = false; workLine = null; turnBefore = null; ownDuringSnapshot = null;
            turnGate.Release();
            // the agent is done: what its changes made the dev server say goes to the page at once (one update), and
            // the canvas's own rebuild or reload held meanwhile runs once
            if (!closedFlag)
            {
                Run("window.__czAgentHold && window.__czAgentHold(false)");
                if (imageOther || imageCss) ImageChanged();
            }
            if (!closedFlag) { ShowWork(); PushStage(); if (queue.Count > 0) Flush(); RecheckClashes(); if (mirror is { Running: false, Prototype.IsWindow: false } && mirrorState == "on") AppDown("stopped"); }
        }
    }

    /// The helper's change: its edits made in the image, exactly (all or none); null if they don't apply.
    /// Why the helper's edits don't apply, said so it can give them again (null: they do).
    string? HelperProblem(StageChange change)
    {
        if (mirror == null) return null;
        if (change.Edits.Count == 0) return "you gave no edits: the source above has the part, so give the edits that make your change in it";
        var appRel = Path.GetRelativePath(mirror.Repo, mirror.App);
        var trial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in change.Edits)
        {
            if (e.Find == e.Replace) return $"an edit of {e.File} changes nothing";
            var rel = Path.GetRelativePath(mirror.Dir, Path.GetFullPath(Path.IsPathRooted(e.File) ? e.File : Path.Combine(mirror.AppDir, e.File.Replace('/', '\\')))).Replace('\\', '/');
            if (rel.StartsWith("..")) rel = Path.Combine(appRel == "." ? "" : appRel, e.File).Replace('\\', '/');
            var t = trial.TryGetValue(rel, out var tt) ? tt : mirror.Read(rel);
            if (t == null) return $"there is no file {e.File} (name it exactly as it's named above, after ---)";
            var next = CanvasMirror.ReplaceUnmarked(t, CanvasWindow.Bytes(e.Find), CanvasWindow.Bytes(e.Replace));
            if (next == null)
            {
                var plain = CanvasMirror.Unmarked(t);
                var n = 0; for (var i = plain.IndexOf(CanvasWindow.Bytes(e.Find), StringComparison.Ordinal); i >= 0; i = plain.IndexOf(CanvasWindow.Bytes(e.Find), i + 1, StringComparison.Ordinal)) n++;
                return n > 1 ? $"the find text of an edit of {e.File} is in it {n} times: make it longer so it's there once" : $"the find text \"{(e.Find.Length > 120 ? e.Find[..120] + "…" : e.Find)}\" isn't in {e.File}: copy it exactly from the file as shown above";
            }
            trial[rel] = next;
        }
        return null;
    }

    StageChange? MirrorHelper(StageChange change)
    {
        // an edit that changes nothing isn't a change: the helper said it did something it didn't (the parent does it)
        if (change.Edits.Count == 0 || change.Edits.Any(e => e.Find == e.Replace)) return null;
        var trial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var appRel = Path.GetRelativePath(mirror!.Repo, mirror.App);
        foreach (var e in change.Edits)
        {
            var rel = Path.GetRelativePath(mirror.Dir, Path.GetFullPath(Path.IsPathRooted(e.File) ? e.File : Path.Combine(mirror.AppDir, e.File.Replace('/', '\\')))).Replace('\\', '/');
            if (rel.StartsWith("..")) rel = Path.Combine(appRel == "." ? "" : appRel, e.File).Replace('\\', '/');
            var t = trial.TryGetValue(rel, out var tt) ? tt : mirror.Read(rel);
            if (t == null) return null;
            var next = CanvasMirror.ReplaceUnmarked(t, CanvasWindow.Bytes(e.Find), CanvasWindow.Bytes(e.Replace));
            if (next == null) return null;
            trial[rel] = next;
        }
        if (trial.All(kv => CanvasMirror.Unmarked(kv.Value) == CanvasMirror.Unmarked(mirror.Read(kv.Key) ?? ""))) return null;
        if (PreviewCss(change.Previews, change.Css) is { Length: > 0 } look) Bridge(look);
        var writes = new List<StageFileState>();
        foreach (var (rel, text) in trial)
        {
            var before = mirror.Read(rel)!;
            mirror.Write(rel, text);
            OwnWriteInTurn(rel, before, text);
            if (mirror.MarkableFiles().Contains(rel)) mirror.Mark(rel);
            writes.Add(new StageFileState { Path = rel, Before = before, After = mirror.Read(rel)! });
        }
        change.Writes = writes; change.Previews = new(); change.Css = null;
        return change;
    }

    // ---------- ↶ and its redo, in the image ----------

    /// A change taken back from the image: its files as they were (merged when something else changed them since).
    bool MirrorUndo(StageChange c, bool redo = false)
    {
        if (mirror == null || c.Writes == null) return false;
        if ((redo ? c.BaseNow : c.BaseWas) is { Count: > 0 } start) { var m0 = mirror; lock (m0) m0.SetBase(start.Select(kv => (kv.Key, kv.Value)), "Computah: a merge taken back or again"); }
        foreach (var w in c.Writes)
        {
            var cur = mirror.Read(w.Path);
            string? from = redo ? w.Before : (w.Deleted == true ? null : w.After), to = redo ? (w.Deleted == true ? null : w.After) : w.Before;
            string? next;
            if (cur == from) next = to;
            else if (cur == null || from == null || to == null) { AppSay("Not taken back: " + Path.GetFileName(w.Path) + " changed since in a way that can't be undone apart.", 8000); return false; }
            else if (CanvasMirror.Replay(cur, from, to) is { } exact) next = exact;   // the same small edit, where it is
            else { var (txt, conflict) = CanvasMirror.Merge(cur, from, to); if (conflict) { AppSay("Not taken back: a later change of " + Path.GetFileName(w.Path) + " touches the same lines; take that one back first.", 8000); return false; } next = txt; }
            OwnWriteInTurn(w.Path, cur, next);
            mirror.Write(w.Path, next);
        }
        // a server that doesn't show source changes by itself: the page again (the watcher skips Computah's own writes,
        // and the page's own patch of the change isn't taken back); a prototype's rebuild covers what it watches
        if ((mirror is { LiveReload: false } && mirror.Prototype?.Rebuild == null) || mirror is { LiveReload: false, Prototype.Rebuild: "reload" }) { imageOther = true; ImageChanged(); }
        RecheckClashes();
        return true;
    }

    // ---------- Commit and Restore ----------

    bool committing;
    async Task MirrorCommit()
    {
        if (committing) return;   // a second click while the first one's merge runs
        if (inFlight || turnGate.CurrentCount == 0) { AppSay("The agent is still working on the canvas: commit once it's done.", 5000); return; }
        LoadStage();
        var changes = appStage.Changes.ToList();
        if (changes.Count == 0) { Run($"__czApi.status({J("Nothing to commit: change the app on the canvas first.")}, false, 4000)"); return; }
        mirrorBusy = true;
        // the button says so at once (a big project's merge takes seconds)
        committing = true; PushStage();
        List<CanvasMirror.Reflected> done;
        HashSet<string>? realClash = null;   // the files that clash themselves (others are held with them: one change)
        // the list's own files (each change keeps what it wrote): a handful, not every file the image's marks touch
        var listed = changes.All(c => c.Writes != null) ? changes.SelectMany(c => c.Writes!.Select(w => w.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : null;
        try
        {
            var m0 = mirror!;
            done = await Task.Run(() =>
            {
                lock (m0)
                {
                    // never half a change: a change with a file that clashes keeps all its files on the canvas
                    if (listed == null) return m0.Reflect(null);
                    var clashing = m0.Reflect(listed, dryRun: true).Where(r => r.Conflict).Select(r => r.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    realClash = clashing.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    for (var grew = clashing.Count > 0; grew;)
                    {
                        grew = false;
                        foreach (var c in changes)
                            if (c.Writes!.Any(w => clashing.Contains(w.Path)))
                                foreach (var w in c.Writes!) grew |= clashing.Add(w.Path);
                    }
                    var res = m0.Reflect(listed.Where(r => !clashing.Contains(r)).ToList());
                    foreach (var r in m0.Reflect(listed.Where(clashing.Contains).ToList(), dryRun: true))
                        res.Add(r with { Conflict = true });
                    return res;
                }
            });
        }
        catch (Exception ex) { mirrorBusy = false; committing = false; PushStage(); AppSay("Commit failed: " + ex.Message, 10000); AfterBusy(); return; }
        finally { committing = false; }
        var ok = done.Where(r => !r.Conflict).ToList(); var clash = done.Where(r => r.Conflict).ToList();
        if (clash.Count == 0 && !ok.Any(r => r.Written))
        {
            // the changes on the canvas end where the project already is (one undone by the next, an agent's "as it was"):
            // nothing to write, and nothing left to commit
            if (ok.Count > 0) mirror!.Advance(ok);
            appStage.Changes.Clear(); SaveStage(); PushStage();
            AppSay("Nothing to write: the project already looks like this (the canvas's changes cancel out). The list is cleared.", 8000);
            await Task.Delay(1500); mirrorBusy = false; AfterBusy(); return;
        }
        var prev = mirror!.Advance(ok);
        var clashFiles = clash.Select(r => r.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase);
        clashes = clash.Where(r => realClash?.Contains(r.Rel) ?? r.RepoBefore != r.Base).Select(r => r.Rel).ToList();
        var committed = changes.Where(c => c.Writes == null || !c.Writes.Any(w => clashFiles.Contains(w.Path))).ToList();
        appCommit = new StageCommit
        {
            At = DateTime.UtcNow, Changes = committed, Checked = true, MirrorBase = prev,
            Files = ok.Where(r => r.Written).Select(r => new StageFileState { Path = Path.Combine(mirror.Repo, r.Rel.Replace('/', '\\')), Before = r.RepoBefore, After = r.RepoAfter ?? "", Deleted = r.RepoAfter == null ? true : null }).ToList(),
        };
        LoadStage();   // (what was done meanwhile is on it too)
        var ids = committed.Select(c => c.Id).ToHashSet();
        appStage.Changes.RemoveAll(c => ids.Contains(c.Id));
        SaveStage(); SaveCommit();
        journal.Clear(); RouteSeen(); miniLog.Clear(); BriefAfterCommit();
        appPhase = ""; missing = new();
        PushStage();
        var wrote = ok.Where(r => r.Written).ToList();
        var names = wrote.Count <= 4 ? string.Join(", ", wrote.Select(r => Path.GetFileName(r.Rel))) : string.Join(", ", wrote.Take(3).Select(r => Path.GetFileName(r.Rel))) + $" and {wrote.Count - 3} more";
        AppSay(wrote.Count > 0 ? $"In the project: {names}." + (clash.Count > 0 ? $" Not {string.Join(", ", clash.Select(r => Path.GetFileName(r.Rel)))}: the project changed the same lines since; those changes stay on the canvas." : " Keep it, or Restore puts the files back.")
                            : $"Not committed: the project changed the same lines of {string.Join(", ", clash.Select(r => Path.GetFileName(r.Rel)))} since. Your changes stay on the canvas: Merge them brings the project's change in.", 9000);
        await Task.Delay(1500); mirrorBusy = false; AfterBusy();
        if (listed != null) _ = UnlistedChanges();
        if (wrote.Count > 0 && branch != null) _ = branch.Merge("the canvas's changes were committed");
    }

    /// After a commit of the list's files: anything else the image changed (written past the list) put on the list,
    /// so it's seen, and committed or taken back like the rest (one git call, in the background).
    async Task UnlistedChanges()
    {
        if (mirror == null) return;
        List<(string rel, string? start, string? now)> extra;
        try { extra = await Task.Run(() => mirror.Changes()); } catch (Exception ex) { Paths.Log("app canvas unlisted: " + ex.Message); return; }
        if (closedFlag || extra.Count == 0) return;
        LoadStage();
        var known = appStage.Changes.SelectMany(c => c.Writes ?? new()).Select(w => w.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        extra = extra.Where(e => !known.Contains(e.rel)).ToList();
        if (extra.Count == 0) return;
        var names = string.Join(", ", extra.Take(3).Select(e => Path.GetFileName(e.rel))) + (extra.Count > 3 ? $" +{extra.Count - 3}" : "");
        appStage.Changes.Add(new StageChange
        {
            Id = "u" + DateTime.UtcNow.Ticks.ToString()[^9..], Label = "Other changes on the canvas: " + names, At = DateTime.UtcNow,
            Writes = extra.Select(e => new StageFileState
            {
                Path = e.rel, Before = e.start != null ? CanvasMirror.Marked(e.rel, e.start) : null, After = mirror.Read(e.rel) ?? "", Deleted = e.now == null ? true : null,
            }).ToList(),
        });
        SaveStage(); PushStage();
        AppSay($"Some changes weren't on the list ({names}): they're on it now.", 8000);
    }

    /// The repository changed a file outside the canvas: the image takes it in (its own changes kept).
    readonly object followGate = new();
    readonly HashSet<string> followLater = new(StringComparer.OrdinalIgnoreCase);   // changed while a commit wrote: followed after
    readonly HashSet<string> followQueue = new(StringComparer.OrdinalIgnoreCase);
    bool followRunning;
    /// A project file changed outside the canvas: taken into the image (its own changes kept), in the background, a
    /// batch at a time, one batch after another (a pull of hundreds of files never holds the canvas).
    void MirrorFollow(string path)
    {
        if (mirror == null) return;
        lock (followGate)
        {
            if (mirrorBusy) { followLater.Add(path); return; }
            followQueue.Add(path);
            if (followRunning) return;
            followRunning = true;
        }
        _ = Task.Run(FollowRun);
    }
    async Task FollowRun()
    {
        while (true)
        {
            await Task.Delay(120);
            List<string> batch;
            var m = mirror;
            lock (followGate)
            {
                batch = followQueue.ToList(); followQueue.Clear();
                if (batch.Count == 0 || m == null || closedFlag) { followRunning = false; return; }
                if (mirrorBusy) { foreach (var p in batch) followLater.Add(p); followRunning = false; return; }
            }
            try
            {
                var rels = batch.Select(p => Path.GetRelativePath(m.Repo, p).Replace('\\', '/')).Where(r => !r.StartsWith("..") && !CanvasMirror.BuildOutput(r)).ToList();
                List<(string rel, bool took, string? before, string? after, bool clash)> done;
                lock (m) done = m.FollowMany(rels);
                await Dispatcher.InvokeAsync(() => FollowDone(done));
            }
            catch (Exception ex) { Paths.Log("app canvas image follow: " + ex.Message); }   // (the next batch still runs)
        }
    }
    void FollowDone(List<(string rel, bool took, string? before, string? after, bool clash)> done)
    {
        var said = false; var changed = false;
        foreach (var (rel, took, before, after, clash) in done)
        {
            if (took) OwnWriteInTurn(rel, before, after);
            var had = clashes.FindIndex(c => string.Equals(c, rel, StringComparison.OrdinalIgnoreCase));
            if (clash && had < 0)
            {
                clashes.Add(rel); changed = true;
                if (!said) { said = true; AppSay($"You changed {Path.GetFileName(rel)} in the project on lines the canvas also changed: the canvas keeps its version for now. Merge them (in the bar) brings yours in.", 10000); }
            }
            else if (!clash && had >= 0) { clashes.RemoveAt(had); changed = true; }   // (it follows now, or the project's edit was taken back)
        }
        if (changed) PushStage();
    }
    /// The clashing files looked at again (a take-back or the agent's turn may have settled them).
    void RecheckClashes() { if (mirror is { } m) foreach (var c in clashes.ToList()) MirrorFollow(Path.Combine(m.Repo, c.Replace('/', '\\'))); }
    /// Everything the project changed that the image doesn't have (the watcher missed some: a big pull).
    void MirrorResync()
    {
        if (mirror is not { } m) return;
        _ = Task.Run(() => { try { foreach (var rel in m.Drifted()) MirrorFollow(Path.Combine(m.Repo, rel.Replace('/', '\\'))); } catch (Exception ex) { Paths.Log("app canvas resync: " + ex.Message); } });   // (followed as one batch)
    }

    /// The app didn't build after a change: the agent fixes the build in the image (the error and the last change said).
    string? firstBuildFailed;   // a desktop app that didn't build when its canvas opened: why
    /// It didn't build when its canvas opened: the agent fixes the project itself (there's no canvas copy to change yet),
    /// then the canvas opens it again.
    // the desktop app's stop panel: its buttons again (what was asked can't be done now)
    void StopPanelBack() => Run("(() => { const d = document.getElementById('czstopdo'); if (d && d.dataset.was) d.innerHTML = d.dataset.was; })()");

    bool fixingFirst, fixLeft;
    void FixFirstBuild()
    {
        if (fixingFirst) { AppSay("Your agent is still fixing it.", 4000); return; }   // (one fix at a time)
        fixLeft = false;
        if (ChatSend == null) { AppSay("No agent is connected to this canvas: fix it in the project, then open the canvas again.", 8000); return; }
        var why = firstBuildFailed ?? mirrorWhy ?? "";
        fixingFirst = true;
        ShowPreparing("Your agent is fixing the app so it builds and runs; the canvas opens it once that's done.", cancel: true, cancelDo: "leaveFix");
        ChatSend(this, null, "The desktop app at " + AppRoot + " doesn't build or run, so its canvas can't open: " + why + "\nFix it in the project so it builds and runs. Don't run it yourself (the canvas does). Reply in one short sentence.",
                 "Fix the app", new(), reply => Dispatcher.BeginInvoke(() => { fixingFirst = false; if (closedFlag) return; AppSay(reply.Trim().Length > 0 ? reply.Trim() : "Done.", 6000); if (mirrorState == "off" && !fixLeft) PrototypeAgain(); }));
    }
    /// The user stopped waiting for the first-build fix: the page that says why, again (the agent's turn ends in its chat;
    /// the canvas doesn't open by itself after it).
    void LeaveFirstFix()
    {
        if (!fixingFirst) return;
        fixLeft = true;
        AppSay("The agent's turn goes on in its chat; Try again opens the canvas once it's done.", 6000);
        NavigateApp();
    }

    void MirrorFixBuild()
    {
        if (mirror is not { } m) return;
        if (ChatSend == null) { AppSay("No agent is connected to this canvas: take back the last change, or fix it in the project.", 8000); StopPanelBack(); return; }
        if (inFlight || turnGate.CurrentCount == 0) { AppSay("The agent is already working on the canvas: it looks at this once that's done.", 5000); StopPanelBack(); return; }
        LoadStage();
        var last = appStage.Changes.LastOrDefault();
        var why = m.StoppedWhy;
        MirrorTurn(MirrorHead() + (why.StartsWith("It didn't build") ? "The app doesn't build any more: " : "The app stopped: ") + why + (last != null ? ". The last change on the canvas was: " + last.Label : "") +
                   ". Fix the source so it builds and runs, keeping what the user changed. Reply in one short sentence.", "Fix the app", null, null);
    }

    // the project's files that clash with the canvas's (the same lines changed on both sides)
    List<string> clashes = new();

    /// The agent brings the project's change of each clashing file into the canvas's copy, keeping the canvas's own;
    /// the project's text becomes the copy's start (so the next commit writes only the canvas's changes).
    void MirrorMergeClashes()
    {
        if (mirror is not { } m || clashes.Count == 0) return;
        if (inFlight || turnGate.CurrentCount == 0 || committing) { AppSay("The agent is busy on the canvas: merge once it's done.", 5000); return; }
        var sb = new System.Text.StringBuilder(MirrorHead());
        sb.Append("The user changed these files in their project on the same lines the canvas changed. In the canvas's copy, bring the project's change in too, keeping the canvas's own changes (both must be there):\n");
        var oldStart = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in clashes)
        {
            var start = m.AtBase(rel); var now = m.InRepo(rel);
            oldStart[rel] = start;
            sb.Append("- ").Append(Path.Combine(m.Dir, rel.Replace('/', '\\'))).Append(" (the project's own: ").Append(Path.Combine(m.Repo, rel.Replace('/', '\\'))).Append("). The project's change:\n");
            foreach (var l in Diff.Lines(start, now).Where(l => l.Kind != DiffKind.Same).Take(80))
                sb.Append(l.Kind == DiffKind.Added ? "  + " : "  - ").Append(l.Text).Append('\n');
        }
        sb.Append("Reply in one short sentence.");
        var asked = clashes; clashes = new(); PushStage();
        MirrorTurn(sb.ToString(), "Merge the project's change", null, null, ended: change =>
        {
            // where the canvas's copy now has the project's change (merging it in again changes nothing), the project's
            // text becomes the start; elsewhere it's still a clash, its start untouched
            var was = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); var now = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var rel in asked)
            {
                var img = m.Read(rel) is { } r ? CanvasMirror.Unmarked(r) : null; var proj = m.InRepo(rel); var old = oldStart.GetValueOrDefault(rel);
                var landed = img != null && proj != null && old != null && CanvasMirror.Merge(img, old, proj) is var (txt, conflict) && !conflict && txt == img;
                if (landed) { was[rel] = old; now[rel] = proj; } else if (!clashes.Contains(rel, StringComparer.OrdinalIgnoreCase)) clashes.Add(rel);
            }
            if (now.Count > 0)
            {
                lock (m) m.SetBase(now.Select(kv => (kv.Key, kv.Value)), "Computah: the project's side of a clash merged on the canvas");
                if (change != null) { change.BaseWas = was; change.BaseNow = now; SaveStage(); }
            }
            if (clashes.Count > 0) AppSay("Not merged: " + string.Join(", ", clashes.Select(Path.GetFileName)) + " still has both changes on the same lines.", 8000);
            PushStage();
        });
    }
}
