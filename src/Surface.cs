using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Assist;

/// What a change of a source file does to the page, said as edits of the page itself, so that the canvas shows it the
/// moment the file changes, long before the dev server has rebuilt the app (seconds, or tens of them, on a big one).
/// Elements are found by their marks (data-cz-src): an attribute, a class, a style, the words, an element taken out,
/// a plain element put in; a string of the code the page shows; a stylesheet's rules (an Angular component's kept to
/// that component's elements). What can't be said for certain (a binding, a loop, a component put in) is left to the
/// dev server: the page shows it when it has rebuilt.
public static class Surface
{
    /// One edit of the page. Kind: attr (Name, Value; null takes it away), class (Add, Remove), style (Set: prop → value,
    /// null takes it away), text (Index: which of its own runs of words, Value), hide, insert (Html, Where: after the
    /// element or first in it), literal (From → To: the page's words that are exactly the code's string).
    public sealed record Op(string Kind, string Mark)
    {
        public string? Name { get; init; }
        public string? Value { get; init; }
        public int Index { get; init; }
        public string[]? Add { get; init; }
        public string[]? Remove { get; init; }
        public Dictionary<string, string?>? Set { get; init; }
        public string? Html { get; init; }
        public string? Where { get; init; }
        public string? From { get; init; }
        public string? To { get; init; }
    }

    public sealed class Result
    {
        public List<Op> Ops = new();
        public string Css = "";
        /// Some of the change can't be shown before the rebuild (a binding, a component, logic).
        public bool Partial;
        public bool Empty => Ops.Count == 0 && Css.Length == 0;
    }

