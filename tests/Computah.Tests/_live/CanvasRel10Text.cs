using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 10: text and content editing fidelity. Double-click (and Enter/F2) word editing on realistic
/// content: markup inside words, words split across lines, entities, emoji, RTL, CJK, long text, script-made words,
/// buttons/links/labels/cells/items, edits twice before the answer, while the agent writes, undo/redo, rich paste,
/// emptying, line breaks.
/// For each edit: does the preview equal what was typed; does the request name the exact place in the file (line,
/// before → after) so an agent that does a literal find-and-replace changes exactly those words; is the check after
/// the agent's turn right (no false "Not as asked", no miss).
/// The stand-in agent (mode "str") works like a file-edit tool: for each text request it takes the exact
/// "In the file, line N: `old` becomes `new`" and replaces it on that line (else the quoted script string; else the
/// quoted words when the file has them once). Requests it can't do that way go to round 3's DOM agent.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel10Text
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "";
        public string Mode = "str";          // str | dom | first | nothing
        public Func<string, string>? Own;    // mode "own": the agent's own edit of the file
        public TaskCompletionSource? Gate;
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new(), How = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
    }

    /// The items of a request.
    static List<string> Items(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();

    static readonly Regex ExactRe = new(@"In the file, line (\d+): `([\s\S]*?)` becomes `([\s\S]*?)`\.(?= With its markup|$)");
    static readonly Regex ScriptRe = new(@"script data, line (\d+): change that string there \(""([\s\S]*?)"" becomes ""([\s\S]*?)""\)");
    static readonly Regex FromToRe = new(@"from ""([\s\S]*?)"" to ""([\s\S]*?)""\.(?= In the file| These words| With its markup|$)");

    /// A find-and-replace agent: returns the new file, or null when a text item can't be done literally.
    static string? StrAgent(Ag a, int n, string src, string prompt)
    {
        var lines = src.Split('\n').ToList();
        var whole = src;
        bool ok = true;
        foreach (var it in Items(prompt))
        {
            if (!it.StartsWith("Change the text of ")) { a.How.Add($"#{n} not text: {it[..Math.Min(60, it.Length)]}"); ok = false; continue; }
            if (ExactRe.Match(it) is { Success: true } e)
            {
                int ln = int.Parse(e.Groups[1].Value) - 1; var old = e.Groups[2].Value; var nw = e.Groups[3].Value;
                var at = ln >= 0 && ln < lines.Count ? lines[ln] : "";
                int k = Regex.Matches(at, Regex.Escape(old)).Count;
                if (k == 1) { lines[ln] = at.Replace(old, nw); a.How.Add($"#{n} EXACT line {ln + 1}: `{old}` -> `{nw}`" + (it.Contains("With its markup") ? " (markup also given)" : "")); continue; }
                a.How.Add($"#{n} EXACT-BROKEN line {ln + 1}: `{old}` is there {k} times"); ok = false; continue;
            }
            if (ScriptRe.Match(it) is { Success: true } s)
            {
                int ln = int.Parse(s.Groups[1].Value) - 1; var old = s.Groups[2].Value; var nw = s.Groups[3].Value;
                var at = ln >= 0 && ln < lines.Count ? lines[ln] : "";
                var q = new[] { "\"", "'", "`" }.FirstOrDefault(c => at.Contains(c + old + c));
                if (q != null) { lines[ln] = at.Replace(q + old + q, q + nw + q); a.How.Add($"#{n} SCRIPT line {ln + 1}: \"{old}\" -> \"{nw}\""); continue; }
                a.How.Add($"#{n} SCRIPT-BROKEN line {ln + 1}"); ok = false; continue;
            }
            var f = FromToRe.Match(it);
            var cur = string.Join("\n", lines);
            if (f.Success && f.Groups[1].Value.Length > 1 && Regex.Matches(cur, Regex.Escape(f.Groups[1].Value)).Count == 1)
            {
                cur = cur.Replace(f.Groups[1].Value, f.Groups[2].Value); lines = cur.Split('\n').ToList();
                a.How.Add($"#{n} LITERAL (no line given): \"{f.Groups[1].Value}\" -> \"{f.Groups[2].Value}\""); continue;
            }
            a.How.Add($"#{n} NOT-LITERAL: the words aren't in the file as written" + (it.Contains("With its markup") ? " (markup given)" : "") + $" :: {it[..Math.Min(140, it.Length)]}");
            // as a thinking agent would: the element by its tag and class, its inside rewritten (the markup when given)
            var d = Regex.Match(it, @"^Change the text of <([a-z0-9]+) class=""([^""]+)"">");
            var mk = Regex.Match(it, @" With its markup: ([\s\S]*)$");
            if (d.Success && f.Success)
            {
                var re = new Regex($@"(<{d.Groups[1].Value}\b[^>]*class=""{Regex.Escape(d.Groups[2].Value)}""[^>]*>)([\s\S]*?)(</{d.Groups[1].Value}>)");
                if (re.Matches(cur).Count == 1)
                {
                    var inner = mk.Success ? mk.Groups[1].Value : f.Groups[2].Value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
                    cur = re.Replace(cur, mm => mm.Groups[1].Value + inner + mm.Groups[3].Value); lines = cur.Split('\n').ToList();
                    a.How.Add($"#{n}   (worked out by its class: inside rewritten {(mk.Success ? "with the markup" : "with the new words")})"); continue;
                }
            }
            ok = false;
        }
        return ok ? string.Join("\n", lines) : null;
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add((text, ctx)); n = a.Prompts.Count; }
            a.Note($"  [request #{n}] summary \"{text}\"\n{ctx}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                try
                {
                    await Task.Delay(300);
                    if (a.Gate != null) await a.Gate.Task;
                    var src = File.ReadAllText(a.M.Path); var now = src;
                    if (a.Mode == "own" && a.Own != null) now = a.Own(src);
                    else if (a.Mode is "str" or "first")
                    {
                        var p = ctx;
                        if (a.Mode == "first") p = Regex.Replace(ctx, @"(?ms)^2\. .*?(?=^Then reply)", "");
                        var done = StrAgent(a, n, src, p);
                        if (done != null) now = done;
                        else
                        {
                            a.Note($"  [agent #{n}] falls back to the DOM agent");
                            var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(p)}, 'literal')");
                            using var jd = JsonDocument.Parse(raw);
                            foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [dom agent #{n}] {l.GetString()}");
                            now = jd.RootElement.GetProperty("src").GetString()!;
                        }
                    }
                    else if (a.Mode == "dom")
                    {
                        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
                        using var jd = JsonDocument.Parse(raw);
                        now = jd.RootElement.GetProperty("src").GetString()!;
                    }
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    await Task.Delay(250);
                    reply("Done.");
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex.Message); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        Ag? a = null;
        CanvasMouse.Run(html, async m =>
        {
            a = new Ag { M = m, Name = name };
            var aa = a;
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { aa.Fails.Add("UI ERROR: " + e.Exception.Message); aa.Note("UI ERROR " + e.Exception); e.Handled = true; };
            Wire(a);
            await m.Js(WatchJs);
            try { await act(a); }
            catch (Exception ex) { a.Fails.Add("TEST ERROR " + ex.Message); a.Note("TEST ERROR " + ex); }
            a.Gate?.TrySetResult();
            for (int i = 0; i < 40 && Volatile.Read(ref a.Busy) > 0; i++) await Task.Delay(150);
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails) +
            "\n\n----- how the agent did each text request -----\n" + string.Join("\n", a.How));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    const string WatchJs = "(() => { if (window.__r9) return 'had'; const W = window.__r9 = { said: [], t0: performance.now() }; const T = () => Math.round(performance.now() - W.t0);" +
        "let cur = {}; const say = (k, s) => { if (cur[k] === s) return; cur[k] = s; if (s != null) W.said.push({ k, s, at: T() }); };" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; say(id.slice(5), t); } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); look(); return 'ok'; })()";
    static async Task ClearSaid(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r9.said = [], 'ok')"); }
    static async Task<string> Said(Ag a)
    {
        // a reload (the script changed) lost the watch: what shows now is what was said
        if (await a.M.Js("String(!!window.__r9)") != "true") { await a.M.Js(WatchJs); await Task.Delay(50); }
        return await a.M.Js("JSON.stringify((window.__r9 ? window.__r9.said : []).map(x => x.k + ': ' + x.s))");
    }
    static async Task<string> SaidOld(Ag a) => await a.M.Js("JSON.stringify((window.__r9 ? window.__r9.said : []).map(x => x.k + ': ' + x.s))");

    static async Task Idle(Ag a, int extra = 1000)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 120; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    // ---------- the hand ----------

    /// the middle of the first occurrence of these words inside the element (viewport)
    static async Task<(double x, double y)> At(CanvasMouse m, string sel, string word)
    {
        var r = await m.Js($"(() => {{ const el = document.querySelector({JsonSerializer.Serialize(sel)}); const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT); for (let n; (n = w.nextNode());) {{ const i = n.nodeValue.indexOf({JsonSerializer.Serialize(word)}); if (i >= 0) {{ const r = document.createRange(); r.setStart(n, i); r.setEnd(n, i + {word.Length}); const b = r.getClientRects()[0]; return [b.left + b.width / 2, b.top + b.height / 2].join(','); }} }} return ''; }})()");
        if (r == "") throw new Exception($"no \"{word}\" in {sel}");
        var p = r.Split(',').Select(double.Parse).ToArray(); return (p[0], p[1]);
    }
    /// selects these words (first occurrence) inside the element
    static Task<string> SelectWords(CanvasMouse m, string sel, string word) =>
        m.Js($"(() => {{ const el = document.querySelector({JsonSerializer.Serialize(sel)}); const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT); for (let n; (n = w.nextNode());) {{ const i = n.nodeValue.indexOf({JsonSerializer.Serialize(word)}); if (i >= 0) {{ const r = document.createRange(); r.setStart(n, i); r.setEnd(n, i + {word.Length}); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }} }} return 'no'; }})()");
    static Task<string> Editing(CanvasMouse m) => m.Js("(() => { const a = document.activeElement; return a && a.isContentEditable ? a.tagName.toLowerCase() + (a.className ? '.' + a.className.split(' ').filter(c => !c.startsWith('__cz')).join('.') : '') : 'none'; })()");

    /// double-click on a word of the element, replace `word` by `with`, Enter
    static async Task<string> Edit(CanvasMouse m, string sel, string word, string with, string? clickOn = null, bool enter = true)
    {
        var p = await At(m, sel, clickOn ?? word);
        await m.DoubleClick(p.x, p.y); await Task.Delay(150);
        var ed = await Editing(m);
        await SelectWords(m, ed == "none" ? sel : sel, word);
        if (with.Length > 0) await m.Type(with); else await m.Key("Backspace", code: "Backspace", vk: 8);
        await Task.Delay(60);
        if (enter) { await m.Key("Enter", vk: 13); await Task.Delay(150); }
        return ed;
    }

    static Task<string> Words(CanvasMouse m, string sel) => m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); if (!n) return '(gone)'; const c = n.cloneNode(true); c.querySelectorAll('br').forEach(b => b.replaceWith(' ')); return c.textContent.replace(/\\s+/g, ' ').trim(); }})()");
    static Task<string> Inner(CanvasMouse m, string sel) => m.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? n.innerHTML : '(gone)'; }})()");
    static string FileInner(string src, string cls)
    {
        // the element with this class in the file, its inner text as written (first one)
        var mm = Regex.Match(src, $@"<([a-z0-9]+)\b[^>]*class=""[^""]*\b{Regex.Escape(cls)}\b[^""]*""[^>]*>([\s\S]*?)</\1>");
        return mm.Success ? mm.Groups[2].Value : "(not in file)";
    }

    /// one edit, sent alone, the agent answers, the verdict read: what the user saw, what was asked, what happened
    static async Task<(string preview, string prompt, string verdict, string file)> Step(Ag a, string label, string sel, string cls, string word, string with, string expectWords, string? clickOn = null, bool wantExact = true, bool keepsMarkup = false)
    {
        var m = a.M;
        await ClearSaid(a);
        int before = a.Prompts.Count;
        var ed = await Edit(m, sel, word, with, clickOn);
        var preview = await Words(m, sel);
        await m.Shot($"{a.Name}-{label}-preview");
        await Idle(a);
        await m.Shot($"{a.Name}-{label}-after");
        var said = await Said(a);
        var prompt = a.Prompts.Count > before ? a.Prompts[^1].prompt : "(no request)";
        var file = FileInner(File.ReadAllText(m.Path), cls);
        var page = await Words(m, sel);
        a.Note($"[{label}] edited <{ed}>; preview \"{preview}\"\n   page now \"{page}\"\n   file inner: {file}\n   said: {said}\n   how: {string.Join(" / ", a.How.Where(h => h.StartsWith($"#{a.Prompts.Count} ")))}");
        a.Expect(preview == expectWords, $"{label}: the preview shows \"{preview}\", typed for \"{expectWords}\"");
        a.Expect(a.Prompts.Count > before, $"{label}: a request was made");
        if (a.Prompts.Count > before)
        {
            var it = Items(prompt).FirstOrDefault() ?? "";
            if (wantExact) a.Expect(a.How.Any(h => h.StartsWith($"#{a.Prompts.Count} EXACT line") || h.StartsWith($"#{a.Prompts.Count} SCRIPT line")),
                $"{label}: the request names the exact place (line, old → new) a find-and-replace agent can use: {it}");
            a.Expect(page == expectWords, $"{label}: after the agent the page shows \"{page}\", typed for \"{expectWords}\"");
            a.Expect(!said.Contains("Not as asked") && !said.Contains("Not in the file"), $"{label}: no false alarm ({said})");
            a.Expect(said.Contains("Done."), $"{label}: the verdict says Done ({said})");
            a.Expect(!Regex.IsMatch(prompt, @"data-cz-|__cz_|contenteditable"), $"{label}: no canvas attributes in the request");
        }
        return (preview, prompt, said, file);
    }

    const string Head = """
<!doctype html><html><head><meta charset="utf-8"><title>Words</title><style id="cz-styles">
* { box-sizing:border-box; margin:0; padding:0 }
body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }
main { max-width:680px; margin:0 auto; padding:20px; display:flex; flex-direction:column; gap:10px }
p, h2, h3 { background:#fff; padding:8px 12px; border-radius:8px }
.amt { color:#2563eb; font-weight:600 }
</style></head><body>
""";

    // ---------- A. markup inside the words ----------

    const string MarkupPage = Head + """
<main>
<p class="a1">Save <strong>20%</strong> on every plan today</p>
<p class="a2">Read the <a href="terms.html">terms</a> before you buy</p>
<p class="a3">First line<br>Second line</p>
<p class="a4">This sentence is written
      across two lines in the file</p>
<p class="a5">Price: <span class="amt">$49</span> per month</p>
<h2 class="a6"><em>Fast</em> and friendly support</h2>
<p class="a7">Plain words only</p>
</main>
</body></html>
""";

    [Fact]
    public void A_markup_inside_words()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-markup", MarkupPage, async a =>
        {
            var m = a.M;
            // control: plain words
            await Step(a, "a7-plain", ".a7", "a7", "only", "here", "Plain words here");
            // a word next to a <strong>: the strong must stay
            await Step(a, "a1-strong", ".a1", "a1", "every", "each", "Save 20% on each plan today");
            a.Expect(Regex.IsMatch(FileInner(File.ReadAllText(m.Path), "a1"), @"<strong>20%</strong>"), "a1: the <strong> is still in the file");
            // the link's own words (double-click on the link)
            await Step(a, "a2-link", ".a2 a", "a2", "terms", "conditions", "conditions");
            // a word beside the link, after the link was clicked (selected) first
            var t = await At(m, ".a2 a", "conditions"); await m.Click(t.x, t.y); await Task.Delay(200);
            await Step(a, "a2-beside", ".a2", "a2", "before", "after", "Read the conditions after you buy");
            a.Expect(Regex.IsMatch(FileInner(File.ReadAllText(m.Path), "a2"), @"<a href=""terms.html"">conditions</a>"), "a2: the link stays a plain link in the file: " + FileInner(File.ReadAllText(m.Path), "a2"));
            // a <br> inside
            await Step(a, "a3-br", ".a3", "a3", "Second", "Next", "First line Next line");
            a.Expect(FileInner(File.ReadAllText(m.Path), "a3").Contains("<br>"), "a3: the <br> stays");
            // words split over two lines in the file
            await Step(a, "a4-split", ".a4", "a4", "across", "over", "This sentence is written over two lines in the file");
            // a span with a class
            await Step(a, "a5-span", ".a5", "a5", "month", "year", "Price: $49 per year");
            a.Expect(FileInner(File.ReadAllText(m.Path), "a5").Contains("<span class=\"amt\">$49</span>"), "a5: the span stays");
            // an <em> first, words after
            await Step(a, "a6-em", ".a6", "a6", "friendly", "kind", "Fast and kind support");
            a.Expect(FileInner(File.ReadAllText(m.Path), "a6").Contains("<em>Fast</em>"), "a6: the <em> stays");
            // the strong's own words
            await Step(a, "a1-inside", ".a1 strong", "a1", "20%", "30%", "30%");
            var end = File.ReadAllText(m.Path);
            File.WriteAllText(Path.Combine(Dir, "A-markup-final.html"), end);
            // nothing around was touched
            a.Expect(end.Contains("<p class=\"a4\">This sentence is written over two lines in the file</p>") || end.Contains("This sentence is written\n      over two lines in the file"), "a4: the split words were changed in place");
        });
        Done(a);
    }

    // ---------- B. entities, emoji, RTL, CJK, long words, quotes ----------

    static readonly string Long = string.Join(" ", Enumerable.Range(0, 60).Select(i => i == 30 ? "middle" : "word" + i));
    static readonly string CharsPage = Head + $$"""
<main>
<p class="b1">Tom &amp; Jerry show</p>
<p class="b2">Only&nbsp;today at noon</p>
<p class="b3">Wait &mdash; there is more</p>
<h3 class="b4">Launch 🚀 today</h3>
<p class="b5" dir="rtl">مرحبا بالعالم الجميل</p>
<p class="b6">Total: שלום עולם 42 items</p>
<p class="b7">こんにちは世界、ようこそ</p>
<p class="b8">{{Long}}</p>
<p class="b9">Say "hello" to them</p>
<p class="b10">Run `npm start` now</p>
</main>
</body></html>
""";

    [Fact]
    public void B_entities_scripts_and_languages()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-chars", CharsPage, async a =>
        {
            var m = a.M;
            string F(string c) => FileInner(File.ReadAllText(m.Path), c);
            await Step(a, "b1-amp", ".b1", "b1", "show", "film", "Tom & Jerry film");
            a.Expect(F("b1") == "Tom &amp; Jerry film", "b1: the file keeps &amp; and changes only the word: " + F("b1"));
            await Step(a, "b2-nbsp", ".b2", "b2", "noon", "night", "Only today at night");
            a.Expect(F("b2").Contains("&nbsp;") || F("b2").Contains(" "), "b2: the no-break space stays: " + F("b2"));
            await Step(a, "b3-mdash", ".b3", "b3", "more", "less", "Wait — there is less");
            await Step(a, "b4-emoji", ".b4", "b4", "today", "now", "Launch 🚀 now");
            await Step(a, "b5-arabic", ".b5", "b5", "بالعالم", "بكم", "مرحبا بكم الجميل");
            await Step(a, "b6-mixed", ".b6", "b6", "items", "pieces", "Total: שלום עולם 42 pieces");
            await Step(a, "b7-cjk", ".b7", "b7", "世界", "皆さん", "こんにちは皆さん、ようこそ");
            await Step(a, "b8-long", ".b8", "b8", "middle", "center", Long.Replace("middle", "center"));
            a.Expect(F("b8") == Long.Replace("middle", "center"), "b8: the long paragraph is whole in the file");
            await Step(a, "b9-quotes", ".b9", "b9", "hello", "goodbye", "Say \"goodbye\" to them");
            await Step(a, "b10-backticks", ".b10", "b10", "now", "today", "Run `npm start` today");
            File.WriteAllText(Path.Combine(Dir, "B-chars-final.html"), File.ReadAllText(m.Path));
        });
        Done(a);
    }

    // ---------- C. words in buttons, links, labels, cells, items, script-made, attributes ----------

    const string KindsPage = Head + """
<main>
<nav class="c-nav"><a class="c1" href="pricing.html">Pricing</a> · <a class="c1b" href="about.html">About</a></nav>
<p><button class="c2">Get started</button></p>
<form><label class="c3" for="em">Email address</label> <input id="em" class="c-in" placeholder="you@example.com"></form>
<table><tr><td class="c4">Monthly</td><td>$9</td></tr></table>
<ul><li class="c5">Unlimited projects</li><li>Priority help</li></ul>
<img class="c-img" alt="Team photo" title="Our team" width="120" height="40" src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='120' height='40'%3E%3Crect width='120' height='40' fill='%2393c5fd'/%3E%3C/svg%3E">
<ul class="feat"></ul>
<h2 class="count"></h2>
</main>
<script>
const items = ["Fast sync", "Offline mode"];
document.querySelector('.feat').innerHTML = items.map(x => '<li>' + x + '</li>').join('');
const n = 3; document.querySelector('.count').textContent = `${n} tasks left`;
</script>
</body></html>
""";

    [Fact]
    public void C_kinds_of_words()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-kinds", KindsPage, async a =>
        {
            var m = a.M;
            await m.Key("e", "ctrl", "KeyE", 69); await Task.Delay(300);   // an app page opens in Use: shape it
            a.Note("mode: " + await m.Js("document.getElementById('__cz_mode') ? document.getElementById('__cz_mode').textContent : '?'"));
            var href0 = await m.Js("location.href");
            await Step(a, "c1-navlink", ".c1", "c1", "Pricing", "Plans", "Plans");
            a.Expect(await m.Js("location.href") == href0, "c1: double-clicking the link didn't navigate");
            await Step(a, "c2-button", ".c2", "c2", "started", "going now", "Get going now");
            await Step(a, "c3-label", ".c3", "c3", "Email address", "Work email", "Work email");
            await Step(a, "c4-cell", ".c4", "c4", "Monthly", "Per month", "Per month");
            await Step(a, "c5-item", ".c5", "c5", "projects", "boards", "Unlimited boards");
            // words the page's script makes from its data
            await Step(a, "c6-scriptdata", ".feat li:nth-child(2)", "feat", "Offline mode", "Works offline", "Works offline");
            a.Expect(File.ReadAllText(m.Path).Contains("\"Works offline\""), "c6: the script's data string changed");
            // words a template literal makes (`${n} tasks left`): no string to change as such
            await ClearSaid(a);
            int before = a.Prompts.Count;
            await Edit(m, ".count", "tasks left", "to do");
            await Task.Delay(200); await m.Shot("C-kinds-c7-preview");
            await Idle(a);
            var said = await Said(a);
            var prompt = a.Prompts.Count > before ? a.Prompts[^1].prompt : "(none)";
            a.Note($"[c7-template] said {said}\n   how: {string.Join(" / ", a.How.Where(h => h.StartsWith($"#{a.Prompts.Count} ")))}\n   page \"{await Words(m, ".count")}\"");
            // what the canvas shows must be what the page will show: a reload runs the script again
            var shown = await Words(m, ".count");
            m.W.GetType().GetMethod("Navigate", BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(m.W, null);
            await Task.Delay(1800);
            var reloaded = await Words(m, ".count");
            a.Note($"   c7 shown before reload \"{shown}\", after reload \"{reloaded}\"");
            a.Expect(!(said.Contains("Done.") && reloaded != "3 to do"), $"c7: a template-made text said Done but a reload shows \"{reloaded}\" (shown \"{shown}\")");
            a.Expect(prompt.Contains("script") || prompt.Contains("template"), "c7: the request says these words are made by the script: " + (Items(prompt).FirstOrDefault() ?? prompt));
            await m.Shot("C-kinds-c7-after-reload");
            // attributes: placeholder, alt, title (no words to double-click)
            var inp = await m.Box(".c-in");
            await m.DoubleClick(inp.x + 20, inp.y + inp.h / 2); await Task.Delay(150);
            a.Note($"[c8-placeholder] after a double-click on the field: editing {await Editing(m)}, focus {await m.Js("document.activeElement.tagName")}");
            await m.Key("Escape", vk: 27);
            var img = await m.Box(".c-img");
            await m.DoubleClick(img.x + 20, img.y + 10); await Task.Delay(150);
            a.Note($"[c9-alt] after a double-click on the picture: editing {await Editing(m)}");
            await m.Key("F2", code: "F2", vk: 113); await Task.Delay(150);
            a.Note($"[c9-alt] F2 on the selected picture: editing {await Editing(m)}");
            await m.Shot("C-kinds-c9");
            await m.Key("Escape", vk: 27);
            File.WriteAllText(Path.Combine(Dir, "C-kinds-final.html"), File.ReadAllText(m.Path));
        });
        Done(a);
    }

    // ---------- D. sequences: twice before the answer, while the agent writes, undo/redo ----------

    const string SeqPage = Head + """
<main>
<p class="d1">Alpha one</p>
<p class="d2">Alpha two</p>
<p class="d3">The red car</p>
<p class="d4">Version one</p>
<p class="d5">Keep these words</p>
</main>
</body></html>
""";

    [Fact]
    public void D1_twice_before_the_answer()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D1-twice", SeqPage, async a =>
        {
            var m = a.M;
            // twice in the pause (one request)
            await ClearSaid(a);
            await Edit(m, ".d1", "Alpha", "Beta");
            await Edit(m, ".d1", "Beta", "Gamma");
            a.Expect(await Words(m, ".d1") == "Gamma one", "d1: the preview shows the last words");
            await m.Shot("D1-twice-d1-preview");
            await Idle(a);
            await m.Shot("D1-twice-d1-after");
            var said = await Said(a);
            a.Note($"[d1] said {said}\n   page \"{await Words(m, ".d1")}\" file \"{FileInner(File.ReadAllText(m.Path), "d1")}\"\n   how: {string.Join(" / ", a.How)}");
            a.Expect(await Words(m, ".d1") == "Gamma one" && FileInner(File.ReadAllText(m.Path), "d1") == "Gamma one", "d1: the page and the file say Gamma one");
            a.Expect(!said.Contains("Not as asked"), "d1: two edits of the same words in one pause: no false 'Not as asked' (" + said + ")");
            a.Expect(Items(a.Prompts[^1].prompt).Count == 1, "d1: the two edits of the same words are one change \"Alpha one\" → \"Gamma one\": " + string.Join(" || ", Items(a.Prompts[^1].prompt)));

            // the second while the first is with the agent
            a.Gate = new TaskCompletionSource();
            await ClearSaid(a);
            await Edit(m, ".d2", "Alpha", "Beta");
            await Task.Delay(2200);   // sent
            await Edit(m, ".d2", "Beta", "Gamma");
            await Task.Delay(300);
            a.Expect(await Words(m, ".d2") == "Gamma two", "d2: the preview shows the last words while the first is out");
            await m.Shot("D1-twice-d2-waiting");
            a.Gate.TrySetResult(); a.Gate = null;
            await Idle(a); await Idle(a, 500);
            await m.Shot("D1-twice-d2-after");
            said = await Said(a);
            a.Note($"[d2] said {said}\n   page \"{await Words(m, ".d2")}\" file \"{FileInner(File.ReadAllText(m.Path), "d2")}\"\n   how: {string.Join(" / ", a.How)}");
            a.Expect(await Words(m, ".d2") == "Gamma two" && FileInner(File.ReadAllText(m.Path), "d2") == "Gamma two", "d2: the page and the file say Gamma two");
            a.Expect(!said.Contains("Not as asked"), "d2: no false alarm (" + said + ")");
        });
        Done(a);
    }

    [Fact]
    public void D2_while_the_agent_writes_and_undo()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D2-during", SeqPage, async a =>
        {
            var m = a.M;
            // the agent writes the very element the user is typing in
            a.Gate = new TaskCompletionSource();
            await ClearSaid(a);
            await Edit(m, ".d3", "red", "blue");
            await Task.Delay(2200);   // out
            await Edit(m, ".d3", "car", "bike", enter: false);   // still typing
            await m.Shot("D2-during-d3-typing-before");
            a.Note($"[d3] typing before the agent's save: editing {await Editing(m)}, words \"{await Words(m, ".d3")}\"");
            a.Gate.TrySetResult(); a.Gate = null;
            await Task.Delay(1800);   // the agent's save lands and is settled
            await m.Shot("D2-during-d3-typing");
            var ed = await Editing(m); var mid = await Words(m, ".d3");
            a.Note($"[d3] while typing after the agent's save: editing {ed}, words \"{mid}\"");
            a.Expect(ed.StartsWith("p") && mid == "The blue bike", $"d3: still typing, the words are what was typed (editing {ed}, \"{mid}\")");
            await m.Key("Enter", vk: 13);
            await Idle(a);
            await m.Shot("D2-during-d3-after");
            var said = await Said(a);
            a.Note($"[d3] said {said}\n   page \"{await Words(m, ".d3")}\" file \"{FileInner(File.ReadAllText(m.Path), "d3")}\"");
            a.Expect(await Words(m, ".d3") == "The blue bike" && FileInner(File.ReadAllText(m.Path), "d3") == "The blue bike", "d3: page and file say The blue bike");
            a.Expect(!said.Contains("Not as asked"), "d3: no false alarm (" + said + ")");

            // undo / redo of a text edit the agent made
            await Step(a, "d4-edit", ".d4", "d4", "one", "two", "Version two");
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(900);
            var u = await Words(m, ".d4"); var uf = FileInner(File.ReadAllText(m.Path), "d4");
            a.Note($"[d4] after Ctrl+Z: page \"{u}\" file \"{uf}\"");
            a.Expect(u == "Version one" && uf == "Version one", $"d4: Ctrl+Z brings back the words (page \"{u}\", file \"{uf}\")");
            await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(900);
            u = await Words(m, ".d4"); uf = FileInner(File.ReadAllText(m.Path), "d4");
            a.Note($"[d4] after Ctrl+Y: page \"{u}\" file \"{uf}\"");
            a.Expect(u == "Version two" && uf == "Version two", $"d4: Ctrl+Y redoes the words (page \"{u}\", file \"{uf}\")");
            await m.Shot("D2-during-d4-redo");

            // taken back in the pause
            int before = a.Prompts.Count;
            await ClearSaid(a);
            await Edit(m, ".d4", "two", "three");
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(400);
            var tb = await Words(m, ".d4");
            await Task.Delay(2200);
            a.Note($"[d4b] taken back in the pause: page \"{tb}\", requests {a.Prompts.Count - before}, said {await Said(a)}");
            a.Expect(tb == "Version two" && a.Prompts.Count == before, $"d4b: Ctrl+Z in the pause puts the words back and sends nothing (\"{tb}\")");
            await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(400);
            a.Note($"[d4b] Ctrl+Y after taking it back: page \"{await Words(m, ".d4")}\", said {await Said(a)}");

            // Ctrl+Z while typing: the typing is undone, not the page
            await ClearSaid(a);
            var p = await At(m, ".d5", "Keep");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await SelectWords(m, ".d5", "Keep"); await m.Type("Hold"); await Task.Delay(100);
            await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(300);
            var w5 = await Words(m, ".d5"); var e5 = await Editing(m);
            a.Note($"[d5] Ctrl+Z while typing: words \"{w5}\", editing {e5}, said {await Said(a)}");
            a.Expect(w5 == "Keep these words" && e5.StartsWith("p"), $"d5: Ctrl+Z while typing undoes the typing only (\"{w5}\", editing {e5})");
            await m.Key("Escape", vk: 27); await Task.Delay(300);
            a.Expect(await Words(m, ".d4") == "Version two", "d5: the page's other words untouched by that Ctrl+Z");
        });
        Done(a);
    }

    // ---------- E. rich paste, emptying, line breaks, a deleted word missed ----------

    const string ShapePage = Head + """
<main>
<p class="e1">Paste a word here</p>
<p class="e2">Delete all of this</p>
<p class="e3">Buy now today</p>
<p class="e4">The cat sleeps</p>
<p class="e5">Hello world</p>
<p class="e6">Call us today</p>
</main>
</body></html>
""";

    static async Task ShiftEnter(CanvasMouse m)
    {
        var core = m.W.Core!;
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyDown", key = "Enter", code = "Enter", modifiers = 8, windowsVirtualKeyCode = 13, text = "\r" }));
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyUp", key = "Enter", code = "Enter", modifiers = 8, windowsVirtualKeyCode = 13 }));
        await Task.Delay(80);
    }

    [Fact]
    public void E1_paste_empty_and_breaks()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E1-shapes", ShapePage, async a =>
        {
            var m = a.M;
            // rich paste: plain words in
            await ClearSaid(a);
            var p = await At(m, ".e1", "word");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await SelectWords(m, ".e1", "word");
            await m.Js("(() => { const dt = new DataTransfer(); dt.setData('text/html', '<b style=\"color:red;font-size:30px\">bold thing</b>'); dt.setData('text/plain', 'bold thing'); document.activeElement.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true })); return 'ok'; })()");
            await Task.Delay(100);
            var inner1 = await Inner(m, ".e1");
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            await m.Shot("E1-shapes-e1-preview");
            a.Expect(inner1 == "Paste a bold thing here", "e1: a rich paste goes in as plain words: " + inner1);
            await Idle(a);
            a.Expect(await Words(m, ".e1") == "Paste a bold thing here", "e1: after the agent");

            // an edit that empties the element
            await ClearSaid(a);
            int before = a.Prompts.Count;
            p = await At(m, ".e2", "Delete");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await m.Js("(() => { const r = document.createRange(); r.selectNodeContents(document.querySelector('.e2')); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; })()");
            await m.Key("Backspace", code: "Backspace", vk: 8); await Task.Delay(100);
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            var h2 = await m.Js("String(Math.round(document.querySelector('.e2').getBoundingClientRect().height))");
            await m.Shot("E1-shapes-e2-preview");
            await Idle(a);
            await m.Shot("E1-shapes-e2-after");
            var said = await Said(a);
            var prompt = a.Prompts.Count > before ? Items(a.Prompts[^1].prompt).FirstOrDefault() ?? "" : "(no request)";
            a.Note($"[e2] emptied: preview height {h2}px; request: {prompt}\n   said {said}\n   file \"{FileInner(File.ReadAllText(m.Path), "e2")}\"");
            a.Expect(a.Prompts.Count > before, "e2: emptying the words makes a request");

            // a line break alone (Shift+Enter between two words)
            await ClearSaid(a);
            before = a.Prompts.Count;
            p = await At(m, ".e5", "world");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await m.Js("(() => { const t = document.querySelector('.e5').firstChild; const r = document.createRange(); r.setStart(t, 6); r.collapse(true); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; })()");
            await ShiftEnter(m);
            var inner5 = await Inner(m, ".e5");
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            await m.Shot("E1-shapes-e5-preview");
            await Idle(a);
            await m.Shot("E1-shapes-e5-after");
            a.Note($"[e5] line break alone: inner while typing {inner5}; requests {a.Prompts.Count - before}; page inner now {await Inner(m, ".e5")}; said {await Said(a)}");
            a.Expect(inner5.Contains("<br>"), "e5: Shift+Enter put a line break in the preview: " + inner5);
            a.Expect(a.Prompts.Count > before, "e5: a line break added between words makes a request (the preview showed two lines)");
            a.Expect((await Inner(m, ".e5")).Contains("<br>") || a.Prompts.Count == before, "e5: ...");

            // a line break and new words: an agent following the request's exact line
            await ClearSaid(a);
            before = a.Prompts.Count;
            p = await At(m, ".e6", "today");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await SelectWords(m, ".e6", "today");
            await ShiftEnter(m); await m.Type("tomorrow"); await Task.Delay(80);
            var inner6 = await Inner(m, ".e6");
            await m.Key("Enter", vk: 13); await Task.Delay(200);
            await m.Shot("E1-shapes-e6-preview");
            await Idle(a);
            await m.Shot("E1-shapes-e6-after");
            said = await Said(a);
            prompt = a.Prompts.Count > before ? Items(a.Prompts[^1].prompt).FirstOrDefault() ?? "" : "(no request)";
            var f6 = FileInner(File.ReadAllText(m.Path), "e6");
            a.Note($"[e6] break + words: typed inner {inner6}\n   request: {prompt}\n   file \"{f6}\" said {said}");
            a.Expect(!(prompt.Contains("In the file, line") && prompt.Contains("With its markup") && !Regex.IsMatch(Regex.Match(prompt, "becomes `([^`]*)`").Groups[1].Value, "<br")),
                "e6: the request's exact line (old → new without the break) contradicts its markup (with <br>): " + prompt);
            a.Expect(!(said.Contains("Done.") && !f6.Contains("<br")), $"e6: the file has no line break (\"{f6}\") yet the verdict is Done ({said})");
        });
        Done(a);
    }

    [Fact]
    public void E2_checks_after_a_partial_agent()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E2-partial", ShapePage, async a =>
        {
            var m = a.M;
            a.Mode = "first";   // does item 1 only
            // item 1 done, item 2 (a word deleted) not: the check must notice
            await ClearSaid(a);
            await Edit(m, ".e4", "cat", "dog");
            await Edit(m, ".e3", " today", "");
            await m.Shot("E2-partial-1-preview");
            await Idle(a);
            await m.Shot("E2-partial-1-after");
            var said = await Said(a);
            a.Note($"[e3] a deleted word missed: page \"{await Words(m, ".e3")}\" file \"{FileInner(File.ReadAllText(m.Path), "e3")}\" said {said}");
            a.Expect(FileInner(File.ReadAllText(m.Path), "e3") == "Buy now today", "(setup) the agent skipped item 2");
            a.Expect(said.Contains("not as asked") || said.Contains("Not as asked"), $"e3: \"Buy now today\" → \"Buy now\" wasn't done, yet the verdict is ({said})");

            // item 2 empties an element: same
            await ClearSaid(a);
            await Edit(m, ".e4", "dog", "bird");
            var p = await At(m, ".e2", "Delete");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await m.Js("(() => { const r = document.createRange(); r.selectNodeContents(document.querySelector('.e2')); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; })()");
            await m.Key("Backspace", code: "Backspace", vk: 8); await m.Key("Enter", vk: 13); await Task.Delay(200);
            await Idle(a);
            await m.Shot("E2-partial-2-after");
            said = await Said(a);
            a.Note($"[e2] an emptying missed: page \"{await Words(m, ".e2")}\" file \"{FileInner(File.ReadAllText(m.Path), "e2")}\" said {said}");
            a.Expect(FileInner(File.ReadAllText(m.Path), "e2") == "Delete all of this", "(setup) the agent skipped item 2");
            a.Expect(said.Contains("not as asked") || said.Contains("Not as asked"), $"e2: emptying wasn't done, yet the verdict is ({said})");
        });
        Done(a);
    }

    // ---------- F. regressions of earlier rounds, and the keyboard path ----------

    static readonly string EmojiAt60 = new string('x', 10) + " " + string.Join(" ", Enumerable.Repeat("abcd", 9)) + " abcdefghi🚀 end words";
    static readonly string RegPage = Head + $$"""
<main>
<p><button class="f1">Get started</button></p>
<h3 class="f2">{{EmojiAt60}}</h3>
<div class="card" style="padding:16px;background:#e0e7ff;border-radius:10px"><h3 class="f3">Card title</h3><p class="f3p">Card body words</p></div>
<p class="f4">Nothing will change</p>
</main>
</body></html>
""";

    [Fact]
    public void F_regressions_and_keyboard()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-reg", RegPage, async a =>
        {
            var m = a.M;
            // round 4: a Space typed in a button's words is a space (not a press)
            await ClearSaid(a);
            var p = await At(m, ".f1", "started");
            await m.DoubleClick(p.x, p.y); await Task.Delay(150);
            await SelectWords(m, ".f1", "started");
            await m.Type("going");
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyDown", key = " ", code = "Space", windowsVirtualKeyCode = 32, text = " " }));
            await m.W.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyUp", key = " ", code = "Space", windowsVirtualKeyCode = 32 }));
            await m.Type("now"); await m.Key("Enter", vk: 13); await Task.Delay(200);
            a.Expect(await Words(m, ".f1") == "Get going now", "f1: Space in a button types a space: " + await Words(m, ".f1"));
            await Idle(a);
            a.Expect(FileInner(File.ReadAllText(m.Path), "f1") == "Get going now", "f1: in the file");
            // round 5: an emoji where the element's words are cut (60 chars)
            await Step(a, "f2-emoji60", ".f2", "f2", "end", "last", EmojiAt60.Replace("end", "last"));
            // round 7: the keyboard path (select a card, F2 edits its first words)
            await ClearSaid(a);
            var c = await m.Box(".card");
            await m.Click(c.x + 5, c.y + 5); await Task.Delay(150); a.Note("[f3] selected: " + await m.Js("(document.querySelector('.__cz_sel') || {}).className"));
            await m.Key("F2", code: "F2", vk: 113); await Task.Delay(150);
            var ed = await Editing(m);
            a.Note($"[f3] F2 on the selected card: editing {ed}");
            await SelectWords(m, ".f3", "title"); await m.Type("heading"); await m.Key("Enter", vk: 13); await Task.Delay(200);
            await Idle(a);
            a.Expect(ed == "h3.f3" && FileInner(File.ReadAllText(m.Path), "f3") == "Card heading", $"f3: F2 edits the card's first words ({ed}, file \"{FileInner(File.ReadAllText(m.Path), "f3")}\")");
            a.Note($"   said {await Said(a)}");
            // round 9: an agent that changes nothing is told so
            a.Mode = "nothing";
            await ClearSaid(a);
            await Edit(m, ".f4", "Nothing", "Something");
            await Idle(a);
            var said = await Said(a);
            a.Note($"[f4] agent did nothing: said {said}");
            a.Expect(said.Contains("didn't change the file"), "f4: an agent that did nothing is said (" + said + ")");
            await m.Shot("F-reg-f4");
        });
        Done(a);
    }
}
