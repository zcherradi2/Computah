using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Assist;

/// A short description of a project for the app canvas's mini chat, made by Computah from the project's own files (no
/// model call, no tokens to make it): what the app is built with, its pages (with their components), its components and
/// where they live, how it styles and translates. Made when the canvas opens, made again when the project's shape changes.
public sealed class CanvasBrief
{
    public string Text { get; init; } = "";
    /// A component's name or tag (CoutsMainOeuvreComponent, app-couts-main-oeuvre) → its file, from the workspace folder.
    public Dictionary<string, string> Components { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// What the brief was made from (the component files and the pages): a change of it means a new brief.
    public string Shape { get; init; } = "";

    static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", "dist", "build", "out", "bin", "obj", ".angular", ".next", ".nuxt", ".svelte-kit", "coverage", ".cache", ".vite", ".turbo", "target", "vendor", ".nx", "tmp", ".idea", ".vscode" };

    static IEnumerable<string> Files(string root, int max = 30000)
    {
        var stack = new Stack<string>(); stack.Push(root); int n = 0;
        while (stack.Count > 0 && n < max)
        {
            var d = stack.Pop();
            string[] subs, files;
            try { subs = Directory.GetDirectories(d); files = Directory.GetFiles(d); } catch { continue; }
            foreach (var s in subs) if (!Skip.Contains(Path.GetFileName(s))) stack.Push(s);
            foreach (var f in files) { n++; yield return f; }
        }
    }

    static string Rel(string root, string f) => Path.GetRelativePath(root, f).Replace('\\', '/');
    static string Read(string f, int max = 200_000) { try { var t = File.ReadAllText(f); return t.Length > max ? t[..max] : t; } catch { return ""; } }

    /// The workspace a folder belongs to: the canvas may be opened on the app's own folder inside an nx or npm
    /// workspace; its package.json, routes and libraries are the workspace's (a .git, nx.json, angular.json or the
    /// highest package.json, up to 4 levels up, never the user's own folder).
    static string Workspace(string root)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        string? best = File.Exists(Path.Combine(root, "package.json")) ? root : null;
        var d = Path.GetDirectoryName(root);
        for (int i = 0; i < 4 && d != null && !string.Equals(d.TrimEnd('\\'), home, StringComparison.OrdinalIgnoreCase); i++, d = Path.GetDirectoryName(d))
        {
            if (File.Exists(Path.Combine(d, "nx.json")) || File.Exists(Path.Combine(d, "angular.json")) || Directory.Exists(Path.Combine(d, ".git"))) return d;
            if (File.Exists(Path.Combine(d, "package.json"))) best = d;
        }
        return best ?? root;
    }

