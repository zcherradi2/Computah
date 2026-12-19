using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Assist;

/// A canvas a session has (SessionRecord.Canvases): its id, title and the HTML file it lives in.
public sealed class CanvasRef
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Path { get; set; } = "";
    /// Its icon: an emoji or one or two letters (null: Computah's face).
    public string? Icon { get; set; }
    /// The icon tile's colour (a name like red or #RRGGBB; null: Computah's dark teal).
    public string? IconColor { get; set; }
    /// An image icon (PNG next to the canvas file): the agent's SVG made into a picture, or the person's own image.
    /// It wins over Icon/IconColor.
    public string? IconImage { get; set; }
    /// An app canvas: the project's running app (its dev server's address). Path is then its stage file.
    public string? Url { get; set; }
    /// An app canvas's project folder: where staged edits are written on commit.
    public string? Root { get; set; }

    public string IconImagePath => System.IO.Path.ChangeExtension(Path, ".icon.png");
}

/// A session's canvases: their files (in Computah's workspace, canvases\) and open windows, and the agent's canvas
/// tags applied to them. Canvas files are written by Computah itself, so they never show as the agent's edits.
public sealed class CanvasBoard
{
    static readonly Dictionary<string, CanvasBoard> boards = new();

    /// The session's canvases changed (save it).
    public static event Action<SessionRecord>? Changed;
    /// A message typed in one of a session's canvases: (session, canvas title, context for the agent, text, reply).
    public static event Action<SessionRecord, string, string, string, List<string>, Action<string>>? ChatRequested;

    /// A session's board if it has one already (the computah_canvas tool of a run with no chat open).
    internal static CanvasBoard? Existing(string sessionId) => boards.TryGetValue(sessionId, out var b) ? b : null;

    public static CanvasBoard For(SessionRecord rec)
    {
        if (!boards.TryGetValue(rec.Id, out var b)) boards[rec.Id] = b = new CanvasBoard(rec);
        return b;
    }

    /// An agent's edit is about to land in this file: every open canvas on it outlines the part (UI thread).
    public static void Aim(string path, string oldText)
    {
        foreach (var b in boards.Values)
            foreach (var w in b.windows.Values)
                if (!w.IsClosed && string.Equals(Path.GetFullPath(w.Page), path, StringComparison.OrdinalIgnoreCase)) w.Aim(oldText);
    }

    /// What this session's agent is doing, for the canvases waiting on it.
    public void Caption(string text) { foreach (var w in windows.Values) if (!w.IsClosed) w.Caption(text); }

    /// The session is gone: its canvas windows close (the files stay).
    public static void Drop(string sessionId)
    {
        if (!boards.Remove(sessionId, out var b)) return;
        foreach (var w in b.windows.Values.ToList()) try { w.Close(); } catch { }
    }

    readonly SessionRecord rec;
    readonly Dictionary<string, CanvasWindow> windows = new(StringComparer.OrdinalIgnoreCase);

    CanvasBoard(SessionRecord rec) => this.rec = rec;

    public IReadOnlyList<CanvasRef> Items => rec.Canvases;

    public static string Folder => System.IO.Path.Combine(Paths.Workspace, "canvases");

