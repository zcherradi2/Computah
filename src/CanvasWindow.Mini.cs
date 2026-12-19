using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Assist;

/// The app canvas's mini chat (Alt): a small, fast helper on the person's own agent (its small model, one call, no
/// tools) that knows the project's brief, the page and the part the user means, and the image so far. A look it can
/// show, it shows on the canvas (an image change, committed with the rest). When the request needs more than it knows
/// (the code's logic, a bug, data, another page), it calls the parent: the session's agent takes that request over,
/// with what the helper understood, and answers in the same chat; the next message starts with the helper again.
public sealed partial class CanvasWindow
{
    CanvasBrief? brief;
    readonly List<(string user, string said)> miniLog = new();   // this canvas's mini chat since the last commit

    CanvasBrief Brief()
    {
        if (brief == null && AppRoot.Length > 0)
        {
            brief = CanvasBrief.Make(AppRoot, Ref.Title);
            try { CanvasBoard.WriteFile(System.IO.Path.ChangeExtension(Page, ".brief.md"), brief.Text + "\n"); } catch { }
        }
        return brief ?? new CanvasBrief();
    }

    /// After a commit: the brief is made again if the project's shape changed (a component or a page came or went).
    void BriefAfterCommit()
    {
        if (brief == null || AppRoot.Length == 0) return;
        var old = brief.Shape; var root = AppRoot; var title = Ref.Title;
        _ = Task.Run(() =>
        {
            var b = CanvasBrief.Make(root, title);
            if (b.Shape != old) Dispatcher.BeginInvoke(() => { brief = b; try { CanvasBoard.WriteFile(System.IO.Path.ChangeExtension(Page, ".brief.md"), b.Text + "\n"); } catch { } });
        });
    }

