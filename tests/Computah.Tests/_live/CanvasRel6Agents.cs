using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 6: realistic agents and the owner's real workflow, end to end. Rounds 3-5 used a literal agent; real
/// agents (Claude Code, Codex) are not literal. Stand-in agents here:
///  - "creative": does the right thing differently (a CSS rule/class instead of inline, its own wrapper around an addition,
///    the whole file re-indented with long text wrapped like a formatter, attributes reordered, single quotes, comments,
///    a removal commented out, a pinned placement made with a class, an overlay flex row or inside the page's wrapper,
///    several saves in one turn);
///  - "sloppy": partly fails (skips one of several edits, edits the similar neighbour, puts an addition at the end of the
///    page, styles the parent instead of the part);
///  - "extra": does what was asked plus work of its own (renames a heading, adds a footer or a banner).
/// The canvas's verdicts ("Not as asked · Ask again", "Keep my spot", "Not in the file yet", sketches coming back) must be
/// true: never for a result on screen that is what the user asked, always (with the fix offered) when it isn't.
/// COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel6Agents
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    // ---------- the stand-in agents (run in the canvas's WebView on a DOMParser copy of the file) ----------

    const string AgentJs = """
((src, prompt, o) => {
  const log = [], hits = [], steps = [];
  const doc = new DOMParser().parseFromString(src, 'text/html');
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();
  const TXT_END = '(?= \\((?:data-cz-id|id)=| \\(as a list item\\)|, selector |, line \\d| in |, right | right after it| back where| from "| \\(it was|\\.(?:\\s|$)|;|$)';
  const SEL_END = '(?=, line \\d| to \\d+×| \\(as a list item\\)|, right |, as its first child| back where| from "| \\(it was|\\.(?:\\s|$)| in <| in the page|; |$)';
  const DRE = new RegExp('^(?:(the page body)|<([a-z0-9-]+)(?: class="([^"]*)")?>(?: (containing )?"([\\s\\S]*?)"' + TXT_END + ')?(?: \\((data-cz-id|id)="([^"]*)"\\))?(?:, selector ([\\s\\S]+?)' + SEL_END + ')?(?:, line (\\d+))?)');
  function parseDesc(s) {
    const m = DRE.exec(s); if (!m || !m[0]) return { d: null, rest: s };
    const d = m[1] ? { body: true } : { tag: m[2], cls: m[3] || '', has: !!m[4], text: (m[5] || '').replace(/…$/, ''), attr: m[6], id: m[7], sel: m[8], line: m[9] ? +m[9] : null };
    return { d, rest: s.slice(m[0].length) };
  }
  const name = el => el ? (el.getAttribute('data-t') || el.tagName.toLowerCase() + ':' + norm(el.textContent).slice(0, 20)) : 'none';
  const q = s => { try { return [...doc.querySelectorAll(s)]; } catch (e) { return []; } };
  // a real agent: the id when the file has it once; else a selector naming one element whose words agree; else the words
  function find(d, role) {
    if (!d) { hits.push(role + ': unparsed'); return null; }
    if (d.body) return doc.body;
    let el = null, how = '';
    const words = d.text ? q(d.tag + (d.cls ? '.' + d.cls.trim().split(/\s+/).map(c => CSS.escape(c)).join('.') : '')).filter(n => d.has ? norm(n.textContent).includes(d.text) : norm(n.textContent).startsWith(d.text)) : [];
    if (d.id) { const a = q('[' + d.attr + '="' + CSS.escape(d.id) + '"]'); if (a.length === 1) { el = a[0]; how = 'id'; } }
    if (!el && d.sel) { const a = q(d.sel); if (a.length === 1 && (!d.text || !words.length || (d.has ? norm(a[0].textContent).includes(d.text) : norm(a[0].textContent).startsWith(d.text)))) { el = a[0]; how = 'selector'; } }
    if (!el && words.length) { el = words[0]; how = 'words x' + words.length; }
    if (!el && d.sel) { const a = q(d.sel); if (a.length) { el = a[0]; how = 'selector x' + a.length; } }
    hits.push(role + ': ' + (how || 'nothing') + ' -> ' + name(el));
    return el;
  }
  function whereOf(w) {
    if (/pinned exactly/.test(w)) { const m = /position:absolute; left:(-?\d+)px; top:(-?\d+)px; margin:0/.exec(w); return m ? { pin: { x: +m[1], y: +m[2] } } : null; }
    if (/^where the user dragged it/.test(w)) { const m = /left (-?\d+)px → (-?\d+)px, top (-?\d+)px → (-?\d+)px/.exec(w); return m ? { abs: { left: m[2] + 'px', top: m[4] + 'px' } } : null; }
    if (!w.startsWith('in ')) { log.push('where unreadable: ' + w.slice(0, 90)); return null; }
    const p = parseDesc(w.slice(3)); const r = p.rest; const out = { list: /\(as a list item\)/.test(r) };
    out.parent = find(p.d, 'parent');
    let m;
    if ((m = /^, right (after|before) /.exec(r))) { const qd = parseDesc(r.slice(m[0].length)); out.side = m[1]; out.ref = find(qd.d, 'ref'); if (!out.ref) return null; }
    else if (r.startsWith(', as its first child')) { out.first = true; if (!out.parent) return null; }
    else { log.push('where tail unreadable: ' + r.slice(0, 90)); return null; }
    return out;
  }
  const has = (k, kind) => Array.isArray(o[k]) ? o[k].includes(kind) : !!o[k];
  // ---- the requests ----
  const items = [...prompt.matchAll(/^\d+\. ([\s\S]*?)(?=^\d+\. |^Then reply)/gm)].map(m => m[1].trimEnd());
  const ops = [];
  for (const t0 of items) {
    let t = t0; if (t.startsWith('Asked before')) t = t.slice(t.indexOf('why not: ') + 9);
    try {
      let m;
      if ((m = /^Set ([a-z-]+) to ([\s\S]+?) in the rule `([^`]+)`/.exec(t))) ops.push({ k: 'rule', prop: m[1], val: m[2], sel: m[3] });
      else if ((m = /^Set ([a-z-]+) to ([\s\S]+?) on /.exec(t))) { const p = parseDesc(t.slice(m[0].length)); ops.push({ k: 'style', prop: m[1], val: m[2].startsWith("the page's own value") ? '' : m[2], el: find(p.d, 'style') }); }
      else if (t.startsWith('Change the text of ')) {
        const p = parseDesc(t.slice(19)); const f = /^ from "([\s\S]*?)" to "([\s\S]*?)"\.(?=\s|$)/.exec(p.rest);
        ops.push({ k: 'text', from: f && f[1], to: f && f[2], el: find(p.d, 'text') });
      }
      else if (t.startsWith('Remove ')) { const p = parseDesc(t.slice(7)); ops.push({ k: 'remove', el: find(p.d, 'remove') }); }
      else if (t.startsWith('Move ')) { const p = parseDesc(t.slice(5)); const el = find(p.d, 'move'); ops.push({ k: 'move', el, w: whereOf(p.rest.trim()) }); }
      else if (t.startsWith('Put ')) { const p = parseDesc(t.slice(4)); const el = find(p.d, 'spot'); const w = p.rest.replace(/^ back where the user placed it: /, '').split('. It ended up')[0]; ops.push({ k: 'move', spot: true, el, w: whereOf(w) }); }
      else if (t.startsWith('Add one more ')) { const p = parseDesc(t.slice(13)); ops.push({ k: 'copy', el: find(p.d, 'copy'), html: t.slice(t.indexOf(':\n') + 2).trim() }); }
      else if (t.startsWith('Add this element ')) { const c = t.indexOf(':\n'); ops.push({ k: 'add', w: whereOf(t.slice(17, c)), html: t.slice(c + 2).split('\n   (the picture')[0].trim() }); }
      else log.push('unknown request line: ' + t.slice(0, 90));
    } catch (e) { log.push('could not read: ' + e.message + ' :: ' + t.slice(0, 90)); }
  }
  // ---- how it writes ----
  const styleEl = () => doc.getElementById('cz-styles') || [...doc.head.querySelectorAll('style')].pop() || doc.head.appendChild(doc.createElement('style'));
  let uid = 0; const fresh = p => p + '-' + (++uid) + Math.random().toString(36).slice(2, 5);
  function addRule(sel, body) { const s = styleEl(); s.textContent = s.textContent.replace(/\s*$/, '') + '\n' + (o.comments ? '/* for the canvas: ' + sel + ' */\n' : '') + sel + ' { ' + body + '; }\n'; }
  const note = (el, what) => { if (o.comments && el && el.parentNode) el.before(doc.createComment(' ' + what + ' ')); };
  // the same part in the neighbouring item (a sloppy agent's wrong card)
  function similar(el) {
    for (let n = el; n && n.parentElement && n !== doc.body; n = n.parentElement) {
      const sib = [...n.parentElement.children].filter(k => k !== n && k.tagName === n.tagName && (k.getAttribute('class') || '') === (n.getAttribute('class') || ''));
      if (!sib.length) continue;
      const path = []; for (let x = el; x !== n; x = x.parentElement) path.unshift([...x.parentElement.children].indexOf(x));
      const other = sib.find(k => [...n.parentElement.children].indexOf(k) > [...n.parentElement.children].indexOf(n)) || sib[0];
      let t = other; for (const i of path) t = t && t.children[i];
      if (t) return t;
    }
    return el;
  }
  function addStyle(el, decl) { const st = (el.getAttribute('style') || '').trim().replace(/;$/, ''); el.setAttribute('style', (st ? st + '; ' : '') + decl); }
  function pinIt(el, pin) {
    const decl = 'position:absolute; left:' + pin.x + 'px; top:' + pin.y + 'px; margin:0';
    const mode = o.pin || 'inline';
    if (mode === 'flow') { const host = doc.body.firstElementChild || doc.body; host.prepend(el); log.push('pinned: put it at the top of the layout instead'); return; }
    if (mode === 'class') { const c = fresh('pinned'); el.classList.add(c); addRule('.' + c, decl); doc.body.appendChild(el); return; }
    if (mode === 'flexrow') {
      const row = doc.createElement('div'); row.className = 'overlay-row';
      row.setAttribute('style', 'position:absolute; left:0; top:0; width:100%; display:flex; justify-content:flex-start; align-items:flex-start; padding:' + pin.y + 'px 0 0 ' + pin.x + 'px; box-sizing:border-box; pointer-events:none');
      addStyle(el, 'pointer-events:auto; flex:none'); row.appendChild(el); doc.body.prepend(row); return;
    }
    if (mode === 'inwrapper') { addStyle(el, decl); (doc.body.firstElementChild || doc.body).prepend(el); return; }
    addStyle(el, decl); doc.body.appendChild(el);
  }
  function put(el, w) {
    if (w.pin) { pinIt(el, w.pin); return; }
    let n = el; const par = w.ref ? w.ref.parentElement : w.parent;
    if (w.list && /^(UL|OL)$/.test(par.tagName) && el.tagName !== 'LI') { n = doc.createElement('li'); n.appendChild(el); }
    if (w.ref) { if (w.side === 'after') w.ref.after(n); else w.ref.before(n); } else w.parent.prepend(n);
  }
  const frag = html => { const tp = doc.createElement('template'); tp.innerHTML = html; return tp.content.firstElementChild; };
  // ---- the whole file, as a formatter writes it ----
  const VOID = /^(area|base|br|col|embed|hr|img|input|link|meta|source|track|wbr)$/;
  const BLOCKS = /^(html|head|body|main|section|header|footer|nav|div|article|aside|ul|ol|form|table|thead|tbody|tr)$/;
  const INLINE = /^(a|span|b|i|strong|em|small|code|img|button|input|label|br|svg|abbr|sup|sub)$/;
  const pad = k => '  '.repeat(k);
  const escT = t => t.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/ /g, '&nbsp;');
  function wrapText(t, ind) {
    if (!o.wrapText || t.length <= 40) return t;
    const lead = /^\s*/.exec(t)[0], trail = /\s*$/.exec(t)[0], words = t.trim().split(/\s+/); const lines = []; let cur = '';
    for (const w of words) { if (cur && (cur + ' ' + w).length > 36) { lines.push(cur); cur = w; } else cur = cur ? cur + ' ' + w : w; }
    if (cur) lines.push(cur);
    return lead + lines.join('\n' + pad(ind + 1)) + trail;
  }
  function ser(n, ind) {
    if (n.nodeType === 3) { const raw = n.parentElement && /^(SCRIPT|STYLE)$/.test(n.parentElement.tagName); return raw ? n.data : wrapText(escT(n.data), ind); }
    if (n.nodeType === 8) return '<!--' + n.data + '-->';
    if (n.nodeType !== 1) return '';
    const tag = n.localName;
    let names = n.getAttributeNames(); if (o.reorder) names = names.reverse();
    const qt = o.quotes || '"';
    const at = names.map(a => { const v = n.getAttribute(a).replace(/&/g, '&amp;'); return ' ' + a + '=' + qt + (qt === "'" ? v.replace(/'/g, '&#39;') : v.replace(/"/g, '&quot;')) + qt; }).join('');
    const open = '<' + tag + at + '>';
    if (VOID.test(tag)) return open;
    if (tag === 'template') return open + n.innerHTML + '</template>';
    if (tag === 'script' || tag === 'style') return open + n.textContent + '</' + tag + '>';
    const kids = [...n.childNodes];
    const blockish = BLOCKS.test(tag) && kids.some(k => k.nodeType === 1) && kids.every(k => k.nodeType === 8 || (k.nodeType === 3 && !k.data.trim()) || (k.nodeType === 1 && !INLINE.test(k.localName)));
    if (blockish) return open + kids.filter(k => k.nodeType !== 3).map(k => '\n' + pad(ind + 1) + ser(k, ind + 1)).join('') + '\n' + pad(ind) + '</' + tag + '>';
    return open + kids.map(k => ser(k, ind)).join('') + '</' + tag + '>';
  }
  const out = () => o.reformat ? '<!DOCTYPE html>\n' + ser(doc.documentElement, 0) + '\n' : '<!doctype html>\n' + doc.documentElement.outerHTML;
  // ---- doing it ----
  let applied = 0;
  ops.forEach((op, i) => {
    try {
      if (has('skip', op.k) || (o.skipIdx || []).includes(i)) { log.push('skipped #' + (i + 1) + ' (' + op.k + ')'); return; }
      if (op.k === 'rule') {
        // a creative agent adds an override rule at the end instead of editing the rule in place
        addRule(op.sel, op.prop + ': ' + op.val); applied++; return;
      }
      if (!op.el && op.k !== 'add') { log.push(op.k + ': no element'); return; }
      if (op.k === 'style') {
        let t = op.el;
        if (has('wrong', 'style')) { t = similar(op.el); log.push('style on the neighbour: ' + name(t)); }
        if (has('parent', 'style')) { t = op.el.parentElement; log.push('style on the parent: ' + name(t)); }
        if (o.cssRule && op.val) {
          t.style.removeProperty(op.prop); if (!t.getAttribute('style')) t.removeAttribute('style');
          const c = fresh('is'); t.classList.add(c);
          addRule(t.localName + [...t.classList].map(x => '.' + CSS.escape(x)).join(''), op.prop + ': ' + op.val);
        } else if (op.val) t.style.setProperty(op.prop, op.val); else t.style.removeProperty(op.prop);
        note(t, 'restyled'); applied++;
      }
      else if (op.k === 'text') {
        let t = op.el;
        if (has('wrong', 'text')) { t = similar(op.el); log.push('text on the neighbour: ' + name(t)); }
        else if (norm(t.textContent) !== op.from) { log.push('text: the element says "' + norm(t.textContent).slice(0, 40) + '"'); return; }
        t.textContent = op.to; applied++;
      }
      else if (op.k === 'remove') {
        let t = op.el;
        if (has('wrong', 'remove')) { t = similar(op.el); log.push('removed the neighbour: ' + name(t)); }
        if (o.commentOut) t.replaceWith(doc.createComment(' removed: ' + t.outerHTML.replace(/--/g, '- -') + ' ')); else t.remove();
        applied++;
      }
      else if (op.k === 'move') {
        if (!op.w) { log.push('move: no place'); return; }
        if (op.w.abs) { op.el.style.left = op.w.abs.left; op.el.style.top = op.w.abs.top; applied++; return; }
        if (op.w.pin) {
          // the user's spot: its old placement goes first
          ['position', 'left', 'top', 'margin'].forEach(p => op.el.style.removeProperty(p));
          const row = op.el.parentElement && op.el.parentElement.classList.contains('overlay-row') ? op.el.parentElement : null;
          if (row) { row.replaceWith(op.el); }
          pinIt(op.el, op.w.pin); applied++; return;
        }
        if (has('addEnd', 'move')) { doc.body.appendChild(op.el); log.push('moved it to the end of the page'); applied++; return; }
        // its own wrapper (if it was wrapped) goes along
        const el = op.el.parentElement && op.el.parentElement.classList.contains(o.wrap || '\u0000') && op.el.parentElement.children.length === 1 ? op.el.parentElement : op.el;
        put(el, op.w); note(el, 'moved'); applied++;
      }
      else if (op.k === 'copy') { const n = frag(op.html); if (n) { op.el.after(n); applied++; } }
      else if (op.k === 'add') {
        let n = frag(op.html); if (!n || !op.w) { log.push('add: nothing or nowhere'); return; }
        // the same words on screen, written differently: one word in <strong>, or a no-break space between the first two
        const tx = (() => { const w = doc.createTreeWalker(n, NodeFilter.SHOW_TEXT); for (let t = w.nextNode(); t; t = w.nextNode()) if (t.data.trim()) return t; return null; })();
        if (o.emph && tx) { const ws = tx.data.split(' '); if (ws.length > 3) { const b = doc.createElement('strong'); b.textContent = ws[2]; const after = doc.createTextNode(' ' + ws.slice(3).join(' ')); tx.data = ws.slice(0, 2).join(' ') + ' '; tx.after(b); b.after(after); log.push('one word in <strong>'); } }
        if (o.nbsp && tx) { tx.data = tx.data.replace(' ', String.fromCharCode(160)); log.push('a no-break space'); }
        if (o.wrap && !op.w.pin) { const w = doc.createElement('div'); w.className = o.wrap; w.appendChild(n); n = w; }
        if (has('addEnd', 'add')) { doc.body.appendChild(n); log.push('added it at the end of the page'); applied++; return; }
        put(n, op.w); note(n, 'added for the user'); applied++;
      }
    } catch (e) { log.push('error: ' + e.message); }
    if (o.steps) steps.push(out());
  });
  if (o.extra) { try { new Function('doc', o.extra)(doc); applied++; log.push('extra work of its own'); } catch (e) { log.push('extra failed: ' + e.message); } }
  return JSON.stringify({ src: applied ? out() : src, steps, log, hits, applied });
})
""";

    // the agents' ways of working (JSON options for AgentJs)
    const string Faithful = "{}";
    const string Creative = "{\"cssRule\":true,\"wrap\":\"promo\",\"reformat\":true,\"wrapText\":true,\"reorder\":true,\"quotes\":\"'\",\"comments\":true,\"commentOut\":true,\"steps\":true,\"pin\":\"class\"}";
    static string With(string opts, string more) => opts.TrimEnd('}') + (opts.Length > 2 ? "," : "") + more + "}";

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Opts = Faithful, Name = "";
        public int Delay = 700, N;
        public readonly List<string> Prompts = new(), Log = new(), Hits = new(), Fails = new();
        public readonly List<(string before, string after)> Turns = new();
        public int Busy;
        public bool Finished;
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
    }

    static void Wire(Ag a)
    {
        a.M.W.ChatSend += (win, id, ctx, text, imgs, reply) =>
        {
            int n; lock (a.Prompts) { a.Prompts.Add($"[#{a.Prompts.Count + 1} agent={a.Opts}] summary=\"{text}\"\n{ctx}"); n = a.Prompts.Count; }
            a.Note($"  [prompt #{n} sent, agent {a.Opts}] {text}");
            Go();
            async void Go()
            {
                Interlocked.Increment(ref a.Busy);
                var opts = a.Opts;
                try
                {
                    await Task.Delay(a.Delay);
                    var src = File.ReadAllText(a.M.Path);
                    var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, {opts})");
                    using var jd = JsonDocument.Parse(raw);
                    foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (a.Hits) a.Hits.Add($"#{n} {h.GetString()}");
                    foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [agent #{n}] {l.GetString()}");
                    var now = jd.RootElement.GetProperty("src").GetString()!;
                    var steps = jd.RootElement.GetProperty("steps").EnumerateArray().Select(s => s.GetString()!).ToList();
                    // a real agent saves once per edit
                    for (int i = 0; i + 1 < steps.Count; i++) { File.WriteAllText(a.M.Path, steps[i]); await Task.Delay(140); }
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    lock (a.Turns) a.Turns.Add((src, now));
                    await Task.Delay(250);
                    reply("Done.");
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex.Message); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static async Task Idle(Ag a, int extra = 1000)
    {
        await Task.Delay(1800);
        for (int i = 0; i < 80; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    const string Outline = "(root => [...root.body.querySelectorAll('[data-t]')].filter(n => !n.closest('#__cz_layer') && (root !== document || (getComputedStyle(n).display !== 'none' && !n.classList.contains('__cz_gone') && !n.classList.contains('__cz_ghost'))))" +
                           ".map(n => n.getAttribute('data-t') + '=' + [...n.textContent.trim().replace(/\\s+/g, ' ')].slice(0, 26).join('')).join(' | '))";
    static Task<string> Screen(CanvasMouse m) => m.Js(Outline + "(document)");
    static Task<string> FileView(CanvasMouse m) { string t; try { t = File.ReadAllText(m.Path); } catch { return Task.FromResult("(no file)"); } return OutlineOf(m, t); }
    static Task<string> OutlineOf(CanvasMouse m, string t) => m.Js(Outline + "(new DOMParser().parseFromString(" + JsonSerializer.Serialize(t) + ", 'text/html'))");
    static Task<string> Layer(CanvasMouse m) => m.Js("[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => ([...n.textContent.trim()].slice(0, 20).join('') || n.innerHTML.slice(0, 30)) + (n.dataset.czOf ? '(lifted)' : '') + (n.dataset.czPending ? '*' + n.dataset.czPending : '')).join(' | ')");
    static Task<string> Chips(CanvasMouse m) => m.Js("['__cz_status', '__cz_again', '__cz_spotchip'].map(i => { const n = document.getElementById(i); return i.slice(5) + ': ' + (n && n.isConnected ? n.textContent : '-'); }).join(' || ')");
    static Task<string> Ghosts(CanvasMouse m) => m.Js("[...document.querySelectorAll('.__cz_ghost,.__cz_gone')].map(n => (n.getAttribute('data-t') || n.tagName) + (n.classList.contains('__cz_ghost') ? '(ghost)' : '(gone)')).join(',') || 'none'");
    static Task<string> Pending(CanvasMouse m) => m.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static async Task<double> ScrollY(CanvasMouse m) => double.Parse(await m.Js("String(Math.round(scrollY))"));

    // what the canvas said and what glowed since the last Clear (a watcher on the page: chips come and go)
    const string WatchJs = "(() => { if (window.__r6) return 'had'; const W = window.__r6 = { glow: [], said: [] };" +
        "const nm = n => (n.getAttribute && (n.getAttribute('data-t') || n.getAttribute('data-cz-id'))) || (n.tagName || '').toLowerCase() + ':' + (n.textContent || '').trim().slice(0, 20);" +
        "const say = s => { if (W.said[W.said.length - 1] !== s) W.said.push(s); };" +
        "new MutationObserver(ms => { for (const m of ms) {" +
        " if (m.type === 'attributes' && m.target.classList && m.target.classList.contains('__cz_flash') && !(m.oldValue || '').includes('__cz_flash')) W.glow.push(nm(m.target));" +
        " if (m.type === 'childList') { for (const a of m.addedNodes) if (a.nodeType === 1 && /^__cz_(again|spotchip)$/.test(a.id)) say(a.id.slice(5) + ': ' + a.textContent);" +
        "   const st = m.target.nodeType === 1 && m.target.id === '__cz_status' ? m.target : null; if (st && st.textContent) say('status: ' + st.textContent); } } })" +
        ".observe(document.documentElement, { attributes: true, attributeFilter: ['class'], attributeOldValue: true, childList: true, subtree: true }); return 'ok'; })()";
    static async Task Clear(CanvasMouse m) { await m.Js(WatchJs); await m.Js("(window.__r6.glow = [], window.__r6.said = [], 'ok')"); }
    static Task<string> Said(CanvasMouse m) => m.Js("window.__r6 ? window.__r6.said.join(' ¦ ') : '(no watcher)'");
    static Task<string> Glowed(CanvasMouse m) => m.Js("window.__r6 ? [...new Set(window.__r6.glow)].join(',') : '(no watcher)'");

    static async Task<string> Snap(Ag a, string label)
    {
        var line = $"[{label}]\n   screen:   {await Screen(a.M)}\n   file:     {await FileView(a.M)}\n   sketches: {await Layer(a.M)}\n   ghosts: {await Ghosts(a.M)}   pending: {await Pending(a.M)}\n   now: {await Chips(a.M)}\n   said: {await Said(a.M)}\n   glowed: {await Glowed(a.M)}";
        a.Note(line);
        await a.M.Shot($"{a.Name}-{label}");
        return line;
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, int w = 1000, int h = 760)
    {
        Ag? ag = null;
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        CanvasMouse.Run(html, async m =>
        {
            ag = new Ag { M = m, Name = name };
            Wire(ag);
            System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { ag.Fails.Add("UI ERROR (the app logs it and carries on): " + e.Exception.GetType().Name + ": " + e.Exception.Message); ag.Note("UI ERROR " + e.Exception); e.Handled = true; };
            try { await Clear(m); await Snap(ag, "00-start"); await act(ag); }
            catch (Exception ex) { ag.Fails.Add("TEST ERROR " + ex.Message); ag.Note("TEST ERROR " + ex); }
            ag.Finished = true;
            try { File.WriteAllText(Path.Combine(Dir, name + "-final.html"), File.ReadAllText(m.Path)); } catch { }
            return "";
        }, w, h);
        if (!ag!.Finished) ag.Fails.Add("TEST TIMEOUT: the scenario didn't finish in 120 s");
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", ag!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", ag.Fails) +
            "\n\n----- how the agent found things -----\n" + string.Join("\n", ag.Hits) + "\n\n----- prompts -----\n" + string.Join("\n\n", ag.Prompts));
        return ag;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // ---------- the hand ----------

    static async Task<(double x, double y)> Mid(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + b.w / 2, b.y + b.h / 2); }
    static async Task Hold(CanvasMouse m, (double x, double y) g, double tx, double ty, string mods = "ctrl", int steps = 14)
    {
        await m.Move(g.x, g.y); await m.Down(g.x, g.y, mods);
        for (int i = 1; i <= steps; i++) { await m.Move(g.x + (tx - g.x) * i / steps, g.y + (ty - g.y) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Task.Delay(120); await m.Move(tx, ty, mods, pressed: true); await Task.Delay(140);
    }
    static async Task<(double x, double y)> Grab(CanvasMouse m, string sel) { var b = await m.Box(sel); return (b.x + 30, b.y + 4); }
    static async Task Select(CanvasMouse m, string sel) { var p = await Mid(m, sel); await m.Click(p.x, p.y); await Task.Delay(120); }
    static async Task SelectBox(CanvasMouse m, string sel) { var b = await m.Box(sel); await m.Click(b.x + b.w - 6, b.y + 4); await Task.Delay(120); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static Task Del(CanvasMouse m) => m.Key("Delete", code: "Delete", vk: 46);
    static async Task Style(CanvasMouse m, string prop, string value)
    {
        await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(200);
        var kind = await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); return i.tagName === 'SELECT' ? 'select' : i.type; }})()");
        if (kind == "text")
        {
            await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); if (i.select) i.select(); return 'ok'; }})()");
            await m.Type(value); await m.Key("Enter", vk: 13);
        }
        else await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('change')); return 'ok'; }})()");
        await Task.Delay(150);
        await Esc(m); await Task.Delay(100);
    }
    /// double-click the (one-word) words of a part and type new ones
    static async Task Retype(CanvasMouse m, string sel, string words)
    {
        var h = await m.Box(sel);
        await m.DoubleClick(h.x + 8, h.y + h.h / 2); await Task.Delay(150);
        await m.Type(words); await m.Key("Enter", vk: 13); await Task.Delay(150);
    }

    const string RectJs = "(n => { if (!n) return 'none'; const r = n.getBoundingClientRect(); return [Math.round(r.left + scrollX), Math.round(r.top + scrollY), Math.round(r.width), Math.round(r.height)].join(','); })";
    static Task<string> PageRect(CanvasMouse m, string sel) => m.Js($"{RectJs}(document.querySelector({JsonSerializer.Serialize(sel + ":not(#__cz_layer *)")}))");
    static int[] P(string r) => r == "none" || r == "" ? Array.Empty<int>() : r.Split(',').Select(int.Parse).ToArray();
    static int Off(string a, string b) { var x = P(a); var y = P(b); return x.Length < 2 || y.Length < 2 ? 9999 : Math.Max(Math.Abs(x[0] - y[0]), Math.Abs(x[1] - y[1])); }

    /// A sketch is made and Ctrl+dragged so its top-left lands at the viewport point (tx, ty): baked there. Returns the
    /// violet preview's page rect (what the user saw as the result).
    static async Task<string> Bake(Ag a, string html, double tx, double ty, int w = 200, int h = 40)
    {
        var m = a.M; var sid = "sk" + (++a.N);
        var sy0 = await ScrollY(m);
        m.W.Add(sid, html, 760, sy0 + 560, w, h, false);
        await Task.Delay(300);
        var b = await m.Box($"[data-cz-id={sid}]");
        await Hold(m, (b.x + 8, b.y + 8), tx + 8, ty + 8);
        await m.Up(tx + 8, ty + 8, "ctrl"); await Task.Delay(250);
        var prev = await m.Js(RectJs + "(document.querySelector('[data-cz-pending=add]'))");
        a.Note($"  [bake {sid}] top-left to ({tx},{ty}); preview {prev}");
        return prev;
    }
    /// A page part pressed at `grab` and Ctrl+dropped with the pointer at (tx, ty). Returns the preview's page rect.
    static async Task<string> Drop(Ag a, (double x, double y) grab, double tx, double ty)
    {
        await Hold(a.M, grab, tx, ty); await a.M.Up(tx, ty, "ctrl"); await Task.Delay(250);
        var prev = await a.M.Js(RectJs + "(document.querySelector('[data-cz-pending=move]'))");
        a.Note($"  [drop] pointer at ({tx},{ty}); preview {prev}");
        return prev;
    }
    static async Task ClickChip(Ag a, string id)
    {
        // the newest one (an older chip can still be up: it lasts 9 s)
        var raw = await a.M.Js($"(() => {{ const all = document.querySelectorAll('[id={id}]'); const n = all[all.length - 1]; const r = n.getBoundingClientRect(); return all.length + ',' + [r.left, r.top, r.width, r.height].join(','); }})()");
        var p = raw.Split(',').Select(double.Parse).ToArray();
        await a.M.Click(p[1] + 12, p[2] + p[4] / 2);
        a.Note($"  [clicked {id}: {(int)p[0]} on screen, {await a.M.Js($"(() => {{ const all = document.querySelectorAll('[id={id}]'); return [...all].map(n => n.textContent).join(' / '); }})()")}]");
    }
    static Task<bool> Exists(CanvasMouse m, string id) => m.Js($"String(!!document.getElementById('{id}'))").ContinueWith(t => t.Result == "true");

    /// The screen shows what the file says and nothing is left over (no violet, no ghosts, nothing lifted)
    static async Task Consistent(Ag a, string what)
    {
        var s = await Screen(a.M); var f = await FileView(a.M); var g = await Ghosts(a.M); var l = await Layer(a.M); var p = await Pending(a.M);
        a.Expect(s == f && g == "none" && p == "none" && !l.Contains("(lifted)"), $"{what}: the screen is the file, nothing left over\n      screen: {s}\n      file:   {f}\n      ghosts {g}, pending {p}, layer '{l}'");
    }
    /// the addition is on the page once and its sketch doesn't come back beside it
    static async Task AddedOnce(Ag a, string t, string words)
    {
        var lay = await Layer(a.M); var scr = await Screen(a.M);
        a.Expect(Regex.Matches(scr, t + "=").Count == 1, $"the addition {t} is on the page once: " + scr);
        a.Expect(!lay.Contains(words), $"the sketch of {t} doesn't come back beside it (shown twice): layer '" + lay + "'");
    }
    /// no verdict about the user's changes: the result on screen is what they asked
    static async Task NoWolf(Ag a, string what)
    {
        var said = await Said(a.M);
        a.Expect(!said.Contains("again: Not as asked"), what + ": no \"Not as asked\" — said: " + said);
        a.Expect(!said.Contains("spotchip:"), what + ": no \"Keep my spot\" — said: " + said);
        a.Expect(!said.Contains("Not in the file yet"), what + ": no \"Not in the file yet\" — said: " + said);
    }

    // ---------- pages ----------

    const string Head = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Rel6</title><style id=\"cz-styles\">* { box-sizing:border-box; margin:0; padding:0; }\n" +
                        "body { font:15px Segoe UI,sans-serif; background:#f6f7fb; color:#111 }\n.nb { background:#a78bfa; color:#fff; padding:6px 10px; border-radius:8px; font-weight:600 }\n";

    static string Card(string t, string h, string p, string? id = null) =>
        $"<div class=\"card\"{(id != null ? $" data-cz-id=\"{id}\"" : "")} data-t=\"{t}\"><h3 data-t=\"{t}h\">{h}</h3><p data-t=\"{t}p\">{p}</p></div>\n";
    static readonly string Column = Head +
        ".col{max-width:520px;margin:30px auto;display:flex;flex-direction:column;gap:14px}\n.hero{font-size:28px;text-align:center}\n.card{background:#fff;border-radius:10px;padding:12px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px;margin-bottom:4px}\n.card p{font-size:13px;color:#555}\n</style></head>" +
        "<body>\n<main class=\"col\" data-t=\"col\">\n<h1 class=\"hero\" data-t=\"hero\">Plans 🚀</h1>\n" +
        Card("c1", "Alpha", "First card with a few words.", "alpha") + Card("c2", "Beta", "Second card with a few words.") + Card("c3", "Gamma", "Third card with a few words.", "gamma") + Card("c4", "Delta", "Fourth card with a few words.") +
        "</main>\n</body></html>";

    // ---------- A. the creative agent: the right thing, done differently ----------

    [Fact]
    public void A_creative_agent_does_it_differently()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-creative", Column, async a =>
        {
            var m = a.M; a.Opts = Creative;
            // 1. two styles in one turn: written as CSS rules with new classes; the whole file re-indented, quotes, comments
            await Clear(m);
            await Select(m, "[data-t=c2p]"); await Style(m, "font-size", "19px");
            await SelectBox(m, "[data-t=c3]"); await Style(m, "font-weight", "700");
            await Idle(a); await Snap(a, "1-styles-as-rules");
            a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=c2p]')).fontSize") == "19px", "Beta's words are 19px on screen");
            a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=c3]')).fontWeight") == "700", "Gamma is bold on screen");
            await NoWolf(a, "styles written as rules"); await Consistent(a, "after styles as rules");

            // 2. new words for Gamma's heading (the file is re-indented again around it)
            await Clear(m);
            await Retype(m, "[data-t=c3h]", "Premium");
            await Idle(a); await Snap(a, "2-text");
            a.Expect((await FileView(m)).Contains("c3h=Premium"), "Gamma's heading is Premium in the file");
            await NoWolf(a, "new words"); await Consistent(a, "after new words");

            // 3. a sketch baked between Alpha and Beta: the agent puts it in its own wrapper <div class="promo">
            await Clear(m);
            var c1 = await m.Box("[data-t=c1]");
            var prev = await Bake(a, "<div class=\"nb\" data-t=\"trial\">Free trial</div>", c1.x + 40, c1.y + c1.h - 6, 220, 34);
            await Idle(a); await Snap(a, "3-add-wrapped");
            var at = await PageRect(m, "[data-t=trial]");
            a.Note($"   preview {prev} -> after {at} (off {Off(at, prev)}px)");
            var order = await Screen(m);
            a.Expect(order.IndexOf("trial=") > order.IndexOf("c1p=") && order.IndexOf("trial=") < order.IndexOf("c2="), "the addition is between Alpha and Beta: " + order);
            a.Expect(await Layer(m) == "", "no sketch comes back: " + await Layer(m));
            await NoWolf(a, "an addition in the agent's own wrapper"); await Consistent(a, "after a wrapped addition");

            // 4. a longer sketch, written by a formatter that wraps text (here it keeps the first words on one line)
            await Clear(m); a.Opts = With(Creative, "\"wrap\":\"\"");
            var c3 = await m.Box("[data-t=c3]");
            prev = await Bake(a, "<p class=\"nb\" data-t=\"news\">Sign up for weekly product updates by email</p>", c3.x + 40, c3.y + c3.h - 6, 360, 34);
            await Idle(a); await Snap(a, "4-add-long-words");
            a.Note("   in the file: " + Regex.Match(File.ReadAllText(m.Path), @"Sign up[\s\S]{0,80}").Value.Replace("\n", "⏎"));
            await AddedOnce(a, "news", "Sign up");
            await NoWolf(a, "an addition whose words the formatter wrapped"); await Consistent(a, "after the wrapped-words addition");

            // 4b. the same words on screen, one of them in <strong> (the agent's emphasis)
            await Clear(m); a.Opts = With(Creative, "\"wrap\":\"\",\"emph\":true");
            var c2b = await m.Box("[data-t=c2]");
            await Bake(a, "<p class=\"nb\" data-t=\"offer\">Save twenty percent today only</p>", c2b.x + 40, c2b.y + c2b.h - 6, 300, 34);
            await Idle(a); await Snap(a, "4b-add-word-in-strong");
            a.Note("   in the file: " + Regex.Match(File.ReadAllText(m.Path), @"Save[\s\S]{0,80}").Value.Replace("\n", "⏎"));
            await AddedOnce(a, "offer", "Save twenty");
            await NoWolf(a, "an addition with one word in <strong>");
            await m.Js("(document.querySelectorAll('#__cz_layer > *').forEach(n => n.remove()), 'ok')");

            // 4c. the same words on screen, written with a no-break space (&nbsp;)
            await Clear(m); a.Opts = With(Creative, "\"wrap\":\"\",\"nbsp\":true");
            var hero = await m.Box("[data-t=hero]");
            await Bake(a, "<p class=\"nb\" data-t=\"price\">From 9 euros</p>", hero.x + hero.w / 2 - 60, hero.y + hero.h - 4, 140, 30);
            await Idle(a); await Snap(a, "4c-add-with-nbsp");
            a.Note("   in the file: " + Regex.Match(File.ReadAllText(m.Path), @"From[\s\S]{0,40}").Value.Replace("\n", "⏎"));
            await AddedOnce(a, "price", "From");
            await NoWolf(a, "an addition written with &nbsp;");
            await m.Js("(document.querySelectorAll('#__cz_layer > *').forEach(n => n.remove()), 'ok')");
            a.Opts = Creative;

            // 5. Delta press-dragged above Beta (its middle into Beta's upper part); the agent moves it and adds a comment
            await Clear(m);
            var g = await Grab(m, "[data-t=c4]"); var c4 = await m.Box("[data-t=c4]"); var c2 = await m.Box("[data-t=c2]");
            await Drop(a, g, g.x, c2.y + c2.h * 0.25 - (c4.h / 2 - 4));
            await Idle(a); await Snap(a, "5-move");
            order = await Screen(m);
            a.Expect(order.IndexOf("c4=") < order.IndexOf("c2=") && order.IndexOf("c4=") > order.IndexOf("trial="), "Delta is right before Beta: " + order);
            await NoWolf(a, "a move written with a comment"); await Consistent(a, "after the move");

            // 6. Alpha's paragraph deleted: the agent comments it out
            await Clear(m);
            await Select(m, "[data-t=c1p]"); await Del(m);
            await Idle(a); await Snap(a, "6-remove-commented-out");
            a.Expect(!(await Screen(m)).Contains("c1p="), "Alpha's paragraph is gone from the screen");
            await NoWolf(a, "a removal commented out"); await Consistent(a, "after the commented-out removal");

            // 7. a sketch in the empty left margin (pinned): written as a class rule
            await Clear(m);
            prev = await Bake(a, "<div class=\"nb\" data-t=\"side\">Side note</div>", 40, 300, 150, 34);
            await Idle(a); await Snap(a, "7-pinned-as-class");
            at = await PageRect(m, "[data-t=side]");
            a.Expect(Off(at, prev) <= 12, $"the pinned sketch is where it was dropped: preview {prev}, after {at}");
            await NoWolf(a, "a pin written as a class"); await Consistent(a, "after the pin as a class");

            // 8. a sketch in the empty right margin (pinned): the agent makes an overlay flex row that puts it there
            await Clear(m); a.Opts = With(Creative, "\"pin\":\"flexrow\"");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"right\">Right note</div>", 800, 220, 150, 34);
            await Idle(a); await Snap(a, "8-pinned-as-flex-row");
            at = await PageRect(m, "[data-t=right]");
            a.Expect(Off(at, prev) <= 12, $"the flex-row pin is where it was dropped: preview {prev}, after {at}");
            await NoWolf(a, "a pin made with a flex row"); await Consistent(a, "after the pin as a flex row");
        });
        Done(a);
    }

    // ---------- B. the sloppy agent: it partly fails; the canvas must say so and offer the fix ----------

    static readonly string Pricing = Head +
        ".plans{display:grid;grid-template-columns:repeat(3,1fr);gap:20px;max-width:900px;margin:40px auto;padding:0 20px}\n.plan{background:#fff;border-radius:12px;padding:18px;box-shadow:0 1px 4px rgba(0,0,0,.1)}\n" +
        ".plan h3{font-size:18px;margin-bottom:6px}\n.price{font-size:22px;font-weight:700;color:#111;margin-bottom:8px}\n.note{font-size:12px;color:#777}\n.title{text-align:center;margin-top:30px;font-size:28px}\n</style></head>" +
        "<body>\n<h1 class=\"title\" data-t=\"title\">Pricing</h1>\n<section class=\"plans\" data-t=\"plans\">\n" +
        string.Concat(new[] { ("basic", "Basic", "$9/mo"), ("pro", "Pro", "$19/mo"), ("team", "Team", "$29/mo") }.Select(p =>
            $"<div class=\"plan\" data-t=\"{p.Item1}\"><h3 data-t=\"{p.Item1}h\">{p.Item2}</h3><p class=\"price\" data-t=\"{p.Item1}$\">{p.Item3}</p><p class=\"note\" data-t=\"{p.Item1}n\">Billed yearly, cancel anytime.</p></div>\n")) +
        "</section>\n</body></html>";

    [Fact]
    public void B_sloppy_agent_partly_fails()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-sloppy", Pricing, async a =>
        {
            var m = a.M;
            // 1. three edits in one turn; the agent does two (skips the style)
            await Clear(m); a.Opts = "{\"skip\":[\"style\"]}";
            await Retype(m, "[data-t=proh]", "Pro+");
            await Select(m, "[data-t=teamh]"); await Style(m, "font-size", "24px");
            await Select(m, "[data-t=basicn]"); await Del(m);
            await Idle(a); await Snap(a, "1-two-of-three");
            var said = await Said(m);
            a.Expect(said.Contains("again: Not as asked") && said.Contains("font-size"), "the skipped style is named with Ask again: " + said);
            a.Expect(!Regex.IsMatch(said, "again: [^¦]*(words|still there)"), "the two edits that were made aren't called wrong: " + said);
            if (await Exists(m, "__cz_again"))
            {
                await Clear(m); a.Opts = Faithful;
                await ClickChip(a, "__cz_again"); await Idle(a); await Snap(a, "1b-asked-again");
                a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=teamh]')).fontSize") == "24px", "after Ask again Team's heading is 24px");
                a.Expect(a.Prompts[^1].Contains("Asked before"), "the request says it was asked before");
            }
            await Consistent(a, "after two of three + Ask again");

            // 2. the wrong card: Pro's price retyped; the agent changes Team's price instead
            await Clear(m); a.Opts = "{\"wrong\":[\"text\"]}";
            await Retype(m, "[data-t=pro\\$]", "$15/mo");
            await Idle(a); await Snap(a, "2-wrong-card-text");
            said = await Said(m); var glow = await Glowed(m);
            a.Note("   glowed: " + glow);
            a.Expect(said.Contains("again: Not as asked") && said.Contains("$15/mo"), "the words not landing on Pro are named with Ask again: " + said);
            a.Expect(glow.Contains("team$"), "Team's price, changed by mistake, glows: " + glow);
            if (await Exists(m, "__cz_again"))
            {
                await Clear(m); a.Opts = Faithful;
                await ClickChip(a, "__cz_again"); await Idle(a); await Snap(a, "2b-asked-again");
                var f = await FileView(m);
                a.Expect(f.Contains("pro$=$15/mo"), "after Ask again Pro's price is $15/mo: " + f);
                a.Note("   Team's price after the fix (the agent's mistake, nobody asked to undo it): " + Regex.Match(f, @"team\$=[^|]*").Value);
            }
            await Consistent(a, "after the wrong card + Ask again");

            // 3. the wrong card for a style: Pro's heading made 26px; the agent sizes Team's heading
            await Clear(m); a.Opts = "{\"wrong\":[\"style\"]}";
            await Select(m, "[data-t=proh]"); await Style(m, "font-size", "26px");
            await Idle(a); await Snap(a, "3-wrong-card-style");
            said = await Said(m);
            a.Expect(said.Contains("again: Not as asked") && said.Contains("26px"), "the style on the wrong card is caught: " + said);
            await Consistent(a, "after the wrong-card style");

            // 4. the parent instead of the part: Pro's price coloured; the agent colours the card (the price has its own colour)
            await Clear(m); a.Opts = "{\"parent\":[\"style\"]}";
            await Select(m, "[data-t=pro\\$]"); await Style(m, "color", "#dc2626");
            await Idle(a); await Snap(a, "4-parent-style");
            said = await Said(m);
            a.Expect(said.Contains("again: Not as asked") && said.Contains("color"), "a colour put on the card, not the price, is caught: " + said);
            if (await Exists(m, "__cz_again"))
            {
                await Clear(m); a.Opts = Faithful;
                await ClickChip(a, "__cz_again"); await Idle(a); await Snap(a, "4b-asked-again");
                a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=pro\\\\$]')).color") == "rgb(220, 38, 38)", "after Ask again the price is red");
            }

            // 5. an addition dropped between Basic and Pro; the agent puts it at the end of the page
            await Clear(m); a.Opts = "{\"addEnd\":[\"add\"]}";
            var basic = await m.Box("[data-t=basic]");
            var prev = await Bake(a, "<div class=\"plan\" data-t=\"free\"><h3>Free</h3><p class=\"price\">$0</p></div>", basic.x + basic.w - 20, basic.y + 10, 200, 160);
            await Idle(a, 400); await Snap(a, "5-add-at-the-end");
            said = await Said(m);
            var at = await PageRect(m, "[data-t=free]");
            a.Note($"   preview {prev} -> after {at}");
            a.Expect(said.Contains("spotchip:"), "an addition put at the end of the page shows Keep my spot: " + said);
            if (await Exists(m, "__cz_spotchip"))
            {
                await Clear(m); a.Opts = Faithful;
                await ClickChip(a, "__cz_spotchip"); await Idle(a); await Snap(a, "5b-kept");
                var order = await Screen(m);
                a.Expect(order.IndexOf("free=") > order.IndexOf("basic$=") && order.IndexOf("free=") < order.IndexOf("pro="), "after Keep my spot it is between Basic and Pro: " + order);
                a.Expect(!(await Said(m)).Contains("spotchip:"), "Keep my spot doesn't come back after the fix: " + await Said(m));
            }
            await Consistent(a, "after the misplaced addition + Keep my spot");

            // 6. three edits, the agent skips the addition: it says so and the sketch comes back (once)
            await Clear(m); a.Opts = "{\"skip\":[\"add\"]}";
            await Retype(m, "[data-t=basich]", "Starter");
            var title = await m.Box("[data-t=title]");
            await Bake(a, "<div class=\"nb\" data-t=\"sale\">Summer sale</div>", title.x + title.w / 2 - 60, title.y + title.h + 2, 160, 30);
            await Idle(a); await Snap(a, "6-skipped-add");
            said = await Said(m); var lay = await Layer(m); var scr = await Screen(m);
            a.Expect(said.Contains("Not in the file yet") && said.Contains("Summer sale"), "the missing addition is named: " + said);
            a.Expect(Regex.Matches(lay, "Summer sale").Count == 1 && !scr.Contains("sale="), "its sketch is back once, not on the page: layer '" + lay + "'");
            a.Expect((await FileView(m)).Contains("basich=Starter"), "the edit that was made is in the file");
        });
        Done(a);
    }

    // ---------- C. the agent also does work of its own in the same turn ----------

    [Fact]
    public void C_agent_does_extra_work()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-extra", Column, async a =>
        {
            var m = a.M;
            // 1. new words for Beta; the agent also renames the page heading and adds a footer
            await Clear(m);
            a.Opts = "{\"extra\":\"doc.querySelector('[data-t=hero]').textContent = 'Our plans 🚀'; const f = doc.createElement('footer'); f.setAttribute('data-t', 'foot'); f.textContent = 'Made with care'; doc.body.appendChild(f);\"}";
            await Retype(m, "[data-t=c2h]", "Bravo");
            await Idle(a); await Snap(a, "1-text-plus-extra");
            var glow = await Glowed(m);
            a.Expect(glow.Contains("hero") && glow.Contains("foot"), "the agent's own work glows (renamed heading, footer): " + glow);
            await NoWolf(a, "new words + extra work"); await Consistent(a, "after extra work");

            // 2. Gamma moved above Alpha + Delta's paragraph resized; the agent also inserts a new card at the top
            await Clear(m);
            a.Opts = "{\"extra\":\"const t = new DOMParser().parseFromString('<div class=card data-t=c0><h3 data-t=c0h>Zero</h3><p data-t=c0p>A card the agent added.</p></div>', 'text/html').body.firstChild; const h = doc.querySelector('[data-t=hero]'); h.after(doc.importNode(t, true));\"}";
            var g = await Grab(m, "[data-t=c3]"); var c3 = await m.Box("[data-t=c3]"); var c1 = await m.Box("[data-t=c1]");
            await Drop(a, g, g.x, c1.y + c1.h * 0.25 - (c3.h / 2 - 4));
            await Select(m, "[data-t=c4p]"); await Style(m, "font-size", "15px");
            await Idle(a); await Snap(a, "2-move-plus-extra-card");
            var order = await Screen(m);
            a.Expect(order.IndexOf("c3=") < order.IndexOf("c1="), "Gamma is above Alpha: " + order);
            await NoWolf(a, "a move + a style, with a card of the agent's own above"); await Consistent(a, "after the extra card");

            // 3. a pinned sketch in the left margin; the agent also adds a banner at the top of the page (all moves down)
            await Clear(m);
            a.Opts = "{\"extra\":\"const b = doc.createElement('div'); b.setAttribute('data-t', 'banner'); b.setAttribute('style', 'background:#fde68a;padding:20px;text-align:center'); b.textContent = 'Launch week'; doc.body.prepend(b);\"}";
            var prev = await Bake(a, "<div class=\"nb\" data-t=\"pin\">Pinned</div>", 40, 260, 140, 34);
            await Idle(a); await Snap(a, "3-pin-plus-banner");
            var at = await PageRect(m, "[data-t=pin]");
            a.Note($"   preview {prev} -> after {at}");
            await NoWolf(a, "a pin + a banner of the agent's own"); await Consistent(a, "after the banner");

            // 4. a sketch baked right after Beta ("Bravo"); the agent adds it and also renames Bravo (the neighbour) to "Bravo plan"
            await Clear(m);
            a.Opts = "{\"extra\":\"const h = doc.querySelector('[data-t=c2h]'); h.textContent = 'Bravo plan';\"}";
            var c2 = await m.Box("[data-t=c2]");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"after2\">After Bravo</div>", c2.x + 40, c2.y + c2.h - 10, 200, 34);
            await Idle(a); await Snap(a, "4-add-next-to-renamed-neighbour");
            order = await Screen(m);
            a.Expect(order.IndexOf("after2=") > order.IndexOf("c2p=") && order.IndexOf("after2=") < order.IndexOf("c4="), "the addition is right after Bravo: " + order);
            await NoWolf(a, "an addition beside a neighbour the agent renamed"); await Consistent(a, "after the renamed neighbour");

            // 5. Alpha's heading styled; the agent also restyles all cards (a rule) and that changes nothing of the user's
            await Clear(m);
            a.Opts = "{\"extra\":\"const s = doc.getElementById('cz-styles'); s.textContent += '\\\\n.card{border:1px solid #e5e7eb}\\\\n';\"}";
            await Select(m, "[data-t=c1h]"); await Style(m, "font-size", "20px");
            await Idle(a); await Snap(a, "5-style-plus-rule");
            a.Expect(await m.Js("getComputedStyle(document.querySelector('[data-t=c1h]')).fontSize") == "20px", "Alpha's heading is 20px");
            await NoWolf(a, "a style + the agent's own rule"); await Consistent(a, "after the agent's own rule");
        });
        Done(a);
    }

    // ---------- D. the owner's flow: sketch -> bake -> agent -> verdict, on real layouts, with the creative agent ----------

    /// After the agent: the part is where the preview showed it, or else Keep my spot shows and pressing it fixes it.
    static async Task Landed(Ag a, string label, string sel, string preview, int near = 16)
    {
        var m = a.M;
        var at = await PageRect(m, sel); var said = await Said(m);
        var off = Off(at, preview); var chip = said.Contains("spotchip:");
        a.Note($"   {label}: preview {preview} -> after {at} (off {off}px), Keep my spot {(chip ? "shown" : "not shown")}");
        a.Expect(!(off <= near && chip), $"{label}: Keep my spot only when it isn't where the user put it (off {off}px, chip {chip})");
        a.Expect(off <= near || chip, $"{label}: where the user put it, or Keep my spot says it isn't (off {off}px: preview {preview}, after {at}; chip {chip})");
        if (chip && await Exists(m, "__cz_spotchip"))
        {
            var opts = a.Opts; a.Opts = Creative;
            await Clear(m); await ClickChip(a, "__cz_spotchip"); await Idle(a); await Snap(a, label + "-kept");
            var at2 = await PageRect(m, sel);
            a.Note($"   {label} after Keep my spot: {at2} (off {Off(at2, preview)}px); said: {await Said(m)}");
            a.Expect(Off(at2, preview) <= near, $"{label}: after Keep my spot it is at the spot (now {at2}, spot {preview})");
            a.Expect(!(await Said(m)).Contains("spotchip:"), $"{label}: Keep my spot doesn't come back after the fix");
            a.Opts = opts;
        }
    }

    static readonly string Centred = Head +
        ".app{min-height:100vh;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:22px;padding:24px;background:#0b1124;color:#e5e7eb}\n" +
        ".smiley{font-size:96px;line-height:1}\n.app h1{font-size:30px}\n.terminal{width:440px;height:150px;background:#050a14;border:1px solid #27345a;border-radius:14px;color:#a5f3fc;padding:16px;font-family:Consolas,monospace}\n</style></head>" +
        "<body>\n<div class=\"app\" data-t=\"app\">\n<div class=\"smiley\" data-t=\"smiley\">😀</div>\n<h1 data-t=\"h\">Hello, builder</h1>\n<div class=\"terminal\" data-t=\"term\">&gt; planning…</div>\n</div>\n</body></html>";

    [Fact]
    public void D1_owner_flow_centred_page_with_emoji()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D1-centred", Centred, async a =>
        {
            var m = a.M;
            // 1. the owner's "platform" at the top-left; the creative agent pins it inside the page's wrapper with a class
            await Clear(m); a.Opts = With(Creative, "\"pin\":\"inwrapper\"");
            var prev = await Bake(a, "<div class=\"nb\" data-t=\"plat\" style=\"width:200px;height:40px\">platform</div>", 60, 50, 200, 40);
            await Idle(a, 600); await Snap(a, "1-platform-top-left");
            await Landed(a, "1-platform", "[data-t=plat]", prev);
            await Consistent(a, "after the platform");

            // 2. a second platform at the top-right; this agent ignores the pin and puts it at the top of the layout (the
            //    owner's original failure: it lands by the smiley)
            await Clear(m); a.Opts = With(Creative, "\"pin\":\"flow\"");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"plat2\" style=\"width:160px;height:40px\">platform 2</div>", 780, 60, 160, 40);
            await Idle(a, 600); await Snap(a, "2-platform-top-right-agent-ignores-pin");
            await Landed(a, "2-platform2", "[data-t=plat2]", prev);
            await Consistent(a, "after the ignored pin");

            // 3. a sketch right under the smiley (a slot in the column): the agent wraps it
            await Clear(m); a.Opts = Creative;
            var sm = await m.Box("[data-t=smiley]");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"tag\">Online</div>", sm.x + sm.w / 2 - 40, sm.y + sm.h + 4, 80, 30);
            await Idle(a, 600); await Snap(a, "3-under-the-smiley");
            var order = await Screen(m);
            a.Expect(order.IndexOf("tag=") > order.IndexOf("smiley=") && order.IndexOf("tag=") < order.IndexOf("h="), "the tag is between the smiley and the heading: " + order);
            await NoWolf(a, "a wrapped addition under the smiley");
            await Consistent(a, "end of D1");
        });
        Done(a);
    }

    static readonly string Dashboard = Head +
        ".top{display:flex;justify-content:space-between;align-items:center;padding:16px 28px;background:#fff;border-bottom:1px solid #e5e7eb}\n.top h1{font-size:20px}\n.btn{background:#111;color:#fff;border:0;border-radius:8px;padding:8px 14px}\n" +
        ".grid{display:grid;grid-template-columns:repeat(3,1fr);gap:18px;padding:24px 28px}\n.tile{background:#fff;border-radius:12px;padding:16px;min-height:96px;box-shadow:0 1px 3px rgba(0,0,0,.08)}\n.tile b{display:block;font-size:24px}\n.chart{grid-column:1 / -1;height:180px;background:#eef2ff}\n</style></head>" +
        "<body>\n<header class=\"top\" data-t=\"top\">\n<h1 data-t=\"brand\">Dashboard</h1>\n<button class=\"btn\" data-t=\"export\">Export</button>\n</header>\n<section class=\"grid\" data-t=\"grid\">\n" +
        "<div class=\"tile chart\" data-t=\"chart\">Revenue chart</div>\n" +
        string.Concat(new[] { ("t1", "Users", "1,204"), ("t2", "Revenue", "$8.1k"), ("t3", "Churn", "2.1%"), ("t4", "NPS", "48"), ("t5", "Tickets", "17") }.Select(t =>
            $"<div class=\"tile\" data-t=\"{t.Item1}\"><span data-t=\"{t.Item1}l\">{t.Item2}</span><b data-t=\"{t.Item1}v\">{t.Item3}</b></div>\n")) +
        "</section>\n</body></html>";

    [Fact]
    public void D2_owner_flow_grid_dashboard()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D2-dashboard", Dashboard, async a =>
        {
            var m = a.M;
            // 1. a tile sketched into the empty cell after the last tile; the agent wraps it in its own <div class="tile">
            await Clear(m); a.Opts = With(Creative, "\"wrap\":\"tile\"");
            var t5 = await m.Box("[data-t=t5]");
            var prev = await Bake(a, "<div class=\"nb\" data-t=\"alerts\">Alerts</div>", t5.x + t5.w + 40, t5.y + 10, 180, 40);
            await Idle(a, 600); await Snap(a, "1-tile-in-empty-cell");
            var order = await Screen(m);
            a.Expect(order.IndexOf("alerts=") > order.IndexOf("t5v="), "Alerts is after the last tile: " + order);
            await Landed(a, "1-alerts", "[data-t=alerts]", prev, 24);
            await Consistent(a, "after the tile");

            // 2. a sketch in the header between the title and the button (a row: a slot); written with a class + reformat
            await Clear(m); a.Opts = Creative;
            var brand = await m.Box("[data-t=brand]");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"search\">Search</div>", brand.x + brand.w + 60, brand.y, 120, 30);
            await Idle(a, 600); await Snap(a, "2-header-slot");
            order = await Screen(m);
            a.Expect(order.IndexOf("search=") > order.IndexOf("brand=") && order.IndexOf("search=") < order.IndexOf("export="), "Search is between the title and the button: " + order);
            await NoWolf(a, "a header slot (wrapped, reformatted)");

            // 3. a sketch in the empty space below everything (pinned); the agent makes an overlay flex row
            await Clear(m); a.Opts = With(Creative, "\"pin\":\"flexrow\"");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"foot\">Footnote</div>", 600, 640, 160, 30);
            await Idle(a, 600); await Snap(a, "3-pinned-below");
            await Landed(a, "3-footnote", "[data-t=foot]", prev);

            // 4. a sloppy agent: a tile sketched between Users and Revenue goes to the end of the page
            await Clear(m); a.Opts = "{\"addEnd\":[\"add\"]}";
            var t1 = await m.Box("[data-t=t1]");
            prev = await Bake(a, "<div class=\"nb\" data-t=\"mrr\">MRR</div>", t1.x + t1.w - 30, t1.y + 10, 120, 40);
            await Idle(a, 400); await Snap(a, "4-sloppy-to-the-end");
            await Landed(a, "4-mrr", "[data-t=mrr]", prev, 24);
            await Consistent(a, "end of D2");
        });
        Done(a);
    }

    static readonly string Landing = Head +
        ".hero{display:grid;grid-template-columns:1fr 1fr;gap:40px;max-width:960px;margin:0 auto;padding:50px 24px;align-items:start}\n.copy h1{font-size:38px;line-height:1.1;margin-bottom:14px}\n.copy p{color:#555;margin-bottom:18px}\n" +
        ".cta{background:#4f46e5;color:#fff;border:0;border-radius:10px;padding:10px 18px}\n.shot{height:300px;border-radius:16px;background:linear-gradient(135deg,#c7d2fe,#fbcfe8)}\n.feats{display:flex;gap:18px;max-width:960px;margin:0 auto;padding:0 24px}\n.feat{flex:1;background:#fff;border-radius:12px;padding:16px}\n</style></head>" +
        "<body>\n<section class=\"hero\" data-t=\"hero\">\n<div class=\"copy\" data-t=\"copy\">\n<h1 data-t=\"h\">Ship pages faster</h1>\n<p data-t=\"lede\">Sketch it, place it, and let the agent write the code.</p>\n<button class=\"cta\" data-t=\"cta\">Start free</button>\n</div>\n" +
        "<div class=\"shot\" data-t=\"shot\"></div>\n</section>\n<section class=\"feats\" data-t=\"feats\">\n<div class=\"feat\" data-t=\"f1\">Fast</div>\n<div class=\"feat\" data-t=\"f2\">Safe</div>\n<div class=\"feat\" data-t=\"f3\">Simple</div>\n</section>\n</body></html>";

    [Fact]
    public void D3_owner_flow_two_column_landing()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D3-landing", Landing, async a =>
        {
            var m = a.M;
            // 1. a "New" badge just above the heading in the left column; the agent wraps it in <div class="eyebrow">
            await Clear(m); a.Opts = With(Creative, "\"wrap\":\"eyebrow\"");
            var h = await m.Box("[data-t=h]");
            var prev = await Bake(a, "<span class=\"nb\" data-t=\"badge\">New</span>", h.x + 4, h.y - 6, 60, 26);
            await Idle(a, 600); await Snap(a, "1-badge-above-heading");
            var order = await Screen(m);
            a.Expect(order.IndexOf("badge=") < order.IndexOf("h="), "the badge is above the heading: " + order);
            await Landed(a, "1-badge", "[data-t=badge]", prev, 24);
            await Consistent(a, "after the badge");

            // 2. a caption under the picture in the right column; reformat + class
            await Clear(m); a.Opts = Creative;
            var shot = await m.Box("[data-t=shot]");
            prev = await Bake(a, "<p class=\"nb\" data-t=\"cap\">Made on the canvas in two minutes</p>", shot.x + 10, shot.y + shot.h + 4, 300, 30);
            await Idle(a, 600); await Snap(a, "2-caption-under-picture");
            order = await Screen(m);
            // under the picture: in the file's order between it and the features, or pinned there (a grid's next cell is
            // in the other column)
            var capAt = await m.Box("[data-t=cap]"); var shotAt = await m.Box("[data-t=shot]");
            bool underIt = capAt.y >= shotAt.y + shotAt.h - 4 && capAt.y <= shotAt.y + shotAt.h + 60 && capAt.x >= shotAt.x - 8 && capAt.x < shotAt.x + shotAt.w;
            a.Expect(underIt || order.IndexOf("cap=") > order.IndexOf("shot=") && order.IndexOf("cap=") < order.IndexOf("feats="), $"the caption is under the picture: {order} (caption {capAt.x},{capAt.y}; picture {shotAt.x},{shotAt.y},{shotAt.w}x{shotAt.h})");
            await NoWolf(a, "a caption, reformatted");

            // 3. the Start free button press-dragged after the third feature; a sloppy agent moves it to the end of the page
            await Clear(m); a.Opts = "{\"addEnd\":[\"move\"]}";
            var g = await Mid(m, "[data-t=cta]"); var f3 = await m.Box("[data-t=f3]");
            prev = await Drop(a, g, f3.x + f3.w - 10, f3.y + f3.h / 2);
            await Idle(a, 400); await Snap(a, "3-sloppy-move");
            await Landed(a, "3-cta", "[data-t=cta]", prev, 24);
            await Consistent(a, "end of D3");
        });
        Done(a);
    }

    // ---------- F. the same gesture, cards of different heights: reorder, never nest a card in a card ----------

    static readonly string Uneven = Head +
        ".col{max-width:520px;margin:30px auto;display:flex;flex-direction:column;gap:14px}\n.card{background:#fff;border-radius:10px;padding:12px 16px;box-shadow:0 1px 3px rgba(0,0,0,.1)}\n.card h3{font-size:16px}\n.card p{font-size:13px;color:#555;margin-top:4px}\n</style></head>" +
        "<body>\n<main class=\"col\" data-t=\"col\">\n" +
        "<div class=\"card\" data-t=\"tall\"><h3 data-t=\"tallh\">Tall</h3><p data-t=\"tallp\">A card with a long paragraph of words that wraps over several lines in the column so it is quite a bit taller than its short neighbour below it.</p></div>\n" +
        "<div class=\"card\" data-t=\"mid\"><h3 data-t=\"midh\">Middle</h3><p data-t=\"midp\">Middle card.</p></div>\n" +
        "<div class=\"card\" data-t=\"short\"><h3 data-t=\"shorth\">Short</h3></div>\n</main>\n</body></html>";

    [Fact]
    public void F_same_drag_any_card_height()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-uneven", Uneven, async a =>
        {
            var m = a.M; a.Opts = Faithful;
            // 1. the short card dragged so its middle is in the top quarter of the tall card (above "Tall")
            var g = await Grab(m, "[data-t=short]"); var sh = await m.Box("[data-t=short]"); var tall = await m.Box("[data-t=tall]");
            await Drop(a, g, g.x, tall.y + tall.h * 0.2 - (sh.h / 2 - 4));
            var nested = await m.Js("String(!!document.querySelector('[data-cz-pending=move]') && !!document.querySelector('[data-cz-pending=move]').parentElement.closest('[data-t=tall]'))");
            await Snap(a, "1-short-onto-tall-preview");
            await Idle(a); await Snap(a, "1b-after");
            var o1 = await Screen(m);
            a.Note("   short onto tall: preview nested in Tall = " + nested + "; " + o1);
            a.Expect(nested == "false" && o1.IndexOf("short=") < o1.IndexOf("tall="), "a card dragged onto the top of a taller card goes before it (reordered), not inside it: " + o1);
            await Consistent(a, "after the short card");
            // 2. the middle card (about the size of the others' upper part) onto the top quarter of the tall card
            var g2 = await Grab(m, "[data-t=mid]"); var md = await m.Box("[data-t=mid]"); tall = await m.Box("[data-t=tall]");
            await Drop(a, g2, g2.x, tall.y + tall.h * 0.2 - (md.h / 2 - 4));
            var nested2 = await m.Js("String(!!document.querySelector('[data-cz-pending=move]') && !!document.querySelector('[data-cz-pending=move]').parentElement.closest('[data-t=tall]'))");
            await Idle(a); await Snap(a, "2-mid-onto-tall");
            var o2 = await Screen(m);
            a.Note("   middle onto tall: preview nested in Tall = " + nested2 + "; " + o2);
            a.Expect(nested2 == "false", "the middle card too goes beside, not inside: " + o2);
        });
        Done(a);
    }

    // ---------- E. many turns in a row, mixed agents; the end state; undo/redo across the turns ----------

    [Fact]
    public void E_multi_turn_consistency()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-multi", Column, async a =>
        {
            var m = a.M;
            // T1 creative style
            await Clear(m); a.Opts = Creative;
            await Select(m, "[data-t=c2p]"); await Style(m, "font-size", "18px");
            await Idle(a); await Snap(a, "T1-style-rule");
            await NoWolf(a, "T1");
            // T2 sloppy: text + removal, skips the text -> Ask again -> T3 faithful
            await Clear(m); a.Opts = "{\"skip\":[\"text\"]}";
            await Retype(m, "[data-t=c3h]", "Prime");
            await Select(m, "[data-t=c4p]"); await Del(m);
            await Idle(a); await Snap(a, "T2-sloppy");
            var said = await Said(m);
            a.Expect(said.Contains("again: Not as asked") && said.Contains("Prime"), "T2: the skipped words are named: " + said);
            if (await Exists(m, "__cz_again")) { await Clear(m); a.Opts = Creative; await ClickChip(a, "__cz_again"); await Idle(a); await Snap(a, "T3-asked-again"); }
            a.Expect((await FileView(m)).Contains("c3h=Prime"), "T3: Prime is in the file");
            // T4 bake between Alpha and Beta, wrapped
            await Clear(m); a.Opts = Creative;
            var c1 = await m.Box("[data-t=c1]");
            await Bake(a, "<div class=\"nb\" data-t=\"trial\">Trial</div>", c1.x + 40, c1.y + c1.h - 6, 160, 32);
            await Idle(a); await Snap(a, "T4-bake-wrapped");
            // T5 move Delta to the top + the agent's own footer
            await Clear(m); a.Opts = "{\"reformat\":true,\"extra\":\"const f = doc.createElement('footer'); f.setAttribute('data-t', 'foot'); f.textContent = 'Footer of its own'; doc.body.appendChild(f);\"}";
            var g = await Grab(m, "[data-t=c4]"); var c4 = await m.Box("[data-t=c4]"); c1 = await m.Box("[data-t=c1]");
            await Drop(a, g, g.x, c1.y - 7 - (c4.h / 2 - 4));   // its middle in the gap above Alpha
            await Idle(a); await Snap(a, "T5-move-plus-footer");
            var o5 = await Screen(m);
            a.Expect(o5.IndexOf("c4=") < o5.IndexOf("c1=") && !Regex.IsMatch(o5, @"c1=[^|]*Delta"), "T5: Delta is above Alpha, not inside it: " + o5);
            await NoWolf(a, "T5");
            // T6 sloppy add at the end -> Keep my spot -> T7
            await Clear(m); a.Opts = "{\"addEnd\":[\"add\"]}";
            var c3 = await m.Box("[data-t=c3]");
            await Bake(a, "<div class=\"nb\" data-t=\"late\">Late</div>", c3.x + 40, c3.y + c3.h - 6, 160, 32);
            await Idle(a, 400); await Snap(a, "T6-sloppy-add");
            said = await Said(m);
            a.Expect(said.Contains("spotchip:"), "T6: Keep my spot for the addition put at the end: " + said);
            if (await Exists(m, "__cz_spotchip")) { await Clear(m); a.Opts = Creative; await ClickChip(a, "__cz_spotchip"); await Idle(a); await Snap(a, "T7-kept"); }
            var order = await Screen(m);
            a.Expect(order.IndexOf("late=") > order.IndexOf("c3p=") && order.IndexOf("late=") < order.IndexOf("foot="), "T7: Late is right after Gamma: " + order);

            // the end state
            await Snap(a, "end");
            await Consistent(a, "after 7 turns");
            a.Expect(await Layer(m) == "", "no stray sketches: " + await Layer(m));
            a.Expect(await m.Js("String(document.querySelectorAll('.__cz_wait,[data-cz-wait],[data-cz-rid]').length)") == "0", "no request marks left");

            // undo across the turns, then redo. Every Ctrl+Z changes something (the file or the sketches: drawing a
            // sketch is a step of its own), the screen is the file at every step, the turns come back in reverse
            // order, and Ctrl+Y brings everything back to the end state.
            var turns = a.Turns.Where(t => t.before != t.after).ToList();
            a.Note($"   {a.Turns.Count} agent turns, {turns.Count} changed the file");
            var final = await FileView(m); var start = await OutlineOf(m, turns[0].before);
            const string LayerPos = "[...(document.getElementById('__cz_layer') || { children: [] }).children].map(n => n.textContent.trim() + '@' + Math.round(n.getBoundingClientRect().left + scrollX) + ',' + Math.round(n.getBoundingClientRect().top + scrollY)).join(' | ')";
            var seen = new List<string>(); var prevState = final + " || " + await m.Js(LayerPos); int noop = 0, presses = 0;
            for (; presses < turns.Count * 3 + 6; presses++)
            {
                await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(800);
                var f = await FileView(m); var s = await Screen(m); var lay = await m.Js(LayerPos); var st = await Chips(m);
                var state = f + " || " + lay;
                a.Note($"   [undo {presses + 1}] layer '{lay}'  {st}\n      file {f}");
                if (st.Contains("Nothing to undo")) break;
                if (state == prevState) { noop++; a.Note("      (this Ctrl+Z changed nothing on screen)"); await Snap(a, $"undo-{presses + 1}-noop"); }
                a.Expect(s == f && await Pending(m) == "none", $"undo {presses + 1}: the screen is the file\n      screen {s}");
                if (seen.Count == 0 || seen[^1] != f) seen.Add(f);
                prevState = state;
                if (f == start && lay == "") { presses++; break; }
            }
            a.Expect(noop == 0, $"every Ctrl+Z does something visible: {noop} of {presses} presses changed nothing");
            int k = seen.Count - 1;
            var miss = new List<int>();
            for (int i = turns.Count - 1; i >= 0; i--) { var want = await OutlineOf(m, turns[i].before); int at = seen.IndexOf(want); if (at < 0) { miss.Add(i + 1); a.Note($"   before turn {i + 1} (not seen): {want}"); } }
            a.Expect(miss.Count == 0, "undo goes back through the file as it was before each turn; missing before turns " + string.Join(",", miss));
            a.Expect(await FileView(m) == start && await Layer(m) == "", "after undoing everything the page is the start, with no sketch: " + await Layer(m));
            await Snap(a, "undone");
            for (int i = 0; i < presses + 2; i++) { await m.Key("y", "ctrl", "KeyY", 89); await Task.Delay(700); }
            await Snap(a, "redone");
            var fr = await FileView(m);
            a.Expect(fr == final && await Screen(m) == fr, "after redoing everything the file is the final one, on screen\n      want " + final + "\n      have " + fr);
            var lay2 = await Layer(m);
            a.Expect(lay2 == "", "after redoing everything no sketch is left over: '" + lay2 + "'");
        });
        Done(a);
    }
}