    const string Attr = CanvasMirror.Attr;
    static readonly Regex MarkRx = new(Regex.Escape(Attr) + "=\"([^\"]+)\"", RegexOptions.Compiled);
    static readonly HashSet<string> Styles = new(StringComparer.OrdinalIgnoreCase) { ".css", ".scss", ".sass", ".less" };
    static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase) { ".ts", ".js", ".mjs", ".tsx", ".jsx", ".py", ".cs", ".php" };

    public static bool Watched(string rel) =>
        Styles.Contains(System.IO.Path.GetExtension(rel)) || Code.Contains(System.IO.Path.GetExtension(rel)) ||
        System.IO.Path.GetExtension(rel).ToLowerInvariant() is ".html" or ".htm" or ".vue" or ".svelte" or ".astro" or ".cshtml" or ".razor" or ".jinja" or ".j2" or ".hbs" or ".njk" or ".erb";

    /// The page's edits for one file's change (its text before and after, as the image has it: marks in). template: for
    /// an Angular component's stylesheet, its template's file (its rules then reach that component's elements only).
    public static Result Diff(string rel, string before, string after, string? template = null)
    {
        var r = new Result();
        before = before.TrimStart('﻿'); after = after.TrimStart('﻿');
        if (CanvasMirror.Unmarked(before) == CanvasMirror.Unmarked(after)) return r;   // marks only: nothing the page shows
        var ext = System.IO.Path.GetExtension(rel).ToLowerInvariant();
        if (Styles.Contains(ext)) { r.Css = Css(before, after, ext, template, r); return r; }
        if (ext is ".vue" or ".svelte")
        {
            var sb = StyleBlocks(before); var sa = StyleBlocks(after);
            if (sb != sa) r.Css = Css(sb, sa, ".scss", rel, r);
        }
        var hasMarks = MarkRx.IsMatch(after) || MarkRx.IsMatch(before);
        if (hasMarks) Template(rel, before, after, r, ext);
        if (Code.Contains(ext)) Literals(StripTemplates(before), StripTemplates(after), r);
        else if (!hasMarks) r.Partial = true;
        return r;
    }

    // ---------- a template: its elements by their marks ----------

    static void Template(string rel, string before, string after, Result r, string ext)
    {
        var marksB = MarkRx.Matches(before).Select(m => m.Groups[1].Value).ToHashSet();
        var marksA = MarkRx.Matches(after).Select(m => m.Groups[1].Value).ToList();
        foreach (var mk in marksA.Distinct())
        {
            if (!marksB.Contains(mk)) continue;
            var eb = CanvasMirror.Find(rel, before, mk); var ea = CanvasMirror.Find(rel, after, mk);
            if (eb == null || ea == null || eb.Name != ea.Name) { r.Partial = true; continue; }
            var ob = CanvasMirror.Unmarked(before[eb.Start..(eb.OpenEnd + 1)]); var oa = CanvasMirror.Unmarked(after[ea.Start..(ea.OpenEnd + 1)]);
            if (ob != oa) Attributes(mk, ob, oa, rel, r);
            var cb = before[(eb.OpenEnd + 1)..eb.ContentEnd]; var ca = after[(ea.OpenEnd + 1)..ea.ContentEnd];
            if (cb != ca) Words(mk, cb, ca, r);
        }
        // taken out: its mark is gone (and it wasn't inside another one taken out: that one hides it)
        var gone = marksB.Where(mk => !marksA.Contains(mk)).ToList();
        foreach (var mk in gone)
        {
            var e = CanvasMirror.Find(rel, before, mk);
            if (e == null) continue;
            var inGone = gone.Any(o => o != mk && CanvasMirror.Find(rel, before, o) is { } oe && oe.Start < e.Start && oe.End >= e.End);
            if (!inGone) r.Ops.Add(new Op("hide", mk));
        }
        Added(rel, before, after, marksB, r, ext);
    }

    static readonly Regex AttrRx = new(@"([^\s=/>""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|\{((?:[^{}]|\{[^{}]*\})*)\}|([^\s>""']+)))?", RegexOptions.Compiled);

    static List<(string name, string? value)> AttrsOf(string open)
    {
        var res = new List<(string, string?)>();
        var nm = Regex.Match(open, @"^<[\w-]+");
        var body = open[nm.Length..].TrimEnd('>').TrimEnd('/');
        foreach (Match m in AttrRx.Matches(body))
        {
            var n = m.Groups[1].Value;
            string? v = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Success ? "{" + m.Groups[4].Value + "}" : m.Groups[5].Success ? m.Groups[5].Value : null;
            res.Add((n, v));
        }
        return res;
    }

    // a binding (Angular [x] (x) *x #x, Vue :x @x v-x, Svelte on:x bind:x, JSX {…}, a template's {{ }}): only the rebuilt app knows its value
    static bool Bound(string name, string? value) =>
        Regex.IsMatch(name, @"^[\[\(\*#:@]|^(v-|on:|bind:|class:|use:|x-)|^on[A-Z]") || value != null && (value.StartsWith('{') || value.Contains("{{") || value.Contains("<%") || value.Contains("@(") || Regex.IsMatch(value, @"@\w"));

    static void Attributes(string mark, string ob, string oa, string rel, Result r)
    {
        var jsx = System.IO.Path.GetExtension(rel).ToLowerInvariant() is ".tsx" or ".jsx";
        var b = AttrsOf(ob).GroupBy(a => a.name).ToDictionary(g => g.Key, g => g.Last().value);
        var a = AttrsOf(oa).GroupBy(x => x.name).ToDictionary(g => g.Key, g => g.Last().value);
        foreach (var name in b.Keys.Union(a.Keys))
        {
            b.TryGetValue(name, out var vb); a.TryGetValue(name, out var va);
            var had = b.ContainsKey(name); var has = a.ContainsKey(name);
            if (had == has && vb == va) continue;
            if (Bound(name, vb) && had || Bound(name, va) && has) { r.Partial = true; continue; }
            var dom = jsx ? name switch { "className" => "class", "htmlFor" => "for", _ => name } : name;
            if (dom == "class")
            {
                var cb = (vb ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries); var ca = (va ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                r.Ops.Add(new Op("class", mark) { Add = ca.Except(cb).ToArray(), Remove = cb.Except(ca).ToArray() });
            }
            else if (dom == "style")
            {
                var sb = Decls(vb ?? ""); var sa = Decls(va ?? "");
                var set = new Dictionary<string, string?>();
                foreach (var p in sa) if (!sb.TryGetValue(p.Key, out var v0) || v0 != p.Value) set[p.Key] = p.Value;
                foreach (var p in sb.Keys) if (!sa.ContainsKey(p)) set[p] = null;
                if (set.Count > 0) r.Ops.Add(new Op("style", mark) { Set = set });
            }
            else r.Ops.Add(new Op("attr", mark) { Name = dom, Value = has ? WebUtility.HtmlDecode(va ?? "") : null });
        }
    }

    static Dictionary<string, string> Decls(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in s.Split(';'))
        {
            var i = part.IndexOf(':');
            if (i <= 0) continue;
            d[part[..i].Trim().ToLowerInvariant()] = part[(i + 1)..].Trim();
        }
        return d;
    }

    /// Its own runs of words (outside its children), in order; null when one is a binding or a block of the template
    /// (they don't come out as the same text nodes).
    internal static List<string>? Runs(string content)
    {
        var runs = new List<string>();
        int depth = 0, i = 0; var cur = new StringBuilder();
        void Close() { if (depth == 0 && cur.ToString().Trim().Length > 0) runs.Add(cur.ToString()); cur.Clear(); }
        while (i < content.Length)
        {
            if (content[i] == '<')
            {
                if (content.AsSpan(i).StartsWith("<!--")) { var z = content.IndexOf("-->", i, StringComparison.Ordinal); i = z < 0 ? content.Length : z + 3; continue; }
                var oe = CanvasMirror.OpenEnd(content, i);
                if (oe < 0) return null;
                var closing = i + 1 < content.Length && content[i + 1] == '/';
                var name = Regex.Match(content[(i + (closing ? 2 : 1))..], @"^[\w-]+").Value;
                if (name.Length == 0) return null;
                if (depth == 0) Close();
                if (closing) depth--;
                else if (content[oe - 1] != '/' && !VoidTag(name)) depth++;
                if (depth < 0) return null;
                i = oe + 1;
                continue;
            }
            if (depth == 0) cur.Append(content[i]);
            i++;
        }
        Close();
        foreach (var run in runs)
            if (run.Contains("{{") || run.Contains('{') || run.Contains('}') || Regex.IsMatch(run, @"@(if|for|switch|case|default|else|defer|empty|let)\b") || run.Contains("<%")) return null;
        return runs;
    }
    static bool VoidTag(string n) => n.ToLowerInvariant() is "area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input" or "link" or "meta" or "source" or "track" or "wbr";

    static void Words(string mark, string cb, string ca, Result r)
    {
        // only the words: its children's own changes are theirs (their marks)
        var rb = Runs(cb); var ra = Runs(ca);
        if (rb == null || ra == null) { if (Strip(cb) != Strip(ca)) r.Partial = true; return; }
        if (rb.Count != ra.Count) { r.Partial = true; return; }
        for (var k = 0; k < rb.Count; k++)
            if (Norm(rb[k]) != Norm(ra[k])) r.Ops.Add(new Op("text", mark) { Index = k, Value = Norm(ra[k]) });
    }
    static string Norm(string s) => Regex.Replace(WebUtility.HtmlDecode(s), @"\s+", " ").Trim();
    static string Strip(string s) => Regex.Replace(CanvasMirror.Unmarked(s), @"\s+", " ");

    // elements in the file that have no mark yet (written since): plain ones are put in where they are; anything bound,
    // a component, a loop: the rebuilt app
    static readonly HashSet<string> NotElements = new(StringComparer.OrdinalIgnoreCase)
    { "ng-template", "ng-container", "ng-content", "template", "slot", "script", "style", "html", "head", "body", "meta", "link", "title", "base", "router-outlet", "transition", "keep-alive", "component", "teleport", "suspense", "partial", "environment", "cache", "text", "noscript" };

    static void Added(string rel, string before, string after, HashSet<string> marksB, Result r, string ext)
    {
        var rx = new Regex(@"<([a-zA-Z][\w-]*)(?=[\s/>])");
        var plainBefore = CanvasMirror.Unmarked(before);
        // where markup is: an Angular component's inline templates, a Vue file's template; the rest of a script is code
        var regions = ext is ".ts" or ".js" ? Regex.Matches(after, @"\btemplate\s*:\s*`(?:\\.|[^`\\])*`").Select(x => (x.Index, x.Index + x.Length)).ToList()
                    : new List<(int, int)> { (0, after.Length) };
        int i = 0;
        while (true)
        {
            var m = rx.Match(after, i);
            if (!m.Success) break;
            var lt = m.Index;
            if (!regions.Any(g => lt >= g.Item1 && lt < g.Item2) || NotElements.Contains(m.Groups[1].Value)) { i = lt + 1; continue; }
            var oe = CanvasMirror.OpenEnd(after, lt);
            if (oe < 0) { i = lt + 1; continue; }
            var open = after[lt..(oe + 1)];
            var mk = MarkRx.Match(open);
            if (mk.Success && marksB.Contains(mk.Groups[1].Value)) { i = oe + 1; continue; }   // there before: its content is looked at by its own mark
            if (mk.Success || !Template(after, lt)) { i = oe + 1; continue; }
            var e = CanvasMirror.ElementAt(rel, after, lt);
            if (e == null) { r.Partial = true; i = oe + 1; continue; }
            var html = after[e.Start..e.End];
            // there before (unmarked: a tag Computah doesn't mark), as often as now: not new
            var plain = CanvasMirror.Unmarked(html);
            if (Count(plainBefore, plain) >= Count(CanvasMirror.Unmarked(after), plain)) { i = e.End; continue; }
            // where it goes: after the marked element just before it at its level, else first in the marked one around it
            var (anchor, where) = Anchor(rel, after, e);
            if (anchor == null || !Plain(html)) { r.Partial = true; i = e.End; continue; }
            r.Ops.Add(new Op("insert", anchor) { Html = CanvasMirror.Unmarked(html), Where = where });
            i = e.End;
        }
    }

    static int Count(string t, string s) { int n = 0, at = 0; while ((at = t.IndexOf(s, at, StringComparison.Ordinal)) >= 0) { n++; at += s.Length; } return n; }

    // inside a template (not a string of code, not a comment)
    static bool Template(string t, int i)
    {
        var open = t.LastIndexOf("<!--", i, StringComparison.Ordinal);
        if (open >= 0 && (t.IndexOf("-->", open, StringComparison.Ordinal) is var close && (close < 0 || close > i))) return false;
        return true;
    }

    static bool Plain(string html) =>
        !html.Contains("{{") && !html.Contains('{') && !Regex.IsMatch(html, @"\s[\[\(\*#:@][\w.\-\]\)]+\s*=|\s(v-|on:|bind:)[\w-]+|@(if|for|switch|defer)\b|<[a-z]+-[\w-]*[\s/>]|<[A-Z]", RegexOptions.None);

    static (string? mark, string where) Anchor(string rel, string t, CanvasMirror.Element e)
    {
        // the marked elements around it and before it, at its level
        string? parent = null; int parentStart = -1;
        string? prev = null; int prevEnd = -1;
        foreach (Match m in MarkRx.Matches(t))
        {
            if (m.Index > e.Start) break;
            var o = CanvasMirror.Find(rel, t, m.Groups[1].Value);
            if (o == null || o.Start >= e.Start) continue;
            if (o.End > e.Start) { if (o.Start > parentStart) { parent = m.Groups[1].Value; parentStart = o.Start; } }
            else if (o.End > prevEnd) { prev = m.Groups[1].Value; prevEnd = o.End; }
        }
        // the one before it is at its level only if it's inside the same parent, with nothing but space or a block's edge between
        if (prev != null && prevEnd > parentStart && Regex.IsMatch(t[prevEnd..e.Start], @"^\s*$")) return (prev, "after");
        if (parent != null && CanvasMirror.Find(rel, t, parent) is { } p && Regex.IsMatch(t[(p.OpenEnd + 1)..e.Start], @"^\s*$")) return (parent, "first");
        return (null, "");
    }

    // ---------- the code: a string it shows ----------

    static readonly Regex StrRx = new(@"(?<![\w$])(['""`])((?:\\.|(?!\1)[^\\\r\n$])*)\1", RegexOptions.Compiled);

    static void Literals(string before, string after, Result r)
    {
        if (before == after) return;
        var lb = StrRx.Matches(before).Select(m => (m.Index, m.Groups[2].Value)).ToList();
        var la = StrRx.Matches(after).Select(m => (m.Index, m.Groups[2].Value)).ToList();
        // the same code with only some strings changed: each changed string is one the page may show
        string Skeleton(string t) => StrRx.Replace(t, "\"\"");
        if (Skeleton(before) != Skeleton(after) || lb.Count != la.Count) { r.Partial = true; return; }
        for (var k = 0; k < lb.Count; k++)
        {
            var (_, f) = lb[k]; var (_, to) = la[k];
            if (f == to) continue;
            if (!Wordy(f) || !Wordy(to)) { r.Partial = true; continue; }   // a key, a path, a class list: not words
            r.Ops.Add(new Op("literal", "") { From = Unescape(f), To = Unescape(to) });
        }
    }
    // words a page may show: not a key, a path, an identifier or a list of classes
    static bool Wordy(string s) =>
        s.Length >= 2 && Regex.IsMatch(s, @"\p{L}") && !Regex.IsMatch(s, @"^[a-z0-9_./:@#-]+$") && !Regex.IsMatch(s, @"^[a-z0-9_-]+(\s+[a-z0-9_-]+)*$") || Regex.IsMatch(s, @"^[a-z]+(\s+[a-z]+)+$");
    static string Unescape(string s) => Regex.Replace(s, @"\\(.)", m => m.Groups[1].Value switch { "n" => "\n", "t" => "\t", var c => c });

    // an Angular component's inline template is markup (its marks): its strings aren't the code's
    static string StripTemplates(string t) => Regex.Replace(t, @"\btemplate\s*:\s*`(?:\\.|[^`\\])*`", "template: ``");

    // ---------- styles: rules flattened (SCSS/LESS nesting, plain variables), the changed declarations ----------

    static string StyleBlocks(string t) => string.Join("\n", Regex.Matches(t, @"<style[^>]*>([\s\S]*?)</style>").Select(m => m.Groups[1].Value));

    internal sealed record Rule(string Media, string Selector, Dictionary<string, string> Decls);

    static string Css(string before, string after, string ext, string? scope, Result r)
    {
        var rb = Rules(before, ext, out var okB); var ra = Rules(after, ext, out var okA);
        if (!okB || !okA) r.Partial = true;
        var old = rb.GroupBy(x => x.Media + "\u0001" + x.Selector).ToDictionary(g => g.Key, g => g.SelectMany(x => x.Decls).GroupBy(kv => kv.Key).ToDictionary(k => k.Key, k => k.Last().Value));
        var sb = new StringBuilder();
        foreach (var g in ra.GroupBy(x => x.Media + "\u0001" + x.Selector))
        {
            var decls = g.SelectMany(x => x.Decls).GroupBy(kv => kv.Key).ToDictionary(k => k.Key, k => k.Last().Value);
            old.TryGetValue(g.Key, out var was);
            var changed = decls.Where(kv => was == null || !was.TryGetValue(kv.Key, out var v0) || v0 != kv.Value).ToList();
            if (was != null && was.Keys.Any(k => !decls.ContainsKey(k))) r.Partial = true;   // a declaration taken out: the rebuild shows what's left
            if (changed.Count == 0) continue;
            var (media, sel) = (g.First().Media, g.First().Selector);
            var scoped = scope != null ? Scope(sel, scope) : sel;
            if (scoped == null) { r.Partial = true; continue; }
            var body = string.Join(";", changed.Select(kv => kv.Key + ":" + kv.Value));
            if (media.Length > 0) sb.Append(media).Append('{').Append(scoped).Append('{').Append(body).Append("}}\n");
            else sb.Append(scoped).Append('{').Append(body).Append("}\n");
        }
        foreach (var k in old.Keys) if (!ra.Any(x => x.Media + "\u0001" + x.Selector == k)) r.Partial = true;   // a rule taken out
        return sb.ToString();
    }

    /// A component's rule kept to its own elements: each selector's last part must be an element of its template
    /// (marked from that file). :host and ::ng-deep: left to the rebuild.
    internal static string? Scope(string selector, string template)
    {
        var parts = new List<string>();
        foreach (var raw in SplitTop(selector, ','))
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;
            if (s.Contains(":host") || s.Contains("::ng-deep") || s.Contains("/deep/") || s.Contains(">>>")) return null;
            var pe = Regex.Match(s, @"::?(before|after|placeholder|selection|first-line|first-letter|marker)\b(\([^)]*\))?\s*$");
            var main = pe.Success ? s[..pe.Index] : s;
            parts.Add(main + ":is([" + Attr + "^=\"" + template + ":\"])" + (pe.Success ? pe.Value : ""));
        }
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    static IEnumerable<string> SplitTop(string s, char by)
    {
        int depth = 0, from = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '(' or '[') depth++;
            else if (s[i] is ')' or ']') depth--;
            else if (s[i] == by && depth == 0) { yield return s[from..i]; from = i + 1; }
        }
        yield return s[from..];
    }

    /// The rules of a stylesheet, nesting flattened (& and descendants), $variables and @variables put in where they are
    /// plain values. ok false: some of it couldn't be read (a mixin, a function of variables): those declarations left out.
    internal static List<Rule> Rules(string text, string ext, out bool ok)
    {
        ok = true;
        var t = Regex.Replace(text, @"/\*[\s\S]*?\*/", "");
        if (ext is ".scss" or ".less" or ".sass") t = Regex.Replace(t, @"(?<![:""'(])//[^\n]*", "");
        var vars = new Dictionary<string, string>();
        var res = new List<Rule>();
        var okLocal = true;
        void Block(string body, string media, IReadOnlyList<string> parents)
        {
            int i = 0;
            var decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var head = new StringBuilder();
            while (i < body.Length)
            {
                var c = body[i];
                if (c == '{')
                {
                    var z = Close(body, i);
                    if (z < 0) { okLocal = false; return; }
                    var sel = head.ToString().Trim(); head.Clear();
                    var inner = body[(i + 1)..z];
                    if (sel.StartsWith("@media") || sel.StartsWith("@supports") || sel.StartsWith("@container")) Block(inner, (media.Length > 0 ? media + " " : "") + Resolve(sel, vars), parents);
                    else if (sel.StartsWith("@")) { if (!sel.StartsWith("@font-face") && !sel.StartsWith("@keyframes") && !sel.StartsWith("@layer")) okLocal = false; }
                    else
                    {
                        var mine = new List<string>();
                        foreach (var part in SplitTop(sel, ',').Select(x => x.Trim()).Where(x => x.Length > 0))
                            if (parents.Count == 0) mine.Add(part.Replace("&", ""));
                            else foreach (var p in parents) mine.Add(part.Contains('&') ? part.Replace("&", p) : p + " " + part);
                        Block(inner, media, mine);
                    }
                    i = z + 1;
                    continue;
                }
                if (c == ';')
                {
                    var d = head.ToString().Trim(); head.Clear(); i++;
                    if (d.Length == 0) continue;
                    var vm = Regex.Match(d, @"^([$@][\w-]+)\s*:\s*(.+?)(\s*!default)?$");
                    if (vm.Success && parents.Count == 0) { vars[vm.Groups[1].Value] = Resolve(vm.Groups[2].Value, vars); continue; }
                    if (d.StartsWith("@") || d.StartsWith("+") || d.StartsWith("$")) { if (!d.StartsWith("@import") && !d.StartsWith("@use") && !d.StartsWith("@forward") && !d.StartsWith("@charset")) okLocal = false; continue; }
                    var k = d.IndexOf(':');
                    if (k <= 0) continue;
                    var v = Resolve(d[(k + 1)..].Trim(), vars);
                    if (Regex.IsMatch(v, @"[$]|@[\w-]|#\{|\b(darken|lighten|mix|rgba?\(\s*\$|map-get|math\.|if)\(")) { okLocal = false; continue; }
                    decls[d[..k].Trim().ToLowerInvariant()] = v.Replace("!important", "").Trim();
                    continue;
                }
                head.Append(c); i++;
            }
            var last = head.ToString().Trim();
            if (last.Contains(':') && parents.Count > 0)
            {
                var k = last.IndexOf(':'); var v = Resolve(last[(k + 1)..].Trim(), vars);
                if (!Regex.IsMatch(v, @"[$]|@[\w-]|#\{")) decls[last[..k].Trim().ToLowerInvariant()] = v.Replace("!important", "").Trim();
            }
            if (decls.Count > 0 && parents.Count > 0)
                foreach (var p in parents.Distinct()) res.Add(new Rule(media, Regex.Replace(p, @"\s+", " ").Trim(), decls));
        }
        Block(t, "", Array.Empty<string>());
        ok = okLocal;
        return res;
    }

    static string Resolve(string v, Dictionary<string, string> vars) =>
        Regex.Replace(v, @"[$@][\w-]+", m => vars.TryGetValue(m.Value, out var x) ? x : m.Value);

    static int Close(string s, int open)
    {
        int depth = 0; char q = '\0';
        for (var i = open; i < s.Length; i++)
        {
            var c = s[i];
            if (q != '\0') { if (c == q) q = '\0'; continue; }
            if (c is '"' or '\'') { q = c; continue; }
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i;
        }
        return -1;
    }
}