    internal static string SafeId(string id)
    {
        var s = Regex.Replace(id.Trim().ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
        return s.Length == 0 ? "canvas" : s.Length > 40 ? s[..40] : s;
    }

    /// An empty page to start from.
    internal static string EmptyPage(string title) =>
        "<!doctype html>\n<html><head><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(title) + "</title>\n" +
        "<style>html,body{margin:0;min-height:100%;background:#f6f7f9;font-family:'Segoe UI',system-ui,sans-serif}</style>\n<style id=\"cz-styles\"></style></head>\n<body></body></html>\n";

    /// A whole document from the agent; a fragment gets wrapped into one.
    internal static string AsDocument(string html, string title)
    {
        var t = html.Trim();
        if (Regex.IsMatch(t, @"^\s*(<!doctype|<html)", RegexOptions.IgnoreCase)) return t + "\n";
        return "<!doctype html>\n<html><head><meta charset=\"utf-8\"><title>" + System.Net.WebUtility.HtmlEncode(title) + "</title></head>\n<body>\n" + t + "\n</body></html>\n";
    }

    internal static void WriteFile(string path, string html)
    {
        // never a protected file (git's internals, Computah's own data), whatever path a canvas was given
        if (BuiltinSession.Protected(System.IO.Path.GetFullPath(path))) throw new UnauthorizedAccessException("a protected file: " + path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, html);
        File.Move(tmp, path, overwrite: true);
    }

    CanvasRef? Find(string id) => rec.Canvases.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// A new name and/or icon (by hand from the canvas, or from the agent). "" icon: back to Computah's face.
    public void SetLook(CanvasRef c, string? title, string? icon, string? color = null)
    {
        bool changed = false;
        if (color != null)
        {
            var col = color.Trim().Length == 0 ? null : NormalColor(color);
            if (col != null || color.Trim().Length == 0)
                if (col != c.IconColor) { c.IconColor = col; changed = true; }
        }
        if (!string.IsNullOrWhiteSpace(title) && title.Trim() != c.Title) { c.Title = title.Trim(); changed = true; }
        if (icon != null)
        {
            var i = icon.Trim();
            var next = i.Length == 0 ? null : i;
            if (next != c.Icon) { c.Icon = next; changed = true; }
            if (c.IconImage != null) { c.IconImage = null; changed = true; }   // letters/emoji (or none) instead of the picture
        }
        if (!changed) return;
        if (windows.TryGetValue(c.Id, out var w) && !w.IsClosed) w.ApplyLook();
        Changed?.Invoke(rec);
    }

    /// The canvas's icon is now this picture (already saved at IconImagePath).
    public void SetIconImage(CanvasRef c)
    {
        c.IconImage = c.IconImagePath;
        if (windows.TryGetValue(c.Id, out var w) && !w.IsClosed) w.ApplyLook();
        Changed?.Invoke(rec);
    }

    /// A colour as #RRGGBB (names like red, hex like #e53935 or e53935), or null if it isn't one.
    internal static string? NormalColor(string s)
    {
        s = s.Trim();
        if (Regex.IsMatch(s, "^[0-9a-fA-F]{6}$")) s = "#" + s;
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(s) is System.Windows.Media.Color col)
                return $"#{col.R:X2}{col.G:X2}{col.B:X2}";
        }
        catch { }
        return null;
    }

    /// What the person typed in "Change icon…": the icon, then optionally a colour ("YT red", "🎬 #e53935").
    internal static (string icon, string? color) ParseIcon(string input)
    {
        var parts = input.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && NormalColor(parts[^1]) is { } col) return (string.Join(" ", parts[..^1]), col);
        return (input.Trim(), null);
    }

    /// The canvas (created with an empty page if new).
    public CanvasRef Ensure(string id, string? title, string? file = null)
    {
        var c = Find(id) ?? (file != null ? rec.Canvases.FirstOrDefault(x => string.Equals(x.Path, file, StringComparison.OrdinalIgnoreCase)) : null);
        // a file that doesn't exist yet is only made inside Computah's workspace (a path from a tag can't create files elsewhere)
        if (c == null && file != null && !File.Exists(file) && !file.StartsWith(System.IO.Path.GetFullPath(Paths.Workspace).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) file = null;
        if (c == null && file != null)
        {
            // a file the agent wrote (or one in the user's project): the canvas shows that file
            c = new CanvasRef { Id = id, Title = string.IsNullOrWhiteSpace(title) ? id : title!.Trim(), Path = file };
            rec.Canvases.Add(c);
            Changed?.Invoke(rec);
        }
        if (c == null)
        {
            // the file name is the id made safe; two ids that clean up the same ("canvas 1" / "canvas-1", or non-Latin
            // names) get -2, -3…: one canvas never writes over another
            var stem = $"{rec.Id[..8]}-{SafeId(id)}";
            var path = System.IO.Path.Combine(Folder, stem + ".html");
            for (int n = 2; rec.Canvases.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)); n++)
                path = System.IO.Path.Combine(Folder, $"{stem}-{n}.html");
            c = new CanvasRef { Id = id, Title = string.IsNullOrWhiteSpace(title) ? id : title!.Trim(), Path = path };
            rec.Canvases.Add(c);
            Changed?.Invoke(rec);
        }
        else if (!string.IsNullOrWhiteSpace(title) && title != c.Title) { c.Title = title!.Trim(); Changed?.Invoke(rec); }
        if (!File.Exists(c.Path)) WriteFile(c.Path, EmptyPage(c.Title));
        return c;
    }

    /// Its window, opened (or brought back from minimized) if needed.
    public CanvasWindow Open(CanvasRef c)
    {
        if (!windows.TryGetValue(c.Id, out var w) || w.IsClosed)
        {
            w = new CanvasWindow(c);
            w.SessionId = rec.Id; w.SessionTitle = rec.Title ?? "";
            var me = w;
            w.ChatSend += (win, _, context, text, images, reply) => ChatRequested?.Invoke(rec, win.Ref.Title, context, text, images, reply);
            w.IconImageMade += () => SetIconImage(c);
            w.LookRequested += (title, icon) =>
            {
                if (icon == null) { SetLook(c, title, null); return; }
                if (icon.Length == 0) { SetLook(c, title, "", ""); return; }
                var (i, col) = ParseIcon(icon);
                SetLook(c, title, i, col ?? "");
            };
            w.Closed += (_, _) => { if (windows.TryGetValue(c.Id, out var cur) && cur == me) windows.Remove(c.Id); };
            windows[c.Id] = w;
            w.Show();
        }
        else
        {
            w.ApplyLook();
            if (w.WindowState == System.Windows.WindowState.Minimized) w.WindowState = System.Windows.WindowState.Normal;
            if (!w.IsVisible) w.Show();
        }
        return w;
    }

    /// A new empty canvas (tray > New canvas).
    public CanvasWindow OpenNew()
    {
        int n = 1;
        while (Find("canvas-" + n) != null) n++;
        return Open(Ensure("canvas-" + n, "Canvas " + n));
    }

    static bool IsAppUrl(string? u) => AppUrl(u) != null;
    /// The address an app canvas of a project folder starts with, before Computah serves its image (no server of the agent's).
    public const string ProjectUrl = "http://127.0.0.1:9/";
    // <canvas-open root="C:\project"/> (url="/a/route" at most): the project itself, served by Computah (no page, no HTML)
    static bool IsProject(HintTag t) => (t.Get("url") is not { } pu || pu.Trim().StartsWith("/")) && t.Get("path") == null && string.IsNullOrWhiteSpace(t.Get("html"))
        && t.Get("root") is { Length: > 0 } r && System.IO.Path.IsPathFullyQualified(r.Trim()) && Directory.Exists(r.Trim());
    internal static string? AppUrl(string? u)
    {
        u = u?.Trim();
        if (string.IsNullOrEmpty(u)) return null;
        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^(localhost|127\.0\.0\.1|\[::1\]|[\w.-]+):\d+(/|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) u = "http://" + u;
        return Uri.TryCreate(u, UriKind.Absolute, out var x) && (x.Scheme == "http" || x.Scheme == "https") ? x.ToString() : null;
    }

    /// The user's project opened on an app canvas directly (a workspace's "Open in canvas"): as the agent's
    /// <canvas-open root="…"/> would. Returns the canvas.
    public CanvasRef? OpenProject(string root, string title)
    {
        var t = new HintTag { Name = "canvas-open" };
        t.Attr["root"] = root; t.Attr["title"] = title;
        Apply(new[] { t });
        return rec.Canvases.LastOrDefault(c => c.Root != null && string.Equals(c.Root, System.IO.Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    /// The computah_canvas tool: the canvas tags applied one by one, each checked first (a canvas or element that isn't
    /// there is said, not made up), and what happened said back, so the agent goes on in the same turn. UI thread.
    public async Task<(string Text, bool Failed, List<CanvasRef> Opened, List<HintTag> Done)> RunTool(string text)
    {
        var tags = new List<HintTag>();
        var f = new HintFilter();
        f.Feed(text, tags);
        f.Flush();
        tags = tags.Where(t => t.Name.StartsWith("canvas-")).ToList();
        var opened = new List<CanvasRef>(); var done = new List<HintTag>();
        if (tags.Count == 0)
            return ("[Computah] Nothing done: no canvas tags in the input. Write them as in your instructions, e.g. " +
                    "<canvas-open path=\"C:\\full\\path\\page.html\" title=\"Page\"/> or <canvas-style canvas=\"page\">.title { color: red; }</canvas-style>.", true, opened, done);
        var lines = new List<string>();
        bool failed = false;
        foreach (var t in tags)
        {
            string? problem;
            try { problem = await Problem(t); }
            catch (Exception ex) { problem = ex.Message; }
            if (problem != null) { lines.Add($"{t.Name}: NOT done: {problem}"); failed = true; continue; }
            try { opened.AddRange(Apply(new[] { t })); done.Add(t); lines.Add(await Outcome(t)); }
            catch (Exception ex) { lines.Add($"{t.Name}: failed: {ex.Message}"); failed = true; }
        }
        return (string.Join("\n", lines), failed, opened, done);
    }

    string Known() => rec.Canvases.Count == 0 ? "there are no canvases yet" : "the canvases are " + string.Join(", ", rec.Canvases.Select(c => $"\"{c.Id}\""));

    /// The canvas a tag is about: its canvas="…" (or id for canvas-icon), else the last one.
    CanvasRef? Target(HintTag t, out string? named)
    {
        named = (t.Get("canvas") ?? (t.Name == "canvas-icon" ? t.Get("id") : null))?.Trim();
        return string.IsNullOrEmpty(named) ? rec.Canvases.LastOrDefault() : Find(named);
    }

    /// Why a tag can't be done as it is (null: it can).
    async Task<string?> Problem(HintTag t)
    {
        string? Body() => t.Get("html");
        switch (t.Name)
        {
            case "canvas-open":
            {
                if (t.Get("root") is { Length: > 0 } root)
                    return System.IO.Path.IsPathFullyQualified(root.Trim()) && Directory.Exists(root.Trim()) ? null : $"the folder {root} doesn't exist (root needs a full path to the app's folder).";
                if (t.Get("url") is { Length: > 0 } u && !IsAppUrl(u) && !u.Trim().StartsWith("/")) return $"\"{u}\" isn't an address (http://localhost:5173/…) or a route (/a/page).";
                if (t.Get("path") is { Length: > 0 } p)
                {
                    if (!System.IO.Path.IsPathFullyQualified(p.Trim())) return "path needs a full path (C:\\…\\page.html).";
                    if (!File.Exists(p.Trim()) && string.IsNullOrWhiteSpace(Body())) return $"there's no file {p}: write the HTML file first, then open it.";
                    return null;
                }
                if (t.Get("id") is { Length: > 0 } id && Find(id) == null && string.IsNullOrWhiteSpace(Body()) && t.Get("url") == null)
                    return $"there's no canvas \"{id}\" to reopen ({Known()}). A new one: path=\"C:\\…\\page.html\" (or root=\"…\" for the user's app).";
                return null;
            }
            case "canvas-add" or "canvas-edit" or "canvas-remove" or "canvas-style" or "canvas-icon":
            {
                var c = Target(t, out var named);
                if (c == null) return named is { Length: > 0 } ? $"there's no canvas \"{named}\" ({Known()})." : "no canvas is open: open one first with canvas-open.";
                var eid = t.Get("id")?.Trim() ?? "";
                if (t.Name is "canvas-add" or "canvas-edit" or "canvas-remove" && eid.Length == 0) return "it needs id=\"…\" (the element's data-cz-id).";
                if (t.Name == "canvas-icon" && string.IsNullOrWhiteSpace(Body())) return "it needs the SVG as its body.";
                if (t.Name == "canvas-add" && string.IsNullOrWhiteSpace(Body())) return "it needs the sketch's HTML as its body.";
                if (t.Name == "canvas-style" && c.Url == null && string.IsNullOrWhiteSpace(Body())) return "it needs CSS rules as its body.";
                if (t.Name is "canvas-edit" or "canvas-remove")
                {
                    if (c.Url != null) return $"\"{c.Id}\" is an app canvas: change it in the project's files (a look first: canvas-style).";
                    var w = Open(c);
                    if (await w.WhereIs(eid) == null)
                    {
                        var ids = w.FileIds();
                        return $"no element with data-cz-id=\"{eid}\" in {System.IO.Path.GetFileName(w.Page)} and no sketch of that id" +
                               (ids.Count > 0 ? $" (ids in the file: {string.Join(", ", ids.Take(40))})." : ". Edit the file with your file tools.");
                    }
                }
                return null;
            }
        }
        return null;
    }

    /// What a tag did, checked on the canvas where it can be.
    async Task<string> Outcome(HintTag t)
    {
        switch (t.Name)
        {
            case "canvas-open":
            {
                var c = (t.Get("id") is { Length: > 0 } id ? Find(id) : null)
                        ?? (t.Get("path") is { Length: > 0 } p ? rec.Canvases.LastOrDefault(x => string.Equals(x.Path, System.IO.Path.GetFullPath(p.Trim()), StringComparison.OrdinalIgnoreCase)) : null)
                        ?? (t.Get("root") is { Length: > 0 } r ? rec.Canvases.LastOrDefault(x => x.Root != null && string.Equals(x.Root, System.IO.Path.GetFullPath(r.Trim()).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) : null)
                        ?? rec.Canvases.LastOrDefault();
                if (c == null) return "canvas-open: done.";
                if (c.Url != null) return $"canvas-open: app canvas \"{c.Id}\" is open (canvas=\"{c.Id}\" in later tags); Computah starts the project's image and shows it.";
                var ids = Open(c).FileIds();
                return $"canvas-open: canvas \"{c.Id}\" shows {c.Path}" + (ids.Count > 0 ? $"; its parts: {string.Join(", ", ids.Take(40))}." : ".");
            }
            case "canvas-style":
            {
                var c = Target(t, out _)!;
                var css = t.Get("html") ?? "";
                if (css.Trim().Length == 0) return $"canvas-style: the looks shown on \"{c.Id}\" were taken away.";
                var miss = await Open(c).Unmatched(css);
                var head = c.Url != null ? $"canvas-style: shown on \"{c.Id}\" now; it stays until the rebuilt page gives the same look (you're told if it doesn't)."
                                         : $"canvas-style: written to the file's <style id=\"cz-styles\"> on \"{c.Id}\".";
                if (miss is ["!"]) return head + " But none of it parsed as CSS rules: check the syntax.";
                if (miss is { Count: > 0 }) return head + " These selectors match nothing on the page now: " + string.Join(", ", miss.Take(12)) + ".";
                return head;
            }
            case "canvas-edit": return $"canvas-edit: \"{t.Get("id")}\" changed on \"{Target(t, out _)!.Id}\".";
            case "canvas-remove": return $"canvas-remove: \"{t.Get("id")}\" removed from \"{Target(t, out _)!.Id}\".";
            case "canvas-add": return $"canvas-add: sketch \"{t.Get("id")}\" floats on \"{Target(t, out _)!.Id}\" for the user to place.";
            case "canvas-icon": return $"canvas-icon: \"{Target(t, out _)!.Id}\" has its new icon.";
        }
        return t.Name + ": done.";
    }

    /// The agent's canvas tags. Returns the canvases it opened (for a chip in the chat).
    public List<CanvasRef> Apply(IEnumerable<HintTag> tags)
    {
        var opened = new List<CanvasRef>();
        foreach (var t in tags)
        {
            double? N(string k) => double.IsNaN(t.Num(k)) ? null : t.Num(k);
            switch (t.Name)
            {
                case "canvas-open" when IsAppUrl(t.Get("url")) || IsProject(t):
                {
                    // the user's project, running: its dev server's address (or none yet: Computah serves it) and its folder
                    var url = AppUrl(t.Get("url")) ?? ProjectUrl + (t.Get("url") ?? "").Trim().TrimStart('/');
                    var rootDir = t.Get("root") is { Length: > 0 } rd && System.IO.Path.IsPathFullyQualified(rd.Trim()) && Directory.Exists(rd.Trim()) ? System.IO.Path.GetFullPath(rd.Trim()).TrimEnd('\\') : null;
                    var id = (t.Get("id") ?? SafeId(t.Get("title") ?? (url.StartsWith(ProjectUrl) && rootDir != null ? System.IO.Path.GetFileName(rootDir) : new Uri(url).Host + "-" + new Uri(url).Port))).Trim();
                    if (Find(id) is { Url: null }) id += "-app";   // a file canvas has that id: a canvas of its own
                    bool isNew = Find(id) == null;
                    if (isNew)
                    {
                        var stage = System.IO.Path.Combine(Folder, $"{rec.Id[..8]}-{SafeId(id)}.stage.json");
                        if (!File.Exists(stage)) WriteFile(stage, CanvasStage.Empty);
                        var nc = Ensure(id, t.Get("title"), stage);
                        nc.Url = url; nc.Root = rootDir; Changed?.Invoke(rec);
                    }
                    var c = Find(id)!;
                    if (!isNew)
                    {
                        if (!string.IsNullOrWhiteSpace(t.Get("title")) && t.Get("title")!.Trim() != c.Title) c.Title = t.Get("title")!.Trim();
                        if (rootDir != null) c.Root = rootDir;
                        Changed?.Invoke(rec);
                    }
                    if (t.Get("icon") != null || t.Get("icon-color") != null) SetLook(c, null, t.Get("icon"), t.Get("icon-color"));
                    var w = Open(c);
                    if (!isNew && t.Get("url") != null) w.AppGo(url);
                    if (isNew) opened.Add(c);
                    break;
                }
                case "canvas-open":
                {
                    var file = t.Get("path") is { Length: > 0 } fp && System.IO.Path.IsPathFullyQualified(fp.Trim()) ? System.IO.Path.GetFullPath(fp.Trim()) : null;
                    var id = (t.Get("id") ?? (file != null ? SafeId(System.IO.Path.GetFileNameWithoutExtension(file)) : "")).Trim();
                    if (id.Length == 0) id = "canvas-" + (rec.Canvases.Count + 1);
                    if (t.Get("id") == null && file != null && rec.Canvases.FirstOrDefault(x => string.Equals(x.Path, file, StringComparison.OrdinalIgnoreCase)) is { } mine) id = mine.Id;
                    else if (t.Get("id") == null && file != null && Find(id) is { } same && !string.Equals(same.Path, file, StringComparison.OrdinalIgnoreCase))
                        for (var n = 2; Find(id) != null; n++) id = SafeId(System.IO.Path.GetFileNameWithoutExtension(file)) + "-" + n;
                    bool isNew = Find(id) == null;
                    var c = Ensure(id, t.Get("title"), file);
                    if (t.Get("icon") != null || t.Get("icon-color") != null) SetLook(c, null, t.Get("icon"), t.Get("icon-color"));
                    var w = Open(c);
                    if (t.Get("html") is { } html && html.Trim().Length > 0) w.Replace(AsDocument(html, c.Title));
                    if (isNew || t.Get("html") != null) opened.Add(c);
                    break;
                }
                case "canvas-icon":
                {
                    var cid = (t.Get("canvas") ?? t.Get("id") ?? rec.Canvases.LastOrDefault()?.Id ?? "").Trim();
                    if (cid.Length == 0 || (t.Get("html") ?? "").Trim().Length == 0) break;
                    Open(Ensure(cid, null)).MakeIcon(t.Get("html")!);
                    break;
                }
                case "canvas-style":
                {
                    var cid = (t.Get("canvas") ?? rec.Canvases.LastOrDefault()?.Id ?? "").Trim();
                    // an app canvas: the look laid over the running app at once, until its dev server shows the source's;
                    // an empty one takes the canvas's looks away (the page shows what the source makes)
                    if (cid.Length > 0 && Find(cid) is { Url: not null } ac)
                    {
                        if ((t.Get("html") ?? "").Trim().Length == 0) Open(ac).DropAllBridges(); else Open(ac).Bridge(t.Get("html")!);
                        break;
                    }
                    if (cid.Length == 0 || (t.Get("html") ?? "").Trim().Length == 0) break;
                    Open(Ensure(cid, null)).Styles(t.Get("html")!);
                    break;
                }
                case "canvas-add" or "canvas-edit" or "canvas-remove":
                {
                    var cid = (t.Get("canvas") ?? rec.Canvases.LastOrDefault()?.Id ?? "").Trim();
                    var eid = (t.Get("id") ?? "").Trim();
                    if (cid.Length == 0 || eid.Length == 0) break;
                    var w = Open(Ensure(cid, null));
                    var html = t.Get("html") ?? "";
                    if (t.Name == "canvas-add") w.Add(eid, html, N("x"), N("y"), N("w"), N("h"), t.Get("baked") is "true" or "yes" or "1");
                    else if (t.Name == "canvas-edit") w.Edit(eid, html);
                    else w.RemoveElement(eid);
                    break;
                }
            }
        }
        return opened;
    }
}
