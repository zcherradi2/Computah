using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Assist;

/// A reply as it streams in, cut into sentences to speak: each one goes as soon as it's complete (the first one a bit
/// sooner, at a comma, so the voice starts quickly). What isn't speech is left out: code blocks, markdown marks,
/// links (said as "a link"), hint numbers, tables. Pure.
public sealed class SpeechText
{
    readonly StringBuilder buf = new();
    bool inCode, first = true;

    /// The new text of the reply; the sentences now ready to be said.
    public List<string> Feed(string delta)
    {
        buf.Append(delta);
        return Take(final: false);
    }

    /// The reply ended: what's left.
    public List<string> Flush() => Take(final: true);

    List<string> Take(bool final)
    {
        var ready = new List<string>();
        while (true)
        {
            var s = buf.ToString();
            int cut = NextCut(s, final);
            if (cut <= 0) break;
            var piece = s[..cut];
            buf.Remove(0, cut);
            // code blocks are skipped whole (said once as "the code is in the chat")
            foreach (var line in piece.Split('\n'))
            {
                if (line.TrimStart().StartsWith("```"))
                {
                    inCode = !inCode;
                    if (inCode) ready.Add("The code is in the chat.");
                    continue;
                }
                if (inCode) continue;
                var spoken = Clean(line);
                if (spoken.Length > 0) ready.Add(spoken);
            }
        }
        if (final) { buf.Clear(); inCode = false; }
        if (ready.Count > 0) first = false;
        return ready.Where(r => r.Length > 0).ToList();
    }

    /// Where the next sentence ends (exclusive), or -1 when none is complete yet.
    int NextCut(string s, bool final)
    {
        if (s.Length == 0) return -1;
        int nl = s.IndexOf('\n');
        for (int i = 0; i < s.Length; i++)
        {
            if (nl >= 0 && i == nl) return nl + 1;
            char c = s[i];
            bool end = c is '.' or '!' or '?' or '。' or '！' or '？' || (c == ':' && i + 1 < s.Length && s[i + 1] == '\n');
            // a full stop ends a sentence when a space follows (not "3.5", "e.g.x", "file.txt")
            if (end && i + 1 < s.Length && char.IsWhiteSpace(s[i + 1]) && !Abbrev(s, i)) return i + 1;
            // the first words go sooner: at a comma once there's enough to say
            if (first && c == ',' && i >= 40 && i + 1 < s.Length && s[i + 1] == ' ') return i + 1;
        }
        return final ? s.Length : -1;
    }

    static readonly string[] Abbrevs = { "e.g", "i.e", "etc", "Mr", "Mrs", "Dr", "vs", "St", "No" };
    static bool Abbrev(string s, int dot)
    {
        int start = dot;
        while (start > 0 && !char.IsWhiteSpace(s[start - 1])) start--;
        var word = s[start..dot];
        return Abbrevs.Any(a => word.Equals(a, StringComparison.OrdinalIgnoreCase));
    }

    /// One line as it should be said.
    internal static string Clean(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("|") || Regex.IsMatch(t, @"^[-=*_]{3,}$")) return "";                       // tables, rules
        t = Regex.Replace(t, @"^#{1,6}\s*", "");                                                     // headings
        t = Regex.Replace(t, @"^([-*+]|\d+[.)])\s+", "");                                            // list marks
        t = Regex.Replace(t, @"!?\[([^\]]*)\]\([^)]*\)", "$1");                                      // [text](url): the text
        t = Regex.Replace(t, @"https?://\S+?(?=[.,;:!?)]*(\s|$))", "a link");
        t = Regex.Replace(t, @"`([^`]*)`", "$1");
        t = Regex.Replace(t, @"(\*\*|__|\*|_)(\S(.*?\S)?)\1", "$2");                                 // bold, italics
        t = Regex.Replace(t, "[①-⑳]", "");                                                 // hint numbers ①…
        t = Regex.Replace(t, @"[A-Za-z]:\\[^\s,;]+", m => System.IO.Path.GetFileName(m.Value.TrimEnd('\\', '.')) is { Length: > 0 } n ? n : "a folder");   // paths: the name
        t = Regex.Replace(t, @"\s+", " ");
        t = Regex.Replace(t, @"\s+([.,;:!?])", "$1").Trim();   // what a removed mark left before the punctuation
        return t;
    }

    /// The language of a reply, roughly, from its common words (en, fr, es, it, pt); "ar" for Arabic script.
    public static string Language(string text) => LanguageOf(text).Lang;

    /// The language and whether it's clear: enough words, well ahead of the next language (or a script of its own).
    public static (string Lang, bool Clear) LanguageOf(string text)
    {
        int letters0 = text.Count(char.IsLetter), arabic0 = Regex.Matches(text, @"[\u0600-\u06FF]").Count;
        if (letters0 > 0 && arabic0 > letters0 * 0.3) return ("ar", true);
        var ws = Regex.Matches(text.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value).ToList();
        var ranked = Scores(ws).OrderByDescending(k => k.Value).ToList();
        if (ranked[0].Value == 0) return ("en", false);
        return (ranked[0].Key, ranked[0].Value >= 4 && ranked[0].Value >= 2 * Math.Max(1, ranked[1].Value));
    }

    static Dictionary<string, int> Scores(List<string> words)
    {
        int Count(params string[] w) => words.Count(w.Contains);
        return new Dictionary<string, int>
        {
            ["en"] = Count("the", "and", "is", "you", "to", "it", "of", "that", "this", "i", "your", "with"),
            ["fr"] = Count("le", "la", "les", "et", "est", "vous", "je", "de", "des", "un", "une", "pour", "que", "pas", "ce"),
            ["es"] = Count("el", "la", "los", "las", "y", "es", "que", "de", "del", "un", "una", "para", "por", "con", "tu", "ti", "mi", "está"),
            ["it"] = Count("il", "gli", "e", "è", "che", "di", "un", "una", "per", "non", "sono", "questo"),
            ["pt"] = Count("o", "os", "as", "e", "é", "que", "de", "um", "uma", "para", "não", "você", "com"),
        };
    }
}
