using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 3: the request itself. Every kind of request the canvas makes (add, pinned add, move, positioned
/// art, style for one / for all with Tab, text incl. script data, remove, Ctrl+D copy, Keep my spot, Ask again, chat
/// "here", blank-page start, pictures) on realistic pages (no data-cz-id, deep div soup, identical items, duplicated
/// ids, script-built lists, inline markup), sent to a LITERAL stand-in agent: it parses the request, finds each element
/// only by the identifiers the request gives (id, else selector, else line, else words) in the file as it was when the
/// request was written, refuses an identifier that names 0 or 2+ elements, and does exactly what the words say. Every
/// element in the test pages carries a data-t mark (never named in a request) so the test knows which one it hit.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel3Requests
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    // ---------- the literal agent (runs in the canvas's WebView on a DOMParser copy of the file) ----------

    const string AgentJs = """
((src, prompt, mode) => {
  const log = [], hits = [];
  const doc = new DOMParser().parseFromString(src, 'text/html');
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();
  const blank = src.replace(/<!--[\s\S]*?-->|<(script|style|template|textarea)\b[^>]*>[\s\S]*?<\/\1\s*>/gi, m => m.replace(/[^\n]/g, ' '));
  const starts = [0]; for (let i = 0; i < src.length; i++) if (src[i] === '\n') starts.push(i + 1);
  const snap = {}; const tagList = t => snap[t] || (snap[t] = [...doc.getElementsByTagName(t)]);
  function byLine(tag, line) {
    const a = starts[line - 1]; if (a == null) return [];
    const b = line < starts.length ? starts[line] : blank.length;
    const m = new RegExp('<' + tag + '\\b', 'i').exec(blank.slice(a, b)); if (!m) return [];
    const k = (blank.slice(0, a + m.index).match(new RegExp('<' + tag + '\\b', 'gi')) || []).length;
    const el = tagList(tag)[k]; return el ? [el] : [];
  }
  const TXT_END = '(?= \\((?:data-cz-id|id)=| \\(as a list item\\)|, selector |, line \\d| in |, right | right after it| back where| from "| \\(it was|\\.(?:\\s|$)|;|$)';
  const SEL_END = '(?=, line \\d| to \\d+×| \\(as a list item\\)|, right |, as its first child| back where| from "| \\(it was|\\.(?:\\s|$)| in <| in the page|; |$)';
  const DRE = new RegExp('^(?:(the page body)|<([a-z0-9-]+)(?: class="([^"]*)")?>(?: (containing )?"([\\s\\S]*?)"' + TXT_END + ')?(?: \\((data-cz-id|id)="([^"]*)"\\))?(?:, selector ([\\s\\S]+?)' + SEL_END + ')?(?:, line (\\d+))?)');
  function parseDesc(s) {
    const m = DRE.exec(s); if (!m || !m[0]) return { d: null, rest: s };
    const d = m[1] ? { body: true } : { tag: m[2], cls: m[3] || '', has: !!m[4], text: (m[5] || '').replace(/…$/, ''), attr: m[6], id: m[7], sel: m[8], line: m[9] ? +m[9] : null };
    return { d, rest: s.slice(m[0].length) };
  }
  const name = el => el.getAttribute('data-t') || (el.getAttribute('data-cz-id') ? '#' + el.getAttribute('data-cz-id') : el.tagName.toLowerCase() + ':' + norm(el.textContent).slice(0, 20));
  // the literal rule: the first identifier given decides (id, then selector, then line, then words); an empty one
  // falls through to the next; one naming 2+ elements is refused. The others are cross-checked.
  function resolve(d) {
    if (!d) return { els: [], how: 'unparsed', notes: [] };
    if (d.body) return { els: [doc.body], how: 'body', notes: [] };
    const tries = [];
    if (d.id) tries.push(['id', [...doc.querySelectorAll('[' + d.attr + '="' + CSS.escape(d.id) + '"]')]]);
    if (d.sel) { let a = []; try { a = [...doc.querySelectorAll(d.sel)]; } catch (e) { a = []; } tries.push(['selector', a]); }
    if (d.line) tries.push(['line', byLine(d.tag, d.line)]);
    if (d.text) { const q = d.tag + (d.cls ? '.' + d.cls.trim().split(/\s+/).map(c => CSS.escape(c)).join('.') : ''); let a = []; try { a = [...doc.querySelectorAll(q)].filter(n => d.has ? norm(n.textContent).includes(d.text) : norm(n.textContent).startsWith(d.text)); } catch (e) {} tries.push(['words', a]); }
    const notes = [];
    let pick = tries.find(t => t[1].length > 0) || tries[0] || ['none', []];
    if (tries[0] && pick !== tries[0]) notes.push(tries[0][0] + ' finds nothing');
    if (pick[1].length === 1) for (const [h, a] of tries) if (a.length === 1 && a[0] !== pick[1][0]) notes.push('CONFLICT ' + pick[0] + '≠' + h + '(' + name(a[0]) + ')');
    if (pick[1].length === 1 && pick[1][0].tagName.toLowerCase() !== d.tag) notes.push('tag mismatch');
    return { els: pick[1], how: pick[0], notes };
  }
  const one = (r, role, kind) => {
    hits.push(kind + ' ' + role + ': ' + r.how + ' x' + r.els.length + (r.notes.length ? ' [' + r.notes.join('; ') + ']' : '') + ' -> ' + r.els.slice(0, 3).map(name).join(' | '));
    return r.els.length === 1 ? r.els[0] : null;
  };
  function whereOf(w, kind) {
    if (/pinned exactly/.test(w)) { const m = /position:absolute; left:(-?\d+)px; top:(-?\d+)px; margin:0/.exec(w); hits.push(kind + ' where: pinned'); return m ? { pin: m[0] } : null; }
    if (/^where the user dragged it/.test(w)) { const m = /left (-?\d+)px → (-?\d+)px, top (-?\d+)px → (-?\d+)px/.exec(w); hits.push(kind + ' where: offsets'); return m ? { abs: { left: m[2] + 'px', top: m[4] + 'px' } } : null; }
    if (!w.startsWith('in ')) { log.push('where unreadable: ' + w.slice(0, 90)); return null; }
    const p = parseDesc(w.slice(3)); const r = p.rest; const o = { list: /\(as a list item\)/.test(r) };
    o.parent = one(resolve(p.d), 'parent', kind);
    let m;
    if ((m = /^, right (after|before) /.exec(r))) { const q = parseDesc(r.slice(m[0].length)); o.side = m[1]; o.ref = one(resolve(q.d), 'ref', kind); if (!o.ref) return null; }
    else if (r.startsWith(', as its first child')) { o.first = true; if (!o.parent) return null; }
    else { log.push('where tail unreadable: ' + r.slice(0, 90)); return null; }
    return o;
  }
  function put(el, o) {
    if (o.pin) { const st = (el.getAttribute('style') || '').trim().replace(/;$/, ''); el.setAttribute('style', (st ? st + '; ' : '') + o.pin); doc.body.appendChild(el); return; }
    let n = el; const par = o.ref ? o.ref.parentElement : o.parent;
    if (o.list && /^(UL|OL)$/.test(par.tagName) && el.tagName !== 'LI') { n = doc.createElement('li'); n.appendChild(el); }
    if (o.ref) { if (o.side === 'after') o.ref.after(n); else o.ref.before(n); } else o.parent.prepend(n);
  }
  const items = [...prompt.matchAll(/^\d+\. ([\s\S]*?)(?=^\d+\. |^Then reply)/gm)].map(m => m[1].trimEnd());
  const ops = [];
  for (const t0 of items) {
    let t = t0; if (t.startsWith('Asked before')) t = t.slice(t.indexOf('why not: ') + 9);
    try {
      let m;
      if ((m = /^Set ([a-z-]+) to ([\s\S]+?) in the rule `([^`]+)`/.exec(t))) ops.push({ k: 'rule', prop: m[1], val: m[2], sel: m[3] });
      else if ((m = /^Set ([a-z-]+) to ([\s\S]+?) on /.exec(t))) { const p = parseDesc(t.slice(m[0].length)); ops.push({ k: 'style', prop: m[1], val: m[2].startsWith("the page's own value") ? '' : m[2], el: one(resolve(p.d), 'target', 'style') }); }
      else if (t.startsWith('Change the text of ')) {
        const p = parseDesc(t.slice(19)); const f = /^ from "([\s\S]*?)" to "([\s\S]*?)"\.(?=\s|$)/.exec(p.rest);
        const sd = /script data, line (\d+)/.exec(t); const mk = / With its markup: ([\s\S]*)$/.exec(t);
        if (sd) hits.push('text target: script data line ' + sd[1]);
        ops.push({ k: 'text', from: f && f[1], to: f && f[2], script: !!sd, markup: mk && mk[1], el: sd ? null : one(resolve(p.d), 'target', 'text') });
      }
      else if (t.startsWith('Remove ')) { const p = parseDesc(t.slice(7)); ops.push({ k: 'remove', el: one(resolve(p.d), 'target', 'remove') }); }
      else if (t.startsWith('Move ')) { const p = parseDesc(t.slice(5)); const el = one(resolve(p.d), 'target', 'move'); ops.push({ k: 'move', el, w: whereOf(p.rest.trim(), 'move') }); }
      else if (t.startsWith('Put ')) { const p = parseDesc(t.slice(4)); const el = one(resolve(p.d), 'target', 'spot'); const w = p.rest.replace(/^ back where the user placed it: /, '').split('. It ended up')[0]; ops.push({ k: 'move', el, w: whereOf(w, 'spot') }); }
      else if ((m = /^Resize /.exec(t))) { const p = parseDesc(t.slice(7)); const z = /^ to (\d+)×(\d+) px/.exec(p.rest); const el = one(resolve(p.d), 'target', 'resize'); ops.push({ k: 'resize', el, w: z && z[1], h: z && z[2], fluid: /max-width: 100%/.test(t), minH: /min-height/.test(t) }); }
      else if (t.startsWith('Add one more ')) { const p = parseDesc(t.slice(13)); const el = one(resolve(p.d), 'target', 'copy'); ops.push({ k: 'copy', el, html: t.slice(t.indexOf(':\n') + 2).trim() }); }
      else if (t.startsWith('Add this element ')) { const c = t.indexOf(':\n'); ops.push({ k: 'add', w: whereOf(t.slice(17, c), 'add'), html: t.slice(c + 2).split('\n   (the picture')[0].trim() }); }
      else log.push('unknown request line: ' + t.slice(0, 90));
    } catch (e) { log.push('could not read: ' + e.message + ' :: ' + t.slice(0, 90)); }
  }
  const frag = html => { const tp = doc.createElement('template'); tp.innerHTML = html; return tp.content.firstElementChild; };
  let applied = 0;
  if (mode !== 'decline' && mode !== 'ignore') for (const o of ops) {
    try {
      if (o.k === 'add' && mode === 'noadd') { log.push('skipped an addition'); continue; }
      if (o.k === 'rule') {
        const esc = o.sel.replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replace(/\s+/g, '\\s+');
        const re = new RegExp('(^|\\})(\\s*)' + esc + '\\s*\\{([^}]*)\\}', 'g');
        let found = 0; for (const st of doc.querySelectorAll('style')) found += [...st.textContent.matchAll(re)].length;
        hits.push('rule `' + o.sel + '`: x' + found);
        if (found !== 1) { log.push('rule `' + o.sel + '` written ' + found + ' times'); continue; }
        const d = new RegExp('(^|[;\\s{])' + o.prop + '\\s*:[^;}]*');
        for (const st of doc.querySelectorAll('style')) st.textContent = st.textContent.replace(re, (all, a, b, body) => all.replace(body, d.test(body) ? body.replace(d, '$1' + o.prop + ': ' + o.val) : body.trim().replace(/;?$/, '; ') + o.prop + ': ' + o.val + ' '));
        applied++; continue;
      }
      if (o.k === 'text' && o.script) {
        let n = 0;
        for (const s of doc.querySelectorAll('script')) for (const q of ['"', "'", '`']) { const a = q + o.from + q; if (s.textContent.includes(a)) { s.textContent = s.textContent.replace(a, q + o.to + q); n++; } }
        log.push('script data: ' + n + ' string(s) changed'); if (n) applied++; continue;
      }
      if (!o.el && o.k !== 'add') { log.push(o.k + ': no single element to apply it to'); continue; }
      if (o.k === 'style') { if (o.val) o.el.style.setProperty(o.prop, o.val); else o.el.style.removeProperty(o.prop); applied++; }
      else if (o.k === 'text') {
        if (o.markup) { o.el.innerHTML = o.markup; applied++; continue; }
        if (norm(o.el.textContent) !== o.from) { log.push('text: the element says "' + norm(o.el.textContent).slice(0, 40) + '", not "' + o.from + '"'); continue; }
        if (o.el.children.length) { log.push('text: it has markup inside and none was given'); continue; }
        o.el.textContent = o.to; applied++;
      }
      else if (o.k === 'remove') { o.el.remove(); applied++; }
      else if (o.k === 'resize') { if (mode === 'first' || !o.w) { log.push('resize: skipped'); continue; } o.el.style.boxSizing = 'border-box'; o.el.style.width = o.w + 'px'; if (o.minH) o.el.style.minHeight = o.h + 'px'; else o.el.style.height = o.h + 'px'; if (o.fluid) o.el.style.maxWidth = '100%'; applied++; }
      else if (o.k === 'move') {
        if (!o.w) { log.push('move: no place'); continue; }
        if (o.w.abs) { o.el.style.left = o.w.abs.left; o.el.style.top = o.w.abs.top; applied++; continue; }
        if (mode === 'elsewhere') { const par = o.w.ref ? o.w.ref.parentElement : o.w.parent || o.el.parentElement; par.prepend(o.el); log.push('moved it to the top instead'); applied++; continue; }
        put(o.el, o.w); applied++;
      }
      else if (o.k === 'copy') { const n = frag(o.html); if (n) { o.el.after(n); applied++; } }
      else if (o.k === 'add') { const n = frag(o.html); if (!n || !o.w) { log.push('add: nothing or nowhere'); continue; } put(n, o.w); applied++; }
    } catch (e) { log.push('error: ' + e.message); }
  }
  return JSON.stringify({ src: applied ? '<!doctype html>\n' + doc.documentElement.outerHTML : src, log, hits, applied });
})
""";

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Mode = "literal", Name = "";
        public int Delay = 300;
        public TaskCompletionSource? Gate;
        public readonly List<string> Prompts = new(), Log = new(), Hits = new();
        public int Busy;
        public void Note(string s) { lock (Log) Log.Add(s); }
    }

    const string BlankPage = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Made</title><style id=\"cz-styles\">body{font:15px Segoe UI}</style></head><body>\n<main data-cz-id=\"main\"><h1 data-cz-id=\"h\">Made by the agent</h1></main>\n</body></html>";

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add($"[#{a.Prompts.Count + 1}] summary=\"{text}\"\n{ctx}"); n = a.Prompts.Count; }
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                var mode = a.Mode;
                try
                {
                    await Task.Delay(a.Delay);
                    if (a.Gate != null) await a.Gate.Task;
                    mode = a.Mode;
                    var src = File.ReadAllText(a.M.Path); var now = src;
                    if (ctx.Contains("is the empty file")) { now = BlankPage; a.Note($"  [agent #{n}] wrote the blank page"); }
                    else
                    {
                        var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, {JsonSerializer.Serialize(mode)})");
                        using var jd = JsonDocument.Parse(raw);
                        foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (a.Hits) a.Hits.Add($"#{n} {h.GetString()}");
                        foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n} {mode}] {l.GetString()}");
                        now = jd.RootElement.GetProperty("src").GetString()!;
                    }
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    await Task.Delay(250);
                    reply(mode == "decline" ? "Couldn't do it." : "Done.");
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex.Message); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static async Task Idle(Ag a, int extra = 900)
    {
        await Task.Delay(1700);
        for (int i = 0; i < 120; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    const string Outline = "(root => [...root.body.querySelectorAll('[data-t],[data-cz-id]')].filter(n => !n.closest('#__cz_layer') && !/^__cz_/.test(n.id) && (root !== document || (getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_gone'))))" +
                           ".map(n => (n.getAttribute('data-t') || n.getAttribute('data-cz-id')) + '=' + n.textContent.trim().replace(/\\s+/g, ' ').slice(0, 22) + (n.getAttribute('style') ? '{' + n.getAttribute('style').replace(/\\s+/g, '').slice(0, 60) + '}' : '') + (n.dataset && n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | '))";
    static Task<string> Screen(CanvasMouse m) => m.Js(Outline + "(document)");
    static Task<string> FileView(CanvasMouse m) => m.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(File.ReadAllText(m.Path)) + ", 'text/html'))");
    static Task<string> Layer(CanvasMouse m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => (n.textContent.trim().slice(0, 20) || n.innerHTML.slice(0, 30)) + (n.dataset.czPending ? '*' + n.dataset.czPending : '') + (n.dataset.czWait ? '(wait)' : '')).join(' | ')");
    static Task<string> Chips(CanvasMouse m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");

    static async Task<string> Snap(Ag a, string label)
    {
        var line = $"[{label}]\n   screen:   {await Screen(a.M)}\n   file:     {await FileView(a.M)}\n   sketches: {await Layer(a.M)}\n   {await Chips(a.M)}";
        a.Note(line);
        await a.M.Shot($"{a.Name}-{label}");
        return line;
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        Ag? ag = null;
        CanvasMouse.Run(html, async m =>
        {
            ag = new Ag { M = m, Name = name };
            Wire(ag);
            await act(ag);
            File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path));
            return "";
        }, w, h);
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", ag!.Log) + "\n\n----- what the literal agent found -----\n" + string.Join("\n", ag.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", ag.Prompts));
        return ag;
    }

    static string Last(Ag a, string label) => a.Log.LastOrDefault(l => l.StartsWith("[" + label + "]")) ?? "";
    static string Part(string snap, string which) => Regex.Match(snap, which + @":[ \t]*(.*)").Groups[1].Value.Trim();
    static string Hit(Ag a, int prompt, string kindRole) => a.Hits.FirstOrDefault(h => h.StartsWith($"#{prompt} {kindRole}:")) ?? "(no such line)";
    /// The literal agent found exactly one element, the right one, with no identifier in the request naming another.
    static void Found(Ag a, int prompt, string kindRole, string expected)
    {
        var h = Hit(a, prompt, kindRole);
        Assert.True(Regex.IsMatch(h, @" x1 (?!\[[^\]]*CONFLICT)") && h.EndsWith("-> " + expected),
            $"{a.Name}: request #{prompt}, {kindRole}: a literal agent can't find '{expected}' by what the request says: {h}\n{(a.Prompts.Count >= prompt ? a.Prompts[prompt - 1] : "")}");
    }

    // ---------- the hand ----------

    static async Task Lift(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl")
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= 14; i++) { await m.Move(g.x + (tx - g.x) * i / 14, g.y + (ty - g.y) * i / 14, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(120);
    }
    static async Task DragFrom(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl") { await Lift(m, g, tx, ty, mods); await m.Up(tx, ty, mods); await Task.Delay(300); }
    static async Task<(double x, double y)> Mid(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h / 2); }
    static async Task<(double x, double y)> Corner(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + 5, b.y + 5); }
    static async Task<(double x, double y)> Below(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h - 3); }

    static async Task EditText(CanvasMouse m, string sel, string words, string? inner = null)
    {
        var b = await m.Box(sel);
        await m.DoubleClick(b.x + 8, b.y + b.h / 2); await Task.Delay(150);
        if (inner != null) await m.Js($"(() => {{ const s = document.querySelector({JsonSerializer.Serialize(inner)}); const r = document.createRange(); r.selectNodeContents(s); getSelection().removeAllRanges(); getSelection().addRange(r); return 'ok'; }})()");
        await m.Type(words);
        await m.Key("Enter", vk: 13); await Task.Delay(150);
    }

    static async Task Select(CanvasMouse m, (double x, double y) at) { await m.Click(at.x, at.y); await Task.Delay(120); }

    static async Task Style(CanvasMouse m, (double x, double y) at, string prop, string value, bool tab = false)
    {
        await Select(m, at);
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(150);
        await m.Js($"(document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop={prop}]').focus(), 'ok')");
        await m.Type(value);
        await m.Key("Enter", vk: 13);
        await m.Key("Escape", vk: 27);
        await Task.Delay(100);
        if (tab) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(150); }
    }

    static async Task Delete(CanvasMouse m, (double x, double y) at) { await Select(m, at); await m.Key("Delete", code: "Delete", vk: 46); await Task.Delay(150); }

    static async Task Sketch(CanvasMouse m, string id, string html, double x, double y, double w = 200, double h = 36)
    {
        m.W.Add(id, html, x, y, w, h, false);
        await Task.Delay(250);
    }

    static Task<string> Ctx(CanvasMouse m, string? id, double? x, double? y) =>
        (Task<string>)typeof(CanvasWindow).GetMethod("Context", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(m.W, new object?[] { id, x, y })!;

    // ---------- pages ----------

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Req</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; }\n" +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }\n.nb { background:#a78bfa; color:#fff; padding:6px 10px; border-radius:8px; font-weight:600 }\n";

    static string Card(string t, string h, string p, bool btn) =>
        $"<div class=\"card\" data-t=\"{t}\"><div class=\"inner\"><h3 data-t=\"{t}h\">{h}</h3><p data-t=\"{t}p\">{p}</p>{(btn ? $"<a class=\"btn\" data-t=\"{t}b\" href=\"#\">Learn more</a>" : "")}</div></div>\n";

    /// A hand-written landing page without a single data-cz-id, as deep as a component framework's output.
    static readonly string Soup = Head + ".site{padding:20px} .grid{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-bottom:24px}\n" +
        ".card{background:#fff;border-radius:10px;padding:14px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px;margin-bottom:6px}\n.card p{font-size:13px;color:#555}\n.btn{display:inline-block;margin-top:8px;color:#4f46e5}\n" +
        "</style></head><body>\n<div class=\"site\"><div class=\"wrap\">\n<div class=\"section\" data-t=\"s1\"><div class=\"container\"><div class=\"row\"><div class=\"grid\">\n" +
        Card("c1", "Starter", "For one person.", true) + Card("c2", "Team", "For small teams.", true) + Card("c3", "Studio", "For studios.", true) + Card("c4", "Agency", "For agencies.", true) +
        "</div></div></div></div>\n<div class=\"section\" data-t=\"s2\"><div class=\"container\"><div class=\"row\"><div class=\"grid\">\n" +
        Card("q1", "★★★★★", "Ana: great tool.", false) + Card("q2", "★★★★★", "Ben: fast and calm.", false) + Card("q3", "★★★★★", "Cy: it just works.", false) +
        "</div></div></div></div>\n</div></div>\n</body></html>";

    /// A shallow page without data-cz-id: a column of review cards that all start with the same stars.
    static readonly string Reviews = Head + ".col{max-width:520px;margin:40px auto;display:flex;flex-direction:column;gap:14px}\n.quote{background:#fff;border-radius:10px;padding:16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.quote h3{font-size:14px;color:#f59e0b}\n" +
        "</style></head><body>\n<main class=\"col\" data-t=\"col\">\n<h2 data-t=\"title\">Reviews</h2>\n" +
        "<div class=\"quote\" data-t=\"q1\"><h3>★★★★★</h3><p data-t=\"q1p\">Ana: great tool.</p></div>\n" +
        "<div class=\"quote\" data-t=\"q2\"><h3>★★★★★</h3><p data-t=\"q2p\">Ben: fast and calm.</p></div>\n" +
        "<div class=\"quote\" data-t=\"q3\"><h3>★★★★★</h3><p data-t=\"q3p\">Cy: it just works.</p></div>\n" +
        "<div class=\"quote\" data-t=\"q4\"><h3>★★★★★</h3><p data-t=\"q4p\">Dee: love it.</p></div>\n</main>\n</body></html>";

    const string Col = ".col{max-width:520px;margin:40px auto;display:flex;flex-direction:column;gap:14px}\n.card{background:#fff;border-radius:10px;padding:14px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n";

    // ---------- A. deep div soup: a selector that names two elements ----------

    [Fact]
    public void A_deep_page_without_ids_selector_names_one_element()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-soup", Soup, async a =>
        {
            var m = a.M;
            await Snap(a, "00-start");
            // the second review's stars (the same words in every review: no line can be given)
            await Style(m, await Mid(m, "[data-t=q2h]"), "font-size", "30px");
            await Idle(a);
            await Snap(a, "01-after-style");
            // the third plan's "Learn more" (the same words on every plan)
            await EditText(m, "[data-t=c3b]", "See Studio");
            await Idle(a);
            await Snap(a, "02-after-text");
        }, 1100, 760);
        Found(a, 1, "style target", "q2h");
        Found(a, 2, "text target", "c3b");
    }

    // ---------- B. a request queued while another is in flight names elements as the old file had them ----------

    [Fact]
    public void B_queued_request_after_a_removal_names_the_right_card()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-stale", Reviews, async a =>
        {
            var m = a.M;
            a.Gate = new TaskCompletionSource();
            await Delete(m, await Corner(m, "[data-t=q1]"));
            await Task.Delay(1800);   // sent; the agent is working
            await Style(m, await Corner(m, "[data-t=q3]"), "padding", "34px");   // queued: "Next: …"
            await Snap(a, "01-queued");
            await Task.Delay(1800);
            a.Gate.SetResult(); a.Gate = null;
            await Idle(a);
            await Snap(a, "02-both-done");
        });
        Found(a, 1, "remove target", "q1");
        Found(a, 2, "style target", "q3");
        var end = Last(a, "02-both-done");
        Assert.Contains("q3=★★★★★Cy: it just works{padding:34px;}", Part(end, "file"));   // the file summary shows a card's first words
    }

    // ---------- C. a list item added (wrapped by the canvas) shifts the numbering of the next request ----------

    [Fact]
    public void C_addition_into_a_list_then_text_of_an_identical_item()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + ".feat li{margin:6px 0 6px 20px}\n</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<h2 data-cz-id=\"ft\">Features</h2>\n<ul class=\"feat\" data-cz-id=\"feat\">\n" +
            "<li data-t=\"l1\">Included</li>\n<li data-t=\"l2\">Included</li>\n<li data-t=\"l3\">Included</li>\n<li data-t=\"l4\">Extra seats</li>\n</ul>\n</main>\n</body></html>";
        var a = Scenario("C-list", page, async a =>
        {
            var m = a.M;
            a.Gate = new TaskCompletionSource();
            await Style(m, await Mid(m, "[data-cz-id=ft]"), "font-size", "30px");
            await Task.Delay(1800);   // in flight: what follows is queued into one request
            await Sketch(m, "s1", "<div class=\"nb\">NEWROW</div>", 700, 560);
            var t = await Below(m, "[data-t=l1]");
            await DragFrom(m, await Mid(m, "[data-cz-id=s1]"), t.x - 150, t.y);
            await EditText(m, "[data-t=l3]", "Included twice");
            await Snap(a, "01-queued");
            a.Gate.SetResult(); a.Gate = null;
            await Idle(a);
            await Snap(a, "02-done");
        });
        Found(a, 2, "text target", "l3");
        var end = Last(a, "02-done");
        Assert.Contains("l3=Included twice", Part(end, "file"));
        Assert.Contains("l4=Extra seats", Part(end, "file"));
    }

    // ---------- D. Tab: "the same for all" names the rule that doesn't win ----------

    [Fact]
    public void D_tab_for_all_names_the_rule_that_gives_the_look()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + ".plan .name { font-size:20px; color:#312e81 }\n.plan { background:#fff; padding:12px; border-radius:8px }\nh3 { font-size:15px; margin-bottom:4px }\n</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n" +
            "<h3 data-cz-id=\"intro\">Pick a plan</h3>\n<div class=\"plan\" data-cz-id=\"pa\"><h3 class=\"name\" data-cz-id=\"pan\">Basic</h3><p>$5</p></div>\n" +
            "<div class=\"plan\" data-cz-id=\"pb\"><h3 class=\"name\" data-cz-id=\"pbn\">Pro</h3><p>$15</p></div>\n<div class=\"plan\" data-cz-id=\"pc\"><h3 class=\"name\" data-cz-id=\"pcn\">Max</h3><p>$40</p></div>\n</main>\n</body></html>";
        string preview = "", after = "";
        var a = Scenario("D-tab", page, async a =>
        {
            var m = a.M;
            await Style(m, await Mid(m, "[data-cz-id=pan]"), "font-size", "28px", tab: true);
            const string sizes = "['intro','pan','pbn','pcn'].map(i => i + ':' + getComputedStyle(document.querySelector('[data-cz-id=' + i + ']')).fontSize).join(' ')";
            preview = await m.Js(sizes);
            await Snap(a, "01-preview");
            await Idle(a);
            after = await m.Js(sizes);
            await Snap(a, "02-after");
            a.Note("preview sizes: " + preview + "\nafter sizes:   " + after);
        });
        Assert.Equal(preview, after);   // what the preview showed is what the file gives
        Assert.Contains("pbn:28px", after);
    }

    // ---------- E. a page whose agent repeated one data-cz-id ----------

    [Fact]
    public void E_repeated_data_cz_id_names_the_part_the_user_touched()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + ".plan{background:#fff;padding:12px;border-radius:8px}\n</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<h2 data-cz-id=\"t\">Plans</h2>\n" +
            "<div class=\"plan\" data-cz-id=\"plan\" data-t=\"d1\"><h3>Basic</h3><p>$5 a month</p></div>\n<div class=\"plan\" data-cz-id=\"plan\" data-t=\"d2\"><h3>Pro</h3><p>$15 a month</p></div>\n" +
            "<div class=\"plan\" data-cz-id=\"plan\" data-t=\"d3\"><h3>Max</h3><p>$40 a month</p></div>\n</main>\n</body></html>";
        string lifted = "";
        var a = Scenario("E-dupid", page, async a =>
        {
            var m = a.M;
            await Style(m, await Corner(m, "[data-t=d3]"), "padding", "30px");
            await Snap(a, "01-preview");
            await Idle(a);
            await Snap(a, "02-after-style");
            // the user lifts the third plan: which one floats?
            var g = await Corner(m, "[data-t=d3]"); var to = await Mid(m, "[data-cz-id=t]");
            await Lift(m, g, to.x, to.y);
            lifted = await m.Js("[...document.querySelectorAll('#__cz_layer > *')].map(n => n.getAttribute('data-t')).join(',')") + " / ghost: " + await m.Js("[...document.querySelectorAll('.__cz_ghost')].map(n => n.getAttribute('data-t')).join(',')");
            a.Note("lifted: " + lifted);
            await m.Shot("E-dupid-03-lifted");
            await m.Up(to.x, to.y, "ctrl"); await Task.Delay(300);
            await Idle(a);
            await Snap(a, "04-after-move");
        });
        Found(a, 1, "style target", "d3");
        Assert.StartsWith("d3 / ghost: d3", lifted);
    }

    // ---------- F. words with inline markup, and an addition with an ampersand ----------

    [Fact]
    public void F_markup_words_and_ampersand_raise_no_false_alarm()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + "</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<p class=\"card\" data-cz-id=\"promo\">Save <strong>20%</strong> on all plans</p>\n" +
            "<p class=\"card\" data-cz-id=\"p2\">Other words here</p>\n</main>\n</body></html>";
        var a = Scenario("F-words", page, async a =>
        {
            var m = a.M;
            await EditText(m, "[data-cz-id=promo]", "30%", inner: "[data-cz-id=promo] strong");
            await Snap(a, "01-typed");
            await Idle(a);
            await Snap(a, "02-after-text");
            await Sketch(m, "s1", "<div class=\"nb\">Fish &amp; Chips Friday</div>", 700, 560);
            var t = await Below(m, "[data-cz-id=p2]");
            await DragFrom(m, await Mid(m, "[data-cz-id=s1]"), t.x, t.y);
            await Idle(a);
            await Snap(a, "03-after-add");
        });
        Found(a, 1, "text target", "#promo");
        var t1 = Last(a, "02-after-text");
        Assert.Contains("promo=Save 30% on all plans", Part(t1, "file"));
        Assert.DoesNotContain("Not in the file yet", t1);
        var t2 = Last(a, "03-after-add");
        Assert.Contains("Fish &amp; Chips Friday</div>", File.ReadAllText(Path.Combine(Dir, "F-words-final.html")));   // (the summary lists parts with ids only)
        Assert.DoesNotContain("Fish", Part(t2, "sketches"));   // added once: not also back as a sketch
        Assert.DoesNotContain("Not in the file yet", t2);
    }

    // ---------- G. a picture and a box without words that the agent didn't add ----------

    [Fact]
    public void G_picture_and_wordless_box_not_added_come_back()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + "</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<h2 data-cz-id=\"t\">Gallery</h2>\n<p class=\"card\" data-cz-id=\"p1\">A caption for the gallery</p>\n</main>\n</body></html>";
        var a = Scenario("G-wordless", page, async a =>
        {
            var m = a.M;
            // a picture as Computah saves one (a real file beside the page; here a 1×1 PNG stretched)
            await Sketch(m, "pic1", "<img src=\"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==\" alt=\"\" style=\"display:block;width:160px;height:90px\">", 650, 520, 160, 90);
            a.Mode = "literal";
            var t = await Below(m, "[data-cz-id=p1]");
            await DragFrom(m, await Mid(m, "[data-cz-id=pic1]"), t.x, t.y);
            await Idle(a);
            await Snap(a, "01-picture-added");
            a.Mode = "noadd";
            await Sketch(m, "box1", "<div style=\"width:180px;height:44px;background:#f59e0b;border-radius:8px\"></div>", 650, 560, 180, 44);
            t = await Below(m, "[data-cz-id=t]");
            await DragFrom(m, await Mid(m, "[data-cz-id=box1]"), t.x, t.y);
            await Idle(a);
            await Snap(a, "02-box-not-added");
            await Sketch(m, "pic2", "<img src=\"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==\" alt=\"\" style=\"display:block;width:160px;height:90px\">", 650, 520, 160, 90);
            t = await Below(m, "[data-cz-id=t]");
            await DragFrom(m, await Mid(m, "[data-cz-id=pic2]"), t.x, t.y);
            await Idle(a);
            await Snap(a, "03-picture-not-added");
        });
        var s = Last(a, "02-box-not-added");
        Assert.True(Part(s, "sketches").Length > 0 || s.Contains("Not in the file yet"),
            "G: the agent didn't add the box, and it is gone: not in the page, not back as a sketch, nothing said: " + s);
        var p = Last(a, "03-picture-not-added");
        Assert.True(Part(p, "sketches").Length > 0 || p.Contains("Not in the file yet"),
            "G: the agent didn't add the picture, and it is gone: not in the page, not back as a sketch, nothing said: " + p);
    }

    // ---------- H. a list the page's script builds from data ----------

    [Fact]
    public void H_script_built_list_style_text_remove()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + ".plans{list-style:none;display:flex;flex-direction:column;gap:8px} .plan{background:#fff;padding:12px;border-radius:8px}\n</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<h2 data-cz-id=\"ttl\">Plans</h2>\n<ul id=\"plans\" class=\"plans\"></ul>\n</main>\n<script>\n" +
            "const plans = [\n  { name: \"Basic\", price: \"$5\" },\n  { name: \"Pro\", price: \"$15\" },\n  { name: \"Max\", price: \"$40\" }\n];\n" +
            "const ul = document.getElementById('plans');\nfor (const p of plans) { const li = document.createElement('li'); li.className = 'plan'; li.innerHTML = '<b>' + p.name + '</b> <span>' + p.price + '</span>'; ul.appendChild(li); }\n</script>\n</body></html>";
        var a = Scenario("H-script", page, async a =>
        {
            var m = a.M;
            await Snap(a, "00-start");
            await EditText(m, "#plans li:nth-child(2) b", "Pro plus");
            await Idle(a);
            await Snap(a, "01-after-text");
            await Style(m, await Corner(m, "#plans li:nth-child(1)"), "padding", "28px");
            await Idle(a);
            await Snap(a, "02-after-style");
            await Delete(m, await Corner(m, "#plans li:nth-child(3)"));
            await Idle(a);
            await Snap(a, "03-after-remove");
        });
        Assert.Contains("#1 text target: script data line", string.Join("\n", a.Hits));
        Assert.Contains("name: \"Pro plus\"", File.ReadAllText(Path.Combine(Dir, "H-script-final.html")).Replace("&quot;", "\""));
        var style = Hit(a, 2, "style target"); var remove = Hit(a, 3, "remove target");
        Assert.True(style.Contains(" x1 ") || a.Prompts.Count >= 2 && a.Prompts[1].Contains("script"),
            "H: the style request names an element that is not in the file (the script builds it) and doesn't say so: " + style + "\n" + (a.Prompts.Count >= 2 ? a.Prompts[1] : ""));
        Assert.True(remove.Contains(" x1 ") || a.Prompts.Count >= 3 && a.Prompts[2].Contains("script"),
            "H: the removal names an element that is not in the file and doesn't say so: " + remove);
    }

    // ---------- I. no data-cz-id: Keep my spot and Ask again ----------

    [Fact]
    public void I_page_without_ids_keep_my_spot_never_cries_wolf()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("I-spot", Reviews, async a =>
        {
            var m = a.M;
            // lifted, the card leaves the column (the others close up): aim at the last card's lower half as it is then
            // (held by its left padding, so the card's middle follows the pointer's height)
            var b0 = await m.Box("[data-t=q1]"); var g = (x: b0.x + 5, y: b0.y + b0.h / 2);
            await Lift(m, g, g.x + 10, g.y + 200);
            var q4 = await m.Box("[data-t=q4]:not(.__cz_ghost)");
            var t = (x: q4.x + 5, y: q4.y + q4.h * 0.8);
            await m.Move(t.x, t.y - 2, "ctrl", pressed: true); await Task.Delay(120); await m.Move(t.x, t.y, "ctrl", pressed: true); await Task.Delay(120);
            await m.Up(t.x, t.y, "ctrl"); await Task.Delay(300);
            await Snap(a, "01-dropped");
            await Idle(a, 1400);
            await Snap(a, "02-after-agent");
            // the same move with an agent that puts it at the top instead
            a.Mode = "elsewhere";
            b0 = await m.Box("[data-t=q2]"); g = (x: b0.x + 5, y: b0.y + b0.h / 2);
            await Lift(m, g, g.x + 10, g.y + 200);
            q4 = await m.Box("[data-t=q4]:not(.__cz_ghost)");
            t = (x: q4.x + 5, y: q4.y + q4.h * 0.8);
            await m.Move(t.x, t.y - 2, "ctrl", pressed: true); await Task.Delay(120); await m.Move(t.x, t.y, "ctrl", pressed: true); await Task.Delay(120);
            await m.Up(t.x, t.y, "ctrl"); await Task.Delay(300);
            await Snap(a, "03-dropped-again");
            await Idle(a, 1400);
            await Snap(a, "04-elsewhere");
        });
        Found(a, 1, "move target", "q1");
        Found(a, 1, "move ref", "q4");
        var s = Last(a, "02-after-agent");
        Assert.Contains("q4p=Dee: love it. | q1=", Part(s, "file"));
        Assert.Contains("spotchip: -", s);   // the agent did it: no Keep my spot
        var e = Last(a, "04-elsewhere");
        Assert.DoesNotContain("spotchip: -", e);   // the agent put it elsewhere: Keep my spot
    }

    [Fact]
    public void J_page_without_ids_ask_again_when_nothing_was_done()
    {
        if (!CanvasMouse.Live) return;
        string chip1 = "", chip2 = "";
        var a = Scenario("J-again", Reviews, async a =>
        {
            var m = a.M;
            a.Mode = "ignore";   // replies "Done." and changes nothing
            await Style(m, await Mid(m, "[data-t=q2p]"), "font-size", "24px");
            await Idle(a, 600);
            chip1 = await Chips(m);
            await Snap(a, "01-style-declined");
            await Delete(m, await Corner(m, "[data-t=q3]"));
            await Idle(a, 600);
            chip2 = await Chips(m);
            await Snap(a, "02-remove-declined");
        });
        Assert.DoesNotContain("again: -", chip1);
        Assert.DoesNotContain("again: -", chip2);
    }

    // ---------- K. every other kind, on a page with ids: the baseline a literal agent must manage ----------

    [Fact]
    public void K_every_request_kind_with_ids()
    {
        if (!CanvasMouse.Live) return;
        const string page = Head + Col + "</style></head><body>\n<main class=\"col\" data-cz-id=\"col\">\n<h2 data-cz-id=\"title\">Coverage</h2>\n" +
            "<p class=\"card\" data-cz-id=\"p1\">Alpha card words</p>\n<p class=\"card\" data-cz-id=\"p2\">Bravo card words</p>\n<p class=\"card\" data-cz-id=\"p3\">Charlie card words</p>\n<p class=\"card\" data-cz-id=\"p4\">Delta card words</p>\n</main>\n" +
            "<div class=\"blob\" data-cz-id=\"blob\" style=\"position:absolute;left:30px;top:420px;width:60px;height:60px;background:#fbbf24;border-radius:50%\"></div>\n</body></html>";
        string chatHere = "", chatOn = "";
        var a = Scenario("K-kinds", page, async a =>
        {
            var m = a.M;
            // 1 pinned add (the empty top-left corner of a centred column)
            await Sketch(m, "s1", "<div class=\"nb\">NEWPIN</div>", 700, 600, 140, 36);
            await DragFrom(m, await Mid(m, "[data-cz-id=s1]"), 110, 70);
            await Idle(a); await Snap(a, "01-pinned");
            // 2 positioned art
            var bl = await Mid(m, "[data-cz-id=blob]");
            a.Note("at the blob: " + await m.Js($"(() => {{ const n = document.elementFromPoint({bl.x}, {bl.y}); return n ? n.outerHTML.slice(0, 120) : 'none'; }})()"));
            await Lift(m, bl, bl.x + 120, bl.y + 30);
            await m.Shot("K-kinds-02a-blob-lifted");
            await m.Up(bl.x + 120, bl.y + 30, "ctrl"); await Task.Delay(300);
            await Idle(a); await Snap(a, "02-art");
            // 3 Ctrl+D
            await Select(m, await Mid(m, "[data-cz-id=p2]"));
            await m.Key("d", "ctrl", "KeyD", 68); await Task.Delay(200);
            await Idle(a); await Snap(a, "03-copy");
            // 4 style for one (4+ share .card)
            await Style(m, await Mid(m, "[data-cz-id=p3]"), "padding", "30px");
            await Idle(a); await Snap(a, "04-style-one");
            // 5 Tab: for all
            await Style(m, await Mid(m, "[data-cz-id=p4]"), "border-radius", "2px", tab: true);
            await Idle(a); await Snap(a, "05-style-all");
            // 6 text
            await EditText(m, "[data-cz-id=p1]", "Alpha renamed");
            await Idle(a); await Snap(a, "06-text");
            // 7 remove
            await Delete(m, await Mid(m, "[data-cz-id=p4]"));
            await Idle(a); await Snap(a, "07-remove");
            // 8 Keep my spot: an agent that puts the part elsewhere, then the chip
            a.Mode = "elsewhere";
            var t = await Below(m, "[data-cz-id=p2]");
            await DragFrom(m, await Mid(m, "[data-cz-id=title]"), t.x, t.y);
            await Idle(a, 1400); await Snap(a, "08-elsewhere");
            a.Mode = "literal";
            await m.Js("(() => { const c = document.getElementById('__cz_spotchip'); if (!c) return 'no chip'; c.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })); return 'ok'; })()");
            await Idle(a, 1400); await Snap(a, "09-spot-kept");
            // 9 Ask again: a declined style, then the chip
            a.Mode = "decline";
            await Style(m, await Mid(m, "[data-cz-id=p3]"), "font-size", "22px");
            await Idle(a, 600); await Snap(a, "10-declined");
            a.Mode = "literal";
            await m.Js("(() => { const c = document.getElementById('__cz_again'); if (!c) return 'no chip'; c.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })); return 'ok'; })()");
            await Idle(a); await Snap(a, "11-asked-again");
            // 10 the chat's "here": on empty space, and on a part
            chatHere = await Ctx(m, null, 880, 300);
            var p1 = await Mid(m, "[data-cz-id=p1]");
            chatOn = await Ctx(m, "p2", p1.x, p1.y);
            a.Note("chat (empty space):\n" + chatHere + "\nchat (on p1, about p2):\n" + chatOn);
            foreach (var (c, tag) in new[] { (chatHere, "HEREEMPTY"), (chatOn, "HEREONP1") })
            {
                var w = Regex.Match(c, "\"here\" for something new means (.*?)\\.?\\s*$", RegexOptions.Multiline).Groups[1].Value;
                var prompt = $"1. Add this element {w}:\n<div class=\"nb\">{tag}</div>\nThen reply";
                var raw = await m.Js($"({AgentJs})({JsonSerializer.Serialize(File.ReadAllText(m.Path))}, {JsonSerializer.Serialize(prompt)}, 'literal')");
                using var jd = JsonDocument.Parse(raw);
                foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) a.Hits.Add($"#chat-{tag} {h.GetString()}");
                a.Note($"chat {tag}: applied={jd.RootElement.GetProperty("applied")} log={string.Join("; ", jd.RootElement.GetProperty("log").EnumerateArray().Select(x => x.GetString()))}");
            }
        });
        var hits = string.Join("\n", a.Hits);
        bool Has(string kindRole, string expected) => a.Hits.Any(h => h.Contains(" " + kindRole + ": ") && h.Contains(" x1 ") && !h.Contains("CONFLICT") && h.EndsWith("-> " + expected));
        Assert.Contains("#1 add where: pinned", hits);
        Assert.True(Has("copy target", "#p2"), hits);
        Assert.True(Has("style target", "#p3"), hits);
        Assert.Contains("rule `.card`: x1", hits);
        Assert.True(Has("text target", "#p1"), hits);
        Assert.True(Has("remove target", "#p4"), hits);
        Assert.True(Has("move target", "#title"), hits);
        Assert.True(Has("move ref", "#p2"), hits);
        Assert.True(Has("spot target", "#title"), hits);
        Assert.True(a.Prompts.Any(p => p.Contains("Asked before")), "K: no Ask again request was made");
        Assert.Contains("#chat-HEREEMPTY add where: pinned", hits);
        Assert.Contains("#chat-HEREONP1 add ref: id x1 -> #p1", hits);
        var end = File.ReadAllText(Path.Combine(Dir, "K-kinds-final.html"));
        Assert.Contains("font-size: 22px", end);
        // positioned art beside the column (its flow slot doesn't change): the drag must become a request
        Assert.True(a.Prompts.Any(p => p.Contains("only its offsets change")), "K: the positioned blob was dragged 120px right and sprang back: no request was made");
    }

    // ---------- L. the blank page ----------

    [Fact]
    public void L_blank_page_start()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("L-blank", "", async a =>
        {
            var m = a.M;
            await Sketch(m, "r1", "<div class=\"nb\">Header with logo</div>", 100, 60, 700, 60);
            await Snap(a, "00-blank");
            await m.Js("(() => { const i = document.querySelector('#__cz_blank input'); i.value = 'A pricing page with three plans'; i.form.requestSubmit(); return 'ok'; })()");
            await Idle(a, 1500);
            await Snap(a, "01-made");
        });
        Assert.Single(a.Prompts);
        Assert.Contains("Header with logo", a.Prompts[0]);
        Assert.Contains("h=Made by the agent", Part(Last(a, "01-made"), "screen"));
    }
}
