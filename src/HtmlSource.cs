using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Assist;

/// A canvas file's HTML as text: where an element is (by data-cz-id or id), and the line something is on. For the
/// agent's older tags (Computah edits that one element in the file) and for telling the agent where things are.
internal static class HtmlSource
{
    static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
        { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr" };

    /// The element whose data-cz-id (or else id) is this: [start, end) of its whole text, or null.
    public static (int start, int end)? Find(string src, string id) => Find(src, "data-cz-id", id) ?? Find(src, "id", id);

    public static (int start, int end)? Find(string src, string attr, string value)
    {
        var m = Regex.Match(src, $@"<([a-zA-Z][\w:-]*)\b[^>]*?\s{Regex.Escape(attr)}\s*=\s*[""']{Regex.Escape(value)}[""'][^>]*>");
        if (!m.Success) return null;
        var tag = m.Groups[1].Value;
        int start = m.Index, pos = m.Index + m.Length;
        if (Void.Contains(tag) || m.Value.EndsWith("/>")) return (start, pos);
        if (tag.ToLowerInvariant() is "script" or "style" or "textarea" or "title")
        {
            var close = Regex.Match(src[pos..], $@"</{tag}\s*>", RegexOptions.IgnoreCase);
            return close.Success ? (start, pos + close.Index + close.Length) : null;
        }
        int depth = 1;
        for (var t = new Regex($@"<!--[\s\S]*?-->|<(/?){Regex.Escape(tag)}\b[^>]*>", RegexOptions.IgnoreCase).Match(src, pos); t.Success; t = t.NextMatch())
        {
            if (t.Value.StartsWith("<!--")) continue;
            if (t.Groups[1].Value == "/") { if (--depth == 0) return (start, t.Index + t.Length); }
            else if (!t.Value.EndsWith("/>")) depth++;
        }
        return null;
    }

    /// The 1-based line of the element: by its id, else its words when they appear once in the body. Null otherwise
    /// (a wrong line is worse than none).
    public static int? LineOf(string src, string? id, string? text, string? tag, string? cls)
    {
        if (src.Length == 0) return null;
        int at = -1;
        if (id != null) at = Find(src, id)?.start ?? -1;
        if (at < 0 && !string.IsNullOrWhiteSpace(text))
        {
            var body = Regex.Match(src, @"<body\b", RegexOptions.IgnoreCase) is { Success: true } b ? b.Index : 0;
            var words = text.Trim(); if (words.Length > 30) words = words[..30];
            foreach (var w in new[] { words, System.Net.WebUtility.HtmlEncode(words) })
            {
                int first = src.IndexOf(w, body, StringComparison.Ordinal);
                if (first >= 0) { if (src.IndexOf(w, first + 1, StringComparison.Ordinal) < 0) at = first; break; }
            }
        }
        return at < 0 ? null : Line(src, at);
    }

    /// The line of a CSS rule with this selector in the file's styles, when it is written once.
    public static int? RuleLine(string src, string? selector)
    {
        if (string.IsNullOrEmpty(selector)) return null;
        var m = Regex.Matches(src, Regex.Escape(selector).Replace("\\ ", "\\s+") + @"\s*\{");
        return m.Count == 1 ? Line(src, m[0].Index) : null;
    }

    static int Line(string src, int at) { int line = 1; for (int k = 0; k < at; k++) if (src[k] == '\n') line++; return line; }

    /// The line of this exact text when it is in the body once (for an exact old → new in a request).
    public static int? Once(string src, string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 2) return null;
        var body = Regex.Match(src, @"<body\b", RegexOptions.IgnoreCase) is { Success: true } b ? b.Index : 0;
        var m = Regex.Matches(src[body..], @">\s*" + Regex.Escape(text) + @"\s*<");
        return m.Count == 1 ? Line(src, body + m[0].Index + 1) : null;
    }