    public static CanvasBrief Make(string root, string? title = null)
    {
        if (Directory.Exists(root)) root = Workspace(root);
        var sb = new StringBuilder();
        var comps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = Directory.Exists(root) ? Files(root).ToList() : new();

        // what it's built with
        string? name = null; var stack = new List<string>();
        var pkgPath = Path.Combine(root, "package.json");
        if (File.Exists(pkgPath))
            try
            {
                using var pkg = JsonDocument.Parse(Read(pkgPath));
                if (pkg.RootElement.TryGetProperty("name", out var nm)) name = nm.GetString();
                var deps = new Dictionary<string, string>();
                foreach (var key in new[] { "dependencies", "devDependencies" })
                    if (pkg.RootElement.TryGetProperty(key, out var d) && d.ValueKind == JsonValueKind.Object)
                        foreach (var p in d.EnumerateObject()) deps[p.Name] = p.Value.GetString() ?? "";
                string V(string k) => deps.TryGetValue(k, out var v) ? " " + v.TrimStart('^', '~') : "";
                if (deps.ContainsKey("@angular/core")) stack.Add("Angular" + V("@angular/core"));
                if (deps.ContainsKey("next")) stack.Add("Next.js" + V("next"));
                else if (deps.ContainsKey("react")) stack.Add("React" + V("react"));
                if (deps.ContainsKey("vue")) stack.Add("Vue" + V("vue"));
                if (deps.ContainsKey("svelte")) stack.Add("Svelte" + V("svelte"));
                if (deps.ContainsKey("nx")) stack.Add("an nx workspace");
                if (deps.ContainsKey("tailwindcss")) stack.Add("Tailwind");
                if (deps.ContainsKey("@angular/material")) stack.Add("Angular Material");
                if (deps.Keys.Any(k => k.StartsWith("@ngx-translate"))) stack.Add("ngx-translate");
                if (deps.ContainsKey("@jsverse/transloco") || deps.ContainsKey("@ngneat/transloco")) stack.Add("Transloco");
                if (deps.ContainsKey("bootstrap")) stack.Add("Bootstrap");
                if (deps.ContainsKey("primeng")) stack.Add("PrimeNG");
            }
            catch { }
        if (files.Any(f => f.EndsWith(".scss", StringComparison.OrdinalIgnoreCase))) stack.Add("SCSS");
        sb.Append($"Project \"{title ?? name ?? Path.GetFileName(root)}\"" + (stack.Count > 0 ? ": " + string.Join(", ", stack.Distinct()) : "") + ".\n");

        // its pages: route tables read as a tree (lazy children under their parent's path), plus file-based routing
        var routeFiles = files.Where(f => Regex.IsMatch(Path.GetFileName(f), @"(routing|routes|router)(\.module)?\.(ts|tsx|js|jsx)$", RegexOptions.IgnoreCase)).Take(60).ToList();
        var tables = new Dictionary<string, string>();   // an exported route array's name → its text
        foreach (var f in routeFiles)
        {
            var t = Read(f);
            foreach (Match m in Regex.Matches(t, @"(?:export\s+)?const\s+(\w+)\s*(?::\s*[\w<>\[\]]+)?\s*=\s*\["))
                if (Balanced(t, m.Index + m.Length - 1) is { } arr) tables[m.Groups[1].Value] = arr;
        }
        var routes = new List<(string path, string comp)>();
        var lazy = new HashSet<string>(tables.Keys.Where(k => routeFiles.Any(f => Regex.IsMatch(Read(f), @"loadChildren[^;]{0,200}?\.(" + Regex.Escape(k) + @")\b"))));
        foreach (var (key, arr) in tables) if (!lazy.Contains(key)) Walk(arr, "", tables, routes, 0);
        foreach (var f in routeFiles)   // React Router's JSX routes
            foreach (Match m in Regex.Matches(Read(f), @"<Route\s+path=['""]([^'""]+)['""][^>]*element=\{<(\w+)"))
                routes.Add((m.Groups[1].Value, m.Groups[2].Value));
        foreach (var f in files.Where(f => Regex.IsMatch(Rel(root, f), @"(^|/)(app|pages)/.*(page|index)\.(tsx|jsx|vue|svelte)$")).Take(40))
            routes.Add(("/" + Regex.Replace(Rel(root, f), @"^(.*?/)?(app|pages)/|/?(page|index)\.\w+$", ""), Path.GetFileNameWithoutExtension(f)));
        var routeList = routes.Where(r => r.comp.Length > 0).Select(r => $"{(r.path.Length == 0 ? "/" : r.path)} → {r.comp}").Distinct().Take(40).ToList();
        if (routeList.Count > 0) sb.Append("Pages: " + string.Join("; ", routeList) + ".\n");

        // its components and where they live (any .ts with @Component: Angular 20 drops the .component suffix)
        var all = new List<(string tag, string cls, string rel)>();
        foreach (var f in files.Where(f => f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)).Take(4000))
        {
            string t;
            try { if (new FileInfo(f).Length > 150_000) continue; t = Read(f, 30_000); } catch { continue; }
            if (!t.Contains("@Component(")) continue;
            var sel = Regex.Match(t, @"selector\s*:\s*['""]([^'""]+)['""]").Groups[1].Value;
            var cls = Regex.Match(t, @"export\s+(?:default\s+)?class\s+(\w+)").Groups[1].Value;
            var rel = Rel(root, f);
            if (cls.Length > 0) comps[cls] = rel;
            if (sel.Length > 0) comps[sel] = rel;
            all.Add((sel, cls, rel));
        }
        foreach (var f in files.Where(f => Regex.IsMatch(f, @"\.(tsx|jsx|vue|svelte)$", RegexOptions.IgnoreCase)).Take(1500))
        {
            var n = Path.GetFileNameWithoutExtension(f);
            if (!char.IsUpper(n.FirstOrDefault())) continue;
            comps[n] = Rel(root, f);
            all.Add(("", n, Rel(root, f)));
        }
        // the pages' own components first, then the shared ones (shell, headers, ui libs), then the rest alphabetically
        var routed = routes.Select(r => r.comp).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int Rank((string tag, string cls, string rel) c) => routed.Contains(c.cls) ? 0 : Regex.IsMatch(c.rel, @"(shell|layout|header|footer|nav|shared|ui)/", RegexOptions.IgnoreCase) ? 1 : 2;
        var listed = all.OrderBy(Rank).ThenBy(c => c.rel, StringComparer.OrdinalIgnoreCase).Where((c, i) => Rank(c) < 2 || i < 18).Take(30)
                        .Select(c => $"{(c.tag.Length > 0 ? "<" + c.tag + ">" : c.cls)} {Regex.Replace(c.rel, @"\.(ts|tsx|jsx|vue|svelte)$", "")}").ToList();
        if (listed.Count > 0) sb.Append("Components: " + string.Join("; ", listed) + (all.Count > listed.Count ? $" (and {all.Count - listed.Count} more)" : "") + ".\n");

