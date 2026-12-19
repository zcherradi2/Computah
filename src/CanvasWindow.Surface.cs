using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Assist;

/// The canvas follows the image's files AT ONCE: whoever changes one (the agent, the user's editor through the
/// repository), the page shows it the moment the file changes, said as edits of the page (Surface), not after the dev
/// server's rebuild (seconds, tens of them on a big app). The edits stay through the app's own re-renders and reloads,
/// and go when the rebuilt app is in (its server said so and went quiet): it then shows the same by itself, without
/// the page being loaded again. What can't be said for certain waits for the rebuild, as before.
public sealed partial class CanvasWindow
{
    sealed class SurfaceItem
    {
        public string Id = "", Rel = "";
        public List<Surface.Op> Ops = new();
        public string? BridgeId;
        public DateTime At;
        public long LogAt;          // the server's output, as long as it was when the file changed
        public DateTime? Built;     // when its server's output (a rebuild) came after it
        public DateTime? LoadedAfter;
        public bool Partial;        // some of its change can't be shown before the rebuild
        public bool Held;           // its server's reload was held (everything was on the page): it stays until the page loads again
    }
    readonly List<SurfaceItem> surface = new();
    readonly ConcurrentDictionary<string, string> surfaceText = new(StringComparer.OrdinalIgnoreCase);   // each file as it was last seen (repo-relative)
    readonly ConcurrentDictionary<string, DateTime> surfacePending = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, bool> surfaceCovered = new(StringComparer.OrdinalIgnoreCase);   // a file's last change fully shown by the surface
    FileSystemWatcher? surfaceWatch;
    DispatcherTimer? surfaceTimer;
    int surfaceSeq;
    string? earlySurfaceScript;
    static readonly TimeSpan SurfaceMax = TimeSpan.FromMinutes(2);
    /// Seen by tests: each change the canvas showed (the file, how many edits, and when, from the file's change).
    internal readonly List<(string rel, int ops, bool css, bool partial, double ms)> SurfaceLog = new();