    /// A run of words as the page shows them (one text node), found in the file however it is written there: entities
    /// (&amp;amp; &amp;nbsp; &amp;mdash;), whitespace and line breaks of the source. Only in text (not in a tag, a script or a style),
    /// only when it is there once. The snippet given is unique in the whole file (widened to its tags when the words
    /// alone are also elsewhere, as "terms" in href="terms.html"), with what goes around the words.
    public static (int line, int endLine, string old, string before, string after)? FindRun(string src, string? run)
    {
        run = (run ?? "").Trim(' ', '\t', '\r', '\n', ' ');
        if (run.Length < 2) return null;
        var sb = new System.Text.StringBuilder();
        var parts = Regex.Split(run, @"[\s ]+");
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(@"(?:\s|&nbsp;|&#160;|&#xa0;)+");
            foreach (var c in parts[i]) sb.Append(CharPat(c));
        }
        // scripts, styles, comments and tags blanked (same length): a match there isn't the page's words
        var blank = Regex.Replace(src, @"<!--[\s\S]*?-->|<(script|style|template|textarea)\b[^>]*>[\s\S]*?</\1\s*>|<[^>]*>", m => new string(' ', m.Length), RegexOptions.IgnoreCase);
        var hits = Regex.Matches(src, sb.ToString()).Where(m => string.CompareOrdinal(blank, m.Index, src, m.Index, m.Length) == 0).ToList();
        if (hits.Count != 1) return null;
        var h = hits[0];
        int a = h.Index, b = h.Index + h.Length;
        if (CountOf(src, src[a..b]) > 1)
        {
            // widened to the tags around it: ">terms</a>"
            int gt = src.LastIndexOf('>', Math.Max(0, a - 1));
            int lt = src.IndexOf('<', b); int lte = lt >= 0 ? src.IndexOf('>', lt) : -1;
            if (gt < 0 || lte < 0 || src[(gt + 1)..a].Trim().Length > 0 || src[b..lt].Trim().Length > 0) return null;
            a = gt; b = lte + 1;
            if (CountOf(src, src[a..b]) > 1) return null;
        }
        return (Line(src, a), Line(src, b - 1), src[a..b], src[a..h.Index], src[(h.Index + h.Length)..b]);
    }

    static int CountOf(string text, string s) { int n = 0; for (int i = text.IndexOf(s, StringComparison.Ordinal); i >= 0; i = text.IndexOf(s, i + 1, StringComparison.Ordinal)) n++; return n; }

    static string CharPat(char c) => c switch
    {
        '&' => "(?:&amp;|&#38;|&)",
        '<' => "(?:&lt;|&#60;)",
        '>' => "(?:&gt;|&#62;|>)",
        '"' => "(?:&quot;|&#34;|\")",
        '\'' => "(?:&#39;|&apos;|')",
        '—' => "(?:&mdash;|&#8212;|—)",
        '–' => "(?:&ndash;|&#8211;|–)",
        '…' => "(?:&hellip;|&#8230;|…)",
        '©' => "(?:&copy;|&#169;|©)",
        '’' => "(?:&rsquo;|&#8217;|’)",
        '‘' => "(?:&lsquo;|&#8216;|‘)",
        '“' => "(?:&ldquo;|&#8220;|“)",
        '”' => "(?:&rdquo;|&#8221;|”)",
        _ => Regex.Escape(c.ToString()),
    };

    /// Words as they go in the file: what must be escaped, a no-break space as &amp;nbsp;.
    /// An element without an id, by its first words (once in the body) and its tag: from its opening tag to its closing one.
    public static (int start, int end)? ElementAt(string src, string? text, string? tag)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrEmpty(tag) || src.Length == 0) return null;
        var body = Regex.Match(src, @"<body\b", RegexOptions.IgnoreCase) is { Success: true } b ? b.Index : 0;
        var words = text.Trim(); if (words.Length > 30) words = words[..30];
        int at = -1;
        foreach (var w in new[] { words, System.Net.WebUtility.HtmlEncode(words) })
        {
            int first = src.IndexOf(w, body, StringComparison.Ordinal);
            if (first >= 0) { if (src.IndexOf(w, first + 1, StringComparison.Ordinal) < 0) at = first; break; }
        }
        if (at < 0) return null;
        var t = Regex.Escape(tag);
        var opens = Regex.Matches(src[..at], $@"<{t}\b[^>]*>", RegexOptions.IgnoreCase).Cast<Match>().Reverse();
        foreach (var o in opens)
        {
            int depth = 0;
            foreach (Match k in Regex.Matches(src[o.Index..], $@"<(/?){t}\b[^>]*>", RegexOptions.IgnoreCase))
            {
                if (k.Groups[1].Value == "") depth++;
                else if (--depth == 0) { int end = o.Index + k.Index + k.Length; if (end > at) return (o.Index, end); break; }
            }
        }
        return null;
    }

    /// The file after a turn with that turn's own changes taken back: a changed stretch of lines that touches the lines
    /// the request was about (in the file before) goes back to what it was; any other change (someone else's) stays.
    /// Null when the files are too large to compare.
    public static string? RevertHunks(string before, string after, ISet<int> region)
    {
        static string[] Lines(string t) => System.Text.RegularExpressions.Regex.Split(t, "(?<=\n)");
        var a = Lines(before); var b = Lines(after);
        // lines alike but for their line ending or a BOM (an editor's save) are the same line
        static string N(string l) => l.TrimStart('\uFEFF').TrimEnd('\r', '\n');
        var na = a.Select(N).ToArray(); var nb = b.Select(N).ToArray();
        bool crlf = after.Contains("\r\n");
        string Back(string l) => N(l) + (l.EndsWith("\n") ? (crlf ? "\r\n" : "\n") : "");
        int p = 0; while (p < a.Length && p < b.Length && na[p] == nb[p]) p++;
        int s = 0; while (s < a.Length - p && s < b.Length - p && na[a.Length - 1 - s] == nb[b.Length - 1 - s]) s++;
        int n = a.Length - p - s, m = b.Length - p - s;
        if ((long)(n + 1) * (m + 1) > 2_500_000) return null;
        var L = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--) for (int j = m - 1; j >= 0; j--) L[i, j] = na[p + i] == nb[p + j] ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
        var sb = new System.Text.StringBuilder();
        for (int k = 0; k < p; k++) sb.Append(b[k]);
        int x = 0, y = 0; bool kept = false;
        while (x < n || y < m)
        {
            if (x < n && y < m && na[p + x] == nb[p + y]) { sb.Append(b[p + y]); x++; y++; continue; }
            int x0 = x, y0 = y;
            while ((x < n || y < m) && !(x < n && y < m && na[p + x] == nb[p + y]))
            {
                if (y < m && (x == n || L[x, y + 1] >= L[x + 1, y])) y++; else x++;
            }
            // the turn's: it touches the lines the request was about, or borders them (a wrapper put around the part)
            bool mine = Enumerable.Range(p + x0, x - x0).Any(region.Contains) || region.Contains(p + x0 - 1) || region.Contains(p + x);
            if (mine) for (int k = x0; k < x; k++) sb.Append(Back(a[p + k]));
            else { for (int k = y0; k < y; k++) sb.Append(b[p + k]); kept = true; }
        }
        for (int k = b.Length - s; k < b.Length; k++) sb.Append(b[k]);
        return kept ? sb.ToString() : before;   // nothing of anyone else's: the file exactly as it was
    }

    // changed stretches between two files' lines: (from line, to line) in the first, (from, to) in the second; lines that
    // differ only by their line ending or a BOM are the same
    static string NormLine(string l) => l.TrimStart('\uFEFF').TrimEnd('\r', '\n');
    static string[] SplitLines(string t) => System.Text.RegularExpressions.Regex.Split(t, "(?<=\n)");
    static List<(int a0, int a1, int b0, int b1)>? Hunks(string[] a, string[] b)
    {
        var na = a.Select(NormLine).ToArray(); var nb = b.Select(NormLine).ToArray();
        int p = 0; while (p < a.Length && p < b.Length && na[p] == nb[p]) p++;
        int s = 0; while (s < a.Length - p && s < b.Length - p && na[a.Length - 1 - s] == nb[b.Length - 1 - s]) s++;
        int n = a.Length - p - s, m = b.Length - p - s;
        if ((long)(n + 1) * (m + 1) > 2_500_000) return null;
        var L = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--) for (int j = m - 1; j >= 0; j--) L[i, j] = na[p + i] == nb[p + j] ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
        var list = new List<(int, int, int, int)>(); int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && na[p + x] == nb[p + y]) { x++; y++; continue; }
            int x0 = x, y0 = y;
            while ((x < n || y < m) && !(x < n && y < m && na[p + x] == nb[p + y])) { if (y < m && (x == n || L[x, y + 1] >= L[x + 1, y])) y++; else x++; }
            list.Add((p + x0, p + x, p + y0, p + y));
        }
        return list;
    }

    /// The lines (1-based, in the second file) of the changes between two files that are away from the given lines of the
    /// first (what a request was about): what else changed.
    public static List<int> OutsideLines(string before, string after, ISet<int> region)
    {
        var res = new List<int>();
        if (Hunks(SplitLines(before), SplitLines(after)) is not { } hs) return res;
        foreach (var (a0, a1, b0, b1) in hs)
        {
            bool mine = Enumerable.Range(a0, a1 - a0).Any(region.Contains) || region.Contains(a0 - 1) || region.Contains(a1);
            if (!mine) res.Add(b1 > b0 ? b0 + 1 : Math.Max(1, b0));
        }
        return res;
    }

    /// Another writer's change (from → to) made again on a file: each changed stretch found, with a line around it, once
    /// in the target. Null when one can't be placed.
    public static string? ApplyPatch(string target, string from, string to)
    {
        var a = SplitLines(from); var b = SplitLines(to); var t = SplitLines(target).ToList();
        if (Hunks(a, b) is not { } hs) return null;
        foreach (var (a0, a1, b0, b1) in Enumerable.Reverse(hs))
        {
            int c0 = Math.Max(0, a0 - 1), c1 = Math.Min(a.Length, a1 + 1);
            var old = a[c0..c1].Select(NormLine).ToList();
            var tn = t.Select(NormLine).ToList();
            int at = -1, count = 0;
            for (int i = 0; i + old.Count <= tn.Count; i++) if (tn.Skip(i).Take(old.Count).SequenceEqual(old)) { at = i; count++; }
            if (count != 1)
            {
                // already there (the target was taken after that change landed): nothing to do for it
                var now = Enumerable.Range(c0, a0 - c0).Select(k => NormLine(a[k])).Concat(Enumerable.Range(b0, b1 - b0).Select(k => NormLine(b[k]))).Concat(Enumerable.Range(a1, c1 - a1).Select(k => NormLine(a[k]))).ToList();
                bool there = false; for (int i = 0; i + now.Count <= tn.Count && !there; i++) there = tn.Skip(i).Take(now.Count).SequenceEqual(now);
                if (there) continue;
                return null;
            }
            var repl = new List<string>(); for (int k = c0; k < a0; k++) repl.Add(t[at + (k - c0)]);
            for (int k = b0; k < b1; k++) repl.Add(b[k]);
            for (int k = a1; k < c1; k++) repl.Add(t[at + (k - c0)]);
            t.RemoveRange(at, old.Count); t.InsertRange(at, repl);
        }
        return string.Concat(t);
    }

    public static string Encode(string? words) => (words ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace(" ", "&nbsp;");

    /// Words the page's script builds around a value (`${n} tasks left`): the script line holding their fixed part.
    public static int? ScriptBuilt(string src, string? words)
    {
        if (string.IsNullOrWhiteSpace(words)) return null;
        var pieces = Regex.Split(words, @"[\d.,:%$€£]+").Select(p => p.Trim()).Where(p => p.Length >= 4 && Regex.IsMatch(p, @"\p{L}")).OrderByDescending(p => p.Length).ToList();
        foreach (var p in pieces)
        {
            int found = -1, count = 0;
            foreach (Match s in Regex.Matches(src, @"<script\b(?![^>]*type\s*=\s*[""']application/(ld\+)?json)[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase))
                for (int i = s.Groups[2].Value.IndexOf(p, StringComparison.Ordinal); i >= 0; i = s.Groups[2].Value.IndexOf(p, i + 1, StringComparison.Ordinal)) { count++; found = s.Groups[2].Index + i; }
            if (count == 1) return Line(src, found);
        }
        return null;
    }

    /// "padding: 20px" as written inside the one rule with this selector, or null.
    public static string? RuleDecl(string src, string? selector, string? prop)
    {
        if (string.IsNullOrEmpty(selector) || string.IsNullOrEmpty(prop)) return null;
        var rules = Regex.Matches(src, Regex.Escape(selector).Replace("\\ ", "\\s+") + @"\s*\{([^}]*)\}");
        if (rules.Count != 1) return null;
        var d = Regex.Matches(rules[0].Groups[1].Value, @"(?<![\w-])" + Regex.Escape(prop) + @"\s*:\s*[^;}]+");
        return d.Count == 1 ? d[0].Value.Trim() : null;
    }

    /// The line of these words as a quoted string inside the page's scripts, when they are there once: words an app
    /// builds from its data are changed in the data, not in markup the file doesn't have.
    public static int? ScriptLine(string src, string? words)
    {
        if (string.IsNullOrWhiteSpace(words) || words.Length < 2) return null;
        int found = -1, count = 0;
        foreach (Match s in Regex.Matches(src, @"<script\b(?![^>]*type\s*=\s*[""']application/(ld\+)?json)[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase))
            foreach (Match q in Regex.Matches(s.Groups[2].Value, "([\"'`])" + Regex.Escape(words) + @"\1"))
            { count++; found = s.Groups[2].Index + q.Index; }
        return count == 1 ? Line(src, found) : null;
    }
}