        // how it styles and translates
        var styleFiles = files.Where(f => Regex.IsMatch(Path.GetFileName(f), @"^(_?variables|_?theme|_?colors|_?tokens|styles|global|globals)\.(s?css|sass|less)$", RegexOptions.IgnoreCase)).Take(8).ToList();
        if (styleFiles.Count > 0) sb.Append("Global styles: " + string.Join(", ", styleFiles.Take(5).Select(f => Rel(root, f))) + ".\n");
        var vars = new List<string>();
        foreach (var f in styleFiles)
            foreach (Match m in Regex.Matches(Read(f, 40_000), @"(?<![\w-])(\$[\w-]+|--[\w-]+)\s*:\s*([^;\n{}]{1,40});"))
            {
                var v = $"{m.Groups[1].Value}: {m.Groups[2].Value.Trim()}";
                if (!vars.Contains(v)) vars.Add(v);
                if (vars.Count >= 24) break;
            }
        if (vars.Count > 0) sb.Append("Style variables: " + string.Join("; ", vars) + ".\n");
        var i18n = files.Where(f => Regex.IsMatch(Rel(root, f), @"(^|/)(i18n|locales?|lang|translations?)/[^/]+\.(json|xlf|xliff|ya?ml)$", RegexOptions.IgnoreCase)).Select(f => Rel(root, f)).Take(6).ToList();
        if (i18n.Count > 0) sb.Append("Translations: " + string.Join(", ", i18n) + ".\n");

