using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Assist;

/// How the canvas works on one kind of project: how to know it, run it on a port of its own, where its elements are
/// in the source (marks), and how its dev server says a rebuild started, finished or failed.
/// Computah ships some (Angular, Next, Vite, npm, ASP.NET, Django, Flask, PHP, plain pages). A project none of them
/// fits gets one written by the user's own agent; Computah tries it on the project's image (it starts, it answers,
/// the page carries the marks, an edit reaches the page) and keeps it for every later project of that kind.
public sealed class CanvasPrototype
{
    public string Name { get; set; } = "";
    /// What the project has: every rule must hold. A rule is a file (a glob from the app's folder, "**/" for any depth)
    /// and optionally words its content has (a regex).
    public List<DetectRule> Detect { get; set; } = new();
    /// "page" (default): the app is a web page its dev server serves. "window": a desktop app (WPF, WinForms, Avalonia…):
    /// the command starts it, and Computah shows its window on the canvas (its picture, its parts by UI Automation).
    public string? Kind { get; set; }
    [JsonIgnore] public bool IsWindow => Kind == "window";
    /// The dev command, run in the app's folder (or Workdir in it). {port} is the image's port.
    public string Run { get; set; } = "";
    public string? Workdir { get; set; }
    /// The page's address once it answers. Default: http://localhost:{port}
    public string? Url { get; set; }
    /// The server shows a source change by itself (hot replacement, its own reload). If not, Computah reloads the page.
    public bool LiveReload { get; set; } = true;
    /// The source files whose elements get marks (extensions Computah can mark: html-like templates, JSX, Vue, Svelte,
    /// Razor…). Empty: the page has no DOM of the source's (a canvas-drawn UI): the canvas works by look only.
    public List<string> Marks { get; set; } = new();
    /// The dev server's words for a rebuild starting, finished, failed (regexes; empty: Computah's general ones).
    public string? BuildStart { get; set; }
    public string? BuildEnd { get; set; }
    public string? BuildError { get; set; }
    /// How a source change gets onto the page when the server doesn't do it by itself: "reload" (the page again),
    /// "keys:r" (keys typed into the server's input, as Flutter's hot reload), "restart" (the server again).
    public string? Rebuild { get; set; }
    /// Source extensions whose change needs that rebuild (".dart", ".xaml"…) beside the ones Computah watches anyway.
    public List<string> Watch { get; set; } = new();
    /// For a page drawn on a canvas (no marks): an edit that visibly changes the page, to prove edits reach it.
    public ProbeEdit? Probe { get; set; }
    /// What the agent learned that the next one should know (a setup step, a quirk).
    public string? Notes { get; set; }
    /// The trial it passed: when, what it checked.
    public string? Verified { get; set; }
    /// The projects it passed its trial on (a short hash of each app folder): any other project tries it first.
    public List<string> TriedOn { get; set; } = new();

    public sealed class ProbeEdit
    {
        public string File { get; set; } = "";
        public string Find { get; set; } = "";
        public string Replace { get; set; } = "";
    }

