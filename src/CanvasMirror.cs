using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Assist;

/// The app canvas's image of a project: a git worktree of the repository (its history shared, its source checked out),
/// with every element its templates write marked by where it is (data-cz-src), served by the project's own dev server.
/// What the user, the helper or the agent changes is changed in the image's files, at the marked place; Commit takes
/// the image's difference from where it started (the marks taken out) and merges it into the repository, the way git
/// merges (a 3-way merge per file). The repository is never touched before that.
public sealed class CanvasMirror
{
    public const string Attr = "data-cz-src";
    /// A desktop UI's mark (XAML): an automation property the app's window shows to UI Automation, where the canvas
    /// reads it (a data- attribute isn't XAML). Only ours are taken out: its value is always a .xaml file's place.
    public const string XamlAttr = "AutomationProperties.ItemStatus";
    internal static bool IsXaml(string relOrId) => Regex.IsMatch(relOrId, @"\.a?xaml(:\d+)?$", RegexOptions.IgnoreCase);
    /// The attribute that marks elements in this file (or this mark's file).
    internal static string AttrOf(string relOrId) => IsXaml(relOrId) ? XamlAttr : Attr;
    static readonly Regex AnyMark = new(" (?:" + Regex.Escape(Attr) + "=\"[^\"]*\"|" + Regex.Escape(XamlAttr) + "=\"[^\"]*\\.a?xaml:\\d+\")", RegexOptions.Compiled);
    static readonly Encoding Bytes = Encoding.Latin1;   // a file as its bytes: what's written back is byte for byte

    public string Repo { get; private set; } = "";      // the repository's root (its working tree)
    public string App { get; private set; } = "";       // the app's folder in the repository (the root, or a folder of a monorepo)
    public string Dir { get; private set; } = "";       // the image: the worktree's root
    public string AppDir => Path.Combine(Dir, Path.GetRelativePath(Repo, App) is "." ? "" : Path.GetRelativePath(Repo, App));
    public string Ref { get; private set; } = "";       // where the image's start (its base commit) is kept
    public string Base => Git(Dir, $"rev-parse {Ref}").output.Trim();
    public string? Url { get; private set; }
    Process? server;
    /// The dev server's output (another file when that one is still held by a server that wouldn't stop).
    public string ServerLog => logFile ?? Path.Combine(Path.GetDirectoryName(Dir)!, Path.GetFileName(Dir) + ".server.log");
    string? logFile;

    // ---------- git ----------