    // Not about how the app looks: the session's agent straight away (no helper call to pay for). Code, bugs, data,
    // the project's workings, or nothing pointed at and nothing visual named.
    // stems (titres, cartes, colors, rounder, agrandis, masquer…); the code's words win over the look's ("corrige le bug
    // de ce bouton" is the parent's)
    static readonly System.Text.RegularExpressions.Regex ParentWords = new(@"\b(bug|crash|plant|error|erreur|exception|fix|corrig|répar|repar|test|deploy|déploi|deploi|api\b|endpoint|database|base de données|backend|sql|query|requête|requete|logic|logique|function\b|fonction\b|commit|git\b|install|npm\b|build|compil|why\b|pourquoi|explain|expliqu|how does|comment (ça|ca|ce|il|elle) (marche|fonctionne)|doesn'?t work|does not work|ne (marche|fonctionne) pas|broken|cassé|casse\b|faux\b|wrong|calcul)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex LookWords = new(@"\b(colou?r|couleur|background|fond|border|bordure|font|police|size|taille|big|small|grand|petit|agrandi|rétréci|retreci|bold|gras|italic|ital|upper|majuscul|minuscul|align|cent(er|re|r)|margin|marge|padding|espac|space|gap|round|arrondi|shadow|ombre|hide|cach|masqu|show|affich|move|déplac|deplac|rename|renomm|text|texte|word|mot|label|libell|title|titr|icon|icône|button|bouton|card|carte|width|largeur|height|hauteur|look|style|violet|red\b|rouge|blue|bleu|green|vert|orange|gr[ae]y|gris|black|noir|white|blanc|dark|light|clair|sombre|delete|supprim|remove|enl[eè]v|add\b|ajout|note|header|en-tête|entete|footer|logo|image|photo)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    internal static bool ForParent(string text, bool pointed) =>
        ParentWords.IsMatch(text) || !pointed && !LookWords.IsMatch(text);

    internal static string MiniPrompt(string brief, string page, string part, string image, IReadOnlyList<(string user, string said)> log, string text) =>
        "You are the quick helper of an app canvas in Computah: the user shapes their running app on a canvas and commits the result to the project later. " +
        "You change only how the app looks or reads ON THE CANVAS (an image change, shown at once with CSS selectors of the running page; it goes into the project at the next commit). " +
        "You never edit files. Answer with ONE JSON object and nothing else:\n" +
        "{\"reply\": \"one short sentence for the user\", \"change\": null or {\"label\": \"what it does, in a few words\", \"note\": \"the source change it will need at commit (file and what changes)\", " +
        "\"previews\": [{\"selector\": \"CSS selector in the running page\", \"text\": \"new words\", \"style\": {\"background-color\": \"#f3eefe\"}, \"addClass\": \"…\", \"removeClass\": \"…\", \"attr\": {\"name\": \"value\"}, \"hide\": true}, " +
        "{\"insert\": \"HTML of a new element\", \"after\": \"CSS selector of the element it goes right after\"}], " +
        "\"css\": null, \"edits\": [{\"file\": \"a source file below, as named\", \"find\": \"text that is in that file exactly once, copied exactly\", \"replace\": \"what it becomes\"}]}, \"callParent\": null or {\"why\": \"what you'd need\", \"summary\": \"what the user wants, as you understood it\"}}\n" +
        "Rules for a change: \"this\" / \"ce\" / \"cette\" means only the part the user means: use its selector, given below. Style keys are CSS properties in kebab-case, values are strings. " +
        "The page already has the styles and components it needs: prefer its own classes (addClass of a class the page uses, a new element made like one beside it) and its colours to new values. " +
        "When the part is one of several alike (cards of a list, rows: one component or class makes them all), a change to their shared rule changes them all: for this one only, its edits give it its own class or prop and style that. " +
        "edits are the change in the project's source, written as they are when the user commits (no one redoes it): they must give exactly what the previews show, in the files' own classes and variables. " +
        "Give them whenever the source below has the part; leave them out ([]) only when it doesn't. " +
        "A new element: an insert preview, placed with after, before or into (a selector). Use css (compiled CSS rules) only when every element of a kind should change, and say so in the label.\n" +
        "Make the change when it's about how something looks or reads on this page and you know enough from what's below. " +
        "Call the parent (the session's agent, who knows the whole project and conversation) when it needs the project's code or logic, data, a bug, another page, or you aren't sure what they mean; then don't make a change. " +
        "A question about the page you can answer from what's below: reply, no change.\n\n" +
        $"THE PROJECT (made from its files):\n{brief}\n\nTHE PAGE: {page}\n" + (part.Length > 0 ? $"THE PART THE USER MEANS: {part}\n" : "") +
        (image.Length > 0 ? $"ON THE CANVAS ALREADY (not in the project yet): {image}\n" : "") +
        (log.Count > 0 ? "EARLIER IN THIS CHAT:\n" + string.Join("\n", log.TakeLast(6).Select(l => $"user: {l.user}\nyou: {l.said}")) + "\n" : "") +
        $"\nTHE USER NOW: {text}";

    /// What the helper knows of the part the user means: its description, its component and files, its HTML and look.
    async Task<string> PartOf(string? id)
    {
        if (id == null) return "";
        var sb = new System.Text.StringBuilder();
        var sources = "";
        try
        {
            var raw = await Eval($"JSON.stringify(__czApi.about({J(id)}))");
            var el = JsonNode.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"null\"") ?? "null");
            if (el?["loc"] is { } loc)
            {
                sb.Append(Describe(loc, "")).Append(Hints(loc));
                var names = new List<string>();
                if (loc["src"]?["names"] is JsonArray n) names.AddRange(n.Select(Str).Where(x => x != null)!);
                if (loc["src"]?["comps"] is JsonArray c) names.AddRange(c.Select(Str).Where(x => x != null)!);
                var mark = mirror != null ? await MarkNear(id) : null;
                var files = Brief().FilesFor(names);
                if (files.Count > 0) sb.Append("; its component's files: " + string.Join(", ", files));
                if (mark != null) sb.Append($"; its element is at line {mark[(mark.LastIndexOf(':') + 1)..]} of {Path.GetRelativePath(mirror!.AppDir, Path.Combine(mirror.Dir, CanvasMirror.FileOf(mark))).Replace('\\', '/')}");
                sb.Append('.');
                if (files.Count > 0 || mark != null) sources = SourcesOf(files, mark);
            }
            var look = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (!n) return ''; const c = n.cloneNode(true); for (const k of [c, ...c.querySelectorAll('*')]) {{ [...k.attributes].filter(a => /^data-cz|^contenteditable/.test(a.name)).forEach(a => k.removeAttribute(a.name)); [...k.classList].filter(x => x.startsWith('__cz')).forEach(x => k.classList.remove(x)); }} const s = getComputedStyle(n); return c.outerHTML.slice(0, 1200) + '\\nIts look: color ' + s.color + ', background ' + s.backgroundColor + ', font ' + s.fontSize + ' ' + s.fontWeight + ', padding ' + s.padding + ', border ' + s.border + ', radius ' + s.borderRadius; }})()");
            if (look != null && JsonSerializer.Deserialize<string>(look) is { Length: > 0 } lk) sb.Append("\nIts HTML: ").Append(lk);
        }
        catch { }
        return sb.ToString() + (sources.Length > 0 ? "\nITS SOURCE (the edits are made in these, exactly):\n" + sources : "");
    }

    /// The component's own files as they are (its code, template and stylesheet), so the helper's edit is the real one.
    /// A long file: the lines around the part pointed at (its template's mark), a stylesheet's start and end (a new
    /// rule goes at its end): the part is always in what it sees, whatever the file's length.
    string SourcesOf(IEnumerable<string> comps, string? mark = null)
    {
        var sb = new System.Text.StringBuilder();
        var baseDir = mirror?.AppDir ?? AppRoot;
        var files = new List<string>();
        string? markFile = null; int markLine = 0;
        if (mark != null && mirror != null && mark.LastIndexOf(':') is var ci and > 0 && int.TryParse(mark[(ci + 1)..], out markLine))
        {
            markFile = Path.GetFullPath(Path.Combine(mirror.Dir, CanvasMirror.FileOf(mark).Replace('/', '\\')));
            var stem0 = Path.Combine(Path.GetDirectoryName(markFile)!, Path.GetFileNameWithoutExtension(markFile));
            files.AddRange(new[] { markFile, stem0 + ".ts", stem0 + ".scss", stem0 + ".css", stem0 + ".less" });
        }
        foreach (var rel in comps.Take(2))
        {
            var full = Path.GetFullPath(Path.Combine(baseDir, rel.Replace('/', '\\')));
            var stem = Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full));
            files.AddRange(new[] { full, stem + ".html", stem + ".scss", stem + ".css", stem + ".less" });
        }
        var total = 0;
        foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (total > 24_000 || !File.Exists(f)) continue;
            string t; try { t = File.ReadAllText(f); } catch { continue; }
            var name = Path.GetRelativePath(baseDir, f).Replace('\\', '/');
            string shown;
            if (string.Equals(f, markFile, StringComparison.OrdinalIgnoreCase) && t.Length > 7000)
            {
                // the lines around the part (as the file has them: the marks count its lines)
                var lines = t.Split('\n');
                int a = Math.Max(0, markLine - 1 - 50), b = Math.Min(lines.Length, markLine - 1 + 70);
                var part = string.Join("\n", lines[a..b]);
                if (mirror != null) part = CanvasMirror.Unmarked(part);
                shown = $"(lines {a + 1}–{b} of {lines.Length}; the part is at line {markLine})\n" + part;
            }
            else
            {
                if (mirror != null) t = CanvasMirror.Unmarked(t);
                if (t.Length <= 7000) shown = t;
                else if (System.Text.RegularExpressions.Regex.IsMatch(f, @"\.(s?css|less|sass)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) shown = t[..3000] + "\n…(lines left out)…\n" + t[^3000..];
                else shown = t[..6000] + "\n…(cut)";
            }
            total += shown.Length;
            sb.Append("--- ").Append(name).Append('\n').Append(shown).Append('\n');
        }
        return sb.ToString();
    }

    // ---------- what the user sees, for the agent ----------

    // the images the user gave, and a picture of the part they point at (the agent sees what they see)
    async Task<List<string>> WithPartShot(string? id, List<string> images)
    {
        var all = new List<string>(images);
        if (id != null && all.Count < 4 && await PartShot(id) is { } shot) all.Add(shot);
        return all;
    }

    /// The part pointed at, as it looks on the canvas now (its selection outline included), with ~60 px around it:
    /// a JPEG (base64) at most 900 px wide. Null if it isn't on the page.
    internal async Task<string?> PartShot(string id)
    {
        if (web.CoreWebView2 == null || !ready) return null;
        try
        {
            var raw = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (!n) return null; const r = n.getBoundingClientRect(); if (!r.width && !r.height) return null; " +
                "const pad = 60, x = Math.max(0, r.left + scrollX - pad), y = Math.max(0, r.top + scrollY - pad); " +
                "const w = Math.min(document.documentElement.scrollWidth - x, r.width + 2 * pad), h = Math.min(Math.max(document.documentElement.scrollHeight, innerHeight) - y, Math.min(r.height + 2 * pad, 900)); " +
                "return JSON.stringify([x, y, w, h]); })()");
            if (raw == null || JsonSerializer.Deserialize<string>(raw) is not { } js || JsonSerializer.Deserialize<double[]>(js) is not { Length: 4 } b || b[2] < 2 || b[3] < 2) return null;
            var scale = Math.Min(1.0, 900 / b[2]);
            var args = J(new { format = "jpeg", quality = 72, captureBeyondViewport = true, clip = new { x = b[0], y = b[1], width = b[2], height = b[3], scale } });
            var res = await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", args);
            using var d = JsonDocument.Parse(res);
            return d.RootElement.TryGetProperty("data", out var data) ? data.GetString() : null;
        }
        catch (Exception ex) { Paths.Log("canvas part shot: " + ex.Message); return null; }
    }

    // ---------- back to how it was ----------

    internal static bool IsRevert(string text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text.Trim().TrimEnd('.', '!').ToLowerInvariant(), @"^please\s+|\s+please$", "");
        var w = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 0 || w.Length > 8) return false;
        // "undo", "reset this", "revert it", "restore that"
        if (w[0] is "undo" or "reset" or "revert" or "restore" && w.Skip(1).All(x => x is "this" or "it" or "that" or "here" or "all" or "everything" or "changes" or "the" or "change")) return true;
        // "put it back", "take this back"
        if (w.Length <= 3 && w[0] is "put" or "take" && w[^1] == "back") return true;
        // "return this to original", "make it as it was", "back to the original", "set it to default"
        var back = t.Contains("original") || t.Contains("as it was") || t.Contains("how it was") || t.Contains("default") || t.EndsWith(" back");
        return back && (w[0] is "return" or "revert" or "reset" or "restore" or "bring" or "put" or "set" or "change" or "turn" or "make" or "go" or "back" or "original");
    }

    // the part's own mark, or the nearest marked one around it
    async Task<string?> MarkNear(string? id)
    {
        if (id == null) return null;
        var raw = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); const m = n && n.closest('[{CanvasMirror.Attr}]'); return m ? m.getAttribute('{CanvasMirror.Attr}') : null; }})()");
        string? mk = null;
        try { mk = raw == null ? null : JsonSerializer.Deserialize<string>(raw); } catch { }
        // the part as it was pointed at: the framework may have drawn it again since (a rebuild while the helper or
        // the agent worked), and its new node has no canvas id
        if (mk != null) { markOf[id] = mk; return mk; }
        return markOf.GetValueOrDefault(id);
    }
    readonly Dictionary<string, string> markOf = new();
    string? lastPart;   // the part of the canvas chat's last message

    /// Every change made to this part (and the parts in it) taken back, newest first, exactly as ↶ does; the canvas's
    /// looks over it go; the page shows the source again at once. Says what it did.
    async Task<string> RevertPart(string id)
    {
        var raw = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (!n) return null; const own = n.closest('[{CanvasMirror.Attr}]'); " +
            $"return JSON.stringify([...new Set([own, ...n.querySelectorAll('[{CanvasMirror.Attr}]')].filter(Boolean).map(m => m.getAttribute('{CanvasMirror.Attr}')))]); }})()");
        List<string> marks = new();
        try { if (raw != null && JsonSerializer.Deserialize<string>(raw) is { } js) marks = JsonSerializer.Deserialize<List<string>>(js) ?? new(); } catch { }
        if (marks.Count == 0) return "I can't tell which part of the source this is, so nothing was taken back.";
        LoadStage();
        bool Touches(StageChange ch) => ch.Mark is { } mk && marks.Contains(mk)
            || ch.Intent != null && MarkOf(ch.Intent) is { } im && marks.Contains(im);
        var list = appStage.Changes.Where(Touches).Reverse().ToList();
        // the canvas's looks over it: gone
        var dropped = 0;
        foreach (var b in bridges.ToList())
        {
            var hit = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (!n) return 0; const sh = new CSSStyleSheet(); try {{ sh.replaceSync({J(b.Css)}); }} catch {{ return 0; }} " +
                "return [...sh.cssRules].some(r => { try { return n.matches(r.selectorText) || !!n.querySelector(r.selectorText) || !!n.closest(r.selectorText); } catch { return false; } }) ? 1 : 0; })()");
            if (hit == "1") { DropBridge(b.Id); dropped++; }
        }
        var done = new List<string>();
        foreach (var ch in list)
        {
            if (ch.Writes != null && !MirrorUndo(ch)) break;
            appStage.Changes.Remove(ch); appDropped.Add(ch); droppedIds.Add(ch.Id);
            done.Add(ch.Label);
            // the page as the source has it again, at once: the style or words Computah patched in, undone there too
            if (ch.Intent is { } it)
            {
                var at = MarkOf(it);
                var sel = J($"[{CanvasMirror.Attr}=\"{at}\"]");
                if (Str(it["kind"]) == "style" && Str(it["prop"]) is { Length: > 0 } prop)
                    Run($"document.querySelectorAll({sel}).forEach(n => {{ n.style.removeProperty({J(prop)}); if ({J(prop)} === 'background') n.style.removeProperty('background-color'); }})");
                else if (Str(it["kind"]) == "text" && Str(it["from"]) is { } f && Str(it["to"]) is { } t)
                    Run($"document.querySelectorAll({sel}).forEach(n => {{ for (const k of n.childNodes) if (k.nodeType === 3 && k.textContent.includes({J(t.Trim())})) {{ k.textContent = k.textContent.replace({J(t.Trim())}, {J(f.Trim())}); return; }} }})");
                else if (Str(it["kind"]) == "move" && it["offset"] != null)
                    Run($"document.querySelectorAll({sel}).forEach(n => n.style.removeProperty('translate'))");
            }
        }
        SaveStage(); PushStage();
        if (mirror is { LiveReload: false } && done.Count > 0) { imageOther = true; ImageChanged(); }
        if (done.Count == 0 && dropped == 0) return "Nothing was changed on this part here: it's as the project has it.";
        var left = list.Count - done.Count;
        return (done.Count > 0 ? $"Back to how it was: took back {done.Count} change{(done.Count == 1 ? "" : "s")} ({string.Join("; ", done.Take(4))})." : "Back to how it was.") +
               (left > 0 ? $" {left} other{(left == 1 ? "" : "s")} couldn't be taken back apart (a later change on the same lines)." : "") +
               " Ctrl+Y brings the last one back.";
    }

    static string? QuickName(string hex) => Colours.FirstOrDefault(kv => kv.Value.Equals(hex, StringComparison.OrdinalIgnoreCase)).Key;

    // whether the part shows the colour now (the page's computed value, the colour normalised the same way)
    // (found by its mark: the page may load again meanwhile, its dev server rebuilding; then it's waited for)
    async Task<bool> QuickShows(string mark, string prop, string value)
    {
        var sel = $"[{CanvasMirror.Attr}=\"{mark}\"]";
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(i < 8 ? 120 : 400);
            var cssProp = prop == "background" ? "background-color" : prop;
            var raw = await Eval($"(() => {{ const n = document.querySelector({J(sel)}); if (!n) return 'gone'; " +
                $"const t = document.createElement('i'); t.style.setProperty({J(cssProp)}, {J(value)}); document.body.appendChild(t); const want = getComputedStyle(t).getPropertyValue({J(cssProp)}); t.remove(); " +
                $"return getComputedStyle(n).getPropertyValue({J(cssProp)}) === want ? 'yes' : 'no'; }})()");
            if (raw == "\"yes\"") return true;
            if (raw == "\"no\"" && i >= 7) return false;   // there, and not showing it (a moment given for the page's patch)
        }
        return false;
    }

    // the part a plain look is for: its own mark (null when only a parent is marked) and the property meant
    async Task<(string? own, string prop)?> QuickLookOn(string id, (string prop, string value) q)
    {
        var raw = await Eval($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (!n) return null; " +
            $"const s = getComputedStyle(n); const bg = s.backgroundColor && !/rgba\\(0, 0, 0, 0\\)|transparent/.test(s.backgroundColor); " +
            $"const btn = /^(BUTTON|INPUT|SELECT)$/.test(n.tagName) || n.getAttribute('role') === 'button' || /\\bbtn\\b|button/i.test(n.className || ''); " +
            $"return JSON.stringify({{ own: n.getAttribute('{CanvasMirror.Attr}'), fill: bg || btn, image: s.backgroundImage !== 'none' }}); }})()");
        if (raw == null || JsonSerializer.Deserialize<string>(raw) is not { } js) return null;
        using var d = JsonDocument.Parse(js);
        var own = d.RootElement.GetProperty("own").ValueKind == JsonValueKind.String ? d.RootElement.GetProperty("own").GetString() : null;
        var prop = q.prop == "auto" ? (d.RootElement.GetProperty("fill").GetBoolean() ? "background-color" : "color") : q.prop;
        if (prop == "background-color" && d.RootElement.GetProperty("image").GetBoolean()) prop = "background";
        return (own, prop);
    }

    /// One message in the app canvas's chat: the helper first (unless it's plainly the parent's), the parent when it says so.
    async Task MiniChat(CanvasChat c, string? id, double? px, double? py, string text, List<string> images, bool aboutPage = false)
    {
        // nothing pointed at (and not the chat about the page): "it", "centered" mean the part of their last message
        if (id == null && !aboutPage && lastPart != null && await Eval($"!!document.querySelector('[data-cz-id=\"' + CSS.escape({J(lastPart)}) + '\"]')") == "true") id = lastPart;
        if (id != null) lastPart = id;
        if (mirror != null && id != null) await MarkNear(id);   // remembered now, while the part is the one pointed at
        if (aboutPage) { await ToParent(c, null, px, py, text, images, null, page: true); return; }
        // "return this to original", "undo this": every change made to this part taken back, exactly; no model
        if (mirror != null && id != null && images.Count == 0 && IsRevert(text))
        {
            c.ShowReply(await RevertPart(id));
            miniLog.Add((text, "taken back")); if (miniLog.Count > 12) miniLog.RemoveAt(0);
            return;
        }
        // a plain look ("make this red", "bold"): on the page at once, and in the source when its part is marked; no model
        if (mirror != null && id != null && images.Count == 0 && QuickLook(text) is { } q && await QuickLookOn(id, q) is { } ql)
        {
            if (ql.own != null)
            {
                void Write(string value)
                {
                    queue.Add(new System.Text.Json.Nodes.JsonObject
                    {
                        ["kind"] = "style", ["prop"] = ql.prop, ["value"] = value, ["label"] = text,
                        ["loc"] = new System.Text.Json.Nodes.JsonObject { ["src"] = new System.Text.Json.Nodes.JsonObject { ["at"] = ql.own, ["own"] = true } },
                    });
                    FlushMirror();
                }
                Write(q.value);
                // what the page shows now: a stronger rule (an !important one) beats a plain inline style; then the
                // inline style is important too (it beats any stylesheet's); still not: the agent finds why
                var shows = await QuickShows(ql.own, ql.prop, q.value);
                if (!shows) { Write(q.value + " !important"); shows = await QuickShows(ql.own, ql.prop, q.value); }
                var what = $"{(ql.prop is "background-color" or "background" ? "its background" : ql.prop == "color" ? "its words" : ql.prop)} {(q.value.StartsWith('#') ? q.value : "")}{(QuickName(q.value) is { } nm ? " (" + nm + ")" : "")}";
                if (shows)
                {
                    miniLog.Add((text, $"{ql.prop} {q.value}")); if (miniLog.Count > 12) miniLog.RemoveAt(0);
                    c.ShowReply($"Done: {what}.");
                    return;
                }
                Bridge($"[data-cz-id=\"{id}\"]{{{ql.prop}:{q.value}}}");
                await ToParent(c, id, px, py, text, images, ($"Computah set {what} on the part's own style (inline, even !important) and the page still doesn't show it", text));
                return;
            }
            // its part isn't marked by itself: shown at once while the helper or the agent finds where the source makes it
            Bridge($"[data-cz-id=\"{id}\"]{{{ql.prop}:{q.value}}}");
        }
        var agent = AgentCall.Chosen();
        if (agent == null || !Settings.Load().CanvasHelper || ForParent(text, id != null)) { await ToParent(c, id, px, py, text, images, null); return; }
        LoadStage();
        var image = string.Join("; ", appStage.Changes.Select(x => x.Label + (x.Route != null && !Here(x) ? $" (on {x.Route})" : "")));
        var page = (appAt.Length > 0 ? appAt : Ref.Url!) + (TrailOf(journal, RouteNow) is { } tr ? " (reached by: " + string.Join(" → ", tr) + ")" : "");
        var prompt = MiniPrompt(Brief().Text, page, await PartOf(id), image, miniLog, text);
        c.Working("Thinking…");
        var raw = images.Count > 0 ? await AgentCall.AskWithImagesAsync(agent, prompt, images, Roles.Helpers, 1500, "canvas helper")
                                   : await AgentCall.AskAsync(agent, prompt, Roles.Helpers, 1500, "canvas helper");
        if (closedFlag) return;
        var (reply, change, parent) = ParseMini(raw);
        // its edits don't fit the source (a find text not copied exactly): once more, told why, before the agent
        if (mirror != null && change != null && parent == null && HelperProblem(change) is { } problem)
        {
            Paths.Log("canvas helper retry: " + problem);
            var again = prompt + "\n\nYOUR ANSWER WAS:\n" + raw + "\nIT DOESN'T APPLY: " + problem + ". Answer again with the whole JSON object.";
            var raw2 = images.Count > 0 ? await AgentCall.AskWithImagesAsync(agent, again, images, Roles.Helpers, 1500, "canvas helper")
                                        : await AgentCall.AskAsync(agent, again, Roles.Helpers, 1500, "canvas helper");
            if (closedFlag) return;
            var r2 = ParseMini(raw2);
            if (raw2 != null && (r2.change != null || r2.parent != null)) { raw = raw2; (reply, change, parent) = r2; }
        }
        if (raw == null || (reply == null && change == null && parent == null)) { await ToParent(c, id, px, py, text, images, null); return; }   // the helper didn't answer: the parent does
        if (parent != null) { await ToParent(c, id, px, py, text, images, parent); return; }
        if (change != null)
        {
            change.Id = "h" + DateTime.UtcNow.Ticks.ToString()[^8..]; change.Route = RouteNow; change.At = DateTime.UtcNow;
            change.Trail = TrailOf(journal, RouteNow);
            if (string.IsNullOrWhiteSpace(change.Label)) change.Label = text.Length > 40 ? text[..39] + "…" : text;
            if (mirror != null)
            {
                change.Mark ??= await MarkNear(id);
                // the image: the helper's edits made in its source (what it showed is what the source now shows)
                if (MirrorHelper(change) is { } made) { LoadStage(); appStage.Changes.Add(made); SaveStage(); PushStage(); if (mirror is { LiveReload: false }) NavigateApp(); miniLog.Add((text, reply ?? made.Label)); if (miniLog.Count > 12) miniLog.RemoveAt(0); c.ShowReply(reply ?? "Done: " + made.Label + "."); return; }
                await ToParent(c, id, px, py, text, images, ("its edits don't apply to the source as it is", reply ?? change.Label)); return;
            }
            await Pin(change, id);
            if (change.Previews.Count == 0 && string.IsNullOrWhiteSpace(change.Css)) { change = null; reply = (reply ?? "") + " (It can't be shown on this page.)"; }
            else { LoadStage(); appStage.Changes.Add(change); SaveStage(); PushStage(); }
        }
        var said = reply ?? (change != null ? "Shown on the canvas: " + change.Label + "." : "Done.");
        miniLog.Add((text, said)); if (miniLog.Count > 12) miniLog.RemoveAt(0);
        c.ShowReply(said);
    }

    // the first whole JSON object in a text (strings respected), null when there's none or it's cut off
    static string? FirstObject(string t)
    {
        for (int a = t.IndexOf('{'); a >= 0; a = t.IndexOf('{', a + 1))
        {
            int depth = 0;
            for (int i = a; i < t.Length; i++)
            {
                char ch = t[i];
                if (ch == '"') { for (i++; i < t.Length && t[i] != '"'; i++) if (t[i] == '\\') i++; continue; }
                if (ch == '{') depth++;
                else if (ch == '}' && --depth == 0)
                {
                    var s = t.Substring(a, i - a + 1);
                    try { if (JsonNode.Parse(s) is JsonObject) return s; } catch { }
                    break;
                }
            }
        }
        return null;
    }

    // a style or attribute map as the layer can set it: kebab-case keys, string values (700, 1.5, true…)
    static void Tidy(JsonObject? m, bool css)
    {
        if (m == null) return;
        foreach (var (k, v) in m.ToList())
        {
            var key = css ? System.Text.RegularExpressions.Regex.Replace(k, "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant() : k;
            var val = v is JsonValue jv ? (jv.TryGetValue<string>(out var s) ? s : jv.ToJsonString().Trim('"')) : v?.ToJsonString() ?? "";
            m.Remove(k); m[key] = val;
        }
    }

    /// A helper's previews, as a hand-made change would be: on the part the user means (its selector and words, when the
    /// helper's selector takes it in along with others), every preview with the words that find its part, a new element
    /// placed after the part when the helper didn't say where; then measured for the check (like parts, shared words).
    async Task Pin(StageChange change, string? id)
    {
        try
        {
            string? sel = null, words = null;
            if (id != null && await Eval($"JSON.stringify(__czApi.about({J(id)}))") is { } ab)
            {
                var loc = JsonNode.Parse(JsonSerializer.Deserialize<string>(ab) ?? "null")?["loc"];
                sel = Str(loc?["sel"]); words = Str(loc?["text"]);
            }
            var raw = await Eval($"JSON.stringify(window.__czApp ? __czApp.pin({J(PreviewsOf(change))}, {J(id)}, {J(sel)}, {J(words)}) : null)");
            var arr = JsonNode.Parse(JsonSerializer.Deserialize<string>(raw ?? "\"null\"") ?? "null") as JsonArray;
            if (arr != null)
            {
                var pinned = arr.Select(x => x == null ? null : JsonSerializer.Deserialize<StagePreview>(x.ToJsonString())).Where(p => p != null).Select(p => p!).ToList();
                change.Previews = pinned;
            }
            // CSS that names parts by their position (nth-of-type) isn't "every element of a kind": it would land on a
            // neighbour once another part goes; the previews say it (found by their words)
            if (change.Css is { } css && System.Text.RegularExpressions.Regex.IsMatch(css, @":nth-(of-type|child)\(")) change.Css = null;
            var m = await Eval($"JSON.stringify(window.__czApp ? __czApp.measure({J(PreviewsOf(change))}) : [])");
            var ms = JsonNode.Parse(JsonSerializer.Deserialize<string>(m ?? "\"[]\"") ?? "[]") as JsonArray;
            for (int i = 0; ms != null && i < ms.Count && i < change.Previews.Count; i++)
            {
                if (ms[i]?["base"] is JsonValue bv && bv.TryGetValue<int>(out var b)) change.Previews[i].Base = b;
                if (ms[i]?["others"] is JsonValue ov && ov.TryGetValue<int>(out var o) && o > 0) change.Previews[i].Others = o;
            }
        }
        catch (Exception ex) { Paths.Log("canvas helper pin: " + ex.Message); }
    }

    internal static (string? reply, StageChange? change, (string why, string summary)? parent) ParseMini(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null, null);
        var text = System.Text.RegularExpressions.Regex.Replace(raw, @"```(?:json)?", "");
        var json = FirstObject(text);
        if (json == null) return text.Contains('{') ? (null, null, null) : (text.Trim(), null, null);   // cut off: the parent answers, never raw JSON to the user
        try
        {
            var o = JsonNode.Parse(json) as JsonObject;
            if (o == null) return (null, null, null);
            if (o["change"]?["previews"] is JsonArray pa) foreach (var p in pa.OfType<JsonObject>()) { Tidy(p["style"] as JsonObject, true); Tidy(p["attr"] as JsonObject, false); if (p["text"] is JsonValue tv && !tv.TryGetValue<string>(out _)) p["text"] = tv.ToJsonString(); }
            var reply = Str(o["reply"]);
            (string, string)? parent = o["callParent"] is JsonObject cp ? (Str(cp["why"]) ?? "", Str(cp["summary"]) ?? "") : null;
            StageChange? change = null;
            if (parent == null && o["change"] is JsonObject ch)
            {
                change = JsonSerializer.Deserialize<StageChange>(ch.ToJsonString());
                if (change != null && change.Previews.Count == 0 && string.IsNullOrWhiteSpace(change.Css)) change = null;
                if (change != null) { change.Previews.RemoveAll(p => string.IsNullOrWhiteSpace(p.Selector) && string.IsNullOrWhiteSpace(p.Insert)); foreach (var p in change.Previews) p.Selector ??= ""; change.Edits.RemoveAll(e => string.IsNullOrWhiteSpace(e.File) || string.IsNullOrEmpty(e.Find)); }
            }
            return (reply, change, parent);
        }
        catch { return (null, null, null); }
    }

    /// The session's agent takes the request (with what the helper understood, when it passed it on), answers in the chat.
    async Task ToParent(CanvasChat c, string? id, double? px, double? py, string text, List<string> images, (string why, string summary)? from, bool page = false)
    {
        var context = await Context(id, px, py);
        if (page) context += "(This message is about the page as a whole: the user didn't point at a part. Where their pointer is, is said only in case they mean \"here\".)\n";
        if (from is { } f) context += $"(The canvas's quick helper passed this on to you: {f.why}. What it understood: {f.summary})\n";
        if (miniLog.Count > 0) context += "(Earlier in this canvas's chat: " + string.Join(" / ", miniLog.TakeLast(3).Select(l => $"user: {l.user} → {l.said}")) + ")\n";
        if (mirror != null)
        {
            if (from != null) c.Working("Asking the main agent…");
            var markHere = id != null ? await MarkNear(id) : null;
            var seen = await WithPartShot(id, images);
            if (seen.Count > images.Count) context += "(A picture of the part the user points at, outlined, with what's around it, is attached: it's what they see now.)\n";
            MirrorTurn(context, text, null, reply =>
            {
                c.ShowReply(reply);
                miniLog.Add((text, reply.Length > 200 ? reply[..200] + "…" : reply)); if (miniLog.Count > 12) miniLog.RemoveAt(0);
            }, markHere, seen, small: true);
            return;
        }
        TurnStarts();   // what the agent writes into the project for a chat message: kept or restored
        if (from != null) c.Working("Asking the main agent…");
        var seen2 = await WithPartShot(id, images);
        if (seen2.Count > images.Count) context += "(A picture of the part the user points at, outlined, with what's around it, is attached: it's what they see now.)\n";
        ChatSend?.Invoke(this, id, context, text, seen2, reply => Dispatcher.BeginInvoke(async () =>
        {
            c.ShowReply(reply);
            miniLog.Add((text, reply.Length > 200 ? reply[..200] + "…" : reply)); if (miniLog.Count > 12) miniLog.RemoveAt(0);
            await Task.Delay(400); DirectEdits(TurnEnds());
            if (!closedFlag) { LoadStage(); PushStage(); } else { projWatcher?.Dispose(); projWatcher = null; }
        }));
    }
}