    static readonly Regex SurfaceSkip = new(@"(^|/)(node_modules|\.git|\.angular|dist|build|bin|obj|\.vs|\.idea|\.next|\.nuxt|\.svelte-kit|__pycache__|coverage)/|\.(spec|test|stories|d|min)\.\w+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    void StartSurface(CanvasMirror m)
    {
        try
        {
            // every file as it is now, to say later what changed (read in the background: a big app has thousands)
            _ = Task.Run(() =>
            {
                try
                {
                    var appRel = Path.GetRelativePath(m.Dir, m.AppDir).Replace('\\', '/');
                    foreach (var rel in CanvasMirror.Git(m.Dir, "ls-files -z").output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (closedFlag) return;
                        if (appRel != "." && !rel.StartsWith(appRel + "/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!Surface.Watched(rel) || SurfaceSkip.IsMatch(rel)) continue;
                        var full = m.Full(rel);
                        try { if (new FileInfo(full).Length < 600_000) surfaceText.TryAdd(rel, ReadText(full)); } catch { }
                    }
                }
                catch (Exception ex) { Paths.Log("canvas surface cache: " + ex.Message); }
            });
            surfaceWatch?.Dispose();
            surfaceWatch = new FileSystemWatcher(m.AppDir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size, InternalBufferSize = 64 * 1024 };
            void On(string path)
            {
                var rel = Path.GetRelativePath(m.Dir, path).Replace('\\', '/');
                if (rel.StartsWith("..") || !Surface.Watched(rel) || SurfaceSkip.IsMatch(rel)) return;
                var first = !surfacePending.ContainsKey(rel);
                surfacePending[rel] = DateTime.UtcNow;
                if (first) _ = Task.Delay(60).ContinueWith(_ => SurfaceFile(m, rel));
            }
            surfaceWatch.Changed += (_, e) => On(e.FullPath); surfaceWatch.Created += (_, e) => On(e.FullPath);
            surfaceWatch.Renamed += (_, e) => On(e.FullPath);
            surfaceWatch.EnableRaisingEvents = true;
            Closed += (_, _) => { surfaceWatch?.Dispose(); surfaceTimer?.Stop(); };
        }
        catch (Exception ex) { Paths.Log("canvas surface watch: " + ex.Message); }
    }

    static string ReadText(string full)
    {
        for (var i = 0; ; i++)
            try
            {
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
                return sr.ReadToEnd();
            }
            catch (IOException) when (i < 6) { System.Threading.Thread.Sleep(25); }
    }

    // one file changed (its writes settled for a moment): what it changes on the page, shown now
    void SurfaceFile(CanvasMirror m, string rel)
    {
        try
        {
            // still being written: a moment more
            if (surfacePending.TryGetValue(rel, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(50)) { _ = Task.Delay(50).ContinueWith(_ => SurfaceFile(m, rel)); return; }
            surfacePending.TryRemove(rel, out _);
            var full = m.Full(rel);
            if (!File.Exists(full)) return;
            var after = ReadText(full);
            var t0 = DateTime.UtcNow;
            var before = surfaceText.TryGetValue(rel, out var b) ? b : Before(m, rel);
            surfaceText[rel] = after;
            if (before == null || before == after) return;
            // Computah's own edit: the page shows it already (an action, a look, a take-back); the repository's (followed): not yet
            var fp = Path.GetFullPath(full);
            var followed = m.Followed.TryGetValue(fp, out var fat) && DateTime.UtcNow - fat < TimeSpan.FromSeconds(3);
            // (its page then decides as before whether to load it again: a copy waits for the page's own element)
            if (!followed && m.Wrote.TryGetValue(fp, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(3)) { surfaceCovered[rel] = false; return; }
            var res = Surface.Diff(rel, before, after, TemplateOf(m, rel));
            surfaceCovered[rel] = !res.Partial && !res.Empty;   // (marks only: as before)
            // nothing on the page changes, and nothing waits for the rebuild: nothing to do (a change only the rebuild shows
            // still counts: the server's next reload must go through)
            if (res.Empty && !res.Partial) { lock (SurfaceLog) SurfaceLog.Add((rel, 0, false, false, 0)); return; }
            Dispatcher.BeginInvoke(() => SurfaceShow(m, rel, res, t0));
        }
        catch (Exception ex) { Paths.Log("canvas surface: " + rel + ": " + ex.Message); }
    }

    // a file not seen yet: as the image started (marked as the image marks it)
    static string? Before(CanvasMirror m, string rel)
    {
        try { return m.AtBase(rel) is { } s ? CanvasMirror.Marked(rel, Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(s))).TrimStart('﻿') : null; }
        catch { return null; }
    }

    // an Angular component's stylesheet: its template's file (its rules reach that component's elements only)
    string? TemplateOf(CanvasMirror m, string rel)
    {
        var mt = Regex.Match(rel, @"^(.*)\.(s?css|less|sass)$", RegexOptions.IgnoreCase);
        if (!mt.Success) return null;
        // a component's: beside its class (x.component.ts, or Angular 20's x.ts) naming it, and its template
        var ts = mt.Groups[1].Value + ".ts";
        var code = surfaceText.TryGetValue(ts, out var c) ? c : File.Exists(m.Full(ts)) ? ReadText(m.Full(ts)) : null;
        if (code == null || !Regex.IsMatch(code, @"@Component\s*\(") || !code.Contains(Path.GetFileName(rel))) return null;
        var html = mt.Groups[1].Value + ".html";
        if (surfaceText.ContainsKey(html) || File.Exists(m.Full(html))) return html;
        return ts;   // an inline template: marked as the .ts file
    }

    void SurfaceShow(CanvasMirror m, string rel, Surface.Result res, DateTime t0)
    {
        if (closedFlag) return;
        var it = new SurfaceItem { Id = "s" + (++surfaceSeq), Rel = rel, Ops = res.Ops, At = DateTime.UtcNow, LogAt = LogLength(m), Partial = res.Partial };
        if (res.Css.Length > 0) it.BridgeId = Bridge(res.Css, quiet: true);
        surface.Add(it);
        PushSurface(); _ = SyncEarlySurface();
        var ms = (DateTime.UtcNow - t0).TotalMilliseconds;
        lock (SurfaceLog) SurfaceLog.Add((rel, it.Ops.Count, res.Css.Length > 0, res.Partial, ms));
        if (surfaceTimer == null)
        {
            surfaceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            surfaceTimer.Tick += (_, _) => SurfaceTick();
        }
        surfaceTimer.Start();
    }

    static long LogLength(CanvasMirror m) { try { return new FileInfo(m.ServerLog).Length; } catch { return 0; } }

    long lastLogLen; DateTime lastLogMove = DateTime.MinValue;
    // the rebuild is in once the server has said something after the change and gone quiet; a page loaded again after
    // it (a server without hot replacement) is in at once
    bool surfaceTicking;
    async void SurfaceTick()
    {
        if (closedFlag || mirror == null) { surfaceTimer?.Stop(); return; }
        if (surface.Count == 0) { surfaceTimer?.Stop(); return; }
        if (surfaceTicking) return;
        surfaceTicking = true;
        try { await SurfaceTickNow(); } catch { } finally { surfaceTicking = false; }
    }
    async Task SurfaceTickNow()
    {
        if (mirror == null) return;
        var len = LogLength(mirror);
        if (len != lastLogLen) { lastLogLen = len; lastLogMove = DateTime.UtcNow; }
        var quiet = DateTime.UtcNow - lastLogMove > TimeSpan.FromMilliseconds(2500);
        var done = new List<SurfaceItem>();
        foreach (var it in surface)
        {
            if (it.Built == null && len != it.LogAt && mirror.LiveReload) it.Built = DateTime.UtcNow;
            var built = it.Built != null && quiet && BuildDone(mirror, it.LogAt);
            var loaded = it.LoadedAfter is { } la && DateTime.UtcNow - la > TimeSpan.FromSeconds(2);
            // (a server without hot replacement: the change stays until the page is loaded again, its server's page then has it)
            if (it.Held && !loaded) continue;
            if (built || loaded || mirror.LiveReload && DateTime.UtcNow - it.At > SurfaceMax) done.Add(it);
        }
        // the server's reload was held (the page showed it all): the page runs the app as it was, so the changes stay on
        // it until it's loaded again (a change the surface can't show lets the next reload through)
        if (done.Count > 0 && !done.All(d => d.LoadedAfter != null) && await Eval("window.__czOwed ? 'y' : ''") is "\"y\"")
        {
            foreach (var d in done.Where(d => d.LoadedAfter == null)) d.Held = true;
            done.RemoveAll(d => d.Held);
        }
        if (done.Count > 0) SurfaceDrop(done);
    }

    // the rebuild is in: its server said it finished (after the change) and didn't fail. A big app's build is silent
    // for seconds between "Changes detected. Rebuilding..." and "generation complete": silence alone isn't the end of
    // it (the page went back to the old look until the update came). A server that says nothing of its builds: its
    // silence is (as before). A failed build: the page keeps showing the change (the Server tab says why).
    static readonly Regex BuildStart = new(@"changes detected|rebuilding|\bcompiling\b|file change detected|starting compilation|building\.\.\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BuildEnd = new(@"generation complete|update sent|page reload|hmr update|\bcompiled\b|built in \d|ready in \d|no output file changes|reloading|restarting", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex BuildError = new(@"\b(ERROR|Error:|error TS\d+|✘|Failed to compile|SyntaxError)", RegexOptions.Compiled);
    internal static bool BuildDone(string tail, CanvasPrototype? p = null)
    {
        tail = Regex.Replace(tail, @"\x1B\[[0-9;]*m", "");
        int Last(Regex r) => r.Matches(tail).Select(x => x.Index).DefaultIfEmpty(-1).Max();
        // the prototype's own words for its server, else the general ones
        Regex Own(string? own, Regex general) { if (own == null) return general; try { return new Regex(own, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); } catch { return general; } }
        var start = Last(Own(p?.BuildStart, BuildStart)); var end = Last(Own(p?.BuildEnd, BuildEnd)); var err = Last(Own(p?.BuildError, BuildError));
        if (err > end) return false;     // it failed
        return start <= end;             // finished (or a server that doesn't say: neither)
    }
    static bool BuildDone(CanvasMirror m, long from)
    {
        try
        {
            using var fs = new FileStream(m.ServerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= from) return true;
            fs.Seek(Math.Max(from, fs.Length - 20_000), SeekOrigin.Begin);
            return BuildDone(new StreamReader(fs).ReadToEnd(), m.Prototype);
        }
        catch { return true; }
    }

    void SurfaceDrop(List<SurfaceItem> items)
    {
        foreach (var it in items)
        {
            surface.Remove(it);
            if (it.BridgeId != null) DropBridge(it.BridgeId);
        }
        var ids = items.Where(i => i.Ops.Count > 0).Select(i => i.Id).ToList();
        if (ids.Count > 0) { Run($"window.__czSurface && __czSurface.drop({J(ids)})"); _ = SyncEarlySurface(); }
        Run($"window.__czHold = {(SurfaceHold ? "true" : "false")}");
    }

    // the page loaded again: the changes not in yet go back on it (they were on it before its first paint already)
    void SurfaceOnReady()
    {
        if (surface.Count == 0) return;
        foreach (var it in surface) it.LoadedAfter ??= mirror is { LiveReload: false } || it.Held || it.Built != null ? DateTime.UtcNow : null;
        PushSurface();
    }

    object SurfaceOps() => surface.SelectMany(it => it.Ops.Select(o => new
    {
        id = it.Id, k = o.Kind, mark = o.Mark, name = o.Name, value = o.Value, i = o.Index, add = o.Add, remove = o.Remove,
        set = o.Set, html = o.Html, where = o.Where, from = o.From, to = o.To,
    })).ToList();

    // the server's own reload may be held only while every change since the page loaded is on it exactly
    bool SurfaceHold => surface.Count > 0 && !surface.Any(i => i.Partial);
    void PushSurface() => Run(SurfaceJs + $";__czSurface.set({J(SurfaceOps())}, {(SurfaceHold ? "true" : "false")})");

    async Task SyncEarlySurface()
    {
        if (web.CoreWebView2 == null) return;
        try
        {
            if (earlySurfaceScript != null) { web.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(earlySurfaceScript); earlySurfaceScript = null; }
            if (!surface.Any(i => i.Ops.Count > 0)) return;
            earlySurfaceScript = await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(SurfaceJs + $";__czSurface.set({J(SurfaceOps())}, false)");
        }
        catch { }
    }

    /// Whether the files changed since were all shown by the surface (a server without hot replacement then needn't load
    /// the page again). Files still settling are taken now.
    internal bool SurfaceCovers(IEnumerable<string> fullPaths)
    {
        if (mirror == null) return false;
        foreach (var p in fullPaths)
        {
            var rel = Path.GetRelativePath(mirror.Dir, p).Replace('\\', '/');
            if (!Surface.Watched(rel) || SurfaceSkip.IsMatch(rel)) return false;
            if (surfacePending.ContainsKey(rel)) SurfaceFile(mirror, rel);
            if (!surfaceCovered.TryGetValue(rel, out var ok) || !ok) return false;
        }
        return true;
    }

    // a dev server's "load the page again" (Vite's, Angular's: full-reload) held while the page shows every change
    // exactly: the page keeps its state; the reload is owed (the next one the canvas lets through, or the user's).
    // While the agent works on the app, every message of its dev server waits (no update after update, no reload after
    // reload, no error of a half-made change): once it's done they all go at once, a single update (or one reload).
    internal const string HoldJs = """
        (() => {
          if (window.__czWsWrapped || !window.WebSocket) return;
          window.__czWsWrapped = true;
          const waiting = [];
          const agent = () => { try { return sessionStorage.getItem('czAgentHold') === '1'; } catch (e) { return false; } };
          window.__czAgentHold = on => {
            try { if (on) sessionStorage.setItem('czAgentHold', '1'); else sessionStorage.removeItem('czAgentHold'); } catch (e) { }
            if (on) return 0;
            const n = waiting.length;
            for (const go of waiting.splice(0)) { try { go(); } catch (e) { } }
            return n;
          };
          window.__czAgentWaiting = () => waiting.length;
          const wait = (f, self, e) => { if (!agent()) return false; waiting.push(() => f.call(self, e)); return true; };
          const held = d => { if (!window.__czHold || typeof d !== 'string' || d.indexOf('full-reload') < 0) return false; try { const m = JSON.parse(d); if (m && m.type === 'full-reload') { window.__czOwed = true; return true; } } catch (e) { } return false; };
          const WS = window.WebSocket;
          class CzWS extends WS {
            addEventListener(t, f, o) { if (t === 'message' && typeof f === 'function') { const g = function (e) { if (wait(f, this, e) || held(e.data)) return; return f.call(this, e); }; return super.addEventListener(t, g, o); } return super.addEventListener(t, f, o); }
            set onmessage(f) { const self = this; super.onmessage = typeof f === 'function' ? (e => { if (!wait(f, self, e) && !held(e.data)) f.call(self, e); }) : f; }
            get onmessage() { return super.onmessage; }
          }
          window.WebSocket = CzWS;
        })();
        """;

    // the page's side: each edit made and kept made through the app's own renders (a mutation is answered before the
    // next paint); a dropped one's own elements taken away
    const string SurfaceJs = """
        window.__czSurface = window.__czSurface || (() => {
          let ops = [], obs = null, applying = false;
          const mine = n => n.closest && n.closest('#__cz_root,[data-cz-overlay],#__cz_layer');
          const nodesOf = m => { try { return [...document.querySelectorAll('[data-cz-src="' + CSS.escape(m) + '"]')].filter(n => !mine(n)); } catch { return []; } };
          const runs = n => [...n.childNodes].filter(c => c.nodeType === 3 && c.nodeValue.trim());
          const tplOf = html => { const t = document.createElement('template'); t.innerHTML = html; return t; };
          const same = (a, html) => { const b = tplOf(html).content.firstElementChild; return !!(a && b && a.tagName === b.tagName && (a.textContent || '').trim() === (b.textContent || '').trim()); };
          function literal(o) {
            if (!document.body) return;
            const w = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            for (let t; (t = w.nextNode());) { const v = t.nodeValue; if (v.trim() === o.from && !(t.parentElement && mine(t.parentElement))) t.nodeValue = v.replace(o.from, o.to); }
            for (const a of ['placeholder', 'title', 'aria-label']) document.querySelectorAll('[' + a + ']').forEach(n => { if (n.getAttribute(a) === o.from) n.setAttribute(a, o.to); });
          }
          function apply() {
            if (applying) return;
            applying = true;
            try {
              for (const o of ops) {
                if (o.k === 'literal') { literal(o); continue; }
                for (const n of nodesOf(o.mark)) {
                  if (o.k === 'attr') { if (o.value == null) { if (n.hasAttribute(o.name)) n.removeAttribute(o.name); } else if (n.getAttribute(o.name) !== o.value) n.setAttribute(o.name, o.value); }
                  else if (o.k === 'class') { for (const c of o.add || []) if (!n.classList.contains(c)) n.classList.add(c); for (const c of o.remove || []) if (n.classList.contains(c)) n.classList.remove(c); }
                  else if (o.k === 'style') { for (const p in o.set || {}) { const v = o.set[p]; if (v == null) { if (n.style.getPropertyValue(p)) n.style.removeProperty(p); } else if (n.style.getPropertyValue(p) !== v) n.style.setProperty(p, v); } }
                  else if (o.k === 'text') { const t = runs(n)[o.i]; if (t) { const v = t.nodeValue, want = v.match(/^\s*/)[0] + o.value + v.match(/\s*$/)[0]; if (v !== want) t.nodeValue = want; } }
                  else if (o.k === 'hide') { if (n.style.getPropertyValue('display') !== 'none' || n.style.getPropertyPriority('display') !== 'important') { n.dataset.czSurfHid = o.id; n.style.setProperty('display', 'none', 'important'); } }
                  else if (o.k === 'insert') {
                    const next = o.where === 'after' ? n.nextElementSibling : n.firstElementChild;
                    if (next && (next.dataset.czSurf === o.id || same(next, o.html))) continue;
                    const t = tplOf(o.html);
                    // the component's own attribute (Angular's emulated encapsulation): its styles reach the new element
                    const ng = [...n.attributes].filter(a => a.name.startsWith('_ngcontent-'));
                    for (const e of t.content.querySelectorAll('*')) for (const a of ng) e.setAttribute(a.name, '');
                    for (const e of t.content.children) e.dataset.czSurf = o.id;
                    if (o.where === 'after') n.after(t.content); else n.prepend(t.content);
                  }
                }
              }
            } catch (e) { }
            finally { if (obs) obs.takeRecords(); applying = false; }
          }
          function watch() {
            if (obs) return;
            if (!document.documentElement) { new MutationObserver((_, o) => { if (document.documentElement) { o.disconnect(); watch(); apply(); } }).observe(document, { childList: true }); return; }
            obs = new MutationObserver(() => { if (ops.length) apply(); });
            obs.observe(document.documentElement, { subtree: true, childList: true, attributes: true, characterData: true });
          }
          return {
            set(list, hold) { ops = list || []; window.__czHold = !!hold; watch(); apply(); },
            drop(ids) {
              const gone = new Set(ids);
              ops = ops.filter(o => !gone.has(o.id));
              for (const id of ids) {
                document.querySelectorAll('[data-cz-surf="' + id + '"]').forEach(n => n.remove());
                document.querySelectorAll('[data-cz-surf-hid="' + id + '"]').forEach(n => { n.style.removeProperty('display'); delete n.dataset.czSurfHid; });
              }
            },
            count() { return ops.length; },
          };
        })();
        """;
}