    public static (int code, string output, string error) Git(string dir, string args, string? stdin = null, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo("git", "-c core.longpaths=true " + args)   // (an Angular tree's paths pass 260 characters)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null,
            StandardOutputEncoding = Bytes, StandardErrorEncoding = Encoding.UTF8,
        };
        if (stdin != null) psi.StandardInputEncoding = Bytes;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var (k, v) in env ?? new()) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        // its bytes as they are (a reader takes a file's byte-order mark away: every such file looked changed); read
        // from the start (a long answer to a long input would fill the pipe while the input is still being written)
        var ms = new MemoryStream();
        var o = p.StandardOutput.BaseStream.CopyToAsync(ms); var e = p.StandardError.ReadToEndAsync();
        if (stdin != null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
        p.WaitForExit(120_000);
        o.Wait();
        return (p.ExitCode, Bytes.GetString(ms.ToArray()), e.Result);
    }
    static string GitOk(string dir, string args, string? stdin = null, Dictionary<string, string>? env = null)
    {
        var r = Git(dir, args, stdin, env);
        if (r.code != 0) throw new InvalidOperationException($"git {args.Split(' ')[0]}: {r.error.Trim()}");
        return r.output;
    }
    const string Who = "-c user.name=Computah -c user.email=computah@localhost -c commit.gpgsign=false";

    /// The repository a folder is in (its working tree's root), or null: the app canvas needs one.
    public static string? RepoOf(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        var r = Git(folder, "rev-parse --show-toplevel");
        return r.code == 0 && r.output.Trim().Length > 0 ? Path.GetFullPath(r.output.Trim().Replace('/', '\\')) : null;
    }

    // a commit of these files' contents on top of a commit, without touching any working tree (a temporary index)
    static string CommitFiles(string gitDir, string parent, IEnumerable<(string rel, string? text)> files, string message)
    {
        var idx = Path.Combine(Path.GetTempPath(), "cz-index-" + Guid.NewGuid().ToString("N")[..8]);
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = idx };
        try
        {
            GitOk(gitDir, $"read-tree {parent}", null, env);
            foreach (var (rel, text) in files)
            {
                var path = rel.Replace('\\', '/');
                if (text == null) { Git(gitDir, $"update-index --force-remove -- \"{path}\"", null, env); continue; }
                var blob = GitOk(gitDir, "hash-object -w --stdin", text).Trim();
                GitOk(gitDir, $"update-index --add --cacheinfo 100644,{blob},\"{path}\"", null, env);
            }
            var tree = GitOk(gitDir, "write-tree", null, env).Trim();
            return GitOk(gitDir, $"{Who} commit-tree {tree} -p {parent} -m \"{message}\"").Trim();
        }
        finally { try { File.Delete(idx); } catch { } }
    }

    /// The text of a file at a commit (null: not there).
    public string? AtBase(string rel, string? commit = null)
    {
        var r = Git(Dir, $"cat-file blob {commit ?? Ref}:\"{rel.Replace('\\', '/')}\"");
        return r.code == 0 ? OnDisk(rel, r.output, CrlfOnDisk(new[] { rel })) : null;
    }

    // ---------- line endings: a start read as git writes it on disk ----------
    // git keeps text with LF and may write it with CRLF (core.autocrlf=true, Git for Windows' default; core.eol=crlf;
    // an eol=crlf attribute). The image's and the project's files are read as they are on disk, so a start read from
    // git is made the same: otherwise every file looks changed and every commit a clash with the project.
    readonly Dictionary<string, bool> crlfOf = new(StringComparer.OrdinalIgnoreCase);
    string? autocrlf, coreEol;

    /// The files (of these) git writes with CRLF on disk.
    HashSet<string> CrlfOnDisk(IEnumerable<string> rels)
    {
        lock (crlfOf)
        {
            autocrlf ??= Git(Dir, "config --get core.autocrlf").output.Trim().ToLowerInvariant();
            coreEol ??= Git(Dir, "config --get core.eol").output.Trim().ToLowerInvariant();
            var all = rels.Select(r => r.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var ask = all.Where(r => !crlfOf.ContainsKey(r)).ToList();
            if (ask.Count > 0)
            {
                // "<path>\0<attribute>\0<value>\0" for each path and attribute (paths as git's bytes)
                var attrs = new Dictionary<string, (string? text, string? eol)>(StringComparer.OrdinalIgnoreCase);
                var o = Git(Dir, "check-attr -z --stdin text eol", string.Concat(ask.Select(r => Encode(r) + "\0"))).output.Split('\0');
                for (var i = 0; i + 2 < o.Length; i += 3)
                {
                    attrs.TryGetValue(o[i], out var a);
                    attrs[o[i]] = o[i + 1] == "text" ? (o[i + 2], a.eol) : o[i + 1] == "eol" ? (a.text, o[i + 2]) : a;
                }
                foreach (var r in ask)
                {
                    var (text, eol) = attrs.GetValueOrDefault(Encode(r));
                    crlfOf[r] = text != "unset" && (eol == "crlf" || eol != "lf" && (autocrlf == "true" || text is "set" or "auto" && coreEol == "crlf"));
                }
            }
            return all.Where(r => crlfOf[r]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// A file's text from git as it is on disk: LF made CRLF where git writes CRLF (text git stored with a CR already,
    /// or binary, as it is: git leaves those too).
    static string OnDisk(string rel, string text, HashSet<string> crlf) =>
        !crlf.Contains(rel.Replace('\\', '/')) || text.IndexOf('\r') >= 0 || text.IndexOf('\0') >= 0 || text.IndexOf('\n') < 0 ? text : text.Replace("\n", "\r\n");

    // ---------- a new project: a prototype to start from ----------

    /// The folder is new (empty, or nothing but a .git): nothing to mirror yet.
    public static bool IsNew(string folder) =>
        Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any(e => Path.GetFileName(e) is not (".git" or ".gitignore"));

    /// A new project's prototype: a page, its stylesheet and its script (no install, served as they are), in a git
    /// repository with a first commit, so the canvas has an original to make its image of.
    public static void Starter(string folder, string title)
    {
        var t = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "New project" : title);
        void W(string rel, string text) => File.WriteAllText(Path.Combine(folder, rel), text.Replace("\r\n", "\n"), new UTF8Encoding(false));
        W("index.html", $"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{t}</title>
  <link rel="stylesheet" href="styles.css">
</head>
<body>
  <header class="top">
    <strong class="brand">{t}</strong>
    <nav>
      <a href="#">Home</a>
      <a href="#about">About</a>
    </nav>
  </header>
  <main>
    <section class="hero">
      <h1>{t}</h1>
      <p class="lead">A first page to shape: change its words, move its parts, ask for what you want.</p>
      <button class="primary" type="button">Get started</button>
    </section>
    <section class="cards">
      <article class="card"><h2>First</h2><p>Something this project does.</p></article>
      <article class="card"><h2>Second</h2><p>Something else it does.</p></article>
      <article class="card"><h2>Third</h2><p>And one more.</p></article>
    </section>
  </main>
  <footer class="foot">Made with Computah</footer>
  <script src="app.js"></script>
</body>
</html>

""");
        W("styles.css", """
:root { --ink: #1f2937; --muted: #6b7280; --accent: #4f46e5; --paper: #ffffff; --bg: #f6f7fb; --line: #e5e7eb; }
* { box-sizing: border-box; }
body { margin: 0; font-family: "Segoe UI", system-ui, sans-serif; color: var(--ink); background: var(--bg); }
.top { display: flex; align-items: center; justify-content: space-between; padding: 14px 32px; background: var(--paper); border-bottom: 1px solid var(--line); position: sticky; top: 0; }
.top nav { display: flex; gap: 16px; }
.top a { color: var(--muted); text-decoration: none; }
main { max-width: 960px; margin: 0 auto; padding: 48px 24px; }
.hero h1 { font-size: 40px; margin: 0 0 12px; }
.lead { color: var(--muted); font-size: 18px; margin: 0 0 24px; }
.primary { background: var(--accent); color: #fff; border: 0; border-radius: 8px; padding: 10px 18px; font-size: 15px; cursor: pointer; }
.cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 16px; margin-top: 48px; }
.card { background: var(--paper); border: 1px solid var(--line); border-radius: 10px; padding: 18px; }
.card h2 { font-size: 18px; margin: 0 0 6px; }
.card p { color: var(--muted); margin: 0; }
.foot { text-align: center; color: var(--muted); padding: 32px; }

""");
        W("app.js", "document.querySelector('.primary')?.addEventListener('click', () => document.querySelector('.cards')?.scrollIntoView({ behavior: 'smooth' }));\n");
        if (!Directory.Exists(Path.Combine(folder, ".git"))) GitOk(folder, "init -q");
        GitOk(folder, "add -A");
        GitOk(folder, $"{Who} commit -qm \"Prototype by Computah\"");
    }

    // ---------- the image: made once, then kept ----------

    /// The image of the app in this folder: made (a worktree from the repository as it is now, its uncommitted work
    /// included) or found again; its files marked.
    public static CanvasMirror Open(string appFolder, string id, string home, Action<string>? step = null)
    {
        step ??= _ => { };
        var repo = RepoOf(appFolder) ?? throw new InvalidOperationException("not a git repository");
        var m = new CanvasMirror { Repo = repo, App = Path.GetFullPath(appFolder).TrimEnd('\\') };
        var key = Regex.Replace(Path.GetFileName(repo), @"[^\w.-]", "_") + "-" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(repo.ToLowerInvariant() + "|" + id)))[..8].ToLowerInvariant();
        m.Dir = Path.Combine(home, key);
        m.Ref = "refs/computah/" + key;
        if (Git(repo, "rev-parse --verify HEAD").code != 0) throw new InvalidOperationException("the repository has no commit yet");
        var known = Git(repo, "worktree list --porcelain").output.Contains(m.Dir.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) && Directory.Exists(m.Dir);
        if (!known || Git(repo, $"rev-parse --verify {m.Ref}").code != 0)
        {
            if (Directory.Exists(m.Dir)) { step("Removing an old image"); Discard(repo, m.Dir); }
            Git(repo, "worktree prune");
            step("Taking the project as it is now (uncommitted work included)");
            var start = m.Snapshot();
            GitOk(repo, $"update-ref {m.Ref} {start}");
            Directory.CreateDirectory(home);
            step("Making the image: a git worktree in " + m.Dir);
            GitOk(repo, $"worktree add --detach \"{m.Dir}\" {start}");
            m.CopyIgnoredSetup();
        }
        else
        {
            step("Using the image made before: " + m.Dir);
            // what the project did while no canvas watched it (an edit, a pull, a branch switch): taken in first
            var drifted = m.Drifted();
            if (drifted.Count > 0) step($"Taking in {drifted.Count} change{(drifted.Count == 1 ? "" : "s")} the project had since");
            try { foreach (var f in m.FollowMany(drifted)) if (f.clash) m.Clashed.Add(f.rel); } catch { }
        }
        step("Linking the project's packages (never copied)");
        m.LinkModules();
        m.Prototype ??= CanvasPrototype.For(m.AppDir, m.App);
        if (m.Prototype != null) step("Runs as: " + m.Prototype.Name + (m.Prototype.BuiltIn ? "" : " (a prototype your agent made)"));
        step("Marking where each element is in the source");
        m.MarkAll();
        return m;
    }

    // the repository's working tree as a commit: HEAD with what isn't committed (changed and new files, not the ignored)
    string Snapshot()
    {
        var head = GitOk(Repo, "rev-parse HEAD").Trim();
        var files = new List<(string, string?)>();
        foreach (var line in GitOk(Repo, "status --porcelain -z --untracked-files=all").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length < 4) continue;
            var rel = line[3..];
            var full = Path.Combine(Repo, rel.Replace('/', '\\'));
            if (Directory.Exists(full)) continue;
            files.Add((rel, File.Exists(full) ? Bytes.GetString(File.ReadAllBytes(full)) : null));
        }
        return files.Count == 0 ? head : CommitFiles(Repo, head, files, "Computah: the working tree as the canvas started");
    }

    // what a dev server needs and git doesn't keep: env files
    void CopyIgnoredSetup()
    {
        foreach (var d in new[] { Repo, App }.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var f in Directory.EnumerateFiles(d, ".env*"))
            {
                var to = Path.Combine(Dir, Path.GetRelativePath(Repo, f));
                if (!File.Exists(to)) File.Copy(f, to);
            }
    }

    /// An image's worktree removed. Its links (junctions to the repository's node_modules) are taken out FIRST, by
    /// themselves: anything that deletes a folder recursively (git worktree remove, Directory.Delete) would otherwise go
    /// through them and delete the repository's own packages.
    public static void Discard(string repo, string dir)
    {
        Unlink(dir);
        Git(repo, $"worktree remove --force \"{dir}\"");
        Unlink(dir);
        if (Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch { }
        Git(repo, "worktree prune");
    }
    /// Every junction or link inside an image (not followed), removed as a link only.
    public static void Unlink(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var stack = new Stack<string>(); stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            IEnumerable<string> subs; try { subs = Directory.EnumerateDirectories(d).ToList(); } catch { continue; }
            foreach (var sd in subs)
            {
                FileAttributes a; try { a = File.GetAttributes(sd); } catch { continue; }
                if ((a & FileAttributes.ReparsePoint) != 0) { try { Directory.Delete(sd, false); } catch (Exception ex) { Paths.Log("image unlink: " + ex.Message); } continue; }   // the link, not what it points at
                if (Path.GetFileName(sd) is ".git" or "node_modules") continue;
                stack.Push(sd);
            }
        }
    }

    // node_modules: the repository's own, linked (a junction), never copied
    void LinkModules()
    {
        foreach (var d in new[] { Repo, App }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var from = Path.Combine(d, "node_modules"); var to = Path.Combine(Dir, Path.GetRelativePath(Repo, d), "node_modules");
            if (!Directory.Exists(from) || Directory.Exists(to)) continue;
            var p = Process.Start(new ProcessStartInfo("cmd", $"/c mklink /J \"{to}\" \"{from}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            p?.WaitForExit(10000);
        }
    }

    // ---------- marks: where each element is ----------

    static readonly HashSet<string> Markup = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".vue", ".svelte", ".tsx", ".jsx", ".ts", ".js", ".astro", ".cshtml", ".razor", ".php", ".jinja", ".j2", ".hbs", ".njk", ".erb" };
    static readonly HashSet<string> NoMark = new(StringComparer.OrdinalIgnoreCase)
    { "ng-template", "ng-container", "ng-content", "template", "slot", "script", "style", "html", "head", "body", "meta", "link", "title", "base", "router-outlet", "transition", "keep-alive", "component", "teleport", "suspense",
      "partial", "environment", "cache", "text", "noscript" };   // (Razor's tag helpers and <text>: not elements)

    (DateTime at, List<string> list)? markable;
    public IEnumerable<string> MarkableFiles()
    {
        if (markable is { } mk && DateTime.UtcNow - mk.at < TimeSpan.FromSeconds(3)) return mk.list;
        var l = MarkableNow().ToList();
        markable = (DateTime.UtcNow, l);
        return l;
    }
    IEnumerable<string> MarkableNow()
    {
        var appRel = Path.GetRelativePath(Repo, App).Replace('\\', '/');
        foreach (var rel in GitOk(Dir, "ls-files -z --cached --others --exclude-standard").Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct())
        {
            if (appRel != "." && !rel.StartsWith(appRel + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!IsMarkable(rel) || Regex.IsMatch(rel, @"(^|/)(node_modules|dist|build|bin|obj|\.angular|e2e|cypress|__tests__)/|\.(spec|test|stories|d|min)\.\w+$", RegexOptions.IgnoreCase)) continue;
            if (Framework && Regex.IsMatch(rel, @"(^|/)index\.html$|(^|/)public/", RegexOptions.IgnoreCase)) continue;
            if (!Framework && Path.GetExtension(rel) is ".js" or ".ts") continue;   // (plain scripts: their strings aren't templates)
            yield return rel;
        }
    }

    /// A file whose elements get marks: by its prototype's list, or (Computah's own prototypes) every template kind.
    internal bool IsMarkable(string rel) => (Prototype?.MarkSet ?? Markup).Contains(Path.GetExtension(rel));

    bool? framework;
    /// A JavaScript app (its pages made by components): public/ holds assets, index.html is a shell. Otherwise (a site
    /// served as it is, by ASP.NET, a static server…) its HTML files are its pages.
    public bool Framework => framework ??= File.Exists(Path.Combine(App, "package.json")) &&
        Regex.IsMatch(File.ReadAllText(Path.Combine(App, "package.json")), "\"(react|vue|svelte|@angular/core|preact|solid-js|next|nuxt|astro|lit)\"");
    /// How this project runs and is marked (null: none fits it yet: the user's agent can write one).
    public CanvasPrototype? Prototype { get; set; }
    /// The dev server shows a source change by itself (hot replacement or a reload of its own).
    public bool LiveReload { get; private set; }

    internal void MarkAll()
    {
        foreach (var rel in MarkableFiles()) Mark(rel);
    }

    /// The file's elements marked (those already marked keep theirs); written only if it changes.
    public void Mark(string rel)
    {
        var full = Path.Combine(Dir, rel.Replace('/', '\\'));
        if (!File.Exists(full)) return;
        var t = Bytes.GetString(File.ReadAllBytes(full));
        var m = Marked(rel.Replace('\\', '/'), t);
        if (m != t) File.WriteAllBytes(full, Bytes.GetBytes(m));
    }

    /// The text with each element's opening tag marked by where it is (file:n, n counting from the file's highest).
    internal static string Marked(string rel, string t)
    {
        var ext = Path.GetExtension(rel).ToLowerInvariant();
        if (ext is ".xaml" or ".axaml") return MarkedXaml(rel, t);
        var regions = ext switch
        {
            ".vue" => TemplateBlock(t),
            ".ts" or ".js" => InlineTemplates(t),
            _ when Markup.Contains(ext) => new List<(int, int)> { (0, t.Length) },
            _ => new()
        };
        if (regions.Count == 0) return t;
        bool jsx = ext is ".tsx" or ".jsx";
        var skip = Skipped(ext, t);
        int n = Regex.Matches(t, Regex.Escape(Attr) + "=\"" + Regex.Escape(rel) + @":(\d+)""").Select(x => int.Parse(x.Groups[1].Value)).DefaultIfEmpty(0).Max();
        var sb = new StringBuilder(t.Length + 2048);
        int last = 0;
        foreach (var (from, to) in regions)
        {
            foreach (Match tag in Regex.Matches(t[..to], @"<([a-zA-Z][\w-]*(?::[\w-]+)?)(?=[\s/>])").Where(x => x.Index >= from))
            {
                var name = tag.Groups[1].Value;
                if (NoMark.Contains(name) || name.Contains(':')) continue;
                if (char.IsUpper(name[0])) continue;   // a component: its own file marks its elements
                if (jsx && !JsxTag(t, tag.Index)) continue;
                if (skip.Any(r => tag.Index >= r.a && tag.Index < r.z)) continue;
                if (!jsx && InsideComment(t, tag.Index)) continue;
                int end = OpenEnd(t, tag.Index);
                if (end < 0) continue;
                if (t.IndexOf(Attr + "=", tag.Index, end - tag.Index, StringComparison.Ordinal) >= 0) continue;   // marked already
                int at = tag.Index + 1 + name.Length;
                sb.Append(t, last, at - last).Append(' ').Append(Attr).Append("=\"").Append(rel).Append(':').Append(++n).Append('"');
                last = at;
            }
        }
        sb.Append(t, last, t.Length - last);
        return sb.ToString();
    }

    // the controls of a XAML UI that UI Automation shows (a panel or a shape has no automation part: nothing to mark;
    // a resource, a style or a setter can't take the property at all)
    static readonly HashSet<string> XamlParts = new(StringComparer.Ordinal)
    {
        "Window", "UserControl", "Page", "Button", "TextBlock", "TextBox", "Label", "CheckBox", "RadioButton", "ComboBox", "ComboBoxItem", "ListBox", "ListBoxItem",
        "ListView", "ListViewItem", "Image", "Slider", "ProgressBar", "Menu", "MenuItem", "TabControl", "TabItem", "Expander", "GroupBox", "ToggleButton", "RepeatButton",
        "PasswordBox", "RichTextBox", "DataGrid", "TreeView", "TreeViewItem", "StatusBar", "StatusBarItem", "ToolBar", "ScrollViewer", "DatePicker", "Calendar",
        "GridSplitter", "Separator", "ContentControl", "ItemsControl", "HeaderedContentControl", "Hyperlink", "Frame", "DocumentViewer", "MediaElement",
        "SelectableTextBlock", "NumericUpDown", "SplitButton", "DropDownButton", "ToggleSwitch", "AutoCompleteBox", "HyperlinkButton", "NumberBox", "InfoBar",
    };

    static string MarkedXaml(string rel, string t)
    {
        int n = Regex.Matches(t, Regex.Escape(XamlAttr) + "=\"" + Regex.Escape(rel) + @":(\d+)""").Select(x => int.Parse(x.Groups[1].Value)).DefaultIfEmpty(0).Max();
        var sb = new StringBuilder(t.Length + 2048);
        int last = 0;
        foreach (Match tag in Regex.Matches(t, @"<([A-Za-z]\w*)(?=[\s/>])"))
        {
            if (!XamlParts.Contains(tag.Groups[1].Value) || InsideComment(t, tag.Index)) continue;
            int end = OpenEnd(t, tag.Index);
            if (end < 0) continue;
            if (t.IndexOf(XamlAttr + "=", tag.Index, end - tag.Index, StringComparison.Ordinal) >= 0) continue;   // marked already, or the app's own
            int at = tag.Index + tag.Length;
            sb.Append(t, last, at - last).Append(' ').Append(XamlAttr).Append("=\"").Append(rel).Append(':').Append(++n).Append('"');
            last = at;
        }
        sb.Append(t, last, t.Length - last);
        return sb.ToString();
    }

    // where a template isn't markup: scripts and styles, Astro's frontmatter, Razor's code blocks, PHP's code
    static List<(int a, int z)> Skipped(string ext, string t)
    {
        var r = new List<(int, int)>();
        void Pairs(string open, string close, bool fromTagEnd = false)
        {
            for (int i = t.IndexOf(open, StringComparison.OrdinalIgnoreCase); i >= 0; i = t.IndexOf(open, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                var a = fromTagEnd ? Math.Max(i + 1, t.IndexOf('>', i) + 1) : i;
                var z = t.IndexOf(close, a, StringComparison.OrdinalIgnoreCase);
                r.Add((a, z < 0 ? t.Length : z));
                if (z < 0) break;
                i = z;
            }
        }
        if (ext is not (".tsx" or ".jsx" or ".ts" or ".js")) { Pairs("<script", "</script", true); Pairs("<style", "</style", true); }
        if (ext == ".astro" && t.StartsWith("---")) { var z = t.IndexOf("\n---", 3, StringComparison.Ordinal); if (z > 0) r.Add((0, z + 4)); }
        if (ext == ".php") Pairs("<?", "?>");
        if (ext is ".razor" or ".cshtml")
            foreach (Match m in Regex.Matches(t, @"@(code|functions)\s*\{"))
            {
                int depth = 0, i = m.Index + m.Length - 1;
                for (; i < t.Length; i++) { if (t[i] == '{') depth++; else if (t[i] == '}' && --depth == 0) break; }
                r.Add((m.Index, i));
            }
        return r;
    }

    /// The marks taken out: the file as the project has it.
    public static string Unmarked(string t) => AnyMark.Replace(t, "");

    static List<(int, int)> TemplateBlock(string t)
    {
        var a = t.IndexOf("<template", StringComparison.Ordinal); var z = t.LastIndexOf("</template>", StringComparison.Ordinal);
        return a >= 0 && z > a ? new() { (OpenEnd(t, a) + 1, z) } : new();
    }
    // Angular's inline templates: template: `…`
    static List<(int, int)> InlineTemplates(string t)
    {
        var r = new List<(int, int)>();
        foreach (Match m in Regex.Matches(t, @"\btemplate\s*:\s*`"))
        {
            int a = m.Index + m.Length, z = a;
            while (z < t.Length && t[z] != '`') { if (t[z] == '\\') z++; z++; }
            if (z < t.Length) r.Add((a, z));
        }
        return r;
    }
    // JSX, not a type argument (useState<string>) or a comparison (i<n): what comes before a tag in JSX
    static bool JsxTag(string t, int i)
    {
        int a = i - 1; while (a >= 0 && char.IsWhiteSpace(t[a])) a--;
        if (a < 0) return true;
        if ("(>}?:,=[&|{".Contains(t[a])) return true;
        return a >= 5 && t.Substring(a - 5, 6) == "return";
    }
    static bool InsideComment(string t, int i)
    {
        var open = t.LastIndexOf("<!--", i, StringComparison.Ordinal);
        return open >= 0 && t.IndexOf("-->", open, StringComparison.Ordinal) is var close && (close < 0 || close > i);
    }

    // ---------- an element by its mark: its tag, its content, its end ----------

    static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase) { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr" };

    /// Where its opening tag ends (the '>'), quotes and braces skipped; -1 if it doesn't.
    internal static int OpenEnd(string t, int lt)
    {
        int depth = 0; char q = '\0';
        for (int i = lt + 1; i < t.Length; i++)
        {
            var c = t[i];
            if (q != '\0') { if (c == q) q = '\0'; continue; }
            if (c is '"' or '\'') { q = c; continue; }
            if (c == '{') depth++;
            else if (c == '}') depth--;
            else if (c == '>' && depth <= 0) return i;
            else if (c == '<' && depth <= 0 && i > lt + 1) return -1;
        }
        return -1;
    }

    public sealed record Element(string File, int Start, int OpenEnd, int ContentEnd, int End, string Name)
    {
        public bool SelfClosed => ContentEnd == OpenEnd + 1 && End == OpenEnd + 1;
    }

    /// The element marked id in this text: its start, its opening tag's end, where its content ends, where it ends.
    internal static Element? Find(string rel, string t, string id)
    {
        var at = t.IndexOf($"{AttrOf(id)}=\"{id}\"", StringComparison.Ordinal);
        if (at < 0) return null;
        return ElementAt(rel, t, t.LastIndexOf('<', at));
    }

    /// The element whose opening tag starts at lt ('<').
    internal static Element? ElementAt(string rel, string t, int lt)
    {
        if (lt < 0) return null;
        var nm = Regex.Match(t[(lt + 1)..], @"^[\w-]+").Value;
        var oe = OpenEnd(t, lt);
        if (oe < 0 || nm.Length == 0) return null;
        if (t[oe - 1] == '/' || Void.Contains(nm)) return new Element(rel, lt, oe, oe + 1, oe + 1, nm);
        // its matching close: the same name opened and closed inside it
        int depth = 1, i = oe + 1;
        var rx = new Regex(@"<(/?)" + Regex.Escape(nm) + @"(?=[\s/>])");
        while (true)
        {
            var m = rx.Match(t, i);
            if (!m.Success) return null;
            if (m.Groups[1].Value == "/") { if (--depth == 0) { var close = t.IndexOf('>', m.Index); return close < 0 ? null : new Element(rel, lt, oe, m.Index, close + 1, nm); } }
            else { var e2 = OpenEnd(t, m.Index); if (e2 > 0 && t[e2 - 1] != '/') depth++; }
            i = m.Index + m.Length;
        }
    }

    // ---------- exact edits of a marked element (null: it can't be said for certain) ----------

    /// Its words: the run in its own content (not inside a child tag, not in a binding).
    internal static string? SetText(string t, Element e, string from, string to)
    {
        if (from.Length == 0 || to.Contains('<') || to.Contains('{') || to.Contains('}')) return null;
        if (IsXaml(e.File))
        {
            // a XAML control's words are mostly an attribute: Text="…", Content="…", Header="…", Title="…"
            static string X(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
            var open = t[e.Start..(e.OpenEnd + 1)];
            var hits = Regex.Matches(open, @"\s(?:Text|Content|Header|Title|ToolTip|PlaceholderText|Watermark)\s*=\s*""([^""]*)""").Where(x => x.Groups[1].Value == Encode(X(from))).ToList();
            if (hits.Count == 1) { var at = e.Start + hits[0].Groups[1].Index; return t[..at] + Encode(X(to)) + t[(at + hits[0].Groups[1].Length)..]; }
            if (hits.Count > 1) return null;
        }
        var content = t[(e.OpenEnd + 1)..e.ContentEnd];
        foreach (var f in new[] { Encode(from), from }.Distinct())
        {
            var hits = AllIndexes(content, f).Where(i => OwnText(content, i)).ToList();
            if (hits.Count != 1) continue;
            var at = e.OpenEnd + 1 + hits[0];
            return t[..at] + (f == Encode(from) ? Encode(to) : to) + t[(at + f.Length)..];   // (UTF-8 bytes, or a Latin-1 file's own)
        }
        return null;
    }
    static string Encode(string s) => Bytes.GetString(Encoding.UTF8.GetBytes(s));
    static IEnumerable<int> AllIndexes(string s, string f) { for (int i = s.IndexOf(f, StringComparison.Ordinal); i >= 0; i = s.IndexOf(f, i + 1, StringComparison.Ordinal)) yield return i; }
    // text of the element itself: not inside a child's tag, not in {{ }} or { }
    static bool OwnText(string c, int i)
    {
        int lt = c.LastIndexOf('<', i), gt = c.LastIndexOf('>', i);
        if (lt > gt) return false;
        int o = c.LastIndexOf('{', i), cl = c.LastIndexOf('}', i);
        return o <= cl;
    }

    /// Words that aren't the element's own markup but a string the code gives it (a component's prop, a data list's
    /// field): changed where that string is, when it's in the app's sources exactly once, as a value (="…", : '…'),
    /// never in a comparison. Null: not found once.
    public (string rel, string before, string after)? SetLiteral(string from, string to)
    {
        if (from.Length < 2 || to.IndexOfAny(new[] { '"', '\'', '`', '\\', '{', '}', '<' }) >= 0) return null;
        var f = Encode(from);
        var rx = new Regex(@"(?<![=!<>])([=:\[{(,]|=>)\s*([""'])" + Regex.Escape(f) + @"\2");
        (string rel, string text, Match m)? one = null;
        foreach (var rel in MarkableFiles().Concat(DataFiles()))
        {
            var t = Read(rel); if (t == null) continue;
            foreach (Match m in rx.Matches(t)) { if (one != null) return null; one = (rel, t, m); }
        }
        if (one is not { } o) return null;
        var g = o.m.Groups[2];
        var at = g.Index + 1;
        return (o.rel, o.text, o.text[..at] + Encode(to) + o.text[(at + f.Length)..]);
    }
    // the app's sources that may hold the words a page shows: its code and data files (not tests, config or builds)
    IEnumerable<string> DataFiles()
    {
        var appRel = Path.GetRelativePath(Repo, App).Replace('\\', '/');
        var marked = MarkableFiles().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in GitOk(Dir, "ls-files -z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (appRel != "." && !rel.StartsWith(appRel + "/", StringComparison.OrdinalIgnoreCase) || marked.Contains(rel)) continue;
            if (!Regex.IsMatch(rel, @"\.(ts|js|mjs|json|cs|py|php|rb|yml|yaml)$", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(rel, @"(^|/)(node_modules|dist|build|bin|obj|tests?|__tests__|e2e|migrations|\.\w+)/|\.(spec|test|d|min|config)\.\w+$|(^|/)(package(-lock)?|tsconfig[\w.]*|angular|nx|project|composer(\.lock)?|appsettings[\w.]*|launchSettings|nuxt\.config|vite\.config|astro\.config|svelte\.config|next\.config|settings)\.\w+$|(^|/)(manage|wsgi|asgi)\.py$", RegexOptions.IgnoreCase)) continue;
            yield return rel;
        }
    }

    /// One of its attributes, a plain value (not one bound to code).
    internal static string? SetAttr(string t, Element e, string name, string value, bool jsx)
    {
        if (value.Contains('"') || value.Contains('{')) return null;
        if (jsx && name == "class") name = "className";
        var open = t[e.Start..(e.OpenEnd + 1)];
        if (Regex.IsMatch(open, @"[\s\[:(]" + Regex.Escape(name) + @"\]?\s*=\s*\{") || Regex.IsMatch(open, @"\[(attr\.)?" + Regex.Escape(name) + @"\]")) return null;   // bound
        var m = Regex.Match(open, @"(\s" + Regex.Escape(name) + @"\s*=\s*"")([^""]*)("")");
        var v = Encode(value);
        string next = m.Success ? open[..m.Groups[2].Index] + v + open[(m.Groups[2].Index + m.Groups[2].Length)..]
                                : open.Insert(1 + e.Name.Length, $" {name}=\"{v}\"");
        return t[..e.Start] + next + t[(e.OpenEnd + 1)..];
    }

    // the XAML controls that take only some looks: a picture (no words, no frame), a link in text (no box), plain text (no frame)
    internal static bool XamlTakes(string tag, string property) => tag switch
    {
        "Image" or "MediaElement" => property is "Width" or "Height" or "Margin" or "Opacity",
        "Hyperlink" => property is "Foreground" or "Background" or "FontSize" or "FontWeight" or "FontStyle" or "FontFamily",
        "TextBlock" or "SelectableTextBlock" => !property.StartsWith("Border"),
        "Separator" => property is "Width" or "Height" or "Margin" or "Opacity" or "Background",
        _ => true,
    };
    // the XAML controls that hold one child (a second one doesn't build)
    // the XAML elements that hold any number of children: a copy or a move is written only among theirs
    internal static readonly HashSet<string> XamlPanels = new(StringComparer.Ordinal)
    { "StackPanel", "WrapPanel", "DockPanel", "UniformGrid", "VirtualizingStackPanel", "RelativePanel", "StackLayout", "VerticalStackLayout", "HorizontalStackLayout",
      "ListBox", "ListView", "ItemsControl", "ComboBox", "Menu", "MenuItem", "ContextMenu", "ToolBar", "StatusBar", "TabControl", "TreeView", "TreeViewItem" };

    /// The tag of the element that holds the one starting at `at` (null: none, or the text isn't plain XML there).
    internal static string? ParentTag(string t, int at)
    {
        var open = new Stack<string>();
        for (var i = t.IndexOf('<'); i >= 0 && i < at; i = t.IndexOf('<', i + 1))
        {
            if (string.CompareOrdinal(t, i, "<!--", 0, 4) == 0) { var z = t.IndexOf("-->", i, StringComparison.Ordinal); if (z < 0) return null; i = z; continue; }
            if (i + 1 < t.Length && t[i + 1] is '?' or '!') continue;
            if (i + 1 < t.Length && t[i + 1] == '/')
            {
                var close = Regex.Match(t[(i + 2)..Math.Min(t.Length, i + 200)], @"^[\w:.]+").Value;
                if (open.Count > 0 && open.Peek() == close) open.Pop();
                continue;
            }
            var name = Regex.Match(t[(i + 1)..Math.Min(t.Length, i + 200)], @"^[\w:.]+").Value;
            var end = OpenEnd(t, i);
            if (name.Length == 0 || end < 0) continue;
            if (t[end - 1] != '/') open.Push(name);
            i = end;
        }
        return open.Count > 0 ? open.Peek() : null;
    }

    internal static readonly HashSet<string> XamlOneChild = new(StringComparer.Ordinal)
    { "Window", "UserControl", "Page", "Button", "Label", "CheckBox", "RadioButton", "ToggleButton", "RepeatButton", "ScrollViewer", "GroupBox", "Expander",
      "TabItem", "ContentControl", "HeaderedContentControl", "ListBoxItem", "ListViewItem", "ComboBoxItem", "Frame", "StatusBarItem", "HyperlinkButton", "SplitButton", "DropDownButton" };

    /// The name (x:Name) a XAML element has, when the app's code uses it (taking it out wouldn't build).
    internal string? NameInCode(string t, Element e)
    {
        var nm = Regex.Match(t[e.Start..(e.OpenEnd + 1)], @"\s(?:x:)?Name\s*=\s*""([^""]+)""");
        if (!nm.Success) return null;
        if (!Regex.IsMatch(nm.Groups[1].Value, @"^\w+$")) return nm.Groups[1].Value;   // (an odd name: not taken out by hand)
        var hit = Git(Dir, $"grep --untracked -l -w -e {nm.Groups[1].Value} -- *.cs");
        return hit.code == 0 && hit.output.Trim().Length > 0 ? nm.Groups[1].Value : null;
    }

    /// A CSS look said as a XAML control's property (color → Foreground, margin → Margin…); null: no exact one.
    internal static (string name, string value)? XamlStyle(string prop, string v)
    {
        v = v.Trim().Replace("!important", "").Trim();
        if (v.Length == 0) return null;
        static string? N(string s) => Regex.Match(s, @"^(-?\d+(?:\.\d+)?)(px)?$") is { Success: true } m ? m.Groups[1].Value : null;
        string? Thick()
        {
            var a = v.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(N).ToArray();
            if (a.Any(x => x == null)) return null;
            return a.Length switch { 1 => a[0], 2 => $"{a[1]},{a[0]}", 3 => $"{a[1]},{a[0]},{a[1]},{a[2]}", 4 => $"{a[3]},{a[0]},{a[1]},{a[2]}", _ => null };   // (CSS: top right bottom left; XAML: left top right bottom)
        }
        (string, string)? As(string name, string? value) => value == null ? null : (name, value);
        return prop.ToLowerInvariant() switch
        {
            "color" => As("Foreground", XamlColor(v)),
            "background" or "background-color" => As("Background", XamlColor(v)),
            "border-color" => As("BorderBrush", XamlColor(v)),
            "border-width" => As("BorderThickness", Thick()),
            "font-size" => As("FontSize", N(v)),
            "font-weight" => As("FontWeight", v.ToLowerInvariant() switch { "bold" or "700" => "Bold", "600" => "SemiBold", "500" => "Medium", "normal" or "400" => "Normal", "300" => "Light", "800" => "ExtraBold", "900" => "Black", "100" or "200" => "Thin", _ => null }),
            "font-style" => As("FontStyle", v is "italic" ? "Italic" : v is "normal" ? "Normal" : null),
            "font-family" => As("FontFamily", Regex.Match(v, @"^\s*[""']?([\w ]+?)[""']?\s*(,|$)") is { Success: true } f ? f.Groups[1].Value : null),
            "width" => As("Width", N(v)),
            "height" => As("Height", N(v)),
            "opacity" => As("Opacity", Regex.IsMatch(v, @"^(0|1|0?\.\d+)$") ? v : null),
            "margin" => As("Margin", Thick()),
            "padding" => As("Padding", Thick()),
            _ => null,
        };
    }

    // a CSS colour as XAML's: #AARRGGBB (or a colour's name)
    static string? XamlColor(string v)
    {
        var h = Regex.Match(v, @"^#([0-9a-fA-F]{3,8})$");
        if (h.Success)
        {
            var x = h.Groups[1].Value;
            return x.Length switch { 3 => "#" + string.Concat(x.Select(c => $"{c}{c}")), 6 => "#" + x, 8 => "#" + x[6..] + x[..6], _ => null };
        }
        var r = Regex.Match(v, @"^rgba?\(\s*(\d+)[\s,]+(\d+)[\s,]+(\d+)(?:[\s,/]+([\d.]+%?))?\s*\)$");
        if (r.Success)
        {
            int B(int i) => Math.Clamp(int.Parse(r.Groups[i].Value), 0, 255);
            var a = 255;
            if (r.Groups[4].Success) { var s = r.Groups[4].Value; var f = double.Parse(s.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture); a = (int)Math.Round(Math.Clamp(s.EndsWith('%') ? f / 100 : f, 0, 1) * 255); }
            return $"#{a:X2}{B(1):X2}{B(2):X2}{B(3):X2}";
        }
        return Regex.IsMatch(v, "^[a-zA-Z]{3,20}$") ? char.ToUpperInvariant(v[0]) + v[1..] : null;
    }

    /// One CSS property on the element itself (its style attribute): only where it's plain text.
    internal static string? SetStyle(string t, Element e, string prop, string value, bool jsx)
    {
        var open = t[e.Start..(e.OpenEnd + 1)];
        if (Regex.IsMatch(open, @"\[(style|ngStyle)|:style\s*=|style\s*=\s*\{")) {
            if (!jsx) return null;
            // JSX: style={{ … }} as plain literals
            var jm = Regex.Match(open, @"style\s*=\s*\{\{([^{}]*)\}\}");
            if (!jm.Success) return null;
            var key = Regex.Replace(prop, "-([a-z])", x => x.Groups[1].Value.ToUpperInvariant());
            var body = jm.Groups[1].Value;
            var kv = Regex.Match(body, @"\b" + Regex.Escape(key) + @"\s*:\s*('[^']*'|""[^""]*""|[\w.]+)");
            var nb = value.Length == 0 ? (kv.Success ? Regex.Replace(body.Remove(kv.Index, kv.Length), @",\s*,", ",").Trim().Trim(',') : body)
                   : kv.Success ? body[..kv.Index] + $"{key}: '{value}'" + body[(kv.Index + kv.Length)..] : body.TrimEnd().TrimEnd(',') + (body.Trim().Length > 0 ? ", " : " ") + $"{key}: '{value}' ";
            var no = open[..jm.Groups[1].Index] + nb + open[(jm.Groups[1].Index + jm.Groups[1].Length)..];
            return t[..e.Start] + no + t[(e.OpenEnd + 1)..];
        }
        var sm = Regex.Match(open, @"(\sstyle\s*=\s*"")([^""]*)("")");
        var decls = sm.Success ? sm.Groups[2].Value.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList() : new();
        decls.RemoveAll(d => d.Split(':')[0].Trim().Equals(prop, StringComparison.OrdinalIgnoreCase));
        if (value.Length > 0) decls.Add($"{prop}: {value}");
        if (jsx)
        {
            if (sm.Success) return null;   // (a style string in JSX isn't valid: leave it)
            if (value.Length == 0) return null;
            var key = Regex.Replace(prop, "-([a-z])", x => x.Groups[1].Value.ToUpperInvariant());
            return t[..e.Start] + open.Insert(1 + e.Name.Length, $" style={{{{ {key}: '{value}' }}}}") + t[(e.OpenEnd + 1)..];
        }
        var css = string.Join("; ", decls);
        string next = sm.Success ? (css.Length > 0 ? open[..sm.Groups[2].Index] + css + open[(sm.Groups[2].Index + sm.Groups[2].Length)..] : open.Remove(sm.Index, sm.Length))
                                 : css.Length > 0 ? open.Insert(1 + e.Name.Length, $" style=\"{css}\"") : open;
        return t[..e.Start] + next + t[(e.OpenEnd + 1)..];
    }

    /// The element taken out (its line too, when it was alone on it).
    internal static string Remove(string t, Element e)
    {
        int a = e.Start, z = e.End;
        int ls = t.LastIndexOf('\n', Math.Max(0, a - 1)) + 1;
        int le = t.IndexOf('\n', z); if (le < 0) le = t.Length;
        if (t[ls..a].Trim().Length == 0 && t[z..le].Trim().Length == 0) { a = ls; z = Math.Min(t.Length, le + 1); }
        return t[..a] + t[z..];
    }

    /// It moved among its neighbours: its markup taken out and put right before / after another marked element, or as
    /// the first child of one (null: they aren't in one file).
    internal static string? MoveTo(string rel, string t, Element e, string targetId, bool after, bool into)
    {
        if (FileOf(targetId) != rel) return null;
        var piece = t[e.Start..e.End];
        var cut = Remove(t, e);
        var target = Find(rel, cut, targetId);
        if (target == null || piece.Contains($"{AttrOf(targetId)}=\"{targetId}\"", StringComparison.Ordinal)) return null;   // (not into itself)
        int at = into ? target.OpenEnd + 1 : after ? target.End : target.Start;
        int ls = cut.LastIndexOf('\n', Math.Max(0, target.Start - 1)) + 1;
        var indent = cut[ls..target.Start];
        bool own = indent.Trim().Length == 0;
        if (into) return cut[..at] + (own ? "\n" + indent + "  " : "") + piece + cut[at..];
        return after ? cut[..at] + (own ? "\n" + indent : " ") + piece + cut[at..]
                     : cut[..at] + piece + (own ? "\n" + indent : " ") + cut[at..];
    }

    /// One more of it, right after it (unmarked: it's marked anew).
    internal static string Duplicate(string t, Element e)
    {
        int ls = t.LastIndexOf('\n', Math.Max(0, e.Start - 1)) + 1;
        var indent = t[ls..e.Start];
        var copy = Unmarked(t[e.Start..e.End]);
        if (IsXaml(e.File)) copy = Regex.Replace(copy, @"\s(x:)?Name\s*=\s*""[^""]*""", "");   // (two of one name don't build)
        var sep = indent.Trim().Length == 0 ? "\n" + indent : " ";
        return t[..e.End] + sep + copy + t[e.End..];
    }

    /// A find/replace said on the file as the project has it (no marks), made on the marked text: the marks around it
    /// stay; elements inside the replaced text are marked anew. Null: the text isn't there exactly once.
    public static string? ReplaceUnmarked(string marked, string find, string replace)
    {
        if (find.Length == 0) return null;
        var map = new List<int>(marked.Length);   // unmarked index → marked index
        var sb = new StringBuilder(marked.Length);
        var rx = AnyMark;
        int i = 0;
        foreach (Match m in rx.Matches(marked))
        {
            for (; i < m.Index; i++) { map.Add(i); sb.Append(marked[i]); }
            i = m.Index + m.Length;
        }
        for (; i < marked.Length; i++) { map.Add(i); sb.Append(marked[i]); }
        map.Add(marked.Length);
        var plain = sb.ToString();
        var at = plain.IndexOf(find, StringComparison.Ordinal);
        var len = find.Length;
        if (at >= 0 && plain.IndexOf(find, at + 1, StringComparison.Ordinal) >= 0) return null;
        if (at < 0)
        {
            // the same words, its spaces and line breaks said otherwise (a model's indentation, CRLF files): once only
            var words = Regex.Split(find.Trim(), @"\s+").Where(w => w.Length > 0).Select(Regex.Escape).ToList();
            if (words.Count == 0) return null;
            var ms = Regex.Matches(plain, string.Join(@"\s+", words));
            if (ms.Count != 1) return null;
            at = ms[0].Index; len = ms[0].Length;
            if (plain.Contains("\r\n") && !replace.Contains('\r')) replace = replace.Replace("\n", "\r\n");
        }
        int a = map[at], z = map[at + len - 1] + 1;
        return marked[..a] + replace + marked[z..];
    }

    // ---------- the image's files ----------

    public string Full(string rel) => Path.Combine(Dir, rel.Replace('/', '\\'));
    public string? Read(string rel) { var f = Full(rel); return File.Exists(f) ? Bytes.GetString(File.ReadAllBytes(f)) : null; }
    /// When Computah itself last wrote each file (the page shows those changes by itself; a watcher leaves them be).
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Wrote = new(StringComparer.OrdinalIgnoreCase);
    /// The files the repository changed (an editor, a pull) and the image took: not on the page yet.
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Followed = new(StringComparer.OrdinalIgnoreCase);
    public void Write(string rel, string? text)
    {
        var f = Full(rel);
        Wrote[Path.GetFullPath(f)] = DateTime.UtcNow;
        if (text == null) { if (File.Exists(f)) File.Delete(f); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllBytes(f, Bytes.GetBytes(text));
    }
    /// A mark's file ("src/app/x.ts:12" → "src/app/x.ts").
    public static string FileOf(string id) => id[..id.LastIndexOf(':')];

    // ---------- Commit: the image's difference, merged into the repository ----------

    public sealed record Reflected(string Rel, string? RepoBefore, string? RepoAfter, string? Base, string? Image, bool Conflict)
    {
        /// The project's file changed (else it already was as the image has it).
        public bool Written => !Conflict && RepoBefore != RepoAfter;
    }

    // a UTF-8 byte-order mark (the file's bytes read as Latin1)
    static bool HasBom(string? t) => t != null && t.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal);
    internal static string? NoBom(string? t) => HasBom(t) ? t![3..] : t;

    /// The files the image changed since its start (marks aside): its text at the start and now. Only those named (the
    /// changes list's own files: a commit's quick way), or every file git sees differ. The starts are read in one git
    /// call (one call per file took about half a minute on a big Angular app: every marked template differs).
    public List<(string rel, string? start, string? now)> Changes(IEnumerable<string>? only = null)
    {
        var res = new List<(string, string?, string?)>();
        var rels = only != null ? only.Select(r => r.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : GitOk(Dir, $"diff --name-only -z {Ref}").Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Concat(GitOk(Dir, "ls-files -z --others --exclude-standard").Split('\0', StringSplitOptions.RemoveEmptyEntries)).Distinct()
                .Select(n => Encoding.UTF8.GetString(Bytes.GetBytes(n))).Where(n => !BuildOutput(n)).ToList();   // (git names files in UTF-8 bytes)
        var starts = AtBaseMany(rels);
        foreach (var line in rels)
        {
            var start = starts.GetValueOrDefault(line);
            var now = Read(line) is { } r ? Unmarked(r) : null;
            if (NoBom(start) != NoBom(now)) res.Add((line, start, now));   // (a tool that drops the byte-order mark changed nothing)
        }
        return res;
    }

    /// Files as the image started, many at once (git cat-file --batch); a file that wasn't there: null.
    public Dictionary<string, string?> AtBaseMany(IReadOnlyCollection<string> rels, string? commit = null)
    {
        var d = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (rels.Count == 0) return d;
        var list = rels.ToList();
        var o = Git(Dir, "cat-file --batch", Encode(string.Concat(list.Select(x => $"{commit ?? Ref}:{x.Replace('\\', '/')}\n")))).output;
        var at = 0;
        foreach (var rel in list)
        {
            var nl = o.IndexOf('\n', at);
            if (nl < 0) { d[rel] = AtBase(rel, commit); continue; }   // (cut short: one by one)
            var head = o[at..nl].Split(' '); at = nl + 1;
            // "<sha> blob <size>", its bytes, a newline; or "<name> missing"
            if (head.Length == 3 && head[1] == "blob" && int.TryParse(head[2], out var size) && at + size <= o.Length) { d[rel] = o.Substring(at, size); at += size + 1; }
            else d[rel] = null;
        }
        var crlf = CrlfOnDisk(d.Where(kv => kv.Value != null).Select(kv => kv.Key));
        foreach (var rel in list) if (d[rel] is { } t) d[rel] = OnDisk(rel, t, crlf);
        return d;
    }

    /// The image's changes merged into the repository's files (3-way: the start, the repository now, the image): what
    /// was written, file by file, as it was and is. A file whose lines the repository changed too goes back unwritten
    /// (Conflict): someone has to decide. Only the files named, when they are (the changes list's).
    public List<Reflected> Reflect(IEnumerable<string>? only = null, bool dryRun = false)
    {
        var res = new List<Reflected>();
        foreach (var (rel, start0, now0) in Changes(only))
        {
            var repoFile = Path.Combine(Repo, rel.Replace('/', '\\'));
            var cur = File.Exists(repoFile) ? Bytes.GetString(File.ReadAllBytes(repoFile)) : null;
            string? merged; bool conflict = false; string? start = start0, now = now0;
            if (cur != null && start != null && now != null) { var bom = HasBom(cur) ? "\u00EF\u00BB\u00BF" : ""; start = bom + NoBom(start); now = bom + NoBom(now); }   // the project's own BOM, whatever the image's
            if (cur == start) merged = now;                           // the repository didn't move: the image's text
            else if (cur == now) merged = now;                        // (already there)
            else if (start == null || now == null || cur == null) { merged = null; conflict = true; }
            else (merged, conflict) = Merge(cur, start, now);
            if (conflict) { res.Add(new Reflected(rel, cur, cur, start, now, true)); continue; }
            if (dryRun) { }
            else if (merged == null) { if (File.Exists(repoFile)) File.Delete(repoFile); }
            else { Directory.CreateDirectory(Path.GetDirectoryName(repoFile)!); if (cur != merged) File.WriteAllBytes(repoFile, Bytes.GetBytes(merged)); }
            res.Add(new Reflected(rel, cur, merged, start, now, false));
        }
        return res;
    }

    /// The one edit that made `to` from `from`, made again on `cur` (where `from`'s changed part still is, found by what
    /// surrounds it): an exact small edit undone or redone while other edits of the same file stay. Null: not found once.
    public static string? Replay(string cur, string from, string to)
    {
        int p = 0, max = Math.Min(from.Length, to.Length);
        while (p < max && from[p] == to[p]) p++;
        int s = 0;
        while (s < max - p && from[from.Length - 1 - s] == to[to.Length - 1 - s]) s++;
        var mid = from[p..(from.Length - s)]; var repl = to[p..(to.Length - s)];
        // what surrounds it on both sides; then on one side only (the other side may be a neighbour's change)
        foreach (var (lc, rc) in new[] { (80, 80), (40, 40), (16, 16), (0, 80), (80, 0), (0, 24), (24, 0), (0, 8), (8, 0), (0, 4), (4, 0) })
        {
            var l = from[Math.Max(0, p - lc)..p]; var r = from[(from.Length - s)..Math.Min(from.Length, from.Length - s + rc)];
            var needle = l + mid + r;
            if (needle.Length < 3) continue;
            if (needle.Length == 0) continue;
            var at = cur.IndexOf(needle, StringComparison.Ordinal);
            if (at < 0 || cur.IndexOf(needle, at + 1, StringComparison.Ordinal) >= 0) continue;
            return cur[..(at + l.Length)] + repl + cur[(at + l.Length + mid.Length)..];
        }
        return null;
    }

    /// Two sides' changes of one file put together: git's 3-way merge; where it refuses (changes on lines next to each
    /// other, not the same lines), each of their changes made on ours by itself, found by what surrounds it. Conflict
    /// only when one of theirs can't be found once in ours.
    internal static (string text, bool conflict) Merge(string ours, string start, string theirs)
    {
        var (g, conflict) = GitMerge(ours, start, theirs);
        if (!conflict) return (g, false);
        var cur = ours;
        foreach (var step in Steps(start, theirs))
        {
            var next = Replay(cur, step.from, step.to);
            if (next == null) return (g, true);
            cur = next;
        }
        return (cur, false);
    }

    // their changes one at a time: for each changed run of lines, the start text and the start text with only that run changed
    internal static List<(string from, string to)> Steps(string start, string theirs)
    {
        var a = start.Split('\n'); var b = theirs.Split('\n');
        int pre = 0; while (pre < a.Length && pre < b.Length && a[pre] == b[pre]) pre++;
        int suf = 0; while (suf < a.Length - pre && suf < b.Length - pre && a[^(suf + 1)] == b[^(suf + 1)]) suf++;
        var am = a[pre..^suf]; var bm = b[pre..^suf];
        var hunks = new List<(int aFrom, int aTo, string[] lines)>();
        if (am.Length * (long)bm.Length > 4_000_000) hunks.Add((pre, pre + am.Length, bm));
        else
        {
            // the longest common run of lines (LCS), and what's between
            var L = new int[am.Length + 1, bm.Length + 1];
            for (int i = am.Length - 1; i >= 0; i--) for (int j = bm.Length - 1; j >= 0; j--) L[i, j] = am[i] == bm[j] ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
            int x = 0, y = 0, ha = -1, hb = -1;
            void Close(int xa, int yb) { if (ha >= 0) { hunks.Add((pre + ha, pre + xa, bm[hb..yb])); ha = hb = -1; } }
            while (x < am.Length || y < bm.Length)
            {
                if (x < am.Length && y < bm.Length && am[x] == bm[y]) { Close(x, y); x++; y++; }
                else { if (ha < 0) { ha = x; hb = y; } if (y < bm.Length && (x >= am.Length || L[x, y + 1] >= L[x + 1, y])) y++; else x++; }
            }
            Close(x, y);
        }
        var res = new List<(string, string)>();
        foreach (var (f, t, lines) in hunks)
        {
            var to = a[..f].Concat(lines).Concat(a[t..]);
            res.Add((start, string.Join("\n", to)));
        }
        return res;
    }

    // git's 3-way merge of one file's texts
    static (string text, bool conflict) GitMerge(string ours, string start, string theirs)
    {
        var d = Path.Combine(Path.GetTempPath(), "cz-merge-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        try
        {
            File.WriteAllBytes(Path.Combine(d, "ours"), Bytes.GetBytes(ours));
            File.WriteAllBytes(Path.Combine(d, "base"), Bytes.GetBytes(start));
            File.WriteAllBytes(Path.Combine(d, "theirs"), Bytes.GetBytes(theirs));
            var r = Git(d, "merge-file -p ours base theirs");
            return (r.output, r.code != 0);
        }
        finally { try { Directory.Delete(d, true); } catch { } }
    }

    /// The image starts again from what was committed (its marks stay in its files): a new start commit.
    public string Advance(IEnumerable<Reflected> done, string message = "Computah: committed from the canvas")
    {
        var prev = Base;
        var next = CommitFiles(Dir, prev, done.Where(r => !r.Conflict).Select(r => (r.Rel, r.Image)), message);
        GitOk(Dir, $"update-ref {Ref} {next}");
        return prev;
    }
    /// Back to an earlier start (a commit restored: its changes are pending again in the image).
    public void ResetTo(string commit) => GitOk(Dir, $"update-ref {Ref} {commit}");

    /// The repository changed a file outside the canvas (an editor, a pull): the image takes it, with what it changed
    /// there kept (merged); its start moves with the repository.
    public bool Follow(string rel) => Follow(rel, out _, out _, out _);
    /// The repository's change taken into the image; clash: the image changed the same lines (it keeps its own).
    public bool Follow(string rel, out string? before, out string? after, out bool clash)
    {
        var took = FollowCore(rel, out before, out after, out clash, out var cur);
        if (took) SetBase(new[] { (rel, cur) }, "Computah: the repository changed " + rel);
        return took;
    }
    /// Many files followed, the start moved once for them all (a pull of hundreds of files: one commit, not hundreds).
    public List<(string rel, bool took, string? before, string? after, bool clash)> FollowMany(IEnumerable<string> rels)
    {
        var res = new List<(string, bool, string?, string?, bool)>(); var moved = new List<(string, string?)>();
        try
        {
            foreach (var rel in rels)
                try
                {
                    var took = FollowCore(rel, out var b, out var a, out var c, out var cur);
                    res.Add((rel, took, b, a, c));
                    if (took) moved.Add((rel, cur));
                }
                catch (Exception ex) { Paths.Log("image follow " + rel + ": " + ex.Message); }   // (a file held by a pull or a save: the next change of it follows it)
        }
        finally
        {
            // whatever was written into the image: its start moved with it (never the project's text taken for the canvas's)
            if (moved.Count > 0) SetBase(moved, moved.Count == 1 ? "Computah: the repository changed " + moved[0].Item1 : $"Computah: the repository changed {moved.Count} files");
        }
        return res;
    }
    bool FollowCore(string rel, out string? before, out string? after, out bool clash, out string? cur)
    {
        before = Read(rel); after = null; clash = false;
        var repoFile = Path.Combine(Repo, rel.Replace('/', '\\'));
        cur = File.Exists(repoFile) ? Bytes.GetString(File.ReadAllBytes(repoFile)) : null;
        var start = AtBase(rel);
        if (cur == start) return false;
        var mine = Read(rel) is { } r ? Unmarked(r) : null;
        string? next;
        if (mine == start) next = cur;
        else if (mine == null || cur == null || start == null) return false;
        else { var (txt, conflict) = Merge(mine, start, cur); if (conflict) { clash = true; return false; } next = txt; }
        Followed[Path.GetFullPath(Full(rel))] = DateTime.UtcNow;
        Write(rel, next);
        if (next != null && IsMarkable(rel)) Mark(rel);
        after = Read(rel);
        return true;
    }

    /// A build's output (never the user's or the agent's change, never followed).
    public static bool BuildOutput(string rel) => Regex.IsMatch(rel, @"(^|/)(obj|node_modules|\.vs|\.dart_tool|build/intermediates|bin/(Debug|Release|x64|x86|ARM64))/", RegexOptions.IgnoreCase);

    /// The project's files (in the app) that aren't what the image started from: changed, added or deleted since.
    public List<string> Drifted()
    {
        var appRel = Path.GetRelativePath(Repo, App).Replace('\\', '/');
        bool Mine(string rel) => appRel == "." || rel.StartsWith(appRel + "/", StringComparison.OrdinalIgnoreCase);
        var rels = Git(Repo, $"diff --name-only -z {Base} --").output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Concat(Git(Repo, "ls-files --others --exclude-standard -z").output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            .Where(Mine).Where(r => !BuildOutput(r)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToList();
        var start = AtBaseMany(rels);
        return rels.Where(r => start.GetValueOrDefault(r) != InRepo(r)).ToList();
    }
    /// Files a reopened image couldn't take in (the canvas changed the same lines).
    public List<string> Clashed { get; } = new();

    /// The project's text of these files becomes the image's start (the rest stays as it is): a Restore puts back only
    /// what the commit wrote; a merge takes the project's side of a clash as the start.
    public void SetBase(IEnumerable<(string rel, string? text)> files, string message)
    {
        var c = CommitFiles(Dir, Base, files, message);
        GitOk(Dir, $"update-ref {Ref} {c}");
    }
    public string? InRepo(string rel) { var f = Path.Combine(Repo, rel.Replace('/', '\\')); return File.Exists(f) ? Bytes.GetString(File.ReadAllBytes(f)) : null; }

    // ---------- its dev server ----------

    /// The project's own dev command, on the image, on a port of its own; the address once it answers.
    public async Task<string> Serve(int timeoutS = 240, Action<string>? step = null, System.Threading.CancellationToken stop = default)
    {
        stopped = false;   // (stopped to be started again: a new start's rebuilds run)
        step ??= _ => { };
        if (Url != null && server is { HasExited: false }) return Url;
        var port = FreePort();
        Prototype ??= CanvasPrototype.For(AppDir, App);
        if (Prototype is { BuiltIn: false, IsWindow: false } np && !np.Run.Contains("{port}")) timeoutS = Math.Min(timeoutS, 90);   // (an app that ignores PORT never answers there)
        var cmd = Prototype?.Command(AppDir, port) ?? throw new NoPrototypeException();
        if (cmd == Static) { step("Pages with no server of their own: Computah serves them, never from a cache"); LiveReload = false; staticServed = true; return Url = StaticServer.Start(AppDir, port); }
        // a server of this image left running (a canvas closed while it hung, another Computah): it holds the image's
        // output file and its build cache, so it's stopped first
        var left = await Task.Run(() => StopLeftovers(Dir));
        if (left > 0) step($"Stopped {left} process{(left == 1 ? "" : "es")} left running in the image by an earlier start");
        // a start that fails (its process ends, or says it crashed and stays without answering) is tried once more, on a
        // new port: a build tool's crash is often a one-off (two builds at once in one folder, a worker that died)
        for (var attempt = 1; ; attempt++)
        {
            var (url, failed) = await Start(cmd, port, timeoutS, step, stop);
            if (stopped) { StopServer(); bridge?.Dispose(); bridge = null; throw new OperationCanceledException("the canvas closed"); }
            if (url != null) return Url = url;
            StopServer();
            if (attempt == 2) throw new InvalidOperationException("the dev server didn't start: " + failed);
            step("It failed (" + failed + "): starting it once more");
            port = FreePort();
            cmd = Prototype.Command(AppDir, port)!;
        }
    }

    // a dev server's output that says it can't go on (it may stay running without ever answering)
    static readonly Regex Fatal = new(@"An unhandled exception occurred|\[FAILED: |npm (ERR!|error) |Error: listen EADDRINUSE|address already in use|Traceback \(most recent call last\)|Unhandled exception\. |Build FAILED|error CS\d{4}:|Cannot find module ", RegexOptions.Compiled);
    static readonly Regex AnsiCodes = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    // one start: the address once it answers, or what went wrong
    async Task<(string? url, string? failed)> Start(string cmd, int port, int timeoutS, Action<string> step, System.Threading.CancellationToken stop = default, bool keepLog = false)
    {
        try { return await StartOnce(cmd, port, timeoutS, step, stop, keepLog); }
        finally { if (bridge != null) WindowBridge.ReleaseForeground(); }   // (a window that never came: the hold is lifted)
    }

    /// Why a desktop app isn't running, in plain words: its build's first error (file, line, what), else its last output.
    internal static string WhyStopped(string log, long from = 0)
    {
        var t = AnsiCodes.Replace(Tail(log, from), "");
        var e = Regex.Matches(t, @"([^\\/\s(""]+\.\w+)\((\d+)(?:,\d+)?\)\s*:\s*error\s+(\w+\d+)\s*:\s*(.+?)(?:\s+\[[^\]]*\])?\s*$", RegexOptions.Multiline).LastOrDefault() ?? Match.Empty;
        if (e.Success) return $"It didn't build: {e.Groups[1].Value}, line {e.Groups[2].Value}: {e.Groups[4].Value.Trim()} ({e.Groups[3].Value})";
        var lines = string.Join(" · ", t.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3));
        return lines.Length > 300 ? lines[^300..] : lines.Length > 0 ? lines : "it stopped without saying why";
    }

    async Task<(string? url, string? failed)> StartOnce(string cmd, int port, int timeoutS, Action<string> step, System.Threading.CancellationToken stop, bool keepLog)
    {
        if (stopped && keepLog) return (null, "the canvas closed");
        step("Starting its dev server: " + cmd);
        // a fresh output file: never an old run's words read as this one's (a rebuild's restart keeps it: its words are
        // read from where the edit was)
        var logFrom = keepLog && File.Exists(ServerLog) ? new FileInfo(ServerLog).Length : 0;   // (this run's words: after it)
        runFrom = logFrom;
        if (keepLog) { }
        else try { File.WriteAllText(ServerLog, ""); }
        catch { logFile = Path.Combine(Path.GetDirectoryName(Dir)!, Path.GetFileName(Dir) + $".server-{DateTime.Now:HHmmss}.log"); File.WriteAllText(ServerLog, ""); }
        var work = Prototype?.Workdir is { Length: > 0 } wd ? Path.Combine(AppDir, wd) : AppDir;
        var psi = new ProcessStartInfo("cmd.exe", "/d /s /c \"" + cmd + (keepLog ? " >> \"" : " > \"") + ServerLog + "\" 2>&1\"") { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true };
        psi.Environment["BROWSER"] = "none"; psi.Environment["PORT"] = port.ToString(); psi.Environment["NG_CLI_ANALYTICS"] = "false";
        psi.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}"; psi.Environment["DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER"] = "1";
        psi.Environment["DOTNET_WATCH_SUPPRESS_EMOJIS"] = "1"; psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        LiveReload = Prototype?.LiveReload ?? !(cmd.StartsWith("dotnet") || cmd.StartsWith("python") || cmd.StartsWith("php"));
        // a server that takes a rebuild by keys (Flutter's "r"): its input stays open to type them
        psi.RedirectStandardInput = Prototype?.Rebuild?.StartsWith("keys:") == true;
        lastStart = (cmd, port);
        if (Prototype is { IsWindow: true } && bridge?.Port != port) { bridge?.Dispose(); bridge = WindowBridge.Start(port, () => server is { HasExited: false } sv ? sv.Id : null, () => server is { HasExited: false } ? null : restarting ? "Starting it again with your change…" : WhyStopped(ServerLog, runFrom)); }
        if (bridge != null) foreach (var (k, v) in bridge.InEnv()) psi.Environment[k] = v;   // (its build gets the canvas hook)
        if (bridge != null) WindowBridge.HoldForeground();   // (its new window never takes the user's keyboard)
        server = Process.Start(psi);
        if (stopped && keepLog) { StopServer(); bridge?.Dispose(); bridge = null; return (null, "the canvas closed"); }
        var url = Prototype?.Address(port, cmd) ?? (cmd.StartsWith("dotnet") || cmd.StartsWith("python") || cmd.StartsWith("php") ? $"http://127.0.0.1:{port}" : $"http://localhost:{port}");
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var said = 0;
        for (var t = DateTime.UtcNow; (DateTime.UtcNow - t).TotalSeconds < timeoutS; await Task.Delay(700))
        {
            if (stop.IsCancellationRequested) { StopServer(); throw new OperationCanceledException(stop); }
            if (server == null || server.HasExited) return (null, "it stopped: " + LastLines(ServerLog));
            try { var r = await http.GetAsync(bridge != null ? url + "/ready" : url); if ((int)r.StatusCode < 500) { step(bridge != null ? "Its window is up: shown on the canvas" : "It answers on " + url); return (url, null); } } catch { }
            // a crash it reported: a few seconds' grace (a server can say an error and still come up), then it's failed
            if (Fatal.Match(AnsiCodes.Replace(Tail(ServerLog, logFrom), "")) is { Success: true } && (DateTime.UtcNow - t).TotalSeconds > 3)
            {
                await Task.Delay(4000);
                try { var r2 = await http.GetAsync(bridge != null ? url + "/ready" : url); if ((int)r2.StatusCode < 500) { step("It answers on " + url); return (url, null); } } catch { }
                return (null, LastLines(ServerLog));
            }
            var s = (int)(DateTime.UtcNow - t).TotalSeconds;
            if (s / 5 > said) { said = s / 5; step(bridge != null ? $"Waiting for its window: {s} s (its output is below)" : $"Waiting for it to answer on {url}: {s} s (its output is below)"); }
        }
        return (null, $"no answer in {timeoutS} s: " + LastLines(ServerLog));
    }

    /// The processes running from an image's folder (by their command line), ended with what they started. Returns how many.
    internal static int StopLeftovers(string dir)
    {
        try
        {
            var me = Environment.ProcessId;
            var q = "Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -ne " + me + " -and $_.CommandLine -and $_.CommandLine.IndexOf('" + dir.Replace("'", "''") + "', [StringComparison]::OrdinalIgnoreCase) -ge 0 } | ForEach-Object { $_.ProcessId }";
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"" + q.Replace("\"", "\\\"") + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var ids = p.StandardOutput.ReadToEnd().Split('\n').Select(l => int.TryParse(l.Trim(), out var id) ? id : 0).Where(id => id > 0).ToList();
            p.WaitForExit(15000);
            foreach (var id in ids)
                try { Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {id}") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000); } catch { }
            return ids.Count;
        }
        catch { return 0; }
    }

    void StopServer()
    {
        if (server is { HasExited: false })
            try { Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {server.Id}") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000); } catch { }
        server = null;
    }

    static string Tail(string f, long from = 0)
    {
        try
        {
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(Math.Min(fs.Length, Math.Max(from, fs.Length - 4000)), SeekOrigin.Begin);
            return new StreamReader(fs).ReadToEnd();
        }
        catch { return ""; }
    }
    // the output's last meaningful lines, plain
    static string LastLines(string f)
    {
        var lines = AnsiCodes.Replace(Tail(f), "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3);
        var s = string.Join(" · ", lines);
        return s.Length > 300 ? s[^300..] : s;
    }

    /// The folders of a workspace the canvas can show: a web front end in it (package.json with a dev server), else its
    /// own folder when it runs by itself (a .NET web project, Django, Flask, PHP, pages). A monorepo gives each front end.
    public static List<string> UiFolders(string folder)
    {
        var res = new List<string>();
        if (!Directory.Exists(folder)) return res;
        bool Node(string d) { try { return File.Exists(Path.Combine(d, "package.json")) && DevCommand(d, 1) != null; } catch { return false; } }
        if (Node(folder)) return new() { folder };
        var skip = new Regex(@"^(node_modules|\.git|\.angular|\.next|\.nuxt|\.svelte-kit|bin|obj|dist|build|out|coverage|vendor|tests?|e2e)$", RegexOptions.IgnoreCase);
        IEnumerable<string> Subs(string d) { try { return Directory.EnumerateDirectories(d).Where(x => !skip.IsMatch(Path.GetFileName(x))).OrderBy(x => x, StringComparer.OrdinalIgnoreCase); } catch { return Array.Empty<string>(); } }
        foreach (var a in Subs(folder))
        {
            if (Node(a)) { res.Add(a); continue; }
            foreach (var b in Subs(a)) if (Node(b)) res.Add(b);
        }
        if (res.Count == 0) { try { if (DevCommand(folder, 1) != null) res.Add(folder); } catch { } }
        return res;
    }

    /// The command that runs the app in this folder (its prototype's), or null when no prototype fits it.
    internal static string? DevCommand(string dir, int port) => CanvasPrototype.For(dir)?.Command(dir, port);

    // a JavaScript project: its framework's dev server, else its dev or start script
    internal static string? NodeCommand(string dir, int port)
    {
        var pj = Path.Combine(dir, "package.json");
        if (!File.Exists(pj)) return null;
        var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pj));
        bool Has(string d) => j?["dependencies"]?[d] != null || j?["devDependencies"]?[d] != null;
        if (Has("@angular/core") && Has("@angular/cli")) return $"npx ng serve --port {port} --host localhost";
        if (Has("next")) return $"npx next dev -p {port}";
        if (Has("vite")) return $"npx vite --port {port} --strictPort";
        if (j?["scripts"]?["dev"] != null) return $"npm run dev -- --port {port}";
        if (j?["scripts"]?["start"] != null) return $"npm start -- --port {port}";
        return null;
    }
    /// A folder of pages with no server of its own: Computah serves it.
    public const string Static = "(static)";

    // a Python web app: Django's manage.py, or a Flask app (debug: its templates read again on each request)
    internal static string? PythonCommand(string dir, int port)
    {
        if (File.Exists(Path.Combine(dir, "manage.py"))) return $"python manage.py runserver 127.0.0.1:{port}";
        foreach (var f in new[] { "app.py", "main.py", "wsgi.py", "server.py" })
        {
            var full = Path.Combine(dir, f);
            if (File.Exists(full) && File.ReadAllText(full).Contains("Flask(")) return $"python -m flask --app {Path.GetFileNameWithoutExtension(f)} run --port {port} --debug";
        }
        return null;
    }
    // PHP: its built-in server, in the folder with index.php
    internal static string? PhpCommand(string dir, int port) =>
        File.Exists(Path.Combine(dir, "index.php")) ? $"php -S 127.0.0.1:{port}" : null;

    // an ASP.NET project (a web SDK project, not a test one): dotnet watch, on the image's port
    /// A .NET desktop app (WPF, WinForms: the project file says Use{what}, and it's an app, not a library): dotnet run.
    internal static string? DesktopCommand(string dir, string what)
    {
        IEnumerable<string> found;
        try { found = Directory.EnumerateFiles(dir, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 }).ToList(); } catch { return null; }
        var app = found.Where(f => !Regex.IsMatch(f, @"[\\/](tests?|bin|obj|node_modules)[\\/]|\.Tests?\.csproj$", RegexOptions.IgnoreCase))
                       .Where(f => { try { var t = File.ReadAllText(f); return Regex.IsMatch(t, $@"<{what}>\s*true\s*</{what}>", RegexOptions.IgnoreCase) && Regex.IsMatch(t, @"<OutputType>\s*WinExe\s*</OutputType>", RegexOptions.IgnoreCase); } catch { return false; } })
                       .OrderBy(f => f.Length).FirstOrDefault();
        return app == null ? null : $"dotnet run --project \"{Path.GetRelativePath(dir, app)}\"";
    }

    internal static string? DotnetCommand(string dir, int port)
    {
        IEnumerable<string> found;
        try { found = Directory.EnumerateFiles(dir, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 }).ToList(); } catch { return null; }
        var web = found.Where(f => !Regex.IsMatch(f, @"[\\/](tests?|bin|obj|node_modules)[\\/]|\.Tests?\.csproj$", RegexOptions.IgnoreCase))
                       .Where(f => { try { return File.ReadAllText(f).Contains("Microsoft.NET.Sdk.Web"); } catch { return false; } })
                       .OrderBy(f => f.Length).FirstOrDefault();
        if (web == null) return null;
        return $"dotnet watch --non-interactive run --project \"{Path.GetRelativePath(dir, web)}\" -- --urls http://127.0.0.1:{port}";
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    (string cmd, int port)? lastStart;
    WindowBridge? bridge;   // a desktop app's window as the page (its own port)
    long runFrom;           // where this run's output starts in the server's log
    volatile bool restarting;
    /// Its server is running (not crashed, not stopped).
    public bool Running => server is { HasExited: false } || server == null && Url != null && staticServed;   // (pages Computah serves itself: no process)
    bool staticServed;
    /// Why its server stopped, in plain words.
    public string StoppedWhy => WhyStopped(ServerLog, runFrom);

    /// The prototype's rebuild: its keys typed into the server's input, or the server started again on its port.
    readonly System.Threading.SemaphoreSlim rebuilding = new(1, 1);
    int rebuildAgain;
    public async Task Rebuild()
    {
        var how = Prototype?.Rebuild;
        if (how == null || how == "reload") return;
        // one at a time: a second one while it runs is that one (two restarts at once would start two servers on a port)
        // asked while one runs: one more after it (an edit made after it read the files still gets onto the page); more
        // asks meanwhile are that same one
        if (!await rebuilding.WaitAsync(0))
        {
            if (System.Threading.Interlocked.Exchange(ref rebuildAgain, 1) == 1) return;
            await rebuilding.WaitAsync();
            System.Threading.Interlocked.Exchange(ref rebuildAgain, 0);
        }
        try { await RebuildNow(how); } finally { rebuilding.Release(); }
    }

    async Task RebuildNow(string how)
    {
        if (how.StartsWith("keys:"))
        {
            try { if (server is { HasExited: false }) { await server.StandardInput.WriteAsync(how[5..] + "\n"); await server.StandardInput.FlushAsync(); } }
            catch (Exception ex) { Paths.Log("canvas rebuild keys: " + ex.Message); }
            return;
        }
        if (how == "restart" && lastStart is { } ls && Prototype != null)
        {
            restarting = true;
            try
            {
                await Task.Run(StopServer);   // (taskkill waits: never on the caller's thread)
                await Start(ls.cmd, ls.port, 120, _ => { }, keepLog: true);
            }
            finally { restarting = false; }
        }
    }

    volatile bool stopped;   // the canvas closed: a rebuild meanwhile starts nothing
    public void Stop()
    {
        stopped = true;
        if (Url != null) StaticServer.Stop(Url);
        if (server is { HasExited: false })
            try { Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {server.Id}") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000); } catch { }
        server = null; Url = null;
        bridge?.Dispose(); bridge = null;
    }
}

/// A folder served as it is (pages with no server of their own, a new project's prototype): files only, never cached.
static class StaticServer
{
    static readonly Dictionary<string, System.Net.HttpListener> running = new();
    static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".htm"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8", [".json"] = "application/json", [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".ico"] = "image/x-icon", [".woff2"] = "font/woff2", [".woff"] = "font/woff", [".txt"] = "text/plain; charset=utf-8",
    };

    public static string Start(string dir, int port)
    {
        var url = $"http://127.0.0.1:{port}";
        var l = new System.Net.HttpListener();
        l.Prefixes.Add(url + "/");
        l.Start();
        lock (running) running[url] = l;
        var root = Path.GetFullPath(dir);
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                System.Net.HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch { break; }
                try
                {
                    var rel = Uri.UnescapeDataString(c.Request.Url!.AbsolutePath).TrimStart('/').Replace('/', '\\');
                    var f = Path.GetFullPath(Path.Combine(root, rel));
                    if (!f.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { c.Response.StatusCode = 403; c.Response.Close(); continue; }
                    if (Directory.Exists(f)) f = Path.Combine(f, "index.html");
                    if (!File.Exists(f) && !Path.HasExtension(f)) f = File.Exists(f + ".html") ? f + ".html" : Path.Combine(root, "index.html");
                    if (!File.Exists(f)) { c.Response.StatusCode = 404; c.Response.Close(); continue; }
                    var bytes = await File.ReadAllBytesAsync(f);
                    c.Response.ContentType = Types.GetValueOrDefault(Path.GetExtension(f), "application/octet-stream");
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.ContentLength64 = bytes.Length;
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
                catch { try { c.Response.Abort(); } catch { } }
            }
        });
        return url;
    }

    public static void Stop(string url)
    {
        lock (running) if (running.Remove(url, out var l)) try { l.Stop(); l.Close(); } catch { }
    }
}

/// No prototype fits the project: Computah doesn't know how to run and mark it yet (the user's agent can write one).
public sealed class NoPrototypeException : InvalidOperationException
{
    public NoPrototypeException(string? why = null) : base(why ?? "Computah doesn't know this kind of project yet (no prototype fits it)") { }
}