        var shape = string.Join("|", comps.Values.Distinct().OrderBy(x => x)) + "#" + string.Join("|", routeList);
        return new CanvasBrief { Text = sb.ToString().TrimEnd(), Components = comps, Shape = shape };
    }

    // the text of a bracketed group starting at `open` ('[' or '{'), strings and comments skipped; null if unbalanced
    static string? Balanced(string t, int open)
    {
        if (open < 0 || open >= t.Length) return null;
        char o = t[open], c = o == '[' ? ']' : '}';
        int depth = 0;
        for (int i = open; i < t.Length; i++)
        {
            char ch = t[i];
            if (ch is '\'' or '"' or '`') { for (i++; i < t.Length && t[i] != ch; i++) if (t[i] == '\\') i++; continue; }
            if (ch == '/' && i + 1 < t.Length && t[i + 1] == '/') { while (i < t.Length && t[i] != '\n') i++; continue; }
            if (ch == '[' || ch == '{') depth++;
            else if (ch == ']' || ch == '}') { depth--; if (depth == 0) return ch == c ? t.Substring(open, i - open + 1) : null; }
        }
        return null;
    }

    // a route object's own text: what's nested inside it (its children, guards' arrays) blanked
    static string Own(string obj)
    {
        var sb = new StringBuilder(obj.Length); int depth = 0;
        for (int i = 0; i < obj.Length; i++)
        {
            char ch = obj[i];
            if (ch is '\'' or '"' or '`')
            {
                int j = i; for (j++; j < obj.Length && obj[j] != ch; j++) if (obj[j] == '\\') j++;
                if (depth <= 1) sb.Append(obj, i, Math.Min(j + 1, obj.Length) - i);
                i = j; continue;
            }
            if (ch == '[' || ch == '{') { depth++; if (depth <= 1) sb.Append(ch); continue; }
            if (ch == ']' || ch == '}') { if (depth <= 1) sb.Append(ch); depth--; continue; }
            if (depth <= 1) sb.Append(ch);
        }
        return sb.ToString();
    }

    // the routes of one route array, under a path prefix (children and lazy children walked in place)
    static void Walk(string arr, string prefix, Dictionary<string, string> tables, List<(string, string)> routes, int depth)
    {
        if (depth > 6) return;
        for (int i = 1; i < arr.Length - 1; i++)
        {
            if (arr[i] is '\'' or '"' or '`') { char q = arr[i]; for (i++; i < arr.Length && arr[i] != q; i++) if (arr[i] == '\\') i++; continue; }
            if (arr[i] != '{') continue;
            var obj = Balanced(arr, i); if (obj == null) return;
            i += obj.Length - 1;
            var own = Own(obj);
            var pm = Regex.Match(own, @"\bpath\s*:\s*['""]([^'""]*)['""]");
            if (!pm.Success) continue;
            var p = pm.Groups[1].Value;
            if (p == "**" || Regex.IsMatch(own, @"\bredirectTo\s*:")) continue;
            var full = "/" + string.Join("/", new[] { prefix.Trim('/'), p.Trim('/') }.Where(x => x.Length > 0));
            string comp = "";
            if (Regex.Match(own, @"\bcomponent\s*:\s*(\w+)") is { Success: true } cm) comp = cm.Groups[1].Value;
            else if (Regex.Match(own, @"loadComponent\s*:[^,}]*?\.then\(\s*\(?\s*\w+\s*\)?\s*=>\s*\w+\.(\w+)") is { Success: true } lm) comp = lm.Groups[1].Value;
            else if (Regex.Match(own, @"loadComponent\s*:[^,}]*?import\(\s*['""]([^'""]+)['""]\s*\)") is { Success: true } im) comp = "(" + im.Groups[1].Value + ")";
            if (comp.Length > 0) routes.Add((full, comp));
            // children: in place, or a lazily loaded table by its name
            var ci = obj.IndexOf("children", StringComparison.Ordinal);
            if (ci >= 0 && obj.IndexOf('[', ci) is int ob and >= 0 && Balanced(obj, ob) is { } kids) Walk(kids, full, tables, routes, depth + 1);
            if (Regex.Match(own, @"loadChildren\s*:[^,}]*?\.then\(\s*\(?\s*\w+\s*\)?\s*=>\s*\w+\.(\w+)") is { Success: true } lc && tables.TryGetValue(lc.Groups[1].Value, out var sub))
                Walk(sub, full, tables, routes, depth + 1);
        }
    }

    /// The source files the part's components live in (by the names and tags the page gives for it).
    public List<string> FilesFor(IEnumerable<string> namesOrTags) =>
        namesOrTags.Select(n => Components.TryGetValue(n, out var f) ? f : null).Where(f => f != null).Select(f => f!).Distinct().Take(4).ToList();
}