    public static string KeyOf(string appDir) =>
        Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(appDir).TrimEnd('\\').ToLowerInvariant())))[..10].ToLowerInvariant();

    [JsonIgnore] public bool BuiltIn { get; private set; }
    [JsonIgnore] public string? File { get; private set; }
    // a shipped prototype's own way to find its command (a project file to point at, a script to pick)
    [JsonIgnore] Func<string, int, string?>? resolve;

    public sealed class DetectRule
    {
        public string File { get; set; } = "";
        public string? Contains { get; set; }
    }

    // ---------- where they are kept ----------

    public static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "prototypes");
    internal static string? HomeOverride;   // (tests)
    static string Dir => HomeOverride ?? Home;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true };

    /// Computah's own first (a loose rule of an agent's never takes a project they run), then the ones the user's
    /// agents made, newest first. Read from disk again only when the folder changed.
    public static List<CanvasPrototype> All() => Shipped.Concat(Mine()).ToList();

    static (string dir, string stamp, List<CanvasPrototype> list)? cache;
    static readonly object cacheLock = new();
    /// The files in the prototypes folder that aren't used, and why (a hand edit that broke one shows here).
    public static List<(string file, string why)> Ignored { get; private set; } = new();

    public static List<CanvasPrototype> Mine()
    {
        var dir = Dir;
        string stamp;
        try { stamp = Directory.Exists(dir) ? string.Join("|", Directory.EnumerateFiles(dir, "*.json").Select(f => f + System.IO.File.GetLastWriteTimeUtc(f).Ticks)) : ""; }
        catch { stamp = ""; }
        lock (cacheLock)
        {
            if (cache is { } c && c.dir == dir && c.stamp == stamp) return c.list;
            var mine = new List<CanvasPrototype>();
            var ignored = new List<(string, string)>();
            try
            {
                if (Directory.Exists(dir))
                    foreach (var f in Directory.EnumerateFiles(dir, "*.json").OrderByDescending(System.IO.File.GetLastWriteTimeUtc))
                    {
                        if (Parse(System.IO.File.ReadAllText(f), out var why) is { } p) { p.File = f; mine.Add(p); }
                        else ignored.Add((f, why ?? "unreadable"));
                    }
            }
            catch { }
            Ignored = ignored;
            cache = (dir, stamp, mine);
            return mine;
        }
    }

    /// The prototype for an app folder: the first whose rules all hold (and, for a shipped one, finds its command).
    /// One an agent made that already passed on this very project comes first (it may have been made because Computah's
    /// own couldn't run it); then Computah's own; then the others, newest first.
    public static CanvasPrototype? For(string appDir, string? project = null)
    {
        var key = KeyOf(project ?? appDir);   // (an image's prototype is the project's: its key is the project's folder)
        var mine = Mine();
        return mine.Where(p => p.TriedOn.Contains(key)).Concat(Shipped).Concat(mine.Where(p => !p.TriedOn.Contains(key))).FirstOrDefault(p => p.Fits(appDir));
    }

    // ---------- a project that can't be a page: said once, not asked again ----------

    static string DeclinedFile(string appDir) => Path.Combine(Dir, "not-possible", KeyOf(appDir) + ".txt");
    /// Why an agent said this project can't run as a page (null: it hasn't).
    public static string? Declined(string appDir) { try { var f = DeclinedFile(appDir); return System.IO.File.Exists(f) ? System.IO.File.ReadAllText(f) : null; } catch { return null; } }
    public static void Decline(string appDir, string? why)
    {
        var f = DeclinedFile(appDir);
        if (why == null) { try { System.IO.File.Delete(f); } catch { } return; }
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        System.IO.File.WriteAllText(f, why);
    }

    public bool Fits(string appDir)
    {
        if (resolve != null) { try { return resolve(appDir, 1) != null; } catch { return false; } }
        return Detect.Count > 0 && Detect.All(r => Holds(appDir, r));
    }

    static bool Holds(string appDir, DetectRule r)
    {
        foreach (var f in Glob(appDir, r.File))
        {
            if (r.Contains == null) return true;
            try { if (Regex.IsMatch(System.IO.File.ReadAllText(f), r.Contains, RegexOptions.None, TimeSpan.FromSeconds(1))) return true; } catch { }
        }
        return false;
    }

    // a file glob from the folder: "pubspec.yaml", "*.csproj", "**/*.xaml" (dependency and build folders skipped)
    internal static IEnumerable<string> Glob(string dir, string glob)
    {
        if (!Directory.Exists(dir)) yield break;
        var g = glob.Replace('\\', '/').TrimStart('/');
        var deep = g.StartsWith("**/");
        if (deep) g = g[3..];
        var folder = Path.GetDirectoryName(g.Replace('/', '\\')) ?? "";
        var name = Path.GetFileName(g);
        var root = Path.Combine(dir, folder);
        if (!Directory.Exists(root)) yield break;
        // folder by folder, never into dependencies or build output (a big tree's match isn't cut off by them)
        var queue = new Queue<(string d, int depth)>();
        queue.Enqueue((root, 0));
        var found = 0;
        while (queue.Count > 0 && found < 50)
        {
            var (d, depth) = queue.Dequeue();
            string[] files;
            try { files = Directory.GetFiles(d, name); } catch { continue; }
            foreach (var f in files) { found++; yield return f; }
            if (!deep || depth >= 5) continue;
            try { foreach (var s in Directory.EnumerateDirectories(d)) if (!SkipDirs.Contains(Path.GetFileName(s))) queue.Enqueue((s, depth + 1)); } catch { }
        }
    }
    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", "bin", "obj", "build", "dist", ".dart_tool", ".angular", ".next", ".nuxt", "vendor", "Pods", ".gradle", "target", "__pycache__", ".venv", "venv", ".vs", ".idea" };

    /// The command for this app folder on a port ({port} put in), or null if it doesn't run here.
    public string? Command(string appDir, int port)
    {
        if (resolve != null) return resolve(appDir, port);
        return Run.Replace("{port}", port.ToString());
    }

    public string Address(int port, string cmd) => IsWindow ? $"http://127.0.0.1:{port}" :   // (the window's page: Computah serves it)
        (Url ?? (cmd.StartsWith("dotnet") || cmd.StartsWith("python") || cmd.StartsWith("php") ? "http://127.0.0.1:{port}" : "http://localhost:{port}")).Replace("{port}", port.ToString());

    // ---------- an agent's prototype: read, checked, kept ----------

    /// The runners a prototype may start (a dev command is one of these with its arguments, nothing chained).
    static readonly HashSet<string> Runners = new(StringComparer.OrdinalIgnoreCase)
    {
        "npm", "npx", "pnpm", "yarn", "bun", "bunx", "uv", "poetry", "pipenv", "deno", "node", "dotnet", "python", "python3", "py", "flask", "uvicorn", "gunicorn",
        "php", "ruby", "bundle", "rails", "go", "cargo", "trunk", "flutter", "dart", "java", "mvn", "mvnw", "gradle", "gradlew",
        "hugo", "jekyll", "zola", "mix",
    };
    static readonly HashSet<string> Markable = new(StringComparer.OrdinalIgnoreCase) { ".xaml", ".axaml", ".html", ".htm", ".vue", ".svelte", ".tsx", ".jsx", ".ts", ".js", ".astro", ".cshtml", ".razor", ".php", ".jinja", ".j2", ".hbs", ".njk", ".erb" };

    /// An agent's prototype, read; null and why if it can't be used.
    public static CanvasPrototype? Parse(string json, out string? problem)
    {
        CanvasPrototype? p;
        try { p = JsonSerializer.Deserialize<CanvasPrototype>(json, Json); }
        catch (Exception ex) { problem = "it isn't valid JSON: " + ex.Message; return null; }
        if (p == null) { problem = "it's empty"; return null; }
        // a name the agent wrote with brackets or a slash ("Blazor Server (Razor components)"): tidied, not refused
        var name = Regex.Replace(Regex.Replace(p.Name ?? "", @"[^\w .+-]", " "), @"\s+", " ").Trim();
        p.Name = name.Length > 40 ? name[..40].TrimEnd() : name;
        problem = p.Problem();
        return problem == null ? p : null;
    }

    /// What's wrong with it (null: nothing).
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "it has no name";
        if (!Regex.IsMatch(Name, @"^[\w .+-]{1,40}$")) return "its name should be a few plain words (letters, digits, - . +)";
        if (Detect.Count == 0) return "it has no detect rules (the files a project of this kind has)";
        foreach (var r in Detect)
        {
            if (string.IsNullOrWhiteSpace(r.File) || r.File.Contains("..") || Path.IsPathRooted(r.File)) return $"the detect rule \"{r.File}\" should be a file glob inside the app's folder";
            if (r.Contains != null) try { _ = new Regex(r.Contains); } catch (Exception ex) { return $"the detect words \"{r.Contains}\" aren't a regex: {ex.Message}"; }
        }
        if (Kind != null && Kind is not ("page" or "window")) return "kind should be \"page\" (a web page) or \"window\" (a desktop app's window)";
        if (string.IsNullOrWhiteSpace(Run)) return "it has no run command";
        if (Regex.IsMatch(Run, @"[&|;<>`^%\r\n]")) return "its run command is one command with its arguments: no &, |, ;, <, >, %, ^ or backquote";
        var first = Regex.Match(Run.Trim(), "^\"?([^\" ]+)").Groups[1].Value;
        var runner = Path.GetFileNameWithoutExtension(first.Replace('/', '\\').Split('\\')[^1]);
        if (!Runners.Contains(runner)) return $"its run command starts with \"{first}\": a prototype may run one of {string.Join(", ", Runners.Order())}";
        if (ArgsProblem(runner.ToLowerInvariant(), Args()) is { } argBad) return "its run command " + argBad;
        if (Workdir != null && (Workdir.Contains("..") || Path.IsPathRooted(Workdir))) return "its workdir should be a folder inside the app's folder";
        if (Url != null && !Regex.IsMatch(Url, @"^https?://(localhost|127\.0\.0\.1)(:\{port\}|:\d+)?(/\S*)?$")) return "its url should be http://localhost:{port}/… (the image's own server)";
        if (IsWindow && Marks.Any(m => !Regex.IsMatch(m, @"^\.?a?xaml$", RegexOptions.IgnoreCase))) return "a window's marks can only be XAML (\".xaml\", \".axaml\": its controls carry them to UI Automation); [] for any other UI";
        if (!IsWindow && Marks.Any(m => Regex.IsMatch(m, @"^\.?a?xaml$", RegexOptions.IgnoreCase))) return "XAML marks are for a desktop window: kind should be \"window\"";
        foreach (var m in Marks) if (!Markable.Contains(m.StartsWith('.') ? m : "." + m)) return $"\"{m}\" isn't a file Computah can mark (it can: {string.Join(" ", Markable)}); leave marks empty for a page drawn on a canvas";
        foreach (var (k, v) in new[] { ("buildStart", BuildStart), ("buildEnd", BuildEnd), ("buildError", BuildError) })
            if (v != null) try { _ = new Regex(v); } catch (Exception ex) { return $"{k} isn't a regex: {ex.Message}"; }
        if (Rebuild != null && !Regex.IsMatch(Rebuild, @"^(reload|restart|keys:[A-Za-z0-9]{1,3})$")) return "rebuild should be null, \"reload\", \"restart\" or \"keys:<what to type>\" (keys: up to 3 letters or digits, as \"keys:r\")";
        foreach (var w in Watch) if (!Regex.IsMatch(w, @"^\.?\w{1,12}$")) return $"\"{w}\" in watch should be a file extension like \".dart\"";
        if (LiveReload && Rebuild is { } rb && rb != "reload") return "liveReload is true (the server updates the page by itself) but rebuild says how to make it: with a rebuild, liveReload is false";
        if (Marks.Count == 0)
        {
            if (Probe == null) return "it has no marks, so it needs a probe: an edit of a source file that visibly changes the page (file, find, replace), to prove edits reach the page";
            if (string.IsNullOrWhiteSpace(Probe.File) || Probe.File.Contains("..") || Path.IsPathRooted(Probe.File)) return "its probe's file should be a path inside the app's folder";
            if (Probe.Find.Length == 0 || Probe.Find == Probe.Replace) return "its probe should find words in the file and replace them with different ones";
        }
        return null;
    }

    // the run command's arguments, quotes taken off
    List<string> Args() => Regex.Matches(Run.Trim(), "\"([^\"]*)\"|(\\S+)").Select(x => x.Groups[1].Success ? x.Groups[1].Value : x.Groups[2].Value).Skip(1).ToList();

    // the Python modules a prototype may run as its server
    static readonly HashSet<string> PyModules = new(StringComparer.OrdinalIgnoreCase) { "http.server", "flask", "django", "uvicorn", "gunicorn", "hypercorn", "streamlit", "mkdocs", "sphinx_autobuild", "pelican", "panel", "gradio", "reflex", "chainlit", "dash", "fastapi" };
    static readonly HashSet<string> BundleExec = new(StringComparer.OrdinalIgnoreCase) { "jekyll", "rails", "middleman", "bridgetown", "rackup", "puma", "hanami" };

    // what each runner may be given: the subcommand that runs a dev server, a module or a script of the project; never
    // code given inline, a package fetched on the spot, an install, or a path outside the app
    static string? ArgsProblem(string runner, List<string> a)
    {
        foreach (var x in a)
        {
            if (Regex.IsMatch(x, @"(^|[\\/])\.\.([\\/]|$)") || Regex.IsMatch(x, @"^[a-zA-Z]:[\\/]|^[\\/]{2}")) return $"names a path outside the app's folder ({x})";
            if (Regex.IsMatch(x, @"^([a-z][a-z0-9+.-]*://|(npm|jsr|github|git|file|pip):)", RegexOptions.IgnoreCase) &&!Regex.IsMatch(x, @"^https?://(localhost|127\.0\.0\.1)\b", RegexOptions.IgnoreCase))
                return $"fetches something from elsewhere ({x}): only the project's own code runs";
        }
        if (runner is "py" && a.Count > 0 && Regex.IsMatch(a[0], @"^-\d(\.\d+)?$")) a = a.Skip(1).ToList();   // (py -3.12 …: the version it picks)
        // pnpm --filter web dev, yarn --cwd web dev: the package it's run in, then the script
        if (runner is "pnpm" or "yarn" && a.Count > 1 && Regex.IsMatch(a[0], "^--(filter|cwd|dir)=.")) a = a.Skip(1).ToList();
        else if (runner is "pnpm" or "yarn" && a.Count > 2 && a[0] is "--filter" or "-F" or "--cwd" or "--dir" or "-C") a = a.Skip(2).ToList();
        var head = a.FirstOrDefault() ?? "";
        var second = a.ElementAtOrDefault(1) ?? "";
        bool Local(string x, params string[] exts) => !x.StartsWith('-') && !x.Contains('@') && exts.Any(e => x.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        string? Need(bool ok, string shape) => ok ? null : "should be " + shape;
        return runner switch
        {
            "npm" => Need(head is "start" || head is "run" or "run-script" && second.Length > 0 && !second.StartsWith('-'), "npm start or npm run <a script of the project>"),
            "pnpm" or "yarn" or "bun" => Need(!(head is "dlx" or "add" or "install" or "i" or "create" or "exec" or "x" or "init" or "global" or "link") && !head.StartsWith('-') && head.Length > 0
                                              && !(head == "run" && (second.Length == 0 || second.StartsWith('-'))), $"{runner} run <a script of the project> (no installs, dlx or create)"),
            "npx" or "bunx" => a.Any(x => x is "-y" or "--yes" or "-p" or "-c" or "--call" || x.StartsWith("--package") || x.StartsWith("--call=")) || a.FirstOrDefault(x => !x.StartsWith('-')) is { } tool && tool.LastIndexOf('@') > 0
                ? "may only run a tool the project already has installed, as it is (no -y, --package, -c, no @version)" : null,
            "uv" or "poetry" or "pipenv" => head != "run" || second.Length == 0 || !Runners.Contains(second) || second is "uv" or "poetry" or "pipenv"
                ? "should be " + runner + " run <one of the tools above> …"
                : ArgsProblem(second.ToLowerInvariant(), a.Skip(2).ToList()) is { } inner ? $"({second}) {inner}" : null,
            "node" => Need(Local(head, ".js", ".mjs", ".cjs"), "node <a script of the project>.js (no -e, -p, -r)"),
            "deno" => Need(head == "task" || head == "run" && a.Skip(1).Any(x => Local(x, ".ts", ".js", ".tsx", ".mjs")) && !a.Any(x => x is "-e" or "--eval"), "deno task <task> or deno run <a file of the project>"),
            "python" or "python3" or "py" => Need(head == "-m" && PyModules.Contains(second.Split('.')[0] == "http" ? second : second.Split('.')[0]) || Local(head, ".py"),
                "python <a script of the project>.py (no -c) or python -m one of " + string.Join(", ", PyModules.Order())),
            "flask" or "uvicorn" or "gunicorn" => null,
            "dotnet" => Need(head is "watch" or "run", "dotnet watch … or dotnet run … (no tool, dnx or exec)"),
            "flutter" => Need(head == "run", "flutter run …"),
            "dart" => Need(head == "run" && !second.Contains(':'), "dart run <the project's own script or package>"),
            "go" => Need(head == "run" && a.Skip(1).Any(x => x.StartsWith('.') || Local(x, ".go")) && !a.Any(x => x.Contains('@')), "go run <the project's own package> (./…, no @version)"),
            "cargo" => Need(head is "run" or "leptos" && (head != "leptos" || second is "watch" or "serve"), "cargo run … or cargo leptos watch"),
            "trunk" => Need(head == "serve", "trunk serve …"),
            "ruby" => Need(Local(head, ".rb") || Regex.IsMatch(head, @"^bin[\\/]\w+$") && second is "server" or "s" or "dev", "ruby <a script of the project>.rb or ruby bin/rails server (no -e)"),
            "bundle" => Need(head == "exec" && BundleExec.Contains(second), "bundle exec " + string.Join("|", BundleExec.Order()) + " …"),
            "rails" => Need(head is "server" or "s", "rails server …"),
            "php" => Need(head == "-S" || head == "artisan" && second == "serve", "php -S … or php artisan serve …"),
            "java" => Need(head == "-jar" && Local(second, ".jar"), "java -jar <the project's jar>"),
            "mvn" or "mvnw" => Need(a.Any(x => x is "spring-boot:run" or "quarkus:dev" or "jetty:run" or "tomcat7:run") && !a.Any(x => x.Contains("exec:")), "mvn spring-boot:run / quarkus:dev …"),
            "gradle" or "gradlew" => Need(a.Any(x => x is "bootRun" or "quarkusDev" or "run" or "appRun"), "gradle bootRun / quarkusDev / run …"),
            "hugo" => Need(head is "server" or "serve", "hugo server …"),
            "jekyll" => Need(head is "serve" or "s", "jekyll serve …"),
            "zola" => Need(head == "serve", "zola serve …"),
            "mix" => Need(head == "phx.server", "mix phx.server"),
            _ => null,
        };
    }

    /// What doesn't hold on this project for the command to be safe: npx runs only a tool installed in it, npm run only
    /// a script its package.json has (nothing downloaded and run on the spot).
    public string? RunsHere(string appDir)
    {
        if (resolve != null) return null;
        var first = Regex.Match(Run.Trim(), "^\"?([^\" ]+)").Groups[1].Value;
        var runner = Path.GetFileNameWithoutExtension(first.Replace('/', '\\').Split('\\')[^1]).ToLowerInvariant();
        var a = Args();
        var work = Workdir is { Length: > 0 } ? Path.Combine(appDir, Workdir) : appDir;
        if (runner is "npx" or "bunx")
        {
            var tool = a.FirstOrDefault(x => !x.StartsWith('-'));
            if (tool == null) return "npx runs nothing";
            var name = tool.Contains('@', StringComparison.Ordinal) && !tool.StartsWith('@') ? tool[..tool.IndexOf('@')] : tool;
            for (var d = new DirectoryInfo(work); d != null; d = d.Parent)
                if (System.IO.File.Exists(Path.Combine(d.FullName, "node_modules", ".bin", name + ".cmd")) || System.IO.File.Exists(Path.Combine(d.FullName, "node_modules", ".bin", name))) return null;
            return $"runs \"{name}\" through {runner}, but the project hasn't installed it (node_modules/.bin): only the project's own tools run";
        }
        if (runner is "npm" or "pnpm" or "yarn" or "bun" && a.Count > 0)
        {
            // the script it runs: npm start / npm run x / pnpm x / yarn run x (bun may also run a file of the project)
            // pnpm --filter web dev: the script of that package of the workspace (by its name or its folder)
            string? pkg = null;
            if (runner is "pnpm" or "yarn" && a.Count > 1 && Regex.Match(a[0], "^--(?:filter|cwd|dir)=(.+)$") is { Success: true } eq) { pkg = eq.Groups[1].Value; a = a.Skip(1).ToList(); }
            else if (runner is "pnpm" or "yarn" && a.Count > 2 && a[0] is "--filter" or "-F" or "--cwd" or "--dir" or "-C") { pkg = a[1]; a = a.Skip(2).ToList(); }
            if (pkg != null)
            {
                var s = a[0] is "run" or "run-script" ? a.ElementAtOrDefault(1) : a[0];
                foreach (var pkgJson in Glob(work, "**/package.json"))
                    try
                    {
                        var j = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(pkgJson));
                        var dir = Path.GetDirectoryName(pkgJson)!;
                        if ((string?)j?["name"] != pkg && !string.Equals(Path.GetFileName(dir), pkg, StringComparison.OrdinalIgnoreCase) && Path.GetFullPath(Path.Combine(work, pkg)) != dir) continue;
                        return s != null && j?["scripts"]?[s] != null ? null : $"runs the script \"{s}\" of {pkg}, whose package.json doesn't have it";
                    }
                    catch { }
                return $"names the package {pkg}, which the project doesn't have";
            }
            var script = a[0] is "run" or "run-script" ? a.ElementAtOrDefault(1) : a[0];
            if (script == null) return "runs no script";
            if (runner == "bun" && System.IO.File.Exists(Path.Combine(work, script))) return null;
            var pj = Path.Combine(work, "package.json");
            try { if (System.IO.File.Exists(pj) && System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(pj))?["scripts"]?[script] != null) return null; } catch { }
            return $"runs the script \"{script}\", which the project's package.json doesn't have";
        }
        // a script file it names: the project's own
        if (runner is "py" && a.Count > 0 && Regex.IsMatch(a[0], @"^-\d(\.\d+)?$")) a = a.Skip(1).ToList();
        if (runner is "node" or "python" or "python3" or "py" or "ruby" && a.FirstOrDefault() is { } file && !file.StartsWith('-') && !System.IO.File.Exists(Path.Combine(work, file)) && !System.IO.File.Exists(Path.Combine(work, file + ".rb")))
            return $"runs {file}, which isn't in the project";
        return null;
    }

    /// Kept for later projects (a file of the user's, theirs to read, change or delete). A fix of one that worked on other
    /// projects is kept beside it (asNew), so those keep theirs.
    public string Save(bool asNew = false)
    {
        Directory.CreateDirectory(Dir);
        var stem = Regex.Replace(Name.ToLowerInvariant(), @"[^\w.-]+", "-").Trim('-');
        // back to the file it came from (a kept fix stays the fix); a new one, or a fix kept beside, gets a free name
        var f = !asNew && File != null ? File : Path.Combine(Dir, stem + ".json");
        for (var n = 2; (asNew || File == null) && System.IO.File.Exists(f); n++) f = Path.Combine(Dir, $"{stem}-{n}.json");
        System.IO.File.WriteAllText(f, JsonSerializer.Serialize(this, Json));
        File = f;
        return f;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    internal HashSet<string>? MarkSet => resolve != null && Marks.Count == 0 ? null : Marks.Select(m => m.StartsWith('.') ? m : "." + m).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ---------- Computah's own ----------

    static CanvasPrototype Own(string name, Func<string, int, string?> r, bool live = true) => new() { Name = name, BuiltIn = true, resolve = r, LiveReload = live, Verified = "shipped with Computah" };

    static readonly List<CanvasPrototype> Shipped = new()
    {
        // desktop apps: their window, shown on the canvas. A XAML change needs a build: the app starts again.
        new() { Name = "WPF", Kind = "window", BuiltIn = true, resolve = (d, _) => CanvasMirror.DesktopCommand(d, "UseWPF"), LiveReload = false, Rebuild = "restart",
                Marks = new() { ".xaml" }, Watch = new() { ".xaml", ".cs", ".csproj", ".resx" }, BuildError = @"error (CS|MC)\d{4}|Build FAILED", Verified = "shipped with Computah" },
        new() { Name = "WinForms", Kind = "window", BuiltIn = true, resolve = (d, _) => CanvasMirror.DesktopCommand(d, "UseWindowsForms"), LiveReload = false, Rebuild = "restart",
                Watch = new() { ".cs", ".resx", ".csproj" }, BuildError = @"error CS\d{4}|Build FAILED", Verified = "shipped with Computah" },
        Own("Node dev server", (d, port) => Has(d, "package.json") ? CanvasMirror.NodeCommand(d, port) : null),
        Own("ASP.NET", (d, port) => Has(d, "package.json") ? null : CanvasMirror.DotnetCommand(d, port), live: false),
        Own("Python web", (d, port) => Has(d, "package.json") ? null : CanvasMirror.PythonCommand(d, port), live: false),
        Own("PHP", (d, port) => Has(d, "package.json") ? null : CanvasMirror.PhpCommand(d, port), live: false),
        Own("Plain pages", (d, _) => !Has(d, "package.json") && System.IO.File.Exists(Path.Combine(d, "index.html")) ? CanvasMirror.Static : null, live: false),
    };
    static bool Has(string d, string f) => System.IO.File.Exists(Path.Combine(d, f));

    /// What a prototype is, for the agent asked to write one.
    public const string Schema = """
        {
          "name": "Flutter web",                       // a few words: the kind of project
          "kind": "page",                              // "page": a web page its server serves; "window": a desktop app's window (Computah shows the window itself: no port, no url)
          "detect": [ { "file": "pubspec.yaml", "contains": "sdk: flutter" } ],   // every rule must hold; file is a glob from the app's folder ("**/x" any depth), contains a regex
          "run": "flutter run -d web-server --web-port {port} --web-hostname 127.0.0.1",   // ONE command (no &&, |, ;, >); {port} = the port it must use (leave it out only if the app reads the PORT environment variable, which Computah sets)
          "workdir": null,                             // a folder inside the app's folder to run it in, or null
          "url": "http://127.0.0.1:{port}",            // where the page answers
          "liveReload": false,                         // true if the server updates the page by itself when a source file changes
          "marks": [],                                 // source extensions whose tags end up as the page's DOM elements (".html", ".razor", ".tsx"…); [] if the UI is drawn on a canvas
          "buildStart": "Performing hot reload|Compiling",   // regexes on the server's output; null for the general ones
          "buildEnd": "Reloaded|Compiled|Serving at",
          "buildError": "Error:|error:",
          "rebuild": "keys:r",                         // when liveReload is false: "reload" (Computah reloads the page), "keys:r" (typed into the server: Flutter's hot reload), "restart"
          "watch": [".dart"],                          // source extensions whose change needs that rebuild
          "probe": { "file": "lib/main.dart", "find": "Flutter Demo Home Page", "replace": "Flutter Demo Home Page!" },   // with no marks: an edit that visibly changes the first page (Computah compares the page's picture before and after, then undoes it)
          "notes": "first run downloads the web SDK (slow)"   // what the next agent should know
        }
        """;
}
