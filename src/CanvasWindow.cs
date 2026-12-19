using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// A canvas: a normal window showing an HTML file live. The FILE belongs to the agent, which develops it with its
/// normal file tools; the canvas follows every save (changed parts are morphed in place and glow). What the person
/// does on the canvas (bake a sketch, move, restyle or retype a page part, delete one) shows at once as a preview and
/// becomes a short request to the agent, which makes the file match. Computah never rewrites the file for them.
/// SKETCHES (floating overlays, dragged anywhere, resized from a corner grip) are the person's scratch layer, kept
/// next to the file in <name>.sketch.json. Alt opens a small chat about what is under the pointer.
public sealed partial class CanvasWindow : Window
{
    public CanvasRef Ref { get; }
    /// The page shown: the canvas's file, or another page of the same site the user followed a link to.
    public string Page { get; private set; } = "";
    readonly WebView2 web = new();
    readonly List<string> pending = new();   // scripts to run once the page is ready
    bool ready, closedFlag;
    IntPtr hwnd;

    /// The person asked something in the canvas: (canvas, element id or null, the context for the agent, their text, reply).
    public event Action<CanvasWindow, string?, string, string, List<string>, Action<string>>? ChatSend;

    public bool IsClosed => closedFlag;
    /// Rename / Change icon from its menu: (new title or null, new icon or null).
    public event Action<string?, string?>? LookRequested;
    /// A picture icon was saved at Ref.IconImagePath.
    public event Action? IconImageMade;

    // the editor that runs in the page: picking, moving, resizing, baking, the outline, saving
    const string Editor = """
        (() => {
          if (window.__czInit || window !== window.top) return; window.__czInit = true;
          const LAYER = '__cz_layer';
          // strings sent out never hold half a character (a cut of words can split an emoji)
          const whole = (k, v) => typeof v === 'string' ? v.replace(/[\ud800-\udbff](?![\udc00-\udfff])|(?<![\ud800-\udbff])[\udc00-\udfff]/g, '') : v;
          window.__czWhole = whole;
          const post = m => { try { chrome.webview.postMessage(JSON.stringify(m, whole)); } catch (e) {} };
          let seq = 0, hovered = null, saveTimer = 0, altAlone = false, grip = null, drag = null;
          const newId = () => 'e' + Date.now().toString(36).slice(-4) + (seq++);
          // Computah's own work runs as "ours" (mine > 0). Nodes the page's scripts create are marked: a morph from the
          // file leaves them alone (the script built them; they aren't in the file).
          let mine = 0;
          const made = new WeakSet();
          const markTree = n => {
            if (mine || !n || typeof n !== 'object' || !(n instanceof Node)) return;
            made.add(n); const w = document.createTreeWalker(n); for (let x = w.nextNode(); x; x = w.nextNode()) made.add(x);
          };
          const ours = f => function (...a) { mine++; try { return f.apply(this, a); } finally { mine--; } };
          const setTimeout = (f, ms) => window.setTimeout(ours(f), ms);
          const addEventListener = (ev, f, c) => window.addEventListener(ev, ours(f), c);
          (() => {
            const D = Document.prototype, N = Node.prototype, E = Element.prototype, H = HTMLElement.prototype;
            const ret = (o, k) => { const f = o && o[k]; if (typeof f !== 'function') return; o[k] = function (...a) { const r = f.apply(this, a); markTree(r); return r; }; };
            ['createElement', 'createElementNS', 'createTextNode', 'createComment', 'createDocumentFragment', 'importNode'].forEach(k => ret(D, k));
            ret(N, 'cloneNode'); ret(Range.prototype, 'createContextualFragment');
            const fresh = (scope, run) => {
              if (mine || !scope) return run();
              const had = new Set(scope.childNodes); const r = run();
              scope.childNodes.forEach(n => { if (!had.has(n)) markTree(n); }); return r;
            };
            const prop = (o, k, scope) => {
              const d = Object.getOwnPropertyDescriptor(o, k); if (!d || !d.set) return;
              Object.defineProperty(o, k, { ...d, set(v) { fresh(scope(this), () => d.set.call(this, v)); } });
            };
            prop(E, 'innerHTML', x => x); prop(N, 'textContent', x => x.nodeType === 1 || x.nodeType === 11 ? x : null); prop(H, 'innerText', x => x);
            prop(E, 'outerHTML', x => x.parentNode); prop(H, 'outerText', x => x.parentNode);
            for (const k of ['insertAdjacentHTML', 'insertAdjacentText']) {
              const f = E[k];
              E[k] = function (where, s) { const w = String(where).toLowerCase(); return fresh(w === 'beforebegin' || w === 'afterend' ? this.parentNode : this, () => f.call(this, where, s)); };
            }
          })();
          const noCz = v => (v || '').split(/\s+/).filter(c => c && !c.startsWith('__cz_')).join(' ');
          let rid = 0;
          const ridEl = new Map(), ridSlot = new Map(); let prevUpTo = 0;
          const intent = o => { o.vw = innerWidth; o.rid = ++rid; if (o.where && o.where.__s) ridSlot.set(o.rid, o.where.__s); post(Object.assign({ t: 'intent' }, o)); return o.rid; };
          // an element waiting for these requests: its latest one and all of them
          const own = (el, r) => { el.dataset.czRid = r; el.dataset.czRids = (el.dataset.czRids ? el.dataset.czRids + ',' : '') + r;
            if (!ridEl.has(r) || el.dataset.czGone) ridEl.set(r, el);   // a move: the part itself, not its preview
            return r; };
          const ridsOf = n => (n.dataset.czRids || n.dataset.czRid || '').split(',').filter(Boolean).map(Number);
          // a part's previews of style or words go: back to what it had (the file's version comes with the morph)
          // a part's inner HTML written again: the ticks and typed words of its fields stay as the user left them
          function setInner(el, html) {
            const st = [...el.querySelectorAll('input,textarea,select')].map(f => [f.id || f.name || '', f.type, f.checked, f.value]);
            el.innerHTML = html;
            const now = [...el.querySelectorAll('input,textarea,select')];
            st.forEach(([k, type, checked, value], i) => { const f = now.find(x => k && (x.id || x.name) === k && x.type === type) || now[i]; if (!f || f.type !== type) return; if (type === 'checkbox' || type === 'radio') f.checked = checked; else f.value = value; });
          }
          function unpend(n) {
            delete n.__was; delete n.__sent;
            if (n.__before) {
              if ('style' in n.__before) { if (n.__before.style == null) n.removeAttribute('style'); else n.setAttribute('style', n.__before.style); }
              if ('html' in n.__before && !n.isContentEditable) setInner(n, n.__before.html);
              if (n.__before.attrs) for (const [k, v] of Object.entries(n.__before.attrs)) { if (v == null) n.removeAttribute(k); else n.setAttribute(k, v); }
              delete n.__before;
            }
            delete n.dataset.czPending; delete n.dataset.czRid; delete n.dataset.czRids;
          }
          // containers whose children the user's previews rearranged: the next morph puts them in the file's order
          const dirtied = new Set();
          function dirty(p) { for (; p; p = p.parentElement) dirtied.add(p); }
          // an element's words as one line (a <br> or a block inside is a space)
          function wordsOf(n) {
            const c = n.cloneNode(true);
            c.querySelectorAll('br').forEach(b => b.replaceWith(' '));
            c.querySelectorAll('p,div,li,h1,h2,h3,h4,h5,h6').forEach(b => b.append(' '));
            return (c.textContent || '').replace(/\s+/g, ' ').trim();
          }
          // a whole section of the page (what one scrolls and reads), not a part: really big, or big with named parts inside
          function isSection(el) {
            const r0 = el.getBoundingClientRect(), pw = el.parentElement ? el.parentElement.getBoundingClientRect().width : innerWidth;
            const big = r0.width * r0.height > innerWidth * innerHeight * 0.3;
            return (r0.width >= pw * 0.98 && r0.height > innerHeight * 0.5) || (big && !!el.querySelector('[data-cz-id]:not([data-cz-live])'));
          }
          // the first words of an element, as they are written in the file (a container: its first text, not all of it)
          const firstWords = el => {
            if (!el.children.length) return (el.textContent || '').slice(0, 300).trim().replace(/\s+/g, ' ');
            const w = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
            for (let n = w.nextNode(); n; n = w.nextNode()) { const t = n.nodeValue.trim(); const c = t && n.parentElement.closest('script,style,[data-cz-pending=add],[data-cz-pending=move],[id^=__cz_]'); if (t && !(c && c !== el && el.contains(c))) return t.replace(/\s+/g, ' '); }
            return '';
          };
          // the CSS rule that gives an element this property, and how many elements share it (the agent may change the rule)
          function specificity(sel) {
            const s = sel.replace(/:(not|is|where|has)\(([^()]*)\)/g, ' $2').replace(/::?[a-z-]+(\([^)]*\))?/gi, m => m.startsWith('::') ? ' x' : ' .p');
            const ids = (s.match(/#[\w-]+/g) || []).length, cls = (s.match(/\.[\w-]+|\[[^\]]+\]/g) || []).length;
            const tags = (s.replace(/#[\w-]+|\.[\w-]+|\[[^\]]+\]/g, ' ').match(/(^|[\s>+~])[a-z][\w-]*/gi) || []).length;
            return ids * 10000 + cls * 100 + tags;
          }
          // a property's longhands (padding: its four sides), and the shorthands a longhand can be written in
          const SHORTS = ['background', 'padding', 'margin', 'border', 'border-top', 'border-right', 'border-bottom', 'border-left', 'border-color', 'border-width',
            'border-style', 'border-radius', 'font', 'flex', 'flex-flow', 'gap', 'grid', 'grid-template', 'list-style', 'outline', 'text-decoration', 'inset', 'overflow',
            'place-items', 'place-content', 'columns'];
          const lhCache = new Map();
          function longhands(p) {
            if (lhCache.has(p)) return lhCache.get(p);
            const s = document.createElement('div').style; s.setProperty(p, 'initial');
            const a = s.length ? [...s] : [p];
            lhCache.set(p, a); return a;
          }
          const shortsOf = L => SHORTS.filter(s => s !== L && longhands(s).includes(L));
          // :hover and the like are what the pointer does, not the part's look
          const STATE = /:(hover|focus|focus-within|focus-visible|active|visited|target)\b/;
          function declares(style, L) {
            let v = style.getPropertyValue(L); if (v) return { imp: style.getPropertyPriority(L) === 'important' };
            for (const s of shortsOf(L)) { v = style.getPropertyValue(s); if (v) return { imp: style.getPropertyPriority(s) === 'important' }; }   // a shorthand (with var() its longhands read empty)
            return null;
          }
          // the style attribute as the file has it (not the preview's)
          function fileStyle(el) {
            const s = el.__before && 'style' in el.__before ? el.__before.style : el.getAttribute('style');
            if (!s) return null;
            const d = document.createElement('div'); d.setAttribute('style', s); return d.style;
          }
          // the rule whose declaration of this longhand wins for the element: active media only, every sheet (linked too),
          // shorthands, !important, document order; its own style attribute when that wins
          function winnerOf(el, L) {
            let best = null;
            const walk = (rs, media, cq) => { for (const r of rs) {
              if (r instanceof CSSMediaRule) { const q = r.conditionText || r.media.mediaText; let ok = false; try { ok = matchMedia(q).matches; } catch (e) {} if (ok) walk(r.cssRules, (media ? media + ' and ' : '') + q); continue; }
              if (typeof CSSContainerRule !== 'undefined' && r instanceof CSSContainerRule) { try { walk(r.cssRules, (media ? media + ' and ' : '') + '@container ' + r.conditionText, true); } catch (e) {} continue; }
              if (!(r instanceof CSSStyleRule)) { if (r.cssRules) { try { walk(r.cssRules, media, cq); } catch (e) {} } continue; }
              const d = declares(r.style, L); if (!d) continue;
              // a container query can't be asked directly: its rule applies if its value is what the part shows
              if (cq) { const dv = r.style.getPropertyValue(L); if (!dv || !el.matches(r.selectorText) || measure(el, L, dv) !== bareValue(el, L)) continue; }
              for (const a0 of r.selectorText.split(',')) {
                const alt = a0.trim(); if (STATE.test(alt) || alt.includes('::')) continue;
                try { if (!el.matches(alt)) continue; } catch (e) { continue; }
                const sp = specificity(alt) + (d.imp ? 1e7 : 0);
                if (!best || sp >= best.sp) best = { sp, sel: r.selectorText, alt, imp: d.imp, media, sheet: r.parentStyleSheet, rule: r };
              }
            } };
            for (const sh of document.styleSheets) {
              if (sh.ownerNode && /^__cz_/.test(sh.ownerNode.id)) continue;
              try { if (sh.media && sh.media.mediaText && !matchMedia(sh.media.mediaText).matches) continue; walk(sh.cssRules, null); } catch (e) {}
            }
            const fs = fileStyle(el); if (fs) { const d = declares(fs, L); if (d && !(best && best.imp && !d.imp)) return { inline: true, imp: d.imp }; }
            return best;
          }
          const countOf = sel => { try { return [...document.body.querySelectorAll(sel)].filter(n => !n.closest('#' + LAYER) && !/^__cz_/.test(n.id)).length; } catch (e) { return 0; } };
          // the CSS rule that gives an element this property (all its longhands), and how many elements share it; a reset
          // (*) isn't a part's rule; several rules (px-4 and py-2): no one rule
          function ruleFor(el, prop) {
            const ws = longhands(prop).map(L => winnerOf(el, L));
            if (ws.some(w => w && w.inline)) return { inline: true, imp: ws.some(w => w && w.imp), count: 1 };
            const named = ws.filter(Boolean);
            if (!named.length) return null;
            const sels = [...new Set(named.map(w => w.sel))];
            if (sels.length > 1) return { mixed: sels, count: 1 };
            const w = named[0];
            if (specificity(w.alt) === 0) return null;
            const sh = w.sheet, file = sh && sh.href && !(sh.ownerNode && sh.ownerNode.tagName === 'STYLE') ? decodeURIComponent(sh.href.split(/[?#]/)[0].split('/').pop()) : null;
            return { sel: w.sel, count: countOf(w.sel), imp: named.some(x => x.imp) || undefined, media: w.media || undefined, file: file || undefined, href: (file && sh.href) || undefined };   // (plain data: it goes in the request)
          }
          // a property as the page's rules give it (the canvas's own inline preview of it set aside)
          function bareValue(el, L) {
            const old = el.getAttribute('style');
            el.style.setProperty('transition', 'none', 'important'); el.style.removeProperty(L); for (const s of shortsOf(L)) el.style.removeProperty(s);
            const v = getComputedStyle(el).getPropertyValue(L).trim();
            if (old == null) el.removeAttribute('style'); else el.setAttribute('style', old);
            return v;
          }
          // padding / margin as its four sides when they differ ("16px 16px 16px 40px"), else null
          function sidesOf(el, prop) {
            if (!/^(padding|margin)$/.test(prop)) return null;
            const cs = getComputedStyle(el), v = ['top', 'right', 'bottom', 'left'].map(s => cs.getPropertyValue(prop + '-' + s).trim());
            return v.every(x => x === v[0]) ? null : v.join(' ');
          }
          // a logical property (padding-inline-start) the page sets on this part for this property: its name
          function logicalOf(el, prop) {
            if (!/^(padding|margin|border)/.test(prop)) return null;
            const base = prop.split('-')[0], names = ['inline-start', 'inline-end', 'inline', 'block-start', 'block-end', 'block'].map(x => base + '-' + x);
            const walk = rs => { for (const r of rs) {
              if (r instanceof CSSMediaRule) { let ok = false; try { ok = matchMedia(r.conditionText || r.media.mediaText).matches; } catch (e) {} if (ok) { const f = walk(r.cssRules); if (f) return f; } continue; }
              if (!(r instanceof CSSStyleRule)) { if (r.cssRules) { try { const f = walk(r.cssRules); if (f) return f; } catch (e) {} } continue; }
              let m = false; try { m = el.matches(r.selectorText); } catch (e) {}
              if (m) for (const n of names) if (r.style.getPropertyValue(n)) return n;
            } return null; };
            for (const sh of document.styleSheets) { if (sh.ownerNode && /^__cz_/.test(sh.ownerNode.id)) continue; try { const f = walk(sh.cssRules); if (f) return f; } catch (e) {} }
            for (const n of names) if (el.style.getPropertyValue(n)) return n;
            return null;
          }
          // a CSS animation (@keyframes) that drives this property: its name
          function animOf(el, prop) {
            const camel = s => s.replace(/-([a-z])/g, (m0, c) => c.toUpperCase());
            const names = longhands(prop).concat([prop]).map(camel);
            try { for (const a of el.getAnimations()) if (a.animationName && a.effect && a.effect.getKeyframes().some(k => names.some(n => n in k))) return a.animationName; } catch (e) {}
            return null;
          }
          // a value as it comes out on this element (em, %, var() of its own context), without a transition in between
          function measure(el, prop, value) {
            const old = el.getAttribute('style');
            el.style.setProperty('transition', 'none', 'important');
            if (value !== undefined) el.style.setProperty(prop, value, 'important');
            const v = getComputedStyle(el).getPropertyValue(prop).trim();
            if (old == null) el.removeAttribute('style'); else el.setAttribute('style', old);
            return v;
          }
          // a property as the part shows it at rest: under the pointer (:hover) or focused, the value its own rule gives
          function restingValue(el, prop) {
            const now = getComputedStyle(el).getPropertyValue(prop).trim();
            let stated = false; try { stated = el.matches(':hover,:focus,:active'); } catch (e) {}
            if (!stated) return now;
            const ws = longhands(prop).map(L => [L, winnerOf(el, L)]).filter(([, w]) => w && w.rule);
            if (!ws.length) return now;
            const old = el.getAttribute('style');
            el.style.setProperty('transition', 'none', 'important');
            for (const [L, w] of ws) { const v = w.rule.style.getPropertyValue(L); if (v) el.style.setProperty(L, v, 'important'); else for (const s of shortsOf(L)) { const sv = w.rule.style.getPropertyValue(s); if (sv) { el.style.setProperty(s, sv, 'important'); break; } } }
            const v = getComputedStyle(el).getPropertyValue(prop).trim();
            if (old == null) el.removeAttribute('style'); else el.setAttribute('style', old);
            return v || now;
          }
          // the same look: equal, or numbers within a pixel / a colour step
          function near(a, b) {
            if (a === b) return true;
            const na = (a.match(/-?\d*\.?\d+/g) || []).map(Number), nb = (b.match(/-?\d*\.?\d+/g) || []).map(Number);
            return na.length > 0 && na.length === nb.length && a.replace(/-?\d*\.?\d+/g, '#') === b.replace(/-?\d*\.?\d+/g, '#') && na.every((x, i) => Math.abs(x - nb[i]) <= 1.5);
          }
          // An element as the agent finds it in the file: its own id if the file has one, a selector from the nearest
          // element with one, its tag, classes and words
          // a selector for the file's own node (anchored at body, or at an id unique in the file), or null
          function fileSel(el) {
            const f = el.__fNow; if (!f || f.nodeType !== 1) return null;
            const doc = f.ownerDocument; if (!doc || !doc.body || !doc.body.contains(f)) return null;
            if (document.body.__f && doc !== document.body.__f.ownerDocument) return null;   // a node of an older version of the file
            const parts = [];
            for (let n = f; n && n !== doc.body; n = n.parentElement) {
              const cz = n.getAttribute('data-cz-id');
              if (cz && doc.querySelectorAll('[data-cz-id="' + CSS.escape(cz) + '"]').length === 1) { parts.unshift('[data-cz-id="' + cz + '"]'); return parts.join(' > '); }
              if (n.id && doc.querySelectorAll('#' + CSS.escape(n.id)).length === 1) { parts.unshift('#' + CSS.escape(n.id)); return parts.join(' > '); }
              if (!n.parentElement) return null;
              const same = [...n.parentElement.children].filter(k => k.tagName === n.tagName);
              parts.unshift(n.tagName.toLowerCase() + (same.length > 1 ? ':nth-of-type(' + (same.indexOf(n) + 1) + ')' : ''));
            }
            parts.unshift('body');
            return parts.join(' > ');
          }
          // an id the file has once (a copy-pasted card repeating its id is named by its place instead)
          function uniqueInFile(el, attr, v) {
            const f = el.__fNow, d = f && f.ownerDocument ? f.ownerDocument : document;
            try { return d.querySelectorAll('[' + attr + '="' + CSS.escape(v) + '"]:not(#' + LAYER + ' *)').length <= 1; } catch (e) { return true; }
          }
          function loc(el) {
            if (!el || el === document.body || el === document.documentElement) return { tag: 'body', sel: 'body' };
            const fileId = n => n.dataset && n.dataset.czId && !n.dataset.czLive && uniqueInFile(n, 'data-cz-id', n.dataset.czId) ? n.dataset.czId : null;
            const path = []; let unsure = false;
            for (let n = el; n && n !== document.body && path.length < 6; n = n.parentElement) {
              if (fileId(n)) { path.unshift('[data-cz-id="' + fileId(n) + '"]'); break; }
              if (n.id && !/^__cz_/.test(n.id)) { path.unshift('#' + n.id); break; }
              const same = [...n.parentElement.children].filter(k => k.tagName === n.tagName && !/^(add|move)$/.test(k.dataset.czPending || '') && !k.closest('#' + LAYER));
              let at = same.indexOf(n), of = same.length;
              // itself waiting to move (the preview isn't where the file has it): counted where the file has it
              if (at < 0 && n.__fNow && n.__fNow.parentElement) { const fs = [...n.__fNow.parentElement.children].filter(k => k.tagName === n.__fNow.tagName); at = fs.indexOf(n.__fNow); of = fs.length; }
              if (of > 1 && at < 0) unsure = true;   // can't be counted: no selector (a bare one would name the first of them)
              path.unshift(n.tagName.toLowerCase() + (of > 1 && at >= 0 ? ':nth-of-type(' + (at + 1) + ')' : ''));
            }
            const plainId = el.id && !/^__cz_/.test(el.id) && uniqueInFile(el, 'id', el.id) ? el.id : null;
            const fileEl = el.__fNow && el.__fNow.nodeType === 1 && el.__fNow.tagName === el.tagName ? el.__fNow : el;
            return { idAttr: fileId(el) ? 'data-cz-id' : plainId ? 'id' : null, id: fileId(el) || plainId, tag: el.tagName.toLowerCase(), cls: noCz(fileEl.getAttribute('class')), leaf: !el.children.length,
                     text: (firstWords(el) || el.getAttribute('alt') || el.getAttribute('placeholder') || '').slice(0, 60), sel: fileSel(el) || (unsure ? undefined : path.join(' > ')),
                     built: made.has(el) || undefined, src: window.__czApp && window.__czApp.hint ? window.__czApp.hint(el) : undefined };
          }
          const whereOf = s => { const w = { parent: loc(s.parent), ref: s.ref ? loc(s.ref) : null, after: !!s.after, list: /^(UL|OL)$/.test(s.parent.tagName) }; Object.defineProperty(w, '__s', { value: s }); return w; };
          function layer() {
            let l = document.getElementById(LAYER);
            if (!l) { l = document.createElement('div'); l.id = LAYER; }
            // on <html>, not in the body: a positioned body (position:relative, centred) would shift everything in it
            if (l.parentElement !== document.documentElement) document.documentElement.appendChild(l);
            // the page's text look, as if it were in the body (sketches look as they will once baked)
            // (line-height as a ratio of the font size, as "1.5" inherits: a computed "24px" would hold for every size)
            const bs = getComputedStyle(document.body), fs = parseFloat(bs.fontSize) || 16, lh = parseFloat(bs.lineHeight);
            l.setAttribute('style', 'position:absolute;left:0;top:0;width:0;height:0;overflow:visible;z-index:2147483000;' +
              'font-family:' + bs.fontFamily + ';font-size:' + bs.fontSize + ';font-weight:' + bs.fontWeight + ';font-style:' + bs.fontStyle +
              ';line-height:' + (lh ? +(lh / fs).toFixed(4) : 'normal') + ';color:' + bs.color + ';letter-spacing:' + bs.letterSpacing +
              ';direction:' + bs.direction + ';text-align:' + bs.textAlign);
            return l;
          }
          const isOverlay = el => !!el && !!el.parentElement && el.parentElement.id === LAYER;
          const movable = el => isOverlay(el);   // baked = part of the page: it stays put, like the rest of it
          const idOf = el => { if (!el.dataset.czId) { el.dataset.czId = newId(); el.dataset.czLive = '1'; } return el.dataset.czId; };
          // an id only to tell the agent what's where: dropped when saving unless the agent then uses it
          // ids sent to the agent are kept in the file: a reload before its reply mustn't lose them
          // a lifted page part's floating copy shares its id: the copy is the one meant
          const byId = id => { const q = '[data-cz-id="' + CSS.escape(id) + '"]'; return document.querySelector('#' + LAYER + ' > ' + q) || document.querySelector(q + ':not(.__cz_gone):not(.__cz_ghost)') || document.querySelector(q); };
          function pick(t, pt) {
            if (!(t instanceof Element) || t.id === '__cz_grip' || t.id === '__cz_insp' || t.id === '__cz_toast' || t.id === '__cz_attr' || t.id === '__cz_app') return null;
            // players and embeds take no clicks while shaping (their controls would): the one under the pointer is the part
            if (pt && !using && !t.closest('#' + LAYER)) {
              let best = null, ba = Infinity;
              for (const m of t.querySelectorAll('iframe,video,audio,embed,object')) { const r = m.getBoundingClientRect(); if (pt.clientX >= r.left && pt.clientX <= r.right && pt.clientY >= r.top && pt.clientY <= r.bottom && r.width * r.height < ba) { ba = r.width * r.height; best = m; } }
              if (best) t = best;
            }
            const ov = t.closest('#' + LAYER + ' > *'); if (ov) return ov;
            if (t === document.body || t === document.documentElement || t.id === LAYER) return null;
            // the block the user clicked (a card, a button), unless a named element around it is about the same thing
            let blk = t;
            if (t instanceof SVGElement && t.ownerSVGElement) { let s = t; while (s.ownerSVGElement) s = s.ownerSVGElement; blk = s; }   // a bar of a chart: the chart
            if (blk.tagName && blk.tagName.toLowerCase() === 'svg' && blk.parentElement && blk.parentElement.closest('button,a')) blk = blk.parentElement.closest('button,a');   // an icon: its button
            if (blk.tagName === 'IMG' && blk.parentElement && blk.parentElement.tagName === 'PICTURE') blk = blk.parentElement;   // the picture with its sources
            const boxed = n => { const c = getComputedStyle(n); return /^inline-(block|flex|grid)$/.test(c.display) && (c.backgroundColor !== 'rgba(0, 0, 0, 0)' || c.backgroundImage !== 'none' || parseFloat(c.borderTopWidth) > 0 || parseFloat(c.paddingLeft) > 0); };
            while (blk.parentElement && blk.parentElement !== document.body && getComputedStyle(blk).display.startsWith('inline') && !/^(BUTTON|INPUT|IMG|SELECT|TEXTAREA|A|svg|SVG|CANVAS|VIDEO|AUDIO|IFRAME|PICTURE|OBJECT|EMBED)$/.test(blk.tagName) && !boxed(blk)) blk = blk.parentElement;
            const named = t.closest('[data-cz-id]');
            if (named && named !== document.body && named.id !== LAYER) {
              const area = n => { const r = n.getBoundingClientRect(); return Math.max(1, r.width * r.height); };
              if (named === blk || named.contains(blk) && area(named) <= area(blk) * 3) return named;
              if (!blk.contains(named)) return blk;
              return named;
            }
            return blk;
          }
          function pageRect(el) { const r = el.getBoundingClientRect(); return { x: Math.round(r.left + scrollX), y: Math.round(r.top + scrollY), w: Math.round(r.width), h: Math.round(r.height) }; }
          function label(el) {
            const t = (el.getAttribute('aria-label') || el.innerText || '').trim().replace(/\s+/g, ' ');
            return el.tagName.toLowerCase() + (t ? ' "' + t.slice(0, 40) + '"' : '');
          }
          // each sketch's page part under it (and where on it): when the layout reflows, the sketch goes with it
          function anchorSketches() {
            for (const n of layer().children) {
              if (n.dataset.czOf || n.dataset.czPending || n.style.position !== 'absolute') continue;
              const x = parseFloat(n.style.left), y = parseFloat(n.style.top); if (isNaN(x) || isNaN(y)) continue;
              const vx = x - scrollX + 4, vy = y - scrollY + 4;
              if (vx < 0 || vy < 0 || vx > innerWidth || vy > innerHeight) continue;   // out of view: the last anchor stays
              const on = document.elementsFromPoint(vx, vy).find(e => !e.closest('#' + LAYER) && !/^__cz_/.test(e.id) && e !== document.body && e !== document.documentElement);
              if (!on) { delete n.__anc; continue; }
              const q = pageRect(on); n.__anc = { on, ox: x - q.x, oy: y - q.y };
            }
          }
          function followSketches() {
            let moved = false; const right = document.documentElement.clientWidth + scrollX;
            for (const n of layer().children) {
              const a = n.__anc; if (!a || !a.on.isConnected || a.on.classList.contains('__cz_gone')) continue;
              const q = pageRect(a.on), w = n.offsetWidth;
              const x = Math.max(scrollX, Math.min(q.x + Math.min(a.ox, Math.max(0, q.w - 20)), right - w - 4)), y = q.y + a.oy;
              if (Math.abs(x - parseFloat(n.style.left)) > 1 || Math.abs(y - parseFloat(n.style.top)) > 1) { n.style.left = Math.round(x) + 'px'; n.style.top = Math.round(y) + 'px'; moved = true; }
            }
            if (moved) save(true); else anchorSketches();
          }
          let saveQuiet = false;
          function save(quiet) { if (quiet) saveQuiet = true; clearTimeout(saveTimer); saveTimer = setTimeout(doSave, 350); }
          // a change still waiting to be saved goes now (before an undo, so the history has it)
          function flushSave() { if (saveTimer) { clearTimeout(saveTimer); doSave(); } }
          function doSave() {
            saveTimer = 0;
            try { anchorSketches(); } catch (e) {}
            const items = [...layer().children].filter(n => !n.dataset.czOf && !n.dataset.czPending).map(n => {
              const c = n.cloneNode(true); c.classList.remove('__cz_sel', '__cz_flash'); if (!c.classList.length) c.removeAttribute('class'); return c.outerHTML;
            });
            items.push(...waitingSketches());
            post({ t: 'sketch', items, quiet: saveQuiet }); saveQuiet = false;
          }
          // additions waiting for the agent, as sketches (a reload meanwhile mustn't lose them), marked with their request:
          // once the agent has added one, its sketch goes (dropWaiting)
          function waitingSketches() {
            return [...document.querySelectorAll('[data-cz-pending=add]')].filter(n => n.__sketch).map(n => {
              const t = document.createElement('template'); t.innerHTML = n.__sketch; const f = t.content.firstElementChild;
              if (!f) return null; f.setAttribute('data-cz-wait', n.dataset.czRid || ''); return f.outerHTML;
            }).filter(Boolean);
          }
          function pageHtml(el) {
            const c = el.cloneNode(true);
            [c, ...c.querySelectorAll('[data-cz-live]')].forEach(n => { if (n.dataset.czLive) n.removeAttribute('data-cz-id'); });
            [c, ...c.querySelectorAll('[class]')].forEach(n => { const k = noCz(n.getAttribute('class')); if (k) n.setAttribute('class', k); else n.removeAttribute('class'); });
            // lifted out of the page: shown with its page style, not the temporary floating one
            if (el.dataset.czStyle !== undefined) { if (el.dataset.czStyle) c.setAttribute('style', el.dataset.czStyle); else c.removeAttribute('style'); }
            [c, ...c.querySelectorAll('*')].forEach(n => ['data-cz-style', 'data-cz-from', 'data-cz-added', 'data-cz-wrap', 'data-cz-tmp', 'data-cz-li', 'data-cz-sized', 'data-cz-live', 'data-cz-pending', 'data-cz-of', 'data-cz-gone', 'data-cz-wait', 'data-cz-rid', 'data-cz-rids', 'contenteditable'].forEach(a => n.removeAttribute(a)));
            return c.outerHTML;
          }
          const origOf = c => c.__orig && c.__orig.isConnected ? c.__orig : document.querySelector(':is(.__cz_ghost,.__cz_gone)[data-cz-id="' + CSS.escape(c.dataset.czId) + '"]:not(#' + LAYER + ' *)');
          const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches;
          // FLIP: elements the change moved start where they were and glide to their new place
          function glide(before) {
            if (calm()) return;
            const moves = [];
            for (const [el, a] of before) {
              if (!el.isConnected || el.style.transform || moves.length > 30) continue;
              const b = el.getBoundingClientRect(), dx = a.left - b.left, dy = a.top - b.top;
              if (Math.abs(dx) >= 2 || Math.abs(dy) >= 2) moves.push([el, dx, dy]);
            }
            for (const [el, dx, dy] of moves) { el.style.transition = 'none'; el.style.transform = 'translate(' + dx + 'px,' + dy + 'px)'; }
            if (!moves.length) return;
            document.body.getBoundingClientRect();
            for (const [el] of moves) { el.style.transition = 'transform .22s cubic-bezier(.2,.8,.2,1)'; el.style.transform = ''; }
            setTimeout(() => moves.forEach(([el]) => { el.style.removeProperty('transition'); if (!el.getAttribute('style')) el.removeAttribute('style'); }), 260);
          }
          // a placed part sinks in
          function settleIn(el) { if (calm() || !el || el.nodeType !== 1) return; el.animate([{ transform: 'scale(.96)', opacity: .6 }, { transform: 'scale(1.01)', opacity: 1, offset: .7 }, { transform: 'none', opacity: 1 }], { duration: 220, easing: 'ease-out' }); }
          // A hint beside the pointer when a power is useful right now; each one twice, then never again
          const seen = {};   // how often each hint was shown (Computah keeps the counts, never the page's storage)
          function hint(key, text) {
            if ((seen[key] || 0) >= 2) return;
            seen[key] = (seen[key] || 0) + 1; post({ t: 'seen', key });
            let h = document.getElementById('__cz_hint');
            if (!h) { h = document.createElement('div'); h.id = '__cz_hint'; document.body.appendChild(h); }
            h.textContent = text;
            h.setAttribute('style', 'position:fixed;left:12px;bottom:44px;z-index:2147483647;pointer-events:none;padding:4px 10px;border-radius:8px;font:12px Segoe UI,sans-serif;' +
              'background:rgba(17,24,39,.88);color:#E5E7EB;transition:opacity .3s');
            clearTimeout(h.__h); h.__h = setTimeout(() => { h.style.opacity = '0'; setTimeout(() => h.remove(), 300); }, 3200);
          }
          // Keep my spot: where the file put what the user placed. A small drift goes quietly; a real one shows the
          // user's spot and offers to put it back (one request)
          function spotOf(el, where) {
            const r = el.getBoundingClientRect(), s = { x: Math.round(r.left + scrollX), y: Math.round(r.top + scrollY), w: Math.round(r.width), h: Math.round(r.height), where };
            // what comes right before it then (the neighbour above, or its container): the spot moves with that (the
            // window narrowed, the agent added something above), and the part itself going in never moves it
            if (where && !where.pin && !where.abs) {
              let a = el.previousElementSibling; while (a && (!inFlow(a) || a.dataset.czPending === 'add' || a.dataset.czPending === 'move' || a.classList.contains('__cz_gone'))) a = a.previousElementSibling;
              if (!a) a = el.parentElement;
              if (a && a.isConnected && a !== document.body && a !== document.documentElement && !a.closest('#' + LAYER)) { const q = pageRect(a); s.ref = a; s.rx = q.x; s.ry = q.y; s.rw = q.w; s.rh = q.h; s.sib = a !== el.parentElement; s.vw = innerWidth; }
            }
            return s;
          }
          const spotted = new Set(); let moveSeq = 0;
          // when a part was last moved: by its id, or (no id) by the element, held weakly
          const movedIds = new Map(), movedEls = new WeakMap();
          const movedAt = { get: k => typeof k === 'string' ? movedIds.get(k) : movedEls.get(k), set: (k, v) => { if (typeof k === 'string') movedIds.set(k, v); else movedEls.set(k, v); } };
          const spotKey = n => n.dataset.czId || n;   // a part by its id (its floating copy shares it), else the element itself (no id given)
          // a node off the page lets go of the parsed file it was paired with (a page kept no copies of old files)
          function unlink(n) {
            const w = document.createTreeWalker(n, NodeFilter.SHOW_ALL);
            for (let k = n; k; k = w.nextNode()) { delete k.__f; delete k.__fNow; delete k.__base; }
          }
          function markSpot(el, where) {
            for (const o of spotted) if (o !== el && o.__spot && o.__spot.ref && (o.__spot.ref === el || el.contains(o.__spot.ref) || o.__spot.ref.contains(el))) delete o.__spot;
            for (const o of [...spotted]) if (!o.isConnected) spotted.delete(o);
            ++moveSeq; movedAt.set(spotKey(el), moveSeq);
            el.__spot = spotOf(el, where); el.__spot.at = moveSeq; el.__spot.refId = el.__spot.ref && el.__spot.ref.dataset ? spotKey(el.__spot.ref) : null; spotted.add(el);
          }
          // where the user's spot is now: by the neighbour it was dropped next to, while the page still has it
          function spotNow(sp) {
            const at = sp.spot, ref = at.ref;
            if (!ref || !ref.isConnected || at.where && (at.where.pin || at.where.abs) || ref.classList.contains('__cz_gone')) return { x: at.x, y: at.y };
            const q = pageRect(ref);
            // the window's width changed (the layout reflowed): right after the neighbour, beside it if there's room, else under it
            if (at.sib && at.vw && Math.abs(innerWidth - at.vw) > 40) {
              const gapX = at.x - (at.rx + at.rw), gapY = at.y - (at.ry + at.rh), right = scrollX + document.documentElement.clientWidth;
              const p = q.x + q.w + Math.max(0, gapX) + Math.min(at.w, q.w) <= right && gapX >= -2 ? { x: q.x + q.w + Math.max(0, gapX), y: q.y } : { x: q.x, y: q.y + q.h + Math.max(0, Math.min(gapY, 40)) };
              p.w = Math.min(at.w, Math.max(40, right - p.x - 4)); return p;
            }
            return { x: at.x + q.x - at.rx, y: at.y + q.y - at.ry };
          }
          let lastSpots = null;
          // the page part these words (or this id) name: the deepest one, never an ancestor that merely starts with them
          function findPart(id, words, tag, cls) {
            if (id) { const n = document.querySelector('[data-cz-id="' + CSS.escape(id) + '"]:not(#' + LAYER + ' *):not(.__cz_gone):not(.__cz_ghost)'); if (n) return n; }
            if (!words) return null;
            const all = [...document.body.querySelectorAll('*')].filter(n => !n.closest('#' + LAYER) && !SKIP(n) && !n.closest('[id^=__cz_]') && firstWords(n).startsWith(words));
            // what was added was a <div class="plan">: that one (its <h3> starts with the same words), the outermost such
            if (tag) {
              const kind = all.filter(n => n.tagName === tag && (!cls || noCz(n.getAttribute('class')).split(/\s+/).some(c => cls.split(/\s+/).includes(c))));
              const k = kind.length ? kind : all.filter(n => n.tagName === tag);
              const top = k.find(n => !k.some(o => o !== n && o.contains(n)));
              if (top) return top;
            }
            return all.find(n => !all.some(o => o !== n && n.contains(o))) || null;
          }
          // the part as the page lays it out: out of wrappers that hold only it (the agent put it in a <div> of its own)
          function outerOf(real, where) {
            let n = real;
            const ref = where && where.ref && where.ref.id ? document.querySelector('[' + (where.ref.idAttr || 'data-cz-id') + '="' + CSS.escape(where.ref.id) + '"]:not(#' + LAYER + ' *)') : null;
            const par = where && where.parent && where.parent.id ? document.querySelector('[' + (where.parent.idAttr || 'data-cz-id') + '="' + CSS.escape(where.parent.id) + '"]:not(#' + LAYER + ' *)') : null;
            while (n.parentElement && n.parentElement !== document.body && n.parentElement !== par && [...n.parentElement.children].filter(inFlow).length === 1 && !(ref && n.parentElement.contains(ref))) n = n.parentElement;
            return n;
          }
          // the part is where the user put it: its neighbour on the side they chose is the one they dropped it next to
          // a node remembered for a part is still that part: the morph reuses nodes in place, so after the agent reorders, the
          // node may now hold another part (its id, else its first words, tell)
          function sameAs(n, l) {
            if (!l) return true;
            if (l.id) { const v = n.getAttribute(l.idAttr || 'data-cz-id'); if (v != null) return v === l.id; }
            return !l.text || firstWords(n).startsWith(String(l.text).slice(0, 30));
          }
          function inPlace(real, where) {
            if (!where) return true;
            const at = where.pin || where.abs;
            if (at) { const q = pageRect(real); return Math.abs(q.x - at.px) <= 12 && Math.abs(q.y - at.py) <= 12; }
            const step = n => { let k = n; do { k = where.after ? k.previousElementSibling : k.nextElementSibling; } while (k && !inFlow(k)); return k; };
            const sib = step(outerOf(real, where));
            if (!where.ref) return !sib || !where.after;
            if (!sib) return false;
            const ref = where.ref;
            // the very neighbour it was dropped next to, while the page still has it; else by its id, else its words
            const s0 = where.__s && where.__s.ref;
            const refEl = s0 && s0.isConnected && !s0.closest('#' + LAYER) && !s0.classList.contains('__cz_gone') && sameAs(s0, ref) ? s0 : null;
            if (refEl && sib === refEl) return true;
            if (!refEl && !ref.id) return firstWords(sib).startsWith((ref.text || '').slice(0, 30));
            if (!refEl && sib.getAttribute(ref.idAttr || 'data-cz-id') === ref.id) return true;
            // a wrapper of the neighbour counts only when the neighbour is its edge on the part's side (the agent wrapped
            // it): before it, the wrapper starts with it; after it, the wrapper ends with it
            // (a wrapper the agent made inside the container it was dropped in, never that container itself)
            const P = where.__s && where.__s.parent;
            if (refEl && P && P.isConnected && !(P !== sib && P.contains(sib))) return false;
            const inner = refEl ? (sib.contains(refEl) ? refEl : null) : sib.querySelector('[' + (ref.idAttr || 'data-cz-id') + '="' + CSS.escape(ref.id) + '"]');
            if (!inner) return false;
            for (let n = inner; n !== sib; n = n.parentElement) {
              const kids = [...n.parentElement.children].filter(inFlow);
              if ((where.after ? kids[kids.length - 1] : kids[0]) !== n) return false;
            }
            return true;
          }
          function keepSpot(spots) {
            lastSpots = spots;
            for (const sp of spots) {
              const found = sp.node && sp.node.isConnected && !sp.node.classList.contains('__cz_gone') ? sp.node : findPart(sp.id, sp.words, sp.tag, sp.cls);
              if (!found) continue;
              const real = sp.node === found ? found : outerOf(found, sp.spot.where);
              if (inPlace(real, sp.spot.where)) continue;
              const now = spotNow(sp);
              const r = real.getBoundingClientRect(), dx = Math.round(r.left + scrollX - now.x), dy = Math.round(r.top + scrollY - now.y);
              // right where the preview showed it (the agent wrote it its own way): nothing to keep
              const inner = found.getBoundingClientRect(), dxi = Math.round(inner.left + scrollX - now.x), dyi = Math.round(inner.top + scrollY - now.y);
              if (Math.abs(dx) <= 4 && Math.abs(dy) <= 4 || Math.abs(dxi) <= 4 && Math.abs(dyi) <= 4) continue;
              sp.w = now.w || sp.spot.w; sp.h = sp.spot.h;
              const g = document.createElement('div'); g.id = '__cz_spot';
              g.setAttribute('style', 'position:absolute;z-index:2147483645;pointer-events:none;border:1.5px dashed #22D3EE;border-radius:6px;left:' + now.x + 'px;top:' + now.y + 'px;width:' + sp.w + 'px;height:' + sp.h + 'px');
              const c = document.createElement('div'); c.id = '__cz_spotchip'; c.textContent = 'You put "' + (sp.words || 'it').slice(0, 24) + '" here · Keep my spot';
              c.setAttribute('style', 'position:absolute;z-index:2147483646;cursor:pointer;padding:3px 9px;border-radius:999px;font:12px Segoe UI,sans-serif;background:#0E7490;color:#fff;left:' + now.x + 'px;top:' + Math.max(0, now.y - 24) + 'px');
              chipKeys(c);
              c.onmousedown = ours(ev => { ev.preventDefault(); ev.stopPropagation(); g.remove(); c.remove();
                if (!real.isConnected) { window.__czApi.status('It isn\'t on the page any more.', false, 2500); return; }
                // the neighbours as the page has them now: the very nodes while they're still those parts, else found by their words
                const w0 = sp.spot.where, s0 = w0 && w0.__s;
                let fresh = w0;
                try {
                  if (w0 && !w0.pin && !w0.abs && s0) {
                    const rn = !w0.ref ? null : s0.ref && s0.ref.isConnected && sameAs(s0.ref, w0.ref) ? s0.ref : findPart(w0.ref.idAttr === 'data-cz-id' ? w0.ref.id : null, w0.ref.text, (w0.ref.tag || '').toUpperCase(), w0.ref.cls);
                    const pn = rn ? rn.parentElement : s0.parent && s0.parent.isConnected ? s0.parent : null;
                    if (pn && rn !== real && !(rn && real.contains(rn)) && (rn || !w0.ref)) fresh = whereOf({ parent: pn, ref: rn, after: w0.after, rowish: s0.rowish });
                  }
                } catch (e) {}
                own(real, intent({ kind: 'spot', loc: loc(real), where: fresh, dx, dy })); real.dataset.czPending = real.dataset.czPending || 'style';
                real.__spot = sp.spot; });   // checked again when the agent is done
              document.querySelectorAll('#__cz_spot,#__cz_spotchip').forEach(n => n.remove());   // one chip at a time: the newest
              document.documentElement.appendChild(g); document.documentElement.appendChild(c);
              setTimeout(() => { g.remove(); c.remove(); }, 9000);
              break;
            }
          }
          // a chip is a button for the keyboard and screen readers: Tab reaches it, Enter or Space answers it
          function chipKeys(c) {
            c.setAttribute('role', 'button'); c.tabIndex = 0; c.setAttribute('dir', 'ltr');
            c.addEventListener('keydown', ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); ev.stopPropagation(); c.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true })); } });
          }
          // "Ask again": what the page doesn't show yet, one click (never by itself)
          function offerAgain(fails, retry) {
            const old = document.getElementById('__cz_again'); if (old) old.remove();
            if (!fails || !fails.length) return;
            const c = document.createElement('div'); c.id = '__cz_again';
            c.textContent = retry ? 'Not done: ' + fails.map(f => f.fact).join('; ') + '  ·  Try again' : 'Not as asked: ' + fails.map(f => f.fact).join('; ') + '  ·  Ask again';
            c.setAttribute('style', 'position:fixed;right:14px;bottom:56px;max-width:min(460px,70vw);z-index:2147483647;cursor:pointer;padding:7px 13px;border-radius:12px;font:12.5px/1.4 Segoe UI,sans-serif;color:#1F2937;background:#FDE68A;box-shadow:0 4px 16px rgba(0,0,0,.2)');
            chipKeys(c);
            c.onmousedown = ours(ev => { ev.preventDefault(); ev.stopPropagation(); c.remove(); post({ t: 'again', fails }); });
            document.body.appendChild(c); placeAgain();
            setTimeout(() => c.remove(), 20000);
          }
          function placeAgain() {
            const c = document.getElementById('__cz_again'); if (!c) return;
            const s = document.getElementById('__cz_status');
            c.style.bottom = (s ? Math.max(56, Math.round(innerHeight - s.getBoundingClientRect().top + 8)) : 56) + 'px';
          }
          let stNote = null, stWork = null, stSub = null;
          function stRender(bar) {
            let s = document.getElementById('__cz_status');
            const text = stNote ? stNote.text : stSub ? stSub.text : stWork;
            if (!text) { if (s) s.remove(); return; }
            if (!s) { s = document.createElement('div'); s.id = '__cz_status'; s.setAttribute('role', 'status'); s.setAttribute('aria-live', 'polite'); document.body.appendChild(s); }
            s.textContent = text;
            const under = stNote ? [stSub && stSub.text, stWork].filter(Boolean).join('\n') : stSub ? stWork || '' : '';
            if (under) s.dataset.work = under; else s.removeAttribute('data-work');
            if (bar && !stNote) {
              const b = document.createElement('i');
              b.setAttribute('style', 'position:absolute;left:10px;right:10px;bottom:3px;height:2px;border-radius:2px;background:#C4B5FD;transform-origin:left;transition:transform ' + bar + 'ms linear');
              s.appendChild(b); requestAnimationFrame(() => requestAnimationFrame(() => { b.style.transform = 'scaleX(0)'; }));
            }
            s.setAttribute('style', 'position:fixed;right:14px;bottom:14px;overflow:hidden;max-width:min(420px,70vw);z-index:2147483647;padding:7px 13px;border-radius:12px;white-space:pre-line;' +
              'font:12.5px/1.4 Segoe UI,sans-serif;color:#fff;box-shadow:0 4px 16px rgba(0,0,0,.28);pointer-events:none;background:' + (!stNote || stNote.busy ? '#5B21B6' : '#1F2937'));
            placeAgain();
          }
          // a short message at the bottom of the canvas (what didn't work, tips)
          function toast(msg, bad, ms) {
            let t = document.getElementById('__cz_toast');
            if (!t) { t = document.createElement('div'); t.id = '__cz_toast'; document.body.appendChild(t); }
            t.textContent = msg;
            t.setAttribute('style', 'position:fixed;left:50%;bottom:16px;transform:translateX(-50%);max-width:80%;z-index:2147483647;padding:8px 14px;' +
              'border-radius:8px;font:13px Segoe UI,sans-serif;color:#fff;box-shadow:0 4px 18px rgba(0,0,0,.35);pointer-events:none;background:' + (bad ? '#B3261E' : '#1F2937'));
            clearTimeout(t.__h); t.__h = setTimeout(() => t.remove(), ms || 3500);
          }
          // what the agent just changed glows for a moment
          function flash(n) { if (!n || n.nodeType !== 1) return; n.classList.add('__cz_flash'); setTimeout(() => { n.classList.remove('__cz_flash'); if (!n.classList.length) n.removeAttribute('class'); }, 1400); }
          // an added element kept in Computah's wrapper div: once in the page, the element itself (a <li> stays a list
          // item, a <button> stays inline), with the size the user gave the wrapper
          function unwrap(el) {
            if (!el || !el.dataset.czWrap || el.children.length !== 1 || [...el.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) return el;
            const c = el.firstElementChild;
            c.dataset.czId = el.dataset.czId; c.dataset.czAdded = '1';
            ['czStyle', 'czFrom'].forEach(k => { if (el.dataset[k] !== undefined) c.dataset[k] = el.dataset[k]; });
            if ((el.style.width && !c.style.width) || (el.style.height && !c.style.height)) c.style.boxSizing = 'border-box';   // the size given is its outer size
            if (el.style.width && !c.style.width) c.style.width = el.style.width;
            if (el.style.height && !c.style.height) c.style.height = el.style.height;
            // what was styled on the wrapper (older canvases, the agent) goes to the element
            for (const p of el.style) if (!/^(position|left|top|width|height)$/.test(p) && !c.style.getPropertyValue(p)) c.style.setProperty(p, el.style.getPropertyValue(p));
            if (el.classList.contains('__cz_sel')) c.classList.add('__cz_sel');
            el.replaceWith(c); return c;
          }
          // The style panel (S, or right-click > Style…): the selected element's size, spacing, type, colours and shape,
          // written as its inline style. It changes the element where it is (baked ones stay put); each change is one
          // undo step. Lives in a shadow root so the page's CSS can't touch it; never saved.
          let insp = null, inspEl = null;
          const skipped = new Set();   // parts a morph left alone (waiting, being edited): see morph
          // the page threw away the part being styled (its script redrew it): the panel closes
          const inspGone = () => {
            if (!insp || !inspEl || inspEl.isConnected) return;
            delete inspEl.__unsent; inspect(null);
            window.__czApi.status('The page redrew that part: select it again to style it.', false, 3500);
          };
          const FIELDS = [
            ['W', 'width', 'text'], ['H', 'height', 'text'], ['Padding', 'padding', 'text'], ['Gap', 'gap', 'text', 'box'],
            ['Radius', 'border-radius', 'text'], ['Font size', 'font-size', 'text'], ['Weight', 'font-weight', 'select', null, ['', '300', '400', '500', '600', '700', '800']],
            ['Text', 'color', 'color'], ['Fill', 'background-color', 'color'], ['Border', 'border', 'text'],
            ['Shadow', 'box-shadow', 'select', null, ['', 'none', '0 1px 3px rgba(0,0,0,.2)', '0 4px 14px rgba(0,0,0,.18)', '0 12px 32px rgba(0,0,0,.22)']]
          ];
          const hex = c => { const m = /rgba?\((\d+),\s*(\d+),\s*(\d+)/.exec(c || ''); return m ? '#' + [m[1], m[2], m[3]].map(v => (+v).toString(16).padStart(2, '0')).join('') : (/^#[0-9a-f]{6}$/i.test(c || '') ? c : '#000000'); };
          // a style change, on the element and (when it is a page part lifted out) on the style it gets back in the page
          const UNITLESS = /^(opacity|z-index|font-weight|line-height|flex-grow|flex-shrink|order|zoom|flex)$/;
          const computedFor = (prop, v) => { const p = document.createElement('div'); p.style.setProperty(prop, v); document.body.appendChild(p); const c = getComputedStyle(p).getPropertyValue(prop); p.remove(); return c.trim(); };
          function setStyle(el, prop, value, send) {
            if (value && /^-?\d*\.?\d+$/.test(String(value).trim()) && !UNITLESS.test(prop)) value = String(value).trim() + 'px';
            const inPage = !el.closest('#' + LAYER);
            if (inPage && value && !CSS.supports(prop, value)) {
              if (send !== false) window.__czApi.status('"' + value + '" isn\'t a value ' + prop + ' takes.', true, 3000);
              return;
            }
            if (inPage) {
              el.__before = el.__before || {}; if (!('style' in el.__before)) el.__before.style = el.getAttribute('style');
              el.__was = el.__was || {}; if (!(prop in el.__was)) el.__was[prop] = sidesOf(el, prop) || restingValue(el, prop);
            }
            const was = inPage ? el.__was[prop] : '';
            const floatingSize = isOverlay(el) && el.dataset.czStyle !== undefined && /^(width|height)$/.test(prop) && !/px$/.test(value || '');
            const win = inPage ? ruleFor(el, prop) : null;
            const anim = inPage ? animOf(el, prop) : null;
            if (!floatingSize) { if (value === '' || value == null) el.style.removeProperty(prop); else el.style.setProperty(prop, value, win && win.imp || anim ? 'important' : ''); }
            // a fill under a gradient or picture wouldn't show: the picture goes too (and the request says so)
            if (inPage && prop === 'background-color' && value && !('img' in el.__was)) el.__was.img = getComputedStyle(el).backgroundImage;
            if (inPage && prop === 'background-color' && el.__was.img && el.__was.img !== 'none') { if (value) el.style.setProperty('background-image', 'none'); else el.style.removeProperty('background-image'); }
            if (el.dataset.czStyle !== undefined) {
              const t = document.createElement('div'); t.setAttribute('style', el.dataset.czStyle);
              if (value === '' || value == null) t.style.removeProperty(prop); else t.style.setProperty(prop, value);
              el.dataset.czStyle = t.getAttribute('style') || '';
            }
            showGrip(el);
            if (!inPage) return;
            // the value it already has (a swatch of its own colour): nothing to ask
            const same = value && !anim && el.__was[prop] === measure(el, prop) && !(el.__was.img && el.__was.img !== 'none' && prop === 'background-color') && !(el.__sent && prop in el.__sent);
            if (same && send !== false) { if (el.__unsent) delete el.__unsent[prop]; if (!el.__sent && !(el.__unsent && Object.keys(el.__unsent).length) && el.dataset.czPending === 'style' && !ridsOf(el).length) unpend(el); return; }
            if (!el.dataset.czPending) el.dataset.czPending = 'style';
            if (send === false) { (el.__unsent = el.__unsent || {})[prop] = value || ''; return; }
            if (el.__unsent) delete el.__unsent[prop];
            if ((value && !CSS.supports(prop, value)) || el.__sent && el.__sent[prop] === (value || '')) return;
            (el.__sent = el.__sent || {})[prop] = value || '';
            lastStyle = { el, prop, value: value || '', rule: win && win.sel ? win : null };
            own(el, intent({ kind: 'style', loc: loc(el), prop, value: value || '', was, rule: win && win.sel ? win : null, inline: win && win.inline || undefined, anim: anim || undefined, logical: logicalOf(el, prop) || undefined,
                             mixed: win && win.mixed || undefined, img: prop === 'background-color' && el.__was.img && el.__was.img !== 'none' ? true : undefined }));
            if (lastStyle.rule && lastStyle.rule.count > 1) hint('tab', 'Tab: the same for all ' + lastStyle.rule.count + ' sharing ' + lastStyle.rule.sel);
          }
          let lastStyle = null, press = null, suppressClick = false, lastChanged = [], pointing = false, ptBase = 0;   // ptBase: points made before a reload   // Tab in the pause: the same change for every element sharing its rule
          const styleTarget = el => el && el.dataset.czWrap && el.children.length === 1 ? el.firstElementChild : el;
          function inspect(el) {
            el = styleTarget(el);
            // leaving an element (closing the panel, another selection): what was typed into it is done
            if (inspEl && inspEl !== el && inspEl.__unsent) { const u = inspEl.__unsent; delete inspEl.__unsent; for (const k in u) setStyle(inspEl, k, u[k]); }
            inspEl = el;
            if (!el) { if (insp) insp.remove(); insp = null; return; }
            if (!el.closest('#' + LAYER) && made.has(el) && !el.__mark) el.__mark = markOf(el);
            if (!insp) {
              insp = document.createElement('div'); insp.id = '__cz_insp';
              insp.setAttribute('style', 'position:fixed;top:12px;z-index:2147483647');
              const root = insp.attachShadow({ mode: 'open' });
              root.innerHTML = '<style>.p{width:238px;background:#1C1D24;color:#E6E8EE;font:12px Segoe UI,sans-serif;border:1px solid #3A3D4A;border-radius:10px;padding:10px;box-shadow:0 8px 28px rgba(0,0,0,.4)}' +
                '.h{display:flex;justify-content:space-between;align-items:center;margin-bottom:8px;font-weight:600}.h b{font-weight:600;overflow:hidden;white-space:nowrap;text-overflow:ellipsis;max-width:190px}' +
                '.x{cursor:pointer;opacity:.7;border:0;background:none;color:inherit;font-size:14px}.r{display:flex;align-items:center;gap:6px;margin:4px 0}.r label{width:62px;opacity:.75}' +
                '.r input,.r select{flex:1;min-width:0;background:#2A2C36;color:#E6E8EE;border:1px solid #3A3D4A;border-radius:6px;padding:3px 6px;font:12px Segoe UI,sans-serif}' +
                '.r input[type=color]{padding:0;height:22px;flex:0 0 34px}.sw{display:flex;flex-wrap:wrap;gap:3px;flex:1}.sw i{width:14px;height:14px;border-radius:4px;cursor:pointer;border:1px solid #0006}</style>' +
                '<div class="p"><div class="h"><b class="t"></b><button class="x" title="Close (Esc)">✕</button></div><div class="f"></div></div>';
              root.querySelector('.x').onclick = ours(() => inspect(null));
              document.body.appendChild(insp);
            }
            const er0 = el.getBoundingClientRect(), leftSide = er0.left + er0.width / 2 > innerWidth / 2;
            insp.style.left = leftSide ? '12px' : ''; insp.style.right = leftSide ? '' : '12px'; insp.style.top = '12px';
            requestAnimationFrame(() => {
              // where it covers the least of the part: a corner of the window, or just above or below the part
              if (!insp || !el.isConnected) return;
              insp.style.maxHeight = ''; insp.style.overflowY = '';
              let pr = insp.getBoundingClientRect(); const er = el.getBoundingClientRect(), w = pr.width;
              // a short window: it fits in the room above or below the part (scrolling) rather than over it
              const below = innerHeight - er.bottom - 20, above = er.top - 20, room = Math.max(below, above);
              if (pr.height > room && room >= 220 && (pr.left < er.right && pr.right > er.left)) {
                insp.style.maxHeight = Math.round(room) + 'px'; insp.style.overflowY = 'auto';
                insp.style.top = Math.round(below >= above ? er.bottom + 8 : er.top - room - 8) + 'px';
                return;
              }
              const h = pr.height;
              const tops = [12, innerHeight - h - 12, er.bottom + 8, er.top - h - 8].filter(t => t >= 0 && t + h <= innerHeight);
              let best = null;
              for (const left of [12, innerWidth - w - 12]) for (const top of tops) {
                const ox = Math.max(0, Math.min(left + w, er.right) - Math.max(left, er.left)), oy = Math.max(0, Math.min(top + h, er.bottom) - Math.max(top, er.top));
                if (!best || ox * oy < best.o) best = { o: ox * oy, left, top };
              }
              if (best) { insp.style.right = ''; insp.style.left = Math.round(best.left) + 'px'; insp.style.top = Math.round(best.top) + 'px'; }
            });
            const root = insp.shadowRoot, f = root.querySelector('.f');
            root.querySelector('.t').textContent = label(el);
            f.innerHTML = '';
            const cs = getComputedStyle(el), boxy = cs.display.includes('flex') || cs.display.includes('grid');
            let swatches = [];
            try { const tk = window.__czApi.tokens(), rs = getComputedStyle(document.documentElement);
                  swatches = tk.vars.map(v => v.split(':')[0]).map(n => ({ css: 'var(' + n + ')', show: rs.getPropertyValue(n).trim() })).filter(s => s.show && !/^(inherit|initial|unset|transparent)$/.test(s.show) && CSS.supports('color', s.show)).slice(0, 8);
                  if (!swatches.length) swatches = tk.colors.concat(tk.backgrounds).slice(0, 8).map(c => ({ css: c, show: c })); } catch (e) {}
            for (const [name, prop, kind, only, opts] of FIELDS) {
              if (only === 'box' && !boxy) continue;
              const row = document.createElement('div'); row.className = 'r';
              const lab = document.createElement('label'); lab.textContent = name; row.appendChild(lab);
              let input;
              if (kind === 'select') { input = document.createElement('select'); opts.forEach(o => { const op = document.createElement('option'); op.value = o; op.textContent = o || '(page)'; input.appendChild(op); }); input.value = el.style.getPropertyValue(prop) || ''; }
              else { input = document.createElement('input'); input.type = kind; }
              if (kind === 'color') input.value = hex(cs.getPropertyValue(prop));
              if (kind === 'text') { input.value = el.style.getPropertyValue(prop); input.placeholder = cs.getPropertyValue(prop).replace(/(\d+\.\d+)px/g, (m0, v) => Math.round(+v) + 'px'); }
              input.dataset.prop = prop; input.setAttribute('aria-label', name);
              input.addEventListener('input', ours(() => { setStyle(inspEl, prop, input.value.trim(), kind !== 'text'); save(); }));
              input.addEventListener('change', ours(() => { setStyle(inspEl, prop, input.value.trim()); save(); }));
              input.addEventListener('keydown', ours(e => {
                if (e.key === 'Enter') { setStyle(inspEl, prop, input.value.trim()); save(); }
                if (e.key === 'Escape') { if (inspEl.style.getPropertyValue(prop) !== '' || input.value.trim()) setStyle(inspEl, prop, input.value.trim()); save(); inspect(null); }
                e.stopPropagation();
              }));
              row.appendChild(input);
              // back to the page's own value for this property
              const reset = document.createElement('button'); reset.className = 'x'; reset.textContent = '↺'; reset.title = 'Back to the page\'s value'; reset.setAttribute('aria-label', name + ': back to the page\'s value');
              reset.onclick = ours(() => { setStyle(inspEl, prop, ''); save(); inspect(inspEl); });
              row.appendChild(reset);
              if (kind === 'color' && swatches.length) {
                const sw = document.createElement('div'); sw.className = 'sw';
                swatches.forEach(s => { const i = document.createElement('i'); i.style.background = s.show; i.title = s.css; i.tabIndex = 0; i.setAttribute('role', 'button'); i.setAttribute('aria-label', name + ' ' + s.css); i.onclick = ours(() => { setStyle(inspEl, prop, s.css); save(); input.value = hex(getComputedStyle(inspEl).getPropertyValue(prop)); }); i.onkeydown = ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); ev.stopPropagation(); i.click(); } }; sw.appendChild(i); });
                const wrap = document.createElement('div'); wrap.className = 'r'; wrap.appendChild(document.createElement('label')); wrap.appendChild(sw);
                f.appendChild(row); f.appendChild(wrap); continue;
              }
              f.appendChild(row);
            }
          }
          // Snapping while an overlay is dragged: its edges and centre catch the edges and centres of the page's blocks
          // and of other overlays within 6 px, with magenta guides and the gap to that element. Alt: no snapping.
          function snapTargets(el) {
            const out = [], vw = innerWidth, vh = innerHeight;
            for (const n of document.body.querySelectorAll('*')) {
              if (out.length > 400) break;
              if (n === el || el.contains(n) || n.contains(el) || SKIP(n) || n.closest('#__cz_insp,#__cz_guides')) continue;
              const r = n.getBoundingClientRect();
              if (r.width < 8 || r.height < 8 || r.bottom < -200 || r.top > vh + 200 || r.right < -200 || r.left > vw + 200) continue;
              if (r.width >= vw - 2 && r.height >= vh - 2) continue;   // the page itself
              out.push({ l: r.left + scrollX, t: r.top + scrollY, r: r.right + scrollX, b: r.bottom + scrollY });
            }
            return out;
          }
          function snap(d, x, y, w, h) {
            const T = 6;
            let bx = null, by = null;
            for (const c of d.targets) {
              for (const [mine, off] of [[x, 0], [x + w / 2, w / 2], [x + w, w]])
                for (const theirs of [c.l, (c.l + c.r) / 2, c.r]) { const dd = theirs - mine; if (Math.abs(dd) <= T && (!bx || Math.abs(dd) < Math.abs(bx.dd))) bx = { dd, at: theirs, c }; }
              for (const [mine, off] of [[y, 0], [y + h / 2, h / 2], [y + h, h]])
                for (const theirs of [c.t, (c.t + c.b) / 2, c.b]) { const dd = theirs - mine; if (Math.abs(dd) <= T && (!by || Math.abs(dd) < Math.abs(by.dd))) by = { dd, at: theirs, c }; }
            }
            if (bx) x += bx.dd; if (by) y += by.dd;
            drawGuides(bx, by, x, y, w, h);
            return { x, y };
          }
          function drawGuides(bx, by, x, y, w, h) {
            let g = document.getElementById('__cz_guides');
            if (!g) { g = document.createElement('div'); g.id = '__cz_guides'; g.setAttribute('style', 'position:absolute;left:0;top:0;width:0;height:0;z-index:2147483646;pointer-events:none'); document.body.appendChild(g); }
            g.innerHTML = '';
            const line = (l, t, ww, hh) => { const d = document.createElement('div'); d.setAttribute('style', `position:absolute;left:${l}px;top:${t}px;width:${ww}px;height:${hh}px;background:#22D3EE`); g.appendChild(d); };
            const tag = (l, t, text) => { const d = document.createElement('div'); d.textContent = text; d.setAttribute('style', `position:absolute;left:${l}px;top:${t}px;transform:translate(-50%,-50%);background:#0891B2;color:#fff;font:11px Segoe UI,sans-serif;padding:1px 5px;border-radius:4px`); g.appendChild(d); };
            if (bx) {
              const top = Math.min(y, bx.c.t), bot = Math.max(y + h, bx.c.b);
              line(bx.at, top, 1, bot - top);
              const gap = y > bx.c.b ? y - bx.c.b : bx.c.t > y + h ? bx.c.t - (y + h) : null;
              if (gap != null) tag(bx.at, y > bx.c.b ? bx.c.b + gap / 2 : y + h + gap / 2, Math.round(gap) + ' px');
            }
            if (by) {
              const left = Math.min(x, by.c.l), right = Math.max(x + w, by.c.r);
              line(left, by.at, right - left, 1);
              const gap = x > by.c.r ? x - by.c.r : by.c.l > x + w ? by.c.l - (x + w) : null;
              if (gap != null) tag(x > by.c.r ? by.c.r + gap / 2 : x + w + gap / 2, by.at, Math.round(gap) + ' px');
            }
          }
          function hideGuides() { const g = document.getElementById('__cz_guides'); if (g) g.remove(); }
          // copy / paste / duplicate (Ctrl+C / V / D): a copy pastes as a new overlay at the pointer, with new ids
          let clip = null;
          function cleanCopy(el) {
            const c = el.cloneNode(true);
            if (el.dataset.czStyle !== undefined) { if (el.dataset.czStyle) c.setAttribute('style', el.dataset.czStyle); else c.removeAttribute('style'); }
            [c, ...c.querySelectorAll('*')].forEach(n => {
              n.classList && n.classList.remove('__cz_sel', '__cz_flash'); if (n.classList && !n.classList.length) n.removeAttribute('class');
              ['data-cz-id', 'data-cz-style', 'data-cz-from', 'data-cz-added', 'data-cz-wrap', 'data-cz-tmp', 'data-cz-li'].forEach(a => n.removeAttribute(a));
            });
            if (el.dataset.czWrap) { ['position', 'left', 'top'].forEach(p => c.style.removeProperty(p)); return { html: c.innerHTML, w: el.offsetWidth, h: el.offsetHeight }; }
            ['position', 'left', 'top', 'margin'].forEach(p => c.style.removeProperty(p));
            return { html: c.outerHTML, w: el.offsetWidth, h: el.offsetHeight };
          }
          let selNode = null;
          const markOf = el => {
            const p = el.parentElement; if (!p) return null;
            return { parent: p, idx: [...p.children].indexOf(el), tag: el.tagName, cls: noCz(el.getAttribute('class')), words: firstWords(el).replace(/\d+/g, '#') };
          };
          // the page's script threw the part away and drew it again: its new self (same place, kind and words, numbers aside)
          function redrawnOf(old) {
            const m = old.__mark; if (!m || !m.parent.isConnected) return null;
            const kids = [...m.parent.children].filter(k => !(k.id || '').startsWith('__cz_'));
            const same = k => k.tagName === m.tag && noCz(k.getAttribute('class')) === m.cls;
            const n = kids.find(k => same(k) && firstWords(k).replace(/\d+/g, '#') === m.words) || (kids[m.idx] && same(kids[m.idx]) ? kids[m.idx] : null);
            if (!n || n.__mark) return null;
            // what the user did to it goes along: the style shown, what was asked and what's waiting
            if (old.__sent) for (const p in old.__sent) { if (old.__sent[p]) n.style.setProperty(p, old.__sent[p]); else n.style.removeProperty(p); }
            if (old.__unsent) for (const p in old.__unsent) { if (old.__unsent[p]) n.style.setProperty(p, old.__unsent[p]); }
            ['__sent', '__unsent', '__was', '__before'].forEach(k => { if (old[k]) n[k] = old[k]; });
            ['data-cz-pending', 'data-cz-rid', 'data-cz-rids', 'data-cz-id', 'data-cz-live'].forEach(a => { if (old.hasAttribute(a) && !n.hasAttribute(a)) n.setAttribute(a, old.getAttribute(a)); });
            n.__mark = markOf(n);
            return n;
          }
          function followRedraw() {
            if (inspEl && !inspEl.isConnected && inspEl.__mark) { const n = redrawnOf(inspEl); if (n) { inspEl = n; if (selNode && !selNode.isConnected) { selNode = n; n.classList.add('__cz_sel'); } } }
            if (selNode && !selNode.isConnected && selNode.__mark) { const n = redrawnOf(selNode); if (n) { selNode = n; n.classList.add('__cz_sel'); } }
          }
          function selectEl(el) {
            document.querySelectorAll('.__cz_sel').forEach(n => { n.classList.remove('__cz_sel'); if (!n.classList.length) n.removeAttribute('class'); });
            if (el) el.classList.add('__cz_sel');
            selNode = el || null;
            if (el && !el.closest('#' + LAYER) && made.has(el)) el.__mark = markOf(el);
            if (insp && el && styleTarget(el) !== inspEl) inspect(el);   // the panel follows the selection
            if (insp && !el) inspect(null);                               // nothing selected: nothing to style
          }
          // Alt held: the box of the part under the pointer (the one Alt's chat would be about), with its name; it
          // follows the pointer and goes when Alt is let go, another key is pressed, a click or the window's blur
          let altBox = null, altOn = false;
          function showAltBox(on) {
            altOn = on;
            if (!on) { if (altBox) altBox.style.display = 'none'; return; }
            if (!altBox) {
              altBox = document.createElement('div'); altBox.id = '__cz_altbox';
              altBox.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483646;box-sizing:border-box;border:2px solid #4c8dff;background:rgba(76,141,255,.08);border-radius:3px;display:none';
              const tag = document.createElement('div');
              tag.style.cssText = 'position:absolute;left:-2px;bottom:100%;margin-bottom:2px;padding:1px 6px;font:600 11px/16px system-ui,sans-serif;color:#fff;background:#4c8dff;border-radius:3px;white-space:nowrap;max-width:320px;overflow:hidden;text-overflow:ellipsis';
              altBox.appendChild(tag);
              document.documentElement.appendChild(altBox);
            }
            const el = hovered && hovered.isConnected ? hovered : null;
            if (!el) { altBox.style.display = 'none'; return; }
            const r = el.getBoundingClientRect();
            Object.assign(altBox.style, { display: 'block', left: r.left + 'px', top: r.top + 'px', width: Math.max(r.width, 2) + 'px', height: Math.max(r.height, 2) + 'px' });
            const tag = altBox.firstChild;
            tag.textContent = label(el) || el.tagName.toLowerCase();
            // the name inside the box when there's no room above it (at the top of the window)
            tag.style.bottom = r.top < 20 ? 'auto' : '100%'; tag.style.top = r.top < 20 ? '2px' : 'auto'; tag.style.left = r.top < 20 ? '2px' : '-2px';
          }
          addEventListener('blur', () => showAltBox(false));
          addEventListener('scroll', () => { if (altOn) showAltBox(true); }, true);
          function showGrip(el) {
            if (!grip) return;
            if (!el || !movable(el)) { grip.style.display = 'none'; grip.__for = null; return; }
            const r = pageRect(el);
            grip.style.left = (r.x + r.w - 6) + 'px'; grip.style.top = (r.y + r.h - 6) + 'px'; grip.style.display = 'block'; grip.__for = el;
          }
          // Where a dropped element goes in the page: the smallest container under the drop point that is bigger than
          // the element (a big card dropped on a small one goes beside it, a button dropped in a card goes in it), then
          // next to its nearest child: beside it when that child sits in a row (flex row, grid, wrapped items), above or
          // below it otherwise. Nothing else moves: one insertion, the rest of the page keeps its order.
          const SKIP = n => /^__cz_/.test(n.id) || n.classList.contains('__cz_ghost') || n.classList.contains('__cz_gone') || /^(TEMPLATE|STYLE|SCRIPT|LINK|META)$/.test(n.tagName);
          function inFlow(n) {
            if (SKIP(n)) return false;
            const cs = getComputedStyle(n);
            return cs.display !== 'none' && cs.position !== 'absolute' && cs.position !== 'fixed';
          }
          function textish(n) {
            // a leaf or a run of text: things go beside it, never inside
            if (/^(IMG|INPUT|BUTTON|SELECT|TEXTAREA|SVG|svg|VIDEO|CANVAS|IFRAME|HR|BR|A|LABEL|P|H1|H2|H3|H4|H5|H6|SPAN|STRONG|EM|SMALL|CODE)$/.test(n.tagName)) return true;
            const kids = [...n.children].filter(inFlow);
            if (!kids.length) return true;
            const d = getComputedStyle(n).display;
            if (d.startsWith('inline') && !d.includes('flex') && !d.includes('grid')) return true;
            // only words and inline bits inside (a list item with a link, a label with a span): a run of text
            return kids.every(k => getComputedStyle(k).display === 'inline');
          }
          function slotAt(cx, cy, el, again) {
            // a point outside the view (scrolled away, dragged past the edge): looked at with it scrolled into view
            if (!again && (cx < 0 || cy < 0 || cx >= innerWidth || cy >= innerHeight)) {
              const sx = scrollX, sy = scrollY, px = cx + sx, py = cy + sy;
              scrollTo({ left: px - innerWidth / 2, top: py - innerHeight / 2, behavior: 'instant' });
              const res = slotAt(Math.min(Math.max(px - scrollX, 0), innerWidth - 1), Math.min(Math.max(py - scrollY, 0), innerHeight - 1), el, true);
              scrollTo({ left: sx, top: sy, behavior: 'instant' }); return res;
            }
            const l = layer(), vis = l.style.visibility; l.style.visibility = 'hidden';
            const ind = document.getElementById('__cz_drop'); if (ind) ind.style.display = 'none';
            let under = document.elementsFromPoint(cx, cy).find(n => !SKIP(n) && !n.closest('#__cz_insp,#__cz_guides,#__cz_toast'));
            l.style.visibility = vis;
            if (!under || under === document.documentElement || under.closest('#' + LAYER) || under.id === '__cz_grip') under = document.body;
            // dropped on empty space: the body's or any container's (a full-size wrapper, a hero), not on a part
            const empty = under === document.body || (!textish(under) && !under.closest('a,button,label,input,select,textarea'));
            const er = el ? el.getBoundingClientRect() : { width: 0, height: 0 };
            // a part of the same kind as the one dragged (a card onto a card, its sibling): beside it, never inside it
            const eo = el && el.__orig, ecls = el ? noCz(el.getAttribute('class')) : '';
            const sameKind = n => !!el && n.tagName === el.tagName && (ecls && noCz(n.getAttribute('class')) === ecls || !!eo && n.parentElement === eo.parentElement);
            let box = under, firstBox = null;
            while (box !== document.body && box.parentElement) {
              const br = box.getBoundingClientRect();
              const roomy = br.width >= er.width * 0.9 && br.height * br.width >= er.width * er.height * 1.2;
              if (!textish(box) && !firstBox) firstBox = box;
              if (!textish(box) && roomy && !sameKind(box)) break;
              box = box.parentElement;
            }
            // wider than everything there (a pasted section in a centred page): it still goes where it was dropped, into
            // the innermost layout container there, made to fit it, never to the top or bottom of the whole page
            let fit = false;
            if (box === document.body && firstBox) { box = firstBox; fit = true; }
            const dist = r => Math.hypot(Math.max(r.left - cx, 0, cx - r.right), Math.max(r.top - cy, 0, cy - r.bottom));
            const roomyFor = n => { const r = n.getBoundingClientRect(); return r.width >= er.width * 0.9 && r.height >= er.height * 1.2 && r.width * Math.max(r.height, 1) >= er.width * er.height * 1.5; };
            let kids, best, bd;
            for (let depth = 0; depth < 12; depth++) {
              // a table's rows and sections only hold cells: it goes into the cell nearest the point
              if (/^(TABLE|THEAD|TBODY|TFOOT|TR)$/.test(box.tagName)) {
                const cells = [...box.querySelectorAll('td,th')];
                if (cells.length) { let c0 = cells[0], cd = Infinity; for (const c of cells) { const d = dist(c.getBoundingClientRect()); if (d < cd) { cd = d; c0 = c; } } box = c0; }
              }
              kids = [...box.children].filter(k => k !== el && inFlow(k));
              if (!kids.length) return { parent: box, ref: null, after: false, rowish: false, empty };
              best = kids[0]; bd = Infinity;
              for (const k of kids) { const d = dist(k.getBoundingClientRect()); if (d < bd) { bd = d; best = k; } }
              // dropped in the empty space under (or beside) a column of the layout: it belongs in that column, after
              // its items, not beside the whole column
              const q = best.getBoundingClientRect(), bcs = getComputedStyle(box);
              const inRow = bcs.display.includes('flex') && bcs.flexDirection.startsWith('row') || bcs.display.includes('grid');
              const alongIt = inRow ? cx >= q.left && cx <= q.right && cy > q.bottom : cy >= q.top && cy <= q.bottom;
              // a real column: nothing else of the layout below it (in a grid, the gap between two rows of cards is not
              // "under a column": the card below is there)
              const lastInBand = !kids.some(k => {
                if (k === best) return false;
                const r = k.getBoundingClientRect();
                return inRow ? r.left < q.right - 2 && r.right > q.left + 2 && r.top >= q.bottom - 2
                             : r.top < q.bottom - 2 && r.bottom > q.top + 2;
              });
              const container = !textish(best) && roomyFor(best) && [...best.children].some(inFlow) && !sameKind(best);
              const gridCells = bcs.display.includes('grid') && bcs.gridTemplateColumns.trim().split(/\s+/).length > 1;
              if (container && (bd === 0 || (alongIt && lastInBand && !gridCells))) { box = best; continue; }
              break;
            }
            const brc = best.getBoundingClientRect();
            const cs = getComputedStyle(box);
            // a row: the box lays out in a row, or another child shares the nearest one's line
            const sameLine = kids.some(k => k !== best && (() => { const r = k.getBoundingClientRect(); return r.top < brc.bottom - 2 && r.bottom > brc.top + 2; })());
            const rowish = (cs.display.includes('flex') && cs.flexDirection.startsWith('row')) || sameLine;
            const rtl = cs.direction === 'rtl';   // a right-to-left row reads from the right: "after" is to the left
            let ref = best, after = rowish ? (rtl ? cx < brc.left + brc.width / 2 : cx > brc.left + brc.width / 2) : cy > brc.top + brc.height / 2, below = false;
            const lines = rowish && kids.some(k => { const r = k.getBoundingClientRect(); return r.top >= brc.bottom - 2 || r.bottom <= brc.top + 2; });
            let pos = -1;
            // the part under the point in its column (a grid's next row): there is something below, so it's no empty space
            const underIt = kids.filter(k => { const r = k.getBoundingClientRect(); return r.top >= cy - 2 && cx >= r.left - 2 && cx <= r.right + 2; })
                                .sort((a, b) => a.getBoundingClientRect().top - b.getBoundingClientRect().top)[0];
            const inGap = underIt && !kids.some(k => { const r = k.getBoundingClientRect(); return r.top <= cy && r.bottom >= cy; });
            if (rowish && lines && inGap) {
              // let go in the gap between two rows: before the part under it (where the hole is), never pinned
              ref = underIt; after = false;
            } else if (rowish && lines) {
              // in lines (a grid of cards): what comes before the point when read row by row
              const before = kids.filter(k => { const r = k.getBoundingClientRect(); return r.bottom <= cy || r.top <= cy && (rtl ? r.left + r.width / 2 > cx : r.left + r.width / 2 < cx); });
              if (before.length) { ref = before[before.length - 1]; after = true; } else { ref = kids[0]; after = false; }
              pos = before.length;
            } else if (rowish && cy > brc.bottom + 2 && cx >= brc.left && cx <= brc.right) { ref = best; after = true; pos = kids.indexOf(best) + 1; }   // under it: after it, never before
            if (pos >= 0) {
              // a grid puts a new item in the next cell: if that cell's column isn't the one dropped in (under the picture
              // of a two-column hero), the flow can't put it there
              const cols = cs.display.includes('grid') ? cs.gridTemplateColumns.trim().split(/\s+/).length : 0;
              const bw = box.getBoundingClientRect().width;
              if (cols > 1 && kids.every(k => k.getBoundingClientRect().width < bw / cols * 1.5)) {
                const lefts = [...new Set(kids.map(k => Math.round(k.getBoundingClientRect().left)))].sort((a, b) => a - b);
                const colAt = x => { let c = 0; lefts.forEach((l, i) => { if (x >= l - 2) c = i; }); return c; };
                if (lefts.length === cols && pos % cols !== colAt(cx) && !underIt) below = true;
              }
            }
            return { parent: box, ref, after, rowish, fit, empty, below };
          }
          // Dropped on empty space the layout can't put anything in (a centred column, the corner of the page): the
          // flow slot would take it far from where it was dropped, so it's pinned there instead, out of the flow. The
          // preview shows it there, and the request asks for exactly that.
          const PIN = 96;
          function rectDist(a, b) { return Math.hypot(Math.max(b.left - a.right, 0, a.left - b.right), Math.max(b.top - a.bottom, 0, a.top - b.bottom)); }
          // a container that lays things out side by side (a toolbar, a grid of cards): its empty space is still a slot
          function rowLayout(n) {
            const cs = getComputedStyle(n);
            if (cs.display.includes('flex')) return cs.flexDirection.startsWith('row') && [...n.children].filter(inFlow).length > 1;
            return cs.display.includes('grid') && cs.gridTemplateColumns.trim().split(/\s+/).length > 1;
          }
          // pinned: dropped on empty space (not in a row layout) where the slot would take it far away: away from the
          // nearest part, or the slot would put it far from where it was let go (r: the drop, page coordinates)
          function pinned(s, r) {
            if (s.empty && s.below) return true;   // a grid's next cell is elsewhere: pinned where it was let go
            if (!s.empty || !s.ref) return false;
            const v = { left: r.x - scrollX, top: r.y - scrollY, right: r.x - scrollX + r.w, bottom: r.y - scrollY + r.h };
            if (rowLayout(s.parent)) { const pq = s.parent.getBoundingClientRect(); return v.right < pq.left - 24 || v.left > pq.right + 24; }   // out beside the row: the margin
            // beside the page's column: the slot's neighbour may be a full-width band (a header) while the drop is level
            // with (or just above) the narrower column next to it, out in its margin
            {
              let nx = s.ref; do { nx = nx.nextElementSibling; } while (nx && !inFlow(nx));
              for (const c of [s.ref, nx]) {
                if (!c || c.closest('#' + LAYER)) continue;
                const q = c.getBoundingClientRect();
                if (q.width >= document.documentElement.clientWidth * 0.85) continue;   // a full-width band: no margin beside it
                if (v.top < q.bottom && v.bottom > q.top - 60 && (v.right < q.left - 24 || v.left > q.right + 24)) return true;
              }
            }
            const q = s.ref.getBoundingClientRect();
            if (rectDist(v, q) > PIN) return true;
            // beside the column altogether (in the page's margin): the slot would pull it across into the column
            return s.rowish ? v.bottom < q.top - 24 || v.top > q.bottom + 24 : v.right < q.left - 24 || v.left > q.right + 24;
          }
          // where left/top of an absolute child of the body count from: the page, or a positioned body (or html)
          function bodyOrigin() {
            for (const b of [document.body, document.documentElement])
              if (getComputedStyle(b).position !== 'static') { const q = b.getBoundingClientRect(); return { x: q.left + scrollX + b.clientLeft, y: q.top + scrollY + b.clientTop, rel: b === document.body ? 'body' : 'html' }; }
            return { x: 0, y: 0, rel: null };
          }
          function pinWhere(r) {
            const o = bodyOrigin();
            return { parent: loc(document.body), ref: null, after: false, list: false,
                     pin: { x: Math.round(r.x - o.x), y: Math.round(r.y - o.y), px: Math.round(r.x), py: Math.round(r.y), rel: o.rel, w: Math.round(r.w), vw: innerWidth } };
          }
          // Lifted out of its place, a copy no longer gets what rules on its ancestors gave it (.side li, inherited type):
          // those values are written in a sheet of its own (not inline: the user's changes are the inline style), each
          // node marked by a __cz_k class (never saved). Sizes and positions are left to the copy (it can be resized).
          const LOOK = ['display', 'font-family', 'font-size', 'font-weight', 'font-style', 'line-height', 'color', 'letter-spacing', 'word-spacing',
            'text-align', 'text-transform', 'text-decoration-line', 'text-decoration-color', 'text-indent', 'white-space', 'vertical-align',
            'list-style-type', 'list-style-position', 'list-style-image', 'padding-top', 'padding-right', 'padding-bottom', 'padding-left',
            'background-color', 'background-image', 'background-size', 'background-position', 'background-repeat',
            'border-top-width', 'border-right-width', 'border-bottom-width', 'border-left-width', 'border-top-style', 'border-right-style',
            'border-bottom-style', 'border-left-style', 'border-top-color', 'border-right-color', 'border-bottom-color', 'border-left-color',
            'border-top-left-radius', 'border-top-right-radius', 'border-bottom-left-radius', 'border-bottom-right-radius', 'box-shadow',
            'flex-direction', 'flex-wrap', 'justify-content', 'align-items', 'align-content', 'row-gap', 'column-gap', 'grid-template-columns',
            'grid-template-rows', 'grid-auto-flow', 'object-fit', 'fill', 'stroke', 'text-shadow', 'font-variant', 'direction'];
          let lookSeq = 0;
          function freezeLook(orig, copy) {
            document.querySelectorAll('style[data-cz-look]').forEach(s => { if (!document.querySelector('#' + LAYER + ' > [data-cz-id="' + CSS.escape(s.dataset.czLook) + '"]')) s.remove(); });
            const a = [orig, ...orig.querySelectorAll('*')], b = [copy, ...copy.querySelectorAll('*')];
            if (a.length !== b.length) return;
            const n = Math.min(a.length, 400), was = [], now = [];
            for (let i = 0; i < n; i++) { was.push(getComputedStyle(a[i])); now.push(getComputedStyle(b[i])); }
            const rules = [];
            for (let i = 0; i < n; i++) {
              const d = [];
              for (const p of LOOK) {
                const v = was[i].getPropertyValue(p);
                if (v !== now[i].getPropertyValue(p) && !(i === 0 && /^(display)$/.test(p))) d.push(p + ':' + v);
              }
              if (!d.length) continue;
              const k = '__cz_k' + (lookSeq++);
              b[i].classList.add(k); rules.push('#' + LAYER + ' .' + k + '{' + d.join(';') + '}');
            }
            if (!rules.length) return;
            const st = document.createElement('style'); st.id = '__cz_look' + lookSeq; st.dataset.czLook = copy.dataset.czId; st.textContent = rules.join('\n');
            (document.head || document.documentElement).appendChild(st);
          }
          // the page's own code may hold elements the file removed: those it names (an id, a class in its inline scripts)
          function scriptHeld(els) {
            const src = [...document.querySelectorAll('script:not([src])')].map(s => s.textContent).join('\n');
            if (!src.trim()) return false;
            const esc = s => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            for (const e of els) for (const n of [e, ...e.querySelectorAll('*')].slice(0, 300)) {
              if (n.tagName === 'SCRIPT') return true;
              if (n.id && !/^__cz_/.test(n.id) && new RegExp('[\'"#`]' + esc(n.id) + '\\b').test(src)) return true;
              for (const c of n.classList) if (!c.startsWith('__cz_') && new RegExp('[.\'"`\\s]' + esc(c) + '(?![\\w-])').test(src)) return true;
            }
            return false;
          }
          function pinAt(n, where) {
            const li = n.parentElement && n.parentElement.dataset.czLi ? n.parentElement : null;
            document.body.appendChild(n);
            if (li) li.remove();
            n.style.position = 'absolute'; n.style.left = where.pin.x + 'px'; n.style.top = where.pin.y + 'px'; n.style.margin = '0';
            if (where.pin.w && !n.style.width && Math.abs(n.getBoundingClientRect().width - where.pin.w) > 2) {
              n.style.boxSizing = 'border-box'; n.style.width = where.pin.w + 'px'; where.pin.keepW = true;
            }
          }
          // a lifted part that is positioned (absolute art): it moves by its own left/top, in its own parent
          function absOf(el) {
            const orig = el.dataset.czOf ? origOf(el) : null;
            return orig && /^(absolute|fixed)$/.test(getComputedStyle(orig).position) ? orig : null;
          }
          function placeAt(el, s) {
            if (s.fit) { el.style.maxWidth = '100%'; el.style.boxSizing = 'border-box'; }
            if (/^(UL|OL)$/.test(s.parent.tagName) && el.tagName !== 'LI') {
              // a list holds list items: it goes in one
              const li = document.createElement('li'); li.dataset.czLi = '1';
              if (!s.ref) s.parent.appendChild(li); else if (s.after) s.ref.after(li); else s.ref.before(li);
              li.appendChild(el); return;
            }
            if (!s.ref) s.parent.appendChild(el);
            else if (s.after) s.ref.after(el); else s.ref.before(el);
          }
          // while an overlay is dragged: a line where it would bake (Ctrl on release bakes it there)
          function showDrop(el) {
            let ind = document.getElementById('__cz_drop');
            if (!ind) { ind = document.createElement('div'); ind.id = '__cz_drop'; document.documentElement.appendChild(ind); }
            const r = el.getBoundingClientRect();
            const s = slotAt(r.left + r.width / 2, r.top + r.height / 2, el);
            if (absOf(el) || pinned(s, pageRect(el))) {
              // it stays exactly where it's let go: its outline, not a line
              ind.setAttribute('style', 'position:absolute;pointer-events:none;z-index:2147483646;border:2px dashed #5CE1FF;border-radius:6px;' +
                'left:' + (r.left + scrollX - 3) + 'px;top:' + (r.top + scrollY - 3) + 'px;width:' + (r.width + 6) + 'px;height:' + (r.height + 6) + 'px');
              return;
            }
            let x, y, w, h;
            if (s.ref) {
              const q = s.ref.getBoundingClientRect();
              if (s.rowish) { x = (s.after ? q.right : q.left) - 2; y = q.top; w = 4; h = q.height; }
              else { x = q.left; y = (s.after ? q.bottom : q.top) - 2; w = q.width; h = 4; }
            } else { const q = s.parent.getBoundingClientRect(); x = q.left + 4; y = q.top + 4; w = Math.max(20, q.width - 8); h = 4; }
            ind.setAttribute('style', 'position:absolute;pointer-events:none;z-index:2147483646;background:#5CE1FF;border-radius:2px;box-shadow:0 0 0 1px #0B1220;' +
              'left:' + (x + scrollX) + 'px;top:' + (y + scrollY) + 'px;width:' + w + 'px;height:' + h + 'px');
          }
          function hideDrop() { const ind = document.getElementById('__cz_drop'); if (ind) ind.remove(); }
          function init() {
            const st = document.createElement('style'); st.id = '__cz_style';
            st.textContent = '#' + LAYER + '>*{position:absolute;outline:1px dashed rgba(92,225,255,.35);outline-offset:1px;cursor:move;transition:outline-color .15s}' +
              '#' + LAYER + '>*:hover{outline-color:rgba(92,225,255,.95)}' +
              '.__cz_sel{outline:2px solid #0284C7!important;outline-offset:1px}' +
              '.__cz_flash{outline:2px solid #34D399!important;outline-offset:2px;transition:outline-color .3s}' +
              '#__cz_grip{position:absolute;width:10px;height:10px;background:#5CE1FF;border:1px solid #0B1220;border-radius:3px;cursor:nwse-resize;z-index:2147483647;display:none}' +
              '.__cz_ghost{opacity:.18!important;outline:2px dashed #A78BFA!important;outline-offset:-2px;pointer-events:none}.__cz_gone{display:none!important}' +
              '#__cz_mode{position:fixed;left:12px;bottom:12px;z-index:2147483647;padding:4px 11px;border-radius:999px;font:12px Segoe UI,sans-serif;cursor:pointer;user-select:none;' +
              'background:#1F2937;color:#E5E7EB;box-shadow:0 2px 10px rgba(0,0,0,.25);opacity:.92}#__cz_mode:hover{opacity:1}' +
              // 9. the canvas's own words read left to right on a right-to-left page
              '#__cz_status,#__cz_again,#__cz_spotchip,#__cz_mode,#__cz_hint,#__cz_place,#__cz_attr,#__cz_toast{direction:ltr;unicode-bidi:isolate;text-align:left}#__cz_mode.use{background:#065F46}' +
              '#__cz_place{position:absolute;z-index:2147483646;padding:4px 10px;border-radius:999px;font:12px Segoe UI,sans-serif;background:#0891B2;color:#fff;cursor:pointer;box-shadow:0 2px 10px rgba(0,0,0,.25)}' +
              'body:not(.__cz_use) :is(iframe,video,audio,embed,object){pointer-events:none}' +
              '#__cz_status[data-work]::after{content:attr(data-work);display:block;margin-top:5px;padding-top:5px;border-top:1px solid rgba(255,255,255,.2);color:#DDD6FE}' +
              '#__cz_blank{position:fixed;inset:0;display:flex;align-items:flex-end;justify-content:center;padding-bottom:16vh;z-index:2147483000;pointer-events:none}' +
              '#__cz_blank form{pointer-events:auto;width:min(560px,86vw);text-align:center;font:15px Segoe UI,sans-serif;color:#374151}' +
              '#__cz_blank input{width:100%;box-sizing:border-box;margin-top:10px;padding:12px 16px;border:1px solid #D1D5DB;border-radius:12px;font:16px Segoe UI,sans-serif;outline:none;box-shadow:0 4px 18px rgba(0,0,0,.06)}' +
              '#__cz_blank input:focus{border-color:#22D3EE}#__cz_blank small{display:block;margin-top:8px;color:#9CA3AF}' +
              'body.__cz_use~#' + LAYER + '{opacity:.35;pointer-events:none}' +
              '[data-cz-pending]{outline:1.5px dashed #A78BFA!important;outline-offset:3px}' +
              '.__cz_aim{outline:2px dashed #34D399!important;outline-offset:3px}.__cz_pointed{outline:2px solid #7C3AED!important;outline-offset:2px}' +
              'body.__cz_dragging,body.__cz_dragging *,body.__cz_dragging~#' + LAYER + ' *{user-select:none!important;cursor:grabbing!important}.__cz_ghost{transition:opacity .2s}';
            (document.head || document.documentElement).appendChild(st);
            grip = document.createElement('div'); grip.id = '__cz_grip'; document.documentElement.appendChild(grip);
            let badgeFrame = 0;
            new MutationObserver(() => { followRedraw(); inspGone(); if (!badgeFrame && document.querySelector('.__cz_pt')) badgeFrame = requestAnimationFrame(() => { badgeFrame = 0; placeBadges(); }); }).observe(document.body, { childList: true, subtree: true });
            let kept = null; try { kept = sessionStorage.getItem('__cz_mode:' + location.pathname); } catch (e) {}
            const pathTo = n => { const p = []; for (; n && n !== document.body; n = n.parentElement) { if (n.id && !/^__cz_/.test(n.id)) { p.unshift('#' + n.id); break; } p.unshift([...n.parentElement.children].indexOf(n)); } return p.join('/'); };
            const atPath = s => { let n = document.body; for (const k of s.split('/')) { if (!k) continue; n = k[0] === '#' ? document.getElementById(k.slice(1)) : n && n.children[+k]; if (!n) return null; } return n; };
            addEventListener('pagehide', () => {
              try {
                sessionStorage.setItem('__cz_scroll:' + location.pathname, scrollX + ',' + scrollY);
                const inner = [];
                for (const n of document.body.querySelectorAll('*')) { if (inner.length >= 20) break; if ((n.scrollTop || n.scrollLeft) && !n.closest('#' + LAYER) && !/^__cz_/.test(n.id)) inner.push([pathTo(n), n.scrollLeft, n.scrollTop]); }
                if (inner.length) sessionStorage.setItem('__cz_inner:' + location.pathname, JSON.stringify(inner));
              } catch (e) {}
            });
            try {
              const si = sessionStorage.getItem('__cz_inner:' + location.pathname);
              if (si) {
                sessionStorage.removeItem('__cz_inner:' + location.pathname);
                const all = JSON.parse(si);
                const back = () => { for (const [p, x, y] of all) { const n = atPath(p); if (n && (n.scrollTop !== y || n.scrollLeft !== x)) { n.scrollLeft = x; n.scrollTop = y; } } };
                requestAnimationFrame(back); addEventListener('load', back, { once: true }); setTimeout(back, 300);
              }
            } catch (e) {}
            try {
              const sc = sessionStorage.getItem('__cz_scroll:' + location.pathname);
              if (sc) {
                sessionStorage.removeItem('__cz_scroll:' + location.pathname);
                const [sx, sy] = sc.split(',').map(Number);
                const back = () => { if (location.hash.length > 1) return; if (scrollY !== sy || scrollX !== sx) scrollTo(sx, sy); };   // a link to a #part goes there
                back(); requestAnimationFrame(back); addEventListener('load', back, { once: true }); setTimeout(back, 300);
              }
            } catch (e) {}
            setMode(kept != null ? kept === 'use' : window.__czApp ? true : !!document.querySelector('script:not([src])') && !!document.querySelector('button,input,select,textarea,[onclick]'));
            blank();
            const old = document.getElementById(LAYER);
            if (old && old.children.length) post({ t: 'migrate', items: [...old.children].map(n => n.outerHTML) });
            layer();
            try {
              // the first tip, once (not on an empty page: there it asks what the page should be)
              setTimeout(() => { if (!isEmpty()) hint('tips', using ? 'This page is an app: use it · Ctrl+E to shape it · Alt to ask about anything'
                                                                   : 'Drag parts to move them · double-click words to edit · S to style · Alt to ask'); }, 600);
            } catch (e) {}
            post({ t: 'ready' });
          }
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', ours(init)); else ours(init)();

          // Use: the page is the app (clicks, typing, its own drags); Shape: Computah's editing. A page with scripts opens in Use.
          var using = false;   // var: init may set it before this line runs
          function setMode(use) {
            if (use && drag && drag.lifted) { const d = drag; drag = null; hideDrop(); hideGuides(); document.body.classList.remove('__cz_dragging'); const o = origOf(d.el); d.el.remove(); if (o) o.classList.remove('__cz_ghost'); }
            using = use;
            try { sessionStorage.setItem('__cz_mode:' + location.pathname, use ? 'use' : 'shape'); } catch (e) {}
            document.body.classList.toggle('__cz_use', use);
            let p = document.getElementById('__cz_mode');
            if (!p) {
              p = document.createElement('div'); p.id = '__cz_mode'; p.title = 'Ctrl+E'; p.onclick = ours(() => setMode(!using));
              p.setAttribute('role', 'switch'); p.setAttribute('aria-live', 'polite'); p.tabIndex = 0;
              p.addEventListener('keydown', ev => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); ev.stopPropagation(); setMode(!using); } });
              document.body.appendChild(p);
            }
            p.setAttribute('aria-checked', use ? 'true' : 'false');
            p.tabIndex = use ? -1 : 0;   // using: Tab is the page's own (Ctrl+E still switches)
            p.className = use ? 'use' : '';
            p.textContent = use ? '▶ Using the app · Ctrl+E to shape' : '✎ Shaping · Ctrl+E to use';
            if (use) { selectEl(null); showGrip(null); hidePlace(); if (insp) inspect(null); }
            // a modal dialog would make the canvas's own panel and notes inert: shaping, it stays open as a plain one; using, modal again
            ours(() => {
              for (const d of document.querySelectorAll('dialog')) try {
                if (!use && d.open && d.matches(':modal')) { d.close(); d.show(); d.__czModal = true; }
                else if (use && d.open && d.__czModal) { d.close(); d.showModal(); delete d.__czModal; }
              } catch (e) {}
            })();
          }
          // An empty page asks what it should be: the words (and any boxes drawn as sketches, as a rough layout) go to the
          // agent, which writes the file
          const isEmpty = () => ![...document.body.childNodes].some(n => n.nodeType === 1 ? !/^__cz_/.test(n.id) && !/^(SCRIPT|STYLE|TEMPLATE)$/.test(n.tagName) : n.nodeType === 3 && n.textContent.trim());
          function blank() {
            if (window.__czApp) return;   // an app canvas: the app fills the page itself
            const b = document.getElementById('__cz_blank');
            if (!isEmpty()) { if (b) b.remove(); return; }
            if (b) return;
            const d = document.createElement('div'); d.id = '__cz_blank';
            d.innerHTML = '<form>What should this page be?<input placeholder="A pricing page with three plans…" autocomplete="off"><small>Boxes you drag in first become its layout.</small></form>';
            d.querySelector('form').onsubmit = ours(ev => {
              ev.preventDefault();
              const text = d.querySelector('input').value.trim(); if (!text) return;
              const W = Math.max(document.documentElement.scrollWidth, 1), H = Math.max(document.documentElement.scrollHeight, innerHeight, 1);
              const rooms = [...layer().children].map(n => { const r = pageRect(n); const im = n.querySelector('img'); return { words: (firstWords(n) || (im ? 'picture ' + im.getAttribute('src') : '')).slice(0, 80), x: Math.round(r.x * 100 / W), y: Math.round(r.y * 100 / H), w: Math.round(r.w * 100 / W), h: Math.round(r.h * 100 / H) }; });
              d.querySelector('small').textContent = 'Asking the agent…';
              post({ t: 'start', text, rooms });
            });
            document.body.appendChild(d);
            setTimeout(() => { const i = d.querySelector('input'); if (i) i.focus(); }, 50);
          }
          // a sketch or lifted part let go without Ctrl: a chip to place it (Enter does the same)
          // the chat's numbered badges sit on what they number, wherever the layout has moved it
          function placeBadges() {
            for (const b of document.querySelectorAll('.__cz_pt')) {
              const n = b.__for; if (!n) continue;
              if (!n.isConnected) { b.style.display = 'none'; continue; }
              const r = pageRect(n); b.style.display = ''; b.style.left = (r.x - 8) + 'px'; b.style.top = (r.y - 8) + 'px';
            }
          }
          let relayoutTimer = 0;
          addEventListener('resize', () => {
            placeBadges(); clearTimeout(relayoutTimer);
            // Keep my spot: drawn again where the spot is now (after the layout has settled)
            relayoutTimer = setTimeout(() => { if (document.getElementById('__cz_spotchip') && lastSpots) { document.querySelectorAll('#__cz_spot,#__cz_spotchip').forEach(n => n.remove()); keepSpot(lastSpots); } placeBadges(); followSketches(); placeAgain(); }, 250);
          });
          function showPlace(el) {
            hidePlace();
            const c = document.createElement('div'); c.id = '__cz_place'; c.textContent = 'Place here  ⏎';
            const r = pageRect(el); c.style.left = r.x + 'px'; c.style.top = (r.y + r.h + 6) + 'px';
            c.onmousedown = ours(ev => { ev.preventDefault(); ev.stopPropagation(); hidePlace(); window.__czApi.bake(idOf(el)); });
            document.documentElement.appendChild(c);
          }
          function hidePlace() { const c = document.getElementById('__cz_place'); if (c) c.remove(); }
          const pointer = { x: null, y: null };
          let noSelect = false;
          addEventListener('selectstart', e => { if (noSelect) e.preventDefault(); }, true);
          addEventListener('mousemove', () => { if (noSelect) { try { getSelection().removeAllRanges(); } catch (er) {} } }, true);
          addEventListener('mouseup', () => { noSelect = false; }, true);
          addEventListener('mousemove', e => { pointer.x = Math.round(e.pageX); pointer.y = Math.round(e.pageY); }, true);
          addEventListener('mousemove', e => {
            if (press && !drag && e.buttons === 1 && Math.hypot(e.pageX - press.sx, e.pageY - press.sy) > 6) {
              const p = press; press = null;
              const r0 = p.el.getBoundingClientRect();
              // whole sections stay put (Shift lifts them anyway): they are what one scrolls and reads
              const pw = p.el.parentElement ? p.el.parentElement.getBoundingClientRect().width : innerWidth;
              const section = isSection(p.el);
              if (!p.shift && section) { noSelect = true; try { getSelection().removeAllRanges(); } catch (er) {} hint('section', 'A whole section: Shift+drag moves it'); }
              else {
                try { getSelection().removeAllRanges(); } catch (er) {}
                const id = idOf(p.el);
                if (window.__czApi.unbake(id, p.el)) {   // the part pressed (a page may repeat an id)
                  const c = byId(id), r = pageRect(c);
                  drag = { el: c, resize: false, sx: p.sx, sy: p.sy, x: r.x, y: r.y, targets: snapTargets(c), lifted: true };
                  c.style.boxShadow = '0 10px 30px rgba(0,0,0,.18)'; c.style.transition = 'box-shadow .12s';
                  suppressClick = true; document.body.classList.add('__cz_dragging');
                  hint('shove', 'Drop it where it goes (Ctrl: placed at once) · Esc puts it back');
                }
              }
            }
            if (drag) {
              const dx = e.pageX - drag.sx, dy = e.pageY - drag.sy;
              if (drag.resize) {
                const W = Math.max(8, drag.w + dx) + 'px', H = Math.max(8, drag.h + dy) + 'px';
                drag.el.style.width = W; drag.el.style.height = H;
                // Computah's wrapper around one element: the element is what gets the size (a button, an image)
                const one = drag.el.dataset.czWrap && drag.el.children.length === 1 ? drag.el.firstElementChild : null;
                if (one) { one.style.width = W; one.style.height = H; one.style.boxSizing = 'border-box'; }
              }
              else {
                let nx = drag.x + dx, ny = drag.y + dy;
                if (!e.altKey) { const r0 = drag.el.getBoundingClientRect(); ({ x: nx, y: ny } = snap(drag, nx, ny, r0.width, r0.height)); } else hideGuides();
                drag.el.style.left = nx + 'px'; drag.el.style.top = ny + 'px';
              }
              drag.moved = true; showGrip(drag.el);
              if (!drag.resize && (dx * dx + dy * dy > 64)) { const now = Date.now(); if (now - (drag.shown || 0) > 60) { drag.shown = now; showDrop(drag.el); } }
              return;
            }
            if (e.target === grip || e.target.id === '__cz_insp') return;
            hovered = pick(e.target, e); if (!using) showGrip(hovered);
            if (altOn) { if (e.altKey) showAltBox(true); else showAltBox(false); }   // (Alt let go outside the window)
          }, true);
          addEventListener('mousedown', e => {
            altAlone = false; suppressClick = false; showAltBox(false);
            if (using || (e.target instanceof Element && (e.target.id === '__cz_mode' || e.target.closest('#__cz_blank')))) return;
            if (!(e.target instanceof Element && e.target.id === '__cz_place')) hidePlace();
            // a lifted page part left floating: clicking elsewhere places it where it is (never left half-moved)
            for (const n of [...layer().children].filter(x => x.dataset.czOf))
              if (!(e.target instanceof Element && (n.contains(e.target) || e.target === grip || e.target.id === '__cz_place' || e.target.closest('#__cz_insp'))))
                window.__czApi.bake(idOf(n));
            if (pointing && e.button === 0) {
              const pe = pick(e.target, e); if (!pe || pe.classList.contains('__cz_pointed')) { e.preventDefault(); return; }
              e.preventDefault(); e.stopPropagation(); suppressClick = true;
              const nb = ptBase + document.querySelectorAll('.__cz_pt').length + 1, b = document.createElement('div'), r = pageRect(pe);
              b.className = '__cz_pt'; b.id = '__cz_pt' + nb; b.textContent = nb;
              b.setAttribute('style', 'position:absolute;z-index:2147483646;pointer-events:none;width:20px;height:20px;border-radius:50%;background:#7C3AED;color:#fff;font:600 11px/20px Segoe UI,sans-serif;text-align:center;left:' + (r.x - 8) + 'px;top:' + (r.y - 8) + 'px');
              b.__for = pe; document.documentElement.appendChild(b); pe.classList.add('__cz_pointed');
              post({ t: 'point', id: idOf(pe), label: label(pe) });
              return;
            }
            if (e.button !== 0 || e.target.id === '__cz_insp') return;
            if (e.target === grip && grip.__for) {
              const el = grip.__for, r = pageRect(el);
              drag = { el, resize: true, sx: e.pageX, sy: e.pageY, w: r.w, h: r.h }; e.preventDefault(); return;
            }
            const el = pick(e.target, e);
            selectEl(el);   // by the element: an id is only given when something needs one (a menu, the agent)
            if (!el) showGrip(null);
            // a field inside an overlay is used, not dragged
            if (e.target instanceof Element && e.target.closest('input,textarea,select,[contenteditable]') && isOverlay(el)) return;
            if (el && movable(el)) {
              const r = pageRect(el);
              drag = { el, resize: false, sx: e.pageX, sy: e.pageY, x: parseFloat(el.style.left) || r.x, y: parseFloat(el.style.top) || r.y, targets: snapTargets(el) };
              e.preventDefault();
            }
            // a page part: pressed, it lifts once the pointer really moves (a click or a double-click stays what it was)
            else if (el && !(e.target instanceof Element && e.target.closest('input,textarea,select,[contenteditable],a[href],label'))) press = { el, sx: e.pageX, sy: e.pageY, shift: e.shiftKey };
          }, true);
          addEventListener('mouseup', e => {
            press = null; document.body.classList.remove('__cz_dragging');
            if (!drag) setTimeout(() => { suppressClick = false; }, 0);
            if (!drag) return;
            const d = drag, m = d.moved; drag = null; hideDrop(); hideGuides(); altAlone = false;
            if (d.lifted) { d.el.style.removeProperty('box-shadow'); d.el.style.removeProperty('transition'); }
            if (d.resize && isOverlay(d.el)) d.el.dataset.czSized = '1';   // resized while lifted: kept on bake
            if (m && !d.resize && e.ctrlKey) { window.__czApi.bake(idOf(d.el)); return; }   // Ctrl+drop: baked right there
            if (m && !d.resize) showPlace(d.el);
            if (m) save();
          }, true);
          addEventListener('click', e => {
            if (suppressClick) { suppressClick = false; e.preventDefault(); e.stopPropagation(); return; }
            if (using) return;
            const t = e.target instanceof Element ? e.target : null;
            if (t && (t.closest('[id^=__cz_]') || t.isContentEditable)) return;   // Computah's own controls, a text being edited
            // shaping: a click selects, it never runs the page (a button's handler, a link away; # links still scroll)
            e.stopImmediatePropagation();
            if (!(t && t.closest('a[href^="#"]'))) e.preventDefault();
          }, true);
          // shaping: the page's own key handlers don't see the keys (only a text being edited, or Computah's panel, does)
          const keysOff = e => {
            if (using || e.key === 'Alt') return;   // Alt alone is the canvas's own (ask about a part)
            const tgt = e.composedPath()[0];
            if (tgt instanceof Element && (tgt.isContentEditable || tgt.closest('[id^=__cz_]') || tgt.getRootNode() instanceof ShadowRoot)) return;
            e.stopImmediatePropagation();
          };
          addEventListener('keyup', keysOff, true); addEventListener('keypress', keysOff, true);
          // shaping: pressing a button or a field doesn't focus it (Enter and Space would press it)
          addEventListener('mousedown', e => { if (!using && e.target instanceof Element && !e.target.isContentEditable && !e.target.closest('[id^=__cz_],#' + LAYER) && e.target.closest('button,input,select,textarea,summary,[tabindex]')) e.preventDefault(); }, true);
          addEventListener('submit', e => {
            const m = ((e.submitter && e.submitter.getAttribute('formmethod')) || (e.target && e.target.getAttribute && e.target.getAttribute('method')) || '').toLowerCase();
            if (using && m === 'dialog') return;   // closes its dialog (it goes nowhere)
            e.preventDefault();
          }, true);   // a design: forms don't go anywhere
          addEventListener('click', () => { if (using) window.__czUsed = true; }, true);   // the user opened something (a reload would close it)
          addEventListener('contextmenu', e => {
            if (e.target.id === '__cz_insp' || using) return;
            e.preventDefault();
            const keyed = e.button !== 2 || viaKeys;   // Shift+F10 / the menu key: the selected part, at its place
            const ks = keyed ? document.querySelector('.__cz_sel') : null;
            const el = ks || pick(e.target, e);
            if (el && !ks) window.__czApi.select(idOf(el));
            let at = {}; if (ks) { const q = ks.getBoundingClientRect(); at = { px: Math.round(q.left + Math.min(24, q.width / 2)), py: Math.round(q.top + Math.min(24, q.height / 2)) }; }
            post(Object.assign({ t: 'menu', id: el ? idOf(el) : null, overlay: isOverlay(el), label: el ? label(el) : null }, at));
          }, true);
          let viaKeys = false;   // the latest choice was by keyboard (Tab), not the pointer
          addEventListener('mousemove', () => { viaKeys = false; }, true);
          addEventListener('keydown', e => {
            if (e.key === 'Alt') { altAlone = !drag; if (!drag && !e.ctrlKey) showAltBox(true); e.preventDefault(); return; }
            showAltBox(false);
            if (e.key === 'Tab' || e.key === 'ArrowUp' || e.key === 'ArrowDown' || e.key === 'F10' || e.key === 'ContextMenu') viaKeys = true;
            // the style panel keeps Tab inside it (its fields, swatches and buttons); Esc there leaves the part selected
            if (e.key === 'Tab' && !using && e.composedPath().some(n => n.id === '__cz_insp') && insp && insp.shadowRoot) {
              const fs = [...insp.shadowRoot.querySelectorAll('input,select,button,[tabindex="0"]')].filter(n => !n.disabled && n.offsetParent !== null);
              if (fs.length) {
                e.preventDefault(); e.stopImmediatePropagation();
                const at = fs.indexOf(insp.shadowRoot.activeElement);
                fs[(at + (e.shiftKey ? -1 : 1) + fs.length) % fs.length].focus();
                return;
              }
            }
            if (e.key === 'Control' && altAlone) return;   // Ctrl+Alt in either order: the chat about the page
            altAlone = false;
            if (e.ctrlKey && e.key.toLowerCase() === 'e') { e.preventDefault(); setMode(!using); return; }
            if (using) return;
            const tgt = e.composedPath()[0];   // inside the style panel's shadow root too
            const typing = tgt instanceof Element && (tgt.isContentEditable || tgt.closest('input,textarea,select'));
            if (typing) return;   // the field's own undo and arrows
            e.stopImmediatePropagation();   // shaping: the page's key handlers never see Computah's keys
            const k = e.key.toLowerCase();
            if (e.key === 'Escape') {
              e.preventDefault();   // the page's own Esc (a dialog's cancel) doesn't run while shaping
              if (drag && drag.lifted) { const d = drag; drag = null; hideDrop(); hideGuides(); document.body.classList.remove('__cz_dragging'); const o = origOf(d.el); d.el.remove(); if (o) o.classList.remove('__cz_ghost'); showGrip(null); return; }
              if (insp) { inspect(null); return; } selectEl(null); showGrip(null); hidePlace(); return;
            }
            // Ctrl+Up / Ctrl+Down: the selected page part moves one place among its neighbours
            if (e.ctrlKey && (e.key === 'ArrowUp' || e.key === 'ArrowDown')) {
              const s2 = document.querySelector('.__cz_sel'); if (!s2 || s2.closest('#' + LAYER)) return;
              e.preventDefault(); window.__czApi.shove(idOf(s2), e.key === 'ArrowDown' ? 1 : -1); return;
            }
            if ((k === 's') && !e.ctrlKey && !e.altKey) {
              const s0 = document.querySelector('.__cz_sel');
              if (s0) {
                e.preventDefault(); inspect(insp && inspEl === styleTarget(s0) ? null : s0);
                if (insp) { const f = insp.shadowRoot && insp.shadowRoot.querySelector('input,select'); if (f) { f.focus(); if (f.select) f.select(); } }   // the keys go to the panel
              }
              return;
            }
            if (e.ctrlKey && (k === 'c' || k === 'd')) {
              const s1 = document.querySelector('.__cz_sel'); if (!s1) return;
              e.preventDefault();
              if (k === 'c') { clip = cleanCopy(s1); try { navigator.clipboard.writeText(clip.html); } catch (er) {} toast('Copied. Ctrl+V pastes it where the pointer is.'); }
              else if (!s1.closest('#' + LAYER)) window.__czApi.copyAfter(idOf(s1));   // a page part: one more right after it
              else { const nid = window.__czApi.duplicate(idOf(s1)); if (nid) selectEl(byId(nid)); }
              return;
            }
            if (e.ctrlKey && k === 'v' && clip) {
              e.preventDefault();
              const nid = newId(), px = pointer.x != null ? pointer.x : scrollX + innerWidth / 2, py = pointer.y != null ? pointer.y : scrollY + innerHeight / 2;
              // no fixed size: the copy keeps its own sizing (it stretches like its siblings once baked)
              window.__czApi.add(nid, clip.html, Math.round(px - clip.w / 2), Math.round(py - clip.h / 2), null, null, false);
              selectEl(byId(nid)); return;
            }
            if (e.ctrlKey && (k === 'z' || k === 'y')) { e.preventDefault(); flushSave(); post({ t: (k === 'y' || e.shiftKey) ? 'redo' : 'undo' }); return; }
            // arrows nudge the selected overlay (Shift: 10 px)
            const sel = document.querySelector('.__cz_sel');
            if (sel && isOverlay(sel) && /^Arrow/.test(e.key)) {
              e.preventDefault();
              const st = e.shiftKey ? 10 : 1, r = pageRect(sel);
              const x = (parseFloat(sel.style.left) || r.x) + (e.key === 'ArrowLeft' ? -st : e.key === 'ArrowRight' ? st : 0);
              const y = (parseFloat(sel.style.top) || r.y) + (e.key === 'ArrowUp' ? -st : e.key === 'ArrowDown' ? st : 0);
              sel.style.left = x + 'px'; sel.style.top = y + 'px'; showGrip(sel); save();
              if (document.getElementById('__cz_place')) showPlace(sel);   // the chip goes along
            }
            // Enter with nothing selected: the chip on screen (Ask again first, else Keep my spot) is answered
            if (!sel && e.key === 'Enter') { const chip = document.getElementById('__cz_again') || document.getElementById('__cz_spotchip'); if (chip) { e.preventDefault(); chip.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true })); return; } }
            if (sel && e.key === 'Delete') { e.preventDefault(); window.__czApi.remove(idOf(sel)); }
            if (sel && e.key === 'Enter' && isOverlay(sel)) { e.preventDefault(); hidePlace(); window.__czApi.bake(idOf(sel)); }
            // Enter or F2 on a page part with words: typed in place, as a double-click does
            else if (sel && (e.key === 'Enter' || e.key === 'F2') && !isOverlay(sel) && (attrOf(sel) || sel.tagName === 'PICTURE' && sel.querySelector('img'))) {
              e.preventDefault(); const tg = sel.tagName === 'PICTURE' ? sel.querySelector('img') : sel; editAttr(tg, attrOf(tg));
            }
            else if (sel && (e.key === 'Enter' || e.key === 'F2') && !isOverlay(sel)) {
              const t = [sel, ...sel.querySelectorAll('*')].find(n => !SKIP(n) && [...n.childNodes].some(c => c.nodeType === 3 && c.textContent.trim()));
              if (t) { e.preventDefault(); t.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true })); }
            }
            if (e.key === 'Tab' && lastStyle && lastStyle.rule && lastStyle.rule.count > 1 && lastStyle.el.isConnected && lastStyle.el.dataset.czPending) {
              e.preventDefault();
              const ls = lastStyle; lastStyle = null;
              let all = []; try { all = [...document.body.querySelectorAll(ls.rule.sel)].filter(n => !n.closest('#' + LAYER) && !/^__cz_/.test(n.id)); } catch (er) {}
              const rid0 = +ls.el.dataset.czRid;
              const mine = all.filter(n => n === ls.el || (r => r && r.sel === ls.rule.sel)(ruleFor(n, ls.prop)));
              mine.forEach(n => { n.__tabFor = rid0; if (n === ls.el) return; n.__before = n.__before || {}; if (!('style' in n.__before)) n.__before.style = n.getAttribute('style');
                                  if (ls.value) n.style.setProperty(ls.prop, ls.value, ls.rule.imp ? 'important' : ''); else n.style.removeProperty(ls.prop); n.dataset.czPending = 'style'; own(n, rid0); });
              const own0 = all.length - mine.length;
              post({ t: 'scope', rid: rid0, all: true, shown: mine.length, own: own0 || undefined });
              window.__czApi.status('All ' + mine.length + ' that share ' + ls.rule.sel + (own0 ? ' (' + own0 + ' with a ' + ls.prop + ' of their own stay)' : '') + ' · Ctrl+Z takes it back', true, 0, 1400);
            }
            // Tab / Shift+Tab: the next or previous part (sketches first, then the page in reading order), selected
            else if (e.key === 'Tab' && !e.ctrlKey && !e.altKey) {
              e.preventDefault();
              const parts = [], seen = new Set();
              for (const n of [...layer().children, ...document.body.querySelectorAll('*')]) {
                if (SKIP(n) || (n.closest('[id^=__cz_]') && !isOverlay(n)) || n.classList.contains('__cz_gone')) continue;
                const r = n.getBoundingClientRect(); if (r.width < 4 || r.height < 4) continue;
                const p = pick(n); if (p && !seen.has(p)) { seen.add(p); parts.push(p); }
              }
              if (!parts.length) return;
              const i = sel ? parts.indexOf(sel) : -1;
              const next = parts[(i < 0 ? (e.shiftKey ? parts.length - 1 : 0) : i + (e.shiftKey ? -1 : 1) + parts.length) % parts.length];
              selectEl(next); showGrip(isOverlay(next) ? next : null);
              try { next.scrollIntoView({ block: 'nearest', inline: 'nearest' }); } catch (er) {}
            }
          }, true);
          addEventListener('dragover', e => { if (e.dataTransfer && [...e.dataTransfer.types].includes('Files')) e.preventDefault(); }, true);
          addEventListener('drop', e => {
            const f = [...((e.dataTransfer && e.dataTransfer.files) || [])].find(x => x.type.startsWith('image/')); if (!f) return;
            e.preventDefault(); sendImage(f, e.pageX, e.pageY);
          }, true);
          addEventListener('paste', e => {
            if (using) return;
            const t = e.target instanceof Element ? e.target : null; if (t && (t.isContentEditable || t.closest('input,textarea'))) return;
            const f = [...((e.clipboardData && e.clipboardData.files) || [])].find(x => x.type.startsWith('image/')); if (!f) return;
            e.preventDefault(); sendImage(f, pointer.x != null ? pointer.x : scrollX + innerWidth / 2, pointer.y != null ? pointer.y : scrollY + innerHeight / 2);
          }, true);
          function sendImage(f, x, y) {
            if (f.size > 15e6) { window.__czApi.status('That picture is too big (over 15 MB).', false, 4000); return; }
            const r = new FileReader();
            r.onload = ours(() => post({ t: 'asset', name: f.name || 'pasted.png', data: r.result, x: Math.round(x), y: Math.round(y) }));
            r.readAsDataURL(f);
          }
          // the one run of words (a text node) the user changed, as it was and as it is: found in the file as written
          function changedRun(oldHtml, el) {
            const tp = document.createElement('template'); tp.innerHTML = oldHtml;
            const texts = r => { const a = []; const w = document.createTreeWalker(r, NodeFilter.SHOW_TEXT); for (let n = w.nextNode(); n; n = w.nextNode()) a.push(n.nodeValue); return a; };
            const A = texts(tp.content), B = texts(el);
            if (A.length !== B.length) return null;
            let k = -1; for (let i = 0; i < A.length; i++) if (A[i] !== B[i]) { if (k >= 0) return null; k = i; }
            if (k < 0 || !A[k].trim()) return null;
            return { from: A[k].trim(), to: B[k].trim() };
          }
          // what the browser's editing leaves: a lone <br> at the end, no-break spaces at the ends and next to a break
          function cleanHtml(h) {
            h = String(h).replace(/(?:\s|&nbsp;)*<br\b[^>]*>\s*$/i, '');
            h = h.replace(/&nbsp;(?=\s*<br\b)/gi, '').replace(/(<br\b[^>]*>)\s*&nbsp;/gi, '$1').replace(/^(?:\s|&nbsp;)+|(?:\s|&nbsp;)+$/g, '');
            return h || null;
          }
          // words that are an attribute: a field's placeholder, a picture's description (alt)
          const attrOf = n => n.matches('input:not([type=checkbox]):not([type=radio]):not([type=hidden]):not([type=range]):not([type=color]),textarea') ? 'placeholder' : n.tagName === 'IMG' ? 'alt' : null;
          function editAttr(el, a) {
            document.getElementById('__cz_attr')?.remove();
            const box = document.createElement('input'); box.id = '__cz_attr';
            const r = el.getBoundingClientRect(), was = el.getAttribute(a), at0 = loc(el);
            box.value = was || ''; box.placeholder = a === 'alt' ? "the picture's description (alt)" : 'the hint in the empty field (placeholder)';
            box.setAttribute('style', 'position:fixed;z-index:2147483647;left:' + Math.max(4, Math.min(r.left, innerWidth - 200)) + 'px;top:' + Math.max(4, Math.min(r.top + Math.min(r.height, 40) / 2 - 14, innerHeight - 40)) + 'px;width:' + Math.max(200, Math.min(r.width, 420)) +
              'px;padding:4px 8px;font:13px Segoe UI,sans-serif;border:2px solid #A78BFA;border-radius:6px;background:#fff;color:#111;box-shadow:0 2px 10px rgba(0,0,0,.25)');
            document.documentElement.appendChild(box); box.focus(); box.select();
            let over = false;
            const end = ours(keep => {
              if (over) return; over = true; box.remove();
              const to = box.value;
              if (!keep || to === (was || '')) return;
              el.__before = el.__before || {}; el.__before.attrs = el.__before.attrs || {}; if (!(a in el.__before.attrs)) el.__before.attrs[a] = was;
              el.setAttribute(a, to);
              if (!el.dataset.czPending) el.dataset.czPending = 'attr';
              own(el, intent({ kind: 'attr', loc: at0, attr: a, from: el.__before.attrs[a] || '', to }));
            });
            box.addEventListener('keydown', ev => { ev.stopPropagation(); if (ev.key === 'Enter') { ev.preventDefault(); end(true); } else if (ev.key === 'Escape') { ev.preventDefault(); end(false); } });
            box.addEventListener('blur', () => end(true));
          }
          // double-click words in the page (a heading, a paragraph, a button): typed in place, Enter or a click away
          // keeps them (a request), Esc puts them back
          addEventListener('dblclick', e => {
            const t = e.target instanceof Element ? e.target : null;
            if (using || !t || t.closest('#' + LAYER) || SKIP(t) || t.isContentEditable) return;
            const attrName = attrOf(t);
            if (attrName) { e.preventDefault(); editAttr(t, attrName); return; }
            if (![...t.childNodes].some(n => n.nodeType === 3 && n.textContent.trim())) return;
            e.preventDefault();
            const words = wordsOf;
            const was = words(t), wasHtml = t.innerHTML, at = loc(t);
            const SOLID = 'input,select,textarea,svg,img,video,audio,iframe,canvas,button', solidN = t.querySelectorAll(SOLID).length;
            const runs = [...t.childNodes].filter(n => n.nodeType === 3 && n.textContent.trim());
            const runAt = runs.length ? [...t.childNodes].indexOf(runs[0]) : -1, runWas = runs.length ? runs[0].textContent : '';
            const onPaste = ev => { ev.preventDefault(); document.execCommand('insertText', false, (ev.clipboardData && ev.clipboardData.getData('text/plain')) || ''); };
            t.addEventListener('paste', onPaste);
            const onRich = ev => { if (/^insert(FromPaste|FromDrop|HTML)$/.test(ev.inputType) && ev.dataTransfer) { ev.preventDefault(); document.execCommand('insertText', false, ev.dataTransfer.getData('text/plain') || ''); } };
            t.addEventListener('beforeinput', onRich);
            // the browser keeps the text nodes typing replaces (its own undo): they mustn't hold on to a parsed copy of the file
            { const w = document.createTreeWalker(t, NodeFilter.SHOW_TEXT); for (let n = w.nextNode(); n; n = w.nextNode()) { delete n.__f; delete n.__fNow; } }
            t.contentEditable = 'true'; t.focus();
            try {
              // a checkbox, a field or an icon among the words: only the words under the pointer are selected (typing keeps the rest)
              if (solidN) {
                const r0 = document.caretRangeFromPoint && document.caretRangeFromPoint(e.clientX, e.clientY);
                const tn = r0 && r0.startContainer.nodeType === 3 && t.contains(r0.startContainer) && r0.startContainer.textContent.trim() ? r0.startContainer : [...t.childNodes].find(n => n.nodeType === 3 && n.textContent.trim());
                const rg = document.createRange(); const s = tn.textContent, a = s.length - s.trimStart().length, b = s.trimEnd().length;
                rg.setStart(tn, a); rg.setEnd(tn, b); const sel = document.getSelection(); sel.removeAllRanges(); sel.addRange(rg);
              } else document.getSelection().selectAllChildren(t);
            } catch (er) {}
            const done = ours(keep => {
              t.removeEventListener('blur', onBlur); t.removeEventListener('keydown', onKey); t.removeEventListener('paste', onPaste); t.removeEventListener('beforeinput', onRich); t.removeAttribute('contenteditable');
              if (!keep) { setInner(t, wasHtml); return; }
              // an icon or a checkbox the editing took with the words (a button's content): back, with the new words in its one run
              if (solidN && t.querySelectorAll(SOLID).length < solidN && runs.length === 1) {
                const typed = t.textContent.replace(/\s+/g, ' ').trim(), i = runAt, s0 = runWas;
                setInner(t, wasHtml);
                const tn = t.childNodes[i]; if (tn && tn.nodeType === 3) tn.textContent = s0.slice(0, s0.length - s0.trimStart().length) + typed + s0.slice(s0.trimEnd().length);
              }
              const brs = h => (String(h).replace(/<br\b[^>]*>\s*$/i, '').match(/<br\b/gi) || []).length;
              const br = brs(t.innerHTML) !== brs(wasHtml);
              if (words(t) !== was || br) {
                t.__before = t.__before || {}; if (!('html' in t.__before)) t.__before.html = wasHtml;
                const prior = t.dataset.czPending === 'text' ? ridsOf(t) : [];
                t.dataset.czPending = 'text';
                const run = changedRun(wasHtml, t);
                own(t, intent({ kind: 'text', loc: at, from: was, to: words(t), html: t.children.length || br ? cleanHtml(t.innerHTML) : null, aria: (t.closest('[aria-label]') || {}).getAttribute ? t.closest('[aria-label]').getAttribute('aria-label') : undefined,
                                fromRun: run && run.from, toRun: run && run.to, br: br || undefined, prior: prior.length ? prior : undefined }));
              } else if (t.innerHTML !== wasHtml) t.innerHTML = wasHtml;   // nothing changed but the editing's leftovers
            });
            const onBlur = () => done(true);
            const onKey = ev => {
              if (ev.key === 'Enter' && !ev.shiftKey) { ev.preventDefault(); t.blur(); }
              else if (ev.key === 'Escape') { ev.preventDefault(); done(false); t.blur(); }
              else if (ev.key === ' ' && t.closest('button')) { ev.preventDefault(); document.execCommand('insertText', false, ' '); }   // a button would take it as a press
              ev.stopPropagation();
            };
            t.addEventListener('blur', onBlur); t.addEventListener('keydown', onKey);
          }, true);
          addEventListener('keyup', e => {
            if (e.key === 'Alt') showAltBox(false);
            if (e.key === 'Alt' && altAlone && e.ctrlKey) {
              // Ctrl+Alt: about the page as a whole (where the pointer is goes along, no part is meant)
              altAlone = false; e.preventDefault();
              post({ t: 'chat', id: null, label: null, page: true, px: pointer.x, py: pointer.y });
              return;
            }
            if (e.key === 'Alt' && altAlone) {
              altAlone = false; e.preventDefault();
              // the part chosen by keyboard (Tab) when that came after the pointer last moved; else the one under the pointer
              const ks = viaKeys && !using ? document.querySelector('.__cz_sel') : null;
              const who = ks || hovered;
              if (who) selectEl(who);
              let px = pointer.x, py = pointer.y;
              if (ks) { const q = ks.getBoundingClientRect(); px = Math.round(q.left + q.width / 2); py = Math.round(q.top + q.height / 2); }
              post({ t: 'chat', id: who ? idOf(who) : null, label: who ? label(who) : null, px, py });
            }
          }, true);

          window.__czApi = {
            add(id, html, x, y, w, h, baked) {
              let el = byId(id);
              if (!el) { el = document.createElement('div'); el.dataset.czId = id; el.dataset.czWrap = '1'; }
              el.innerHTML = html;
              const r0x = Math.round(scrollX + innerWidth / 2), r0y = Math.round(scrollY + innerHeight / 2);
              if (!baked && (x == null || y == null)) { x = Math.round(r0x - (w || 220) / 2); y = Math.round(r0y - (h || 60) / 2); }
              el.style.position = 'absolute'; el.style.left = x + 'px'; el.style.top = y + 'px';
              if (w) el.style.width = w + 'px'; if (h) el.style.height = h + 'px';
              delete el.dataset.czBaked;
              layer().appendChild(el);
              if (baked) {   // straight into the page at that point: x,y is where it goes (a request, like any bake)
                const r = el.getBoundingClientRect();
                el.style.left = Math.round((x == null ? r0x : x) - r.width / 2) + 'px'; el.style.top = Math.round((y == null ? r0y : y) - r.height / 2) + 'px';
                return window.__czApi.bake(id);
              }
              flash(el); save(); return true;
            },
            // remove: a sketch goes from the sketch layer; a lifted part's copy is dropped and the part removed; a page part
            // is hidden at once and removing it from the file is a request
            remove(id) {
              const el = byId(id); if (!el) return false;
              showGrip(null);
              if (isOverlay(el) && !el.dataset.czOf) { el.remove(); save(); return true; }
              const part = el.dataset.czOf ? origOf(el) : el;
              if (el.dataset.czOf) el.remove();
              if (!part) return false;
              const at = loc(part);
              part.classList.remove('__cz_ghost'); part.classList.add('__cz_gone'); part.dataset.czGone = '1';
              own(part, intent({ kind: 'remove', loc: at, html: pageHtml(part).slice(0, 600) }));
              return true;
            },
            // What is at a page point: the element there and the slot something dropped there would take
            pointInfo(x, y, again) {
              // a spot scrolled out of view: looked at with it in view (as a drop would be)
              if (!again && (x - scrollX < 0 || y - scrollY < 0 || x - scrollX >= innerWidth || y - scrollY >= innerHeight)) {
                const sx = scrollX, sy = scrollY;
                scrollTo({ left: x - innerWidth / 2, top: y - innerHeight / 2, behavior: 'instant' });
                try { return window.__czApi.pointInfo(x, y, true); } finally { scrollTo({ left: sx, top: sy, behavior: 'instant' }); }
              }
              const s = slotAt(x - scrollX, y - scrollY, null);
              const l = layer(); l.style.visibility = 'hidden';
              const at = document.elementsFromPoint(x - scrollX, y - scrollY).find(n => !SKIP(n) && !n.closest('#__cz_insp,#__cz_guides,#__cz_toast')); l.style.visibility = '';
              const named = at && at !== document.body && at !== document.documentElement ? pick(at) : null;
              // empty space far from the slot the layout offers: "here" means this very spot (pinned), as a drop would
              let where = whereOf(s);
              if (pinned(s, { x, y, w: 1, h: 1 })) where = pinWhere({ x, y });
              return { x, y, at: named ? loc(named) : null, where };
            },
            // the element the user means, for the chat: a sketch (its HTML) or a page part (as found in the file)
            about(id) {
              const el = byId(id); if (!el) return null;
              if (isOverlay(el) && !el.dataset.czOf) return { sketch: true, html: pageHtml(el).slice(0, 3000) };
              return { loc: loc(el.dataset.czOf ? origOf(el) || el : el) };
            },
            resketch(id, html) {
              const el = document.querySelector('#' + LAYER + ' > [data-cz-id="' + CSS.escape(id) + '"]');
              if (!el) { toast('Couldn\'t find "' + id + '" in the file or the sketches.', true); return false; }
              el.innerHTML = html; flash(el); save(); return true;
            },
            // Bake: into the page where it was dropped. Computah shows it there at once (waiting, violet) and asks the agent
            // to make the file match: a sketch is added; a lifted page part is moved, with every change the user made.
            bake(id, given) {
              const el = byId(id); if (!el || !isOverlay(el)) return false;
              showGrip(null); hideDrop();
              const r = pageRect(el);
              const absPart = given ? null : absOf(el);
              const s = given || (absPart ? { parent: absPart.parentElement, ref: absPart, after: true, rowish: false } : slotAt(r.x + r.w / 2 - scrollX, r.y + r.h / 2 - scrollY, el));
              const pin = !given && !absPart && pinned(s, r);
              if (el.dataset.czOf) {
                { const o0 = origOf(el); if (o0 && el.__baseInner != null && el.innerHTML === el.__baseInner && o0.innerHTML !== el.innerHTML) { el.innerHTML = o0.innerHTML; el.__base = pageHtml(o0); } }
                const info = window.__czApi.liftInfo(id, given), orig = origOf(el);
                if (!info || !info.changes.length) { el.remove(); if (orig) orig.classList.remove('__cz_ghost'); hidePlace(); return true; }   // back as it was
                const resized = info.changes.some(c => c.startsWith('resized'));
                if (el.dataset.czStyle) el.setAttribute('style', el.dataset.czStyle); else el.removeAttribute('style');
                if (resized) { el.style.boxSizing = 'border-box'; el.style.width = r.w + 'px'; el.style.height = r.h + 'px'; }
                ['czStyle', 'czFrom', 'czOf', 'czSized'].forEach(k => delete el.dataset[k]);
                // where the part was before this drag (its ghost, still in place now; later it's hidden and has no box),
                // less the offset it already had: the source's offset is from where the layout puts it
                const fromR = orig ? pageRect(orig) : null;
                const fromT = orig ? (getComputedStyle(orig).translate || 'none') : 'none';
                let where = whereOf(s);
                el.dataset.czPending = 'move';
                placeAt(el, s);
                if (pin) {
                  where = pinWhere(r);
                  if (fromR) { const t = fromT === 'none' ? [0, 0] : fromT.split(' ').map(parseFloat); where.pin.fx = Math.round(fromR.x - (t[0] || 0)); where.pin.fy = Math.round(fromR.y - (t[1] || 0)); }
                  pinAt(el, where);
                }
                if (absPart) {
                  // positioned art moves by its own left/top: by as much as it was dragged
                  const cs = getComputedStyle(absPart), o = pageRect(absPart);
                  const wasL = Math.round(parseFloat(cs.left) || 0), wasT = Math.round(parseFloat(cs.top) || 0);
                  const L = wasL + (r.x - o.x), T = wasT + (r.y - o.y);
                  el.style.position = cs.position; el.style.left = L + 'px'; el.style.top = T + 'px'; el.style.right = 'auto'; el.style.bottom = 'auto';
                  where = { parent: loc(absPart.parentElement), ref: null, after: false, list: false, abs: { left: L, top: T, wasLeft: wasL, wasTop: wasT, px: r.x, py: r.y } };
                }
                const r1 = intent({ kind: 'move', loc: el.__loc || (orig ? loc(orig) : null), changes: info.changes, made: info.changes.some(c => !c.startsWith('moved')) ? info.now : null, where });
                own(el, r1);
                if (orig) {
                  // moving a part that was already moved (its preview): the preview goes, the part's real original carries on
                  const prev = orig.dataset.czPending === 'move' ? orig : null;
                  const home = prev ? document.querySelector('[data-cz-gone][data-cz-id="' + CSS.escape(orig.dataset.czId || '') + '"]:not([data-cz-pending=move])') : orig;
                  if (prev) prev.remove();
                  if (home) { home.classList.remove('__cz_ghost'); home.classList.add('__cz_gone'); home.dataset.czGone = '1'; own(home, r1); }
                }
                markSpot(el, where); settleIn(el);
                save(); return true;
              }
              const sketch = el.cloneNode(true); sketch.classList.remove('__cz_sel', '__cz_flash'); sketch.removeAttribute('data-cz-wait'); el.removeAttribute('data-cz-wait');
              ['position', 'left', 'top'].forEach(p => el.style.removeProperty(p));
              if (!el.dataset.czSized) { el.style.removeProperty('width'); el.style.removeProperty('height'); }   // its floating box isn't the user's choice
              delete el.dataset.czSized;
              const n = unwrap(el);
              let where = whereOf(s);
              n.dataset.czPending = 'add'; n.__sketch = sketch.outerHTML;
              placeAt(n, s);
              const t0 = document.createElement('template'); t0.innerHTML = pageHtml(n);
              if (pin) { where = pinWhere(r); pinAt(n, where); }
              t0.content.querySelectorAll('[data-cz-id]').forEach(x => x.removeAttribute('data-cz-id'));
              own(n, intent({ kind: 'add', html: t0.innerHTML, where }));
              markSpot(n, where); settleIn(n);
              save(); return true;
            },
            // Unbake (lift): a floating copy to move, resize and restyle; the part stays in the page, hidden, until the bake
            unbake(id, part) {
              const el = part && part.isConnected ? part : byId(id); if (!el || el.closest('#' + LAYER)) return false;
              const r = pageRect(el), c = el.cloneNode(true);
              // turned or scaled (a spinner): its own size, centred where it shows (not the box its rotation covers)
              if (el instanceof HTMLElement && getComputedStyle(el).transform !== 'none' && el.offsetWidth && el.offsetHeight) {
                const ow = el.offsetWidth, oh = el.offsetHeight; r.x = Math.round(r.x + (r.w - ow) / 2); r.y = Math.round(r.y + (r.h - oh) / 2); r.w = ow; r.h = oh;
              }
              c.classList.remove('__cz_sel', '__cz_flash'); if (!c.classList.length) c.removeAttribute('class');
              [c, ...c.querySelectorAll('[data-cz-rid],[data-cz-rids],[data-cz-pending]')].forEach(n => { delete n.dataset.czPending; delete n.dataset.czRid; delete n.dataset.czRids; });
              c.__base = pageHtml(el); c.__baseInner = c.innerHTML;
              c.dataset.czId = id; c.dataset.czOf = '1'; c.__orig = el; c.__loc = loc(el);
              c.dataset.czStyle = el.getAttribute('style') || '';
              c.dataset.czFrom = [r.x, r.y, r.w, r.h].join(',');
              c.style.position = 'absolute'; c.style.margin = '0'; c.style.boxSizing = 'border-box';
              c.style.left = r.x + 'px'; c.style.top = r.y + 'px'; c.style.width = r.w + 'px'; c.style.height = r.h + 'px';
              el.classList.add('__cz_ghost'); el.classList.remove('__cz_sel');
              layer().appendChild(c); freezeLook(el, c); c.__baseInner = c.innerHTML; selectEl(c); showGrip(c); return true;
            },
            // A stylesheet the page links changed on disk: it is fetched again (no reload)
            restyle(name) {
              let n = 0;
              for (const l of document.querySelectorAll('link[rel~="stylesheet"][href]')) {
                let u; try { u = new URL(l.href); } catch (e) { continue; }
                if (!/^(file|https?):$/.test(u.protocol) || u.host && u.host !== location.host) continue;
                if (name && !decodeURIComponent(u.pathname).toLowerCase().endsWith('/' + name.toLowerCase())) continue;
                u.searchParams.set('__cz', Date.now()); l.href = u.href; n++;
              }
              return n;
            },
            // The file changed (the agent saved it): the page is brought to it in place (scroll, selection, sketches, what
            // waits for the agent and what the page's scripts built all stay); what changed glows
            morph(html, adopt) {
              const doc = new DOMParser().parseFromString(html, 'text/html');
              const fkey = n => n.id ? '#' + n.id : n.name ? n.tagName + '|' + n.name + '|' + (n.type === 'radio' || n.type === 'checkbox' ? n.getAttribute('value') || '' : '') : null;
              const fstate = new Map();
              for (const n of document.querySelectorAll('input,textarea,select')) {
                const k = fkey(n); if (!k || n.closest('#' + LAYER)) continue;
                if ((n.type === 'checkbox' || n.type === 'radio') ? n.checked !== n.defaultChecked : n.tagName === 'SELECT' ? [...n.options].some(o => o.selected !== o.defaultSelected) : n.value !== n.defaultValue)
                  fstate.set(k, { n, checked: n.checked, value: n.value });
              }
              const changed = new Set();
              let replaced = 0; const gone = [];
              const ui = n => made.has(n) || n.nodeType === 1 && (/^__cz_/.test(n.id) || n.dataset.czPending === 'add' || n.dataset.czPending === 'move' || n.id === LAYER ||
                                                     n.dataset.czLi && !!n.querySelector(':scope > [data-cz-pending=add],:scope > [data-cz-pending=move]'));   // the list item holding a waiting addition
              const key = n => n.nodeType !== 1 ? null : n.getAttribute('data-cz-id') && !(n.dataset && n.dataset.czLive) ? 'c:' + n.getAttribute('data-cz-id') : n.id ? '#' + n.id : null;
              // an attribute the file changed (the page's own state in the others stays: an open tab, a theme)
              const attrs = (live, f, old) => {
                let diff = false;
                const names = new Set([...f.getAttributeNames(), ...(old ? old.getAttributeNames() : live.getAttributeNames())]);
                for (const a of names) {
                  if (a === 'contenteditable' || a.startsWith('data-cz-') && !f.hasAttribute(a)) continue;
                  const want = f.getAttribute(a);
                  if (old && old.getAttribute(a) === want) continue;
                  if (a === 'class') {
                    if (noCz(live.getAttribute('class')) === noCz(want)) continue;
                    const oldC = new Set(old ? noCz(old.getAttribute('class')).split(/\s+/).filter(Boolean) : []), wantC = noCz(want).split(/\s+/).filter(Boolean);
                    const script = old ? [...live.classList].filter(c => !c.startsWith('__cz_') && !oldC.has(c) && !wantC.includes(c)) : [];   // the page's own state (active, open)
                    const k = [...wantC, ...script, ...[...live.classList].filter(c => c.startsWith('__cz_'))].filter(Boolean).join(' ');
                    if (k) live.setAttribute('class', k); else live.removeAttribute('class');
                    diff = true; continue;
                  }
                  if (want == null) { if (live.hasAttribute(a)) { live.removeAttribute(a); diff = true; } }
                  else if (live.getAttribute(a) !== want) { live.setAttribute(a, want); diff = true; }
                }
                return diff;
              };
              const pair = (live, f) => { live.__f = f; live.__fNow = f; const a = [...live.childNodes], b = [...f.childNodes]; for (let i = 0; i < a.length && i < b.length; i++) pair(a[i], b[i]); };
              // the same in the file (isEqualNode doesn't look into a <template>'s content)
              const same = (a, b) => {
                if (!a.isEqualNode(b)) return false;
                if (a.nodeType !== 1) return true;
                const ta = a.tagName === 'TEMPLATE' ? [a, ...a.querySelectorAll('template')] : [...a.querySelectorAll('template')];
                if (!ta.length) return true;
                const tb = b.tagName === 'TEMPLATE' ? [b, ...b.querySelectorAll('template')] : [...b.querySelectorAll('template')];
                return ta.length === tb.length && ta.every((t, i) => t.innerHTML === tb[i].innerHTML);
              };
              // a part skipped while it waits or is edited: morphs go down to it again until it has caught up with the file
              for (const s of [...skipped]) if (!s.isConnected) skipped.delete(s);
              const holds = live => skipped.size > 0 && [...skipped].some(s => live.contains(s));
              const node = (live, f) => {
                live.__fNow = f;
                if (!adopt && live.nodeType === 1 && (live.dataset.czPending || live.isContentEditable)) { kidsNow(live, f); skipped.add(live); return false; }
                const caughtUp = skipped.delete(live);
                const old = caughtUp ? null : live.__f; live.__f = f;
                if (adopt) { if (live.nodeType === 1) kids(live, f); return false; }
                if (old && same(old, f) && !dirtied.has(live) && !holds(live)) { if (live.nodeType === 1) pairSame(live, f); return false; }   // not changed in the file (its parts learn their new place in it)
                if (live.nodeType !== 1) { if (live.nodeValue !== f.nodeValue) { live.nodeValue = f.nodeValue; return !!f.nodeValue.trim(); } return false; }
                const d = attrs(live, f, caughtUp ? null : old);
                if (live.tagName === 'SCRIPT') return d;
                if (live.tagName === 'TEMPLATE') { if (live.innerHTML !== f.innerHTML) live.innerHTML = f.innerHTML; return d; }
                // only its own attributes changed: its children stay as they are (a list the page's script drew isn't
                // given the file's placeholder items back)
                if (old && old.innerHTML === f.innerHTML && !dirtied.has(live) && !holds(live)) { pairSame(live, f); return d; }
                kids(live, f);
                return d;
              };
              // unchanged in the file: every node of it (words too) is paired with this version, so no older parsed file is
              // kept alive by nodes still pointing into it
              const pairSame = (lp, fp) => {
                const a = [...lp.childNodes].filter(n => !ui(n) && !(n.nodeType === 1 && n.closest && n.closest('#' + LAYER))), b = [...fp.childNodes];
                if (a.length !== b.length) { kidsNow(lp, fp); return; }
                for (let i = 0; i < a.length; i++) {
                  if (a[i].nodeType !== b[i].nodeType) { kidsNow(lp, fp); return; }
                  a[i].__fNow = b[i]; if (!(a[i].nodeType === 1 && (a[i].dataset.czPending || a[i].isContentEditable))) { a[i].__f = b[i]; if (a[i].nodeType === 1) pairSame(a[i], b[i]); } else kidsNow(a[i], b[i]);
                }
              };
              // a waiting part isn't touched, but its parts still learn where they are in the file
              const kidsNow = (lp, fp) => { const a = [...lp.children].filter(n => !ui(n)), b = [...fp.children]; for (let i = 0; i < a.length && i < b.length; i++) { a[i].__fNow = b[i]; kidsNow(a[i], b[i]); } };
              const kids = (lp, fp) => {
                const live = [...lp.childNodes].filter(n => !ui(n));
                // a page may repeat an id (copy-pasted cards): each one pairs with the next one in the file
                const byKey = new Map(); for (const n of live) { const k = key(n); if (k) { if (!byKey.has(k)) byKey.set(k, []); byKey.get(k).push(n); } }
                const used = new Set(), out = [];
                let i = 0;
                for (const f of [...fp.childNodes]) {
                  let m = null; const k = key(f);
                  if (k && byKey.has(k)) m = byKey.get(k).find(x => !used.has(x)) || null;
                  else if (!k) {
                    // an unchanged node without an id: the one that was exactly this in the file (a removal before it
                    // mustn't shift every card onto its neighbour); otherwise the next one in order
                    const same = f.nodeType === 1 ? live.findIndex((x, xi) => xi >= i && !used.has(x) && !key(x) && x.__f && x.__f.isEqualNode(f)) : -1;
                    if (same >= 0) { m = live[same]; i = same + 1; }
                  }
                  if (!m && !k) {
                    let j = i; while (j < live.length && (used.has(live[j]) || key(live[j]))) j++;
                    if (j < live.length && live[j].nodeType === f.nodeType && (f.nodeType !== 1 || live[j].tagName === f.tagName)) { m = live[j]; i = j + 1; }
                  }
                  if (m) { used.add(m); if (node(m, f)) changed.add(m.nodeType === 1 ? m : lp); out.push(m); }
                  else if (!adopt) { const n = document.importNode(f, true); pair(n, f); out.push(n); if (n.nodeType === 1) changed.add(n); else if (n.textContent.trim()) changed.add(lp); }
                }
                if (adopt) return;
                for (const n of live) if (!used.has(n)) { n.remove(); unlink(n); if (n.nodeType === 1) { replaced++; if (gone.length < 50) gone.push(n); } if (n.nodeType === 1 || n.textContent.trim()) changed.add(lp); }
                let at = lp.firstChild;
                for (const n of out) {
                  while (at && at !== n && ui(at)) at = at.nextSibling;
                  if (at === n) at = at.nextSibling; else lp.insertBefore(n, at);
                }
              };
              const B = document.body, Hd = document.head, oldB = B.__f, oldH = Hd.__f;
              const before = new Map();
              if (!adopt) for (const n of B.querySelectorAll('[data-cz-id],[id]')) {
                if (before.size >= 200) break;
                if (n.closest('#' + LAYER) || /^__cz_/.test(n.id)) continue;
                const r = n.getBoundingClientRect(); if (r.bottom > -300 && r.top < innerHeight + 300) before.set(n, r);   // near the view only
              }
              B.__f = doc.body; Hd.__f = doc.head;
              if (adopt) { kids(Hd, doc.head); kids(B, doc.body); return 0; }
              if (!oldH || !same(oldH, doc.head)) kids(Hd, doc.head); else kidsNow(Hd, doc.head);
              if (!oldB || dirtied.has(B) || holds(B) || !same(oldB, doc.body)) { attrs(B, doc.body, oldB); kids(B, doc.body); } else kidsNow(B, doc.body);
              dirtied.clear();
              if (document.title !== doc.title) document.title = doc.title;
              blank();
              if (replaced && scriptHeld(gone)) { clearTimeout(saveTimer); doSave(); post({ t: 'reload', used: !!window.__czUsed }); return 0; }   // the app's code held the old elements
              for (const [k, s] of fstate) {
                if (s.n.isConnected) continue;   // the same field: it kept its state
                let m = null; try { m = k[0] === '#' ? document.getElementById(k.slice(1)) : [...document.querySelectorAll('input,textarea,select')].find(x => fkey(x) === k); } catch (e) {}
                if (!m || m.closest('#' + LAYER)) continue;
                if (m.type === 'checkbox' || m.type === 'radio') m.checked = s.checked; else m.value = s.value;
              }
              glide(before);
              // what glows: the smallest changed parts
              const list = [...changed].filter(n => n.nodeType === 1 && n.isConnected && n !== document.body && n !== document.documentElement && !n.closest('head'));
              const inner = new Set(); for (const n of list) for (let p = n.parentElement; p && p !== B; p = p.parentElement) { if (inner.has(p)) break; inner.add(p); }
              list.filter(n => !inner.has(n)).slice(0, 30).forEach(flash);
              lastChanged = list.filter(n => !inner.has(n)).slice(0, 30);
              showGrip(null); placeBadges(); setTimeout(placeBadges, 450);   // and once what moved has glided there
              return list.length;
            },
            // Previews of requests (those the test picks) go back to the file's version: an addition or move is taken out,
            // a style or text change puts back what the element had, a removed part shows again. Additions in `back` (the
            // agent didn't make them) return to the sketch layer.
            unpreview(test, back, quiet, now, apply, onlyIf) {
              const took = new Set();
              document.querySelectorAll('[data-cz-pending]').forEach(n => {
                const rs = ridsOf(n); if (!rs.some(test)) return;
                if (onlyIf && !rs.every(onlyIf)) { window.__czApi.status('Part of it was already sent: it comes back after the agent.', false, 2500); return; }
                if (!onlyIf && !rs.every(test)) { const left = rs.filter(x => !test(x)); rs.filter(test).forEach(x => took.add(x)); n.dataset.czRid = left[left.length - 1]; n.dataset.czRids = left.join(','); return; }
                rs.forEach(x => took.add(x));
                const r = +n.dataset.czRid;
                const kind = n.dataset.czPending;
                if (kind === 'add' || kind === 'move') {
                  if (kind === 'add' && n.__sketch && back && rs.some(x => back.includes(x))) { const t = document.createElement('template'); t.innerHTML = n.__sketch; if (t.content.firstElementChild) layer().appendChild(t.content.firstElementChild); }
                  const orig = kind === 'move' && apply ? [...document.querySelectorAll('[data-cz-gone]')].find(o => ridsOf(o).some(x => rs.includes(x))) : null;
                  if (orig && n.dataset.czInPlace) {
                    // dropped in free space, kept where the layout has it and offset there: the part back in its own place
                    const was = n.classList.contains('__cz_sel');
                    n.remove(); orig.classList.remove('__cz_ghost', '__cz_gone'); if (was) orig.classList.add('__cz_sel');
                    unpend(orig); delete orig.dataset.czGone;
                    return;
                  }
                  if (orig) {
                    const was = n.classList.contains('__cz_sel');
                    dirty(orig.parentElement); n.replaceWith(orig); dirty(orig.parentElement);   // the file decides where it is now
                    orig.classList.remove('__cz_ghost', '__cz_gone'); if (was) orig.classList.add('__cz_sel');
                    unpend(orig); delete orig.dataset.czGone;
                    return;
                  }
                  const li = n.parentElement && n.parentElement.dataset.czLi ? n.parentElement : null; n.remove(); if (li && !li.children.length) li.remove();
                  return;
                }
                if (n.dataset.czGone) return;   // a moved part's original: its move brings it back (below), whole
                unpend(n);
              });
              document.querySelectorAll('[data-cz-gone]').forEach(n => { if (!ridsOf(n).some(test) || onlyIf && !ridsOf(n).every(onlyIf) || !onlyIf && !ridsOf(n).every(test)) return; ridsOf(n).forEach(x => took.add(x)); unpend(n); n.classList.remove('__cz_ghost', '__cz_gone'); delete n.dataset.czGone; delete n.dataset.czRid; delete n.dataset.czRids; });
              if (now) { saveQuiet = !!quiet; clearTimeout(saveTimer); doSave(); } else save(quiet);
              return [...took];
            },
            // the agent's turn is over: requests up to `upTo` are the file's now (`back`: additions it didn't make)
            settle(html, upTo, back) {
              // requests answered before the previous turn: nothing reads them any more (check() runs right after a turn)
              for (const [r, n] of ridEl) if (r <= prevUpTo) { ridEl.delete(r); ridSlot.delete(r); if (n && !n.isConnected) { delete n.__f; delete n.__fNow; delete n.__base; delete n.__before; } }
              for (const o of [...spotted]) if (!o.isConnected) { spotted.delete(o); delete o.__f; delete o.__fNow; }
              prevUpTo = Math.max(prevUpTo, upTo === Infinity ? rid : upTo);
              // where the user put things, to compare with where the file puts them (Keep my spot)
              const spots = [...document.querySelectorAll('[data-cz-pending=add],[data-cz-pending=move],[data-cz-pending=style]')].filter(n => n.__spot && ridsOf(n).some(r => r <= upTo))
                .filter(n => !(n.__spot.ref && n.__spot.ref.dataset && (movedAt.get(spotKey(n.__spot.ref)) || 0) > (n.__spot.at || 0)))   // its neighbour was moved after it: the later move says where things go
                .map(n => ({ words: firstWords(n).slice(0, 40), id: n.dataset.czLive ? null : n.dataset.czId, spot: n.__spot,
                             tag: n.tagName, cls: noCz(n.getAttribute('class')),
                             node: n.dataset.czPending === 'move' ? [...document.querySelectorAll('[data-cz-gone]')].find(o => ridsOf(o).some(x => ridsOf(n).includes(x))) : n.dataset.czPending === 'style' ? n : null }));
              window.__czApi.unpreview(r => r <= upTo, back || [], true, false, true);
              window.__czApi.dropWaiting(upTo, back);
              const changed = window.__czApi.morph(html);
              setTimeout(() => keepSpot(spots), 300);   // after what moved has glided there (measured at rest)
              return changed;
            },
            // a request taken back before it was sent (Ctrl+Z in the pause): its preview goes, a sketch comes back
            revert(r, queued) { const q = new Set(queued || [r]); const took = window.__czApi.unpreview(x => x === r, [r], true, false, false, x => q.has(x)); if (took.length) window.__czApi.status('Taken back.', false, 1500); return took; },
            // the Alt chat is open: clicks point at things (numbered badges); closed, the badges go
            pointing(on, base) { pointing = !!on; ptBase = on ? base || 0 : 0; if (!on) { document.querySelectorAll('.__cz_pt').forEach(b => b.remove()); document.querySelectorAll('.__cz_pointed').forEach(n => n.classList.remove('__cz_pointed')); } return true; },
            // the element the agent changed in its last turn (for "Not like that")
            recent(id) { const el = byId(id); return !!el && lastChanged.some(n => n === el || n.contains(el) || el.contains(n)); },
            // the agent's file edit is about to land on the part with this id: a dashed outline until the save
            aim(id) { const el = id ? document.querySelector('[data-cz-id="' + CSS.escape(id) + '"]:not(#' + LAYER + ' *)') : null; if (!el) return false; el.classList.add('__cz_aim'); setTimeout(() => el.classList.remove('__cz_aim'), 8000); return true; },
            hintsSeen(map) { Object.assign(seen, map || {}); return true; },
            again(fails, retry) { offerAgain(fails, retry); return true; },
            // after the agent's turn: does the page show what was asked? (what it can tell for sure; nothing guessed)
            check(items) {
              const out = [];
              const probe = (prop, v) => { const p = document.createElement('div'); p.style.setProperty(prop, v); document.body.appendChild(p); const c = getComputedStyle(p).getPropertyValue(prop); p.remove(); return c; };
              for (const it of items || []) {
                const L = it.loc || {};
                const mine = ridEl.get(it.rid);
                const el = mine && mine.isConnected && !mine.closest('#' + LAYER) ? mine
                         : L.id ? document.querySelector('[' + (L.idAttr || 'data-cz-id') + '="' + CSS.escape(L.id) + '"]:not(#' + LAYER + ' *)') : null;
                const otherWidth = it.vw && Math.abs(innerWidth - it.vw) > 8;   // the window was resized since: a size or a @media rule may not apply here
                const changedSince = el && ridsOf(el).some(x => x > it.rid);   // the user changed this part again since: that's what counts now
                if (it.kind === 'style' && it.value && el && el.isConnected && !otherWidth && !changedSince) {
                  const want = measure(el, it.prop, it.value), have = measure(el, it.prop);
                  if (want && have && !near(want, have)) out.push({ rid: it.rid, fact: (L.text ? '"' + L.text + '" ' : '') + it.prop + ' is ' + have + ', asked ' + it.value });
                  else if (it.img && getComputedStyle(el).backgroundImage !== 'none') out.push({ rid: it.rid, fact: (L.text ? '"' + L.text + '" ' : '') + 'still has its background picture or gradient over the colour' });
                  else if (it.all && it.rule) {
                    let others = []; try { others = [...document.body.querySelectorAll(it.rule.sel)].filter(n => n !== el && n.__tabFor === it.rid); } catch (e) {}
                    const off = others.filter(n => !near(measure(n, it.prop, it.value), measure(n, it.prop)));
                    if (off.length) out.push({ rid: it.rid, fact: off.length + ' of the ' + (others.length + 1) + ' using ' + it.rule.sel + ' don\'t show ' + it.prop + ' ' + it.value });
                  }
                  // asked for this one only, and every other one using the rule got it too
                  else if (!it.all && it.rule && it.rule.count > 1 && want === have && want !== (it.was || '').trim()) {
                    let others = []; try { others = [...document.querySelectorAll(it.rule.sel)].filter(o => o !== el && !o.closest('#' + LAYER)); } catch (e) {}
                    if (others.length && others.every(o => getComputedStyle(o).getPropertyValue(it.prop) === want))
                      out.push({ rid: it.rid, fact: 'the other ' + others.length + ' using ' + it.rule.sel + ' got ' + it.prop + ' ' + it.value + ' too (asked for this one only)' });
                  }
                }
                const newer = changedSince;
                if (it.kind === 'text' && el && !el.isContentEditable && !newer) {
                  const now = wordsOf(el), to = it.to || '';
                  if (to && !now.includes(to) || it.from && now === it.from && it.from !== to) out.push({ rid: it.rid, fact: to ? 'the words are "' + now.slice(0, 40) + '", asked "' + to.slice(0, 40) + '"' : '"' + now.slice(0, 40) + '" is still there, asked to empty it' });
                  else if (it.br && it.html && (it.html.match(/<br\b/gi) || []).length > el.querySelectorAll('br').length) out.push({ rid: it.rid, fact: 'the line break isn\'t there' });
                }
                const rs = it.kind === 'move' && (it.changes || []).map(c => /^resized: \d+×\d+ → (\d+)×(\d+)/.exec(c)).find(Boolean);
                if (rs && el && el.isConnected && !otherWidth) {
                  const q = el.getBoundingClientRect();
                  if (Math.abs(q.width - rs[1]) > 8 || Math.abs(q.height - rs[2]) > 8) out.push({ rid: it.rid, fact: (L.text ? '"' + L.text + '" ' : '') + 'is ' + Math.round(q.width) + '×' + Math.round(q.height) + ', asked ' + rs[1] + '×' + rs[2] });
                }
                if (it.kind === 'attr' && el && el.isConnected && !changedSince && (el.getAttribute(it.attr) || '') !== (it.to || ''))
                  out.push({ rid: it.rid, fact: 'its ' + it.attr + ' is "' + (el.getAttribute(it.attr) || '').slice(0, 40) + '", asked "' + (it.to || '').slice(0, 40) + '"' });
                if (it.kind === 'remove' && el && el.isConnected && !el.classList.contains('__cz_gone')) out.push({ rid: it.rid, fact: '"' + (L.text || L.tag) + '" is still there' });
              }
              return out;
            },
            relocate(rids) {
              const out = {};
              for (const r of rids || []) {
                const el = ridEl.get(r), s = ridSlot.get(r), o = {};
                if (el && el.isConnected && el.__fNow) o.loc = loc(el);
                if (s && s.parent && s.parent.isConnected && (!s.ref || s.ref.isConnected)) o.where = whereOf(s);
                out[r] = o;
              }
              return out;
            },
            // the request has left: Tab can't widen it any more
            sent() { lastStyle = null; return true; },
            // the sketches as they'd be saved (C# writes them itself right before a reload)
            sketchItems() { return [...layer().children].filter(n => !n.dataset.czOf && !n.dataset.czPending).map(n => { const c = n.cloneNode(true); c.classList.remove('__cz_sel', '__cz_flash'); if (!c.classList.length) c.removeAttribute('class'); return c.outerHTML; })
                              .concat(waitingSketches()); },
            // sketches kept for additions that were waiting (a reload came in between): the agent's answer decides
            dropWaiting(upTo, back) {
              [...layer().querySelectorAll(':scope > [data-cz-wait]')].forEach(s => {
                const r = +s.dataset.czWait; if (!(r <= upTo)) return;
                if ((back || []).includes(r)) s.removeAttribute('data-cz-wait'); else s.remove();   // not added: it stays a sketch
              });
              return true;
            },
            // a blank page got made from its boxes: the boxes go (pictures stay, to be placed); undoable
            clearRooms() { [...layer().children].filter(n => !n.dataset.czOf && !n.querySelector('img')).forEach(n => n.remove()); save(); return true; },
            // the sketches from the sketch file (on load, after an undo)
            sketch(items) {
              const l = layer();
              const was = l.querySelector(':scope > .__cz_sel'), selId = was && was.dataset.czId;
              [...l.children].filter(n => !n.dataset.czOf && !n.dataset.czPending).forEach(n => n.remove());
              for (const h of items || []) { const t = document.createElement('template'); t.innerHTML = h; if (t.content.firstElementChild) l.appendChild(t.content.firstElementChild); }
              if (selId) { const n = l.querySelector(':scope > [data-cz-id="' + CSS.escape(selId) + '"]'); if (n) { selectEl(n); showGrip(n); } }   // still selected: the keys go on working on it
              return true;
            },
            // the page went back or forward in its history: what the chips offered is about another state
            clearChips() { document.querySelectorAll('#__cz_spot,#__cz_spotchip,#__cz_again').forEach(n => n.remove()); lastSpots = null; return true; },
            // a small note at the bottom right: what Computah is doing for the user, the agent's answer
            // busy without a time: the line about what's going on (the pause, the agent working, what goes next), kept
            // until replaced; anything else is a note for a while, shown over it (the line still shows under the note)
            status(text, busy, ms, bar, keep) {
              // a new change's pause: the user acts again, an older note is done with
              if (busy && !ms) { if (bar && stNote) { clearTimeout(stNote.h); stNote = null; if (stSub) clearTimeout(stSub.h); stSub = null; } stWork = text || null; stRender(bar); return true; }
              if (!text) { if (stNote) clearTimeout(stNote.h); stNote = null; stRender(); return true; }
              // an agent's answer may be markdown: read as text
              text = String(text).replace(/\*\*([^*]+)\*\*/g, '$1').replace(/__([^_]+)__/g, '$1').replace(/`([^`]+)`/g, '$1').replace(/^#{1,6}\s+/gm, '')
                                 .replace(/([.:!?])[ \t]+[-*•][ \t]+/g, '$1\n• ').replace(/\n\s*[-*•][ \t]+/g, '\n• ').replace(/\n{2,}/g, '\n').trim();
              const t = Math.min(30000, Math.max(ms || 6000, text.length * 55));   // long enough to read
              // an answer that matters (a question, what didn't land) isn't pushed away by a plain one: that goes under it
              if (stNote && stNote.keep && !keep) {
                if (stSub) clearTimeout(stSub.h);
                stSub = { text, h: setTimeout(() => { stSub = null; stRender(); }, Math.min(t, 9000)) };
                stRender(); return true;
              }
              if (stNote) clearTimeout(stNote.h);
              stNote = { text, busy, keep: !!keep, h: setTimeout(() => { stNote = null; stRender(); }, t) };
              stRender(); return true;
            },
            // the shared styles with these rules added or replaced by selector (an empty rule removes one)
            mergeCss(text, css) {
              const parse = t => { try { const sh = new CSSStyleSheet(); sh.replaceSync(t || ''); return [...sh.cssRules]; } catch (e) { return null; } };
              const add = parse(css); if (!add) return null;
              const key = r => r instanceof CSSStyleRule ? 's:' + r.selectorText : r.cssText.split('{')[0].trim();
              const out = (parse(text) || []).map(r => ({ k: key(r), t: r.cssText }));
              for (const r of add) {
                const k = key(r), i = out.findIndex(o => o.k === k);
                if (r instanceof CSSStyleRule && r.style.length === 0 && !(r.cssRules && r.cssRules.length)) { if (i >= 0) out.splice(i, 1); continue; }
                if (i >= 0) out[i].t = r.cssText; else out.push({ k, t: r.cssText });
              }
              return '\n' + out.map(o => o.t).join('\n') + '\n';
            },
            duplicate(id) {
              const el = byId(id); if (!el) return null;
              const c = el.cloneNode(true), r = pageRect(el);
              c.dataset.czId = newId(); c.classList.remove('__cz_sel', '__cz_flash'); if (!c.classList.length) c.removeAttribute('class');
              delete c.dataset.czBaked; delete c.dataset.czStyle; delete c.dataset.czFrom; delete c.dataset.czTmp;
              c.querySelectorAll('.__cz_sel,.__cz_flash').forEach(n => n.classList.remove('__cz_sel', '__cz_flash'));
              c.querySelectorAll('[data-cz-id]').forEach(n => n.dataset.czId = newId());   // no two elements share an id
              c.style.position = 'absolute'; c.style.left = (r.x + 20) + 'px'; c.style.top = (r.y + 20) + 'px';
              // floating at the original's outer size; baked, it gets the original's own page style back
              c.dataset.czStyle = el.dataset.czStyle !== undefined ? el.dataset.czStyle : (el.getAttribute('style') || '');
              c.style.boxSizing = 'border-box'; c.style.margin = '0';
              c.style.width = r.w + 'px'; c.style.height = r.h + 'px';
              layer().appendChild(c); save(); return c.dataset.czId;
            },
            html(id) { const el = byId(id); return el ? pageHtml(el) : null; },
            // one place up or down among its neighbours (the same request as a drag there)
            shove(id, dir) {
              let el = byId(id); if (!el || el.closest('#' + LAYER)) return false;
              const sibOf = e => { let s = dir > 0 ? e.nextElementSibling : e.previousElementSibling; while (s && (!inFlow(s) || /^(add|move)$/.test(s.dataset.czPending || ''))) s = dir > 0 ? s.nextElementSibling : s.previousElementSibling; return s; };
              let sib = sibOf(el);
              // a component's only part (a card its own tag renders, in a list): the component moves
              while (!sib && window.__czApp && el.parentElement && el.parentElement !== document.body && el.parentElement.tagName.includes('-') && el.parentElement.children.length === 1) { el = el.parentElement; sib = sibOf(el); }
              if (sib && el !== byId(id)) id = idOf(el);
              if (!sib) { window.__czApi.status(dir > 0 ? 'It is already the last one.' : 'It is already the first one.', false, 1800); return false; }
              const parent = el.parentElement;
              window.__czApi.unbake(id);
              return window.__czApi.bake(id, { parent, ref: sib, after: dir > 0, rowish: false });
            },
            // Ctrl+D on a page part: one more of it right after it (a request; the user then changes its words)
            copyAfter(id) {
              const el = byId(id); if (!el || el.closest('#' + LAYER)) return false;
              if (el.dataset.czPending || isSection(el)) { window.__czApi.status('Ctrl+D copies a part, not a whole section or something not in the file yet.', false, 3000); return false; }
              const c = el.cloneNode(true);
              // the copy's own ids (email → email-2), with its label's for= and aria-* links pointing at them: each label stays tied to its field
              const all = [c, ...c.querySelectorAll('*')], fresh = new Map();
              all.forEach(n => { if (n.id) { let k = 2, v; do { v = n.id.replace(/-\d+$/, '') + '-' + k++; } while (document.getElementById(v) || [...fresh.values()].includes(v)); fresh.set(n.id, v); } });
              all.forEach(n => {
                ['data-cz-id', 'data-cz-live'].forEach(a => n.removeAttribute(a));
                if (n.id) n.id = fresh.get(n.id);
                for (const a of ['for', 'aria-labelledby', 'aria-describedby', 'aria-controls']) {
                  const v = n.getAttribute(a); if (v == null) continue;
                  const t = v.split(/\s+/).map(x => fresh.get(x) || x).join(' ');
                  if (v.split(/\s+/).some(x => fresh.has(x))) n.setAttribute(a, t); else n.removeAttribute(a);   // a link out of the copy would be a second label for the original
                }
              });
              c.classList.remove('__cz_sel', '__cz_flash');
              const s = { parent: el.parentElement, ref: el, after: true };
              const where = whereOf(s), like = loc(el);
              c.dataset.czPending = 'add';
              el.after(c); settleIn(c);
              own(c, intent({ kind: 'add', html: pageHtml(c), where, like }));
              c.__spot = null;
              selectEl(c); hint('copy', 'Double-click its words to change them');
              return true;
            },
            // A lifted page part, before its bake: what it was in the page, what it is now, and every change the user
            // made (where it went, size, style, attributes, text). Null when it wasn't lifted from the page.
            liftInfo(id, given) {
              const el = byId(id); if (!el || !el.dataset.czOf) return null;
              const orig = origOf(el); if (!orig) return null;
              const t = document.createElement('template'); t.innerHTML = pageHtml(el);
              const now = t.content.firstElementChild;
              const bt = document.createElement('template'); bt.innerHTML = el.__base != null ? el.__base : pageHtml(orig);
              const before = bt.content.firstElementChild;
              const r = pageRect(el), from = (el.dataset.czFrom || '').split(',').map(Number);
              const nm = n => n === document.body ? 'the page body' : '<' + n.tagName.toLowerCase() + '> ' + JSON.stringify(firstWords(n).slice(0, 40));
              const where = (p, ref, after) => 'in ' + nm(p) + (ref ? ', ' + (after ? 'after ' : 'before ') + nm(ref) : ', as its first item');
              let prev = orig.previousElementSibling; while (prev && !inFlow(prev)) prev = prev.previousElementSibling;
              let next = orig.nextElementSibling; while (next && !inFlow(next)) next = next.nextElementSibling;
              const home = orig.parentElement, wasAt = where(home, prev || next, !!prev);
              const s = given || slotAt(r.x + r.w / 2 - scrollX, r.y + r.h / 2 - scrollY, el);
              const changes = [];
              const moved = !!given || from.length === 4 && (Math.abs(from[0] - r.x) >= 6 || Math.abs(from[1] - r.y) >= 6);
              const sameSpot = s.parent === home && ((s.ref === prev && s.after) || (s.ref === next && !s.after) || (!s.ref && !prev && !next));
              if (moved && (!sameSpot || absOf(el))) changes.push('moved (it was ' + wasAt + (s.parent === home ? '; same container' : '; now another container') + ')');
              if (el.dataset.czSized === '1' && from.length === 4 && (Math.abs(from[2] - r.w) >= 6 || Math.abs(from[3] - r.h) >= 6))
                changes.push('resized: ' + from[2] + '×' + from[3] + ' → ' + r.w + '×' + r.h + ' px');
              const decl = s0 => { const o = {}; (s0 || '').split(/;(?![^(]*\))/).forEach(d => { const i = d.indexOf(':'); if (i > 0) o[d.slice(0, i).trim().toLowerCase()] = d.slice(i + 1).trim(); }); return o; };
              const a = decl(before.getAttribute('style')), b = decl(now.getAttribute('style'));
              for (const k of new Set([...Object.keys(a), ...Object.keys(b)]))
                if (a[k] !== b[k]) changes.push(a[k] === undefined ? 'added ' + k + ': ' + b[k] : b[k] === undefined ? 'removed ' + k + ' (was ' + a[k] + ')' : k + ' changed from ' + a[k] + ' to ' + b[k]);
              if (before.tagName !== now.tagName) changes.push('element: <' + before.tagName.toLowerCase() + '> → <' + now.tagName.toLowerCase() + '>');
              const attrs = n => { const o = {}; for (const at of n.attributes) if (at.name !== 'style' && !at.name.startsWith('data-cz-')) o[at.name] = at.value; return o; };
              const A = attrs(before), B = attrs(now);
              for (const k of new Set([...Object.keys(A), ...Object.keys(B)]))
                if ((A[k] || '') !== (B[k] || '')) changes.push(k + ': ' + JSON.stringify(A[k] || '') + ' → ' + JSON.stringify(B[k] || ''));
              const tx = n => n.textContent.trim().replace(/\s+/g, ' ');
              if (tx(before) !== tx(now)) changes.push('text: ' + JSON.stringify(tx(before).slice(0, 160)) + ' → ' + JSON.stringify(tx(now).slice(0, 160)));
              else if (before.innerHTML.trim() !== now.innerHTML.trim()) changes.push('its inner HTML changed (compare before and now)');
              return { changes, before: before.outerHTML.slice(0, 3000), now: now.outerHTML.slice(0, 3000) };
            },

            flush() { flushSave(); return true; },
            undo() { flushSave(); post({ t: 'undo' }); return true; },
            redo() { flushSave(); post({ t: 'redo' }); return true; },
            inspect(id) { const el = id ? byId(id) : null; if (el) selectEl(el); inspect(el); return true; },
            // the page's look, for the agent to match: CSS variables, fonts, the colours, radii and spacing used most
            tokens() {
              const vars = [];
              const seen = new Set();
              const walk = rules => { for (const r of rules) {
                if (r.cssRules && !r.selectorText) { walk(r.cssRules); continue; }   // @media, @layer, @supports
                if (r.selectorText && /(^|,)\s*(:root|html|body)\s*(,|$)/.test(r.selectorText))
                  for (const p of r.style) if (p.startsWith('--') && !seen.has(p) && vars.length < 40) { seen.add(p); vars.push(p + ':' + r.style.getPropertyValue(p).trim()); }
              } };
              for (const sh of document.styleSheets) { try { walk(sh.cssRules); } catch (e) { } }
              const count = new Map(), add = (k, v) => { if (!v || v === '0px' || v === 'none' || v === 'normal' || v === 'rgba(0, 0, 0, 0)') return; const key = k + ' ' + v; count.set(key, (count.get(key) || 0) + 1); };
              const all = [...document.body.querySelectorAll('*')], step = Math.max(1, Math.ceil(all.length / 400));
              all.filter((_, i) => i % step === 0).forEach(n => {
                if (n.closest('#' + LAYER) || SKIP(n)) return;
                const cs = getComputedStyle(n);
                add('color', cs.color); add('background', cs.backgroundColor); add('radius', cs.borderTopLeftRadius);
                add('font', cs.fontFamily.split(',')[0] + ' ' + cs.fontSize + ' ' + cs.fontWeight); add('gap', cs.gap); add('padding', cs.padding);
              });
              const top = k => [...count.entries()].filter(([x]) => x.startsWith(k + ' ')).sort((a, b) => b[1] - a[1]).slice(0, 5).map(([x]) => x.slice(k.length + 1));
              const b = getComputedStyle(document.body);
              return { vars, body: b.fontFamily + ' ' + b.fontSize + ', ' + b.color + ' on ' + b.backgroundColor,
                       colors: top('color'), backgrounds: top('background'), radii: top('radius'), fonts: top('font'), gaps: top('gap'), paddings: top('padding') };
            },
            select(id) { selectEl(id ? byId(id) : null); },
            // an SVG icon made into a PNG (the page has the browser's renderer): sent back as a data URL
            iconFromSvg(svg, size) {
              if (!/xmlns=/.test(svg)) svg = svg.replace(/<svg\b/i, '<svg xmlns="http://www.w3.org/2000/svg"');
              const img = new Image();
              img.onload = () => {
                const c = document.createElement('canvas'); c.width = c.height = size;
                c.getContext('2d').drawImage(img, 0, 0, size, size);
                post({ t: 'icon', png: c.toDataURL('image/png') });
              };
              img.onerror = () => post({ t: 'icon', error: 'that SVG could not be drawn' });
              img.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg);
              return true;
            },
            outline() {
              const items = [];
              const tag = el => isOverlay(el) ? (el.dataset.czOf ? 'lifted' : 'sketch') : made.has(el) ? 'built by the page script' : 'page';
              const all = [...document.querySelectorAll('[data-cz-id]')];
              [...all.filter(isOverlay), ...all.filter(n => !isOverlay(n))].forEach(el => {
                if (items.length >= 60) return;
                const r = pageRect(el);
                items.push({ id: el.dataset.czId, kind: tag(el), label: label(el), x: r.x, y: r.y, w: r.w, h: r.h });
              });
              return { title: document.title, w: document.documentElement.scrollWidth, h: document.documentElement.scrollHeight, items };
            }
          };
          for (const k of Object.keys(window.__czApi)) window.__czApi[k] = ours(window.__czApi[k]);
        })();
        """;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    public CanvasWindow(CanvasRef r)
    {
        Ref = r; Page = r.Path;
        Monitors.Work(this);
        Opened.Add(this); Closed += (_, _) => { Opened.Remove(this); AppCanvasesChanged?.Invoke(); };
        if (r.Url != null) Dispatcher.BeginInvoke(() => AppCanvasesChanged?.Invoke());
        ApplyLook();
        Width = 1100; Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x1D, 0x24));
        Content = r.Url != null ? AppShell() : web;
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
            // Alt alone belongs to the canvas (its small chat): without this, Windows also puts the window in its
            // system-menu mode, and the next key or click became a menu command (N = minimize).
            HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                const int WM_SYSCOMMAND = 0x0112, SC_KEYMENU = 0xF100;
                if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_KEYMENU && lParam == IntPtr.Zero) handled = true;
                return IntPtr.Zero;
            });
        };
        Loaded += async (_, _) =>
        {
            if (hwnd != IntPtr.Zero) Native.SetCaptureExcluded(hwnd, false);   // the agent may look at it
            await Init();
        };
    }

    async Task Init()
    {
        try
        {
            await web.EnsureCoreWebView2Async(await LiveMockupWindow.Env());
            var c = web.CoreWebView2;
            // the agent's browser tool reaches this page too (c1, c2…)
            var asPage = WebPages.Add(web, "canvas", () => "app canvas \"" + Dispatcher.Invoke(() => Title) + "\"");   // (asked from the agent's tool thread)
            Closed += (_, _) => WebPages.Remove(asPage);
            c.Settings.AreDevToolsEnabled = false;
            c.Settings.AreDefaultContextMenusEnabled = false;
            c.Settings.IsStatusBarEnabled = false;
            // built pages (module scripts, fetch, /assets paths) need a real origin: the canvas's folder is served as one
            // the page only: links and forms don't navigate away, no popups or downloads
            c.NavigationStarting += (_, e) =>
            {
                // only the canvas file itself (a link, a form's submit with "?…", anything else stays put); a cancelled
                // navigation leaves the page as it was, so it stays ready for the agent's changes
                var u = e.Uri;
                if (App) { if (!AppNavigation(u)) e.Cancel = true; return; }
                int q = u.IndexOfAny(new[] { '?', '#' });
                var self = PageUri;
                if (navTo != null && u.Equals(navTo, StringComparison.OrdinalIgnoreCase)) { navTo = null; ready = false; return; }   // ours (another page, at its #part)
                if (q >= 0 && u[q] == '#' && u[..q].Equals(self, StringComparison.OrdinalIgnoreCase) && ready) return;   // an in-page link (#faq)
                if (!(q >= 0 ? u[..q] : u).Equals(self, StringComparison.OrdinalIgnoreCase) || q >= 0)
                {
                    e.Cancel = true;
                    if (ready) Dispatcher.BeginInvoke(() => Follow(u));   // a link: another page of the site opens here, the rest is said
                    return;
                }
                ready = false;
            };
            // a navigation that failed: no new page will say it's ready, so an undo in flight is over
            c.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) { loadFailures = 0; return; }
                if (e.WebErrorStatus == Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.OperationCanceled) return;   // ours (a link)
                if (App && e.HttpStatusCode > 0 && e.HttpStatusCode is not (502 or 503 or 504)) return;   // (the app answered: its own 404 or error page is what it shows)
                if (App) { AppDown(e.WebErrorStatus.ToString()); return; }
                Paths.Log($"canvas: the page didn't load ({e.WebErrorStatus})");
                if (++loadFailures <= 1) Reload();
            };
            c.NewWindowRequested += (_, e) => { e.Handled = true; var u = e.Uri; if (ready) Dispatcher.BeginInvoke(() => Follow(u)); };
            c.DownloadStarting += (_, e) => e.Cancel = true;
            c.WebMessageReceived += (_, e) => OnMessage(e.TryGetWebMessageAsString());
            if (App)
            {
                await c.AddScriptToExecuteOnDocumentCreatedAsync(AppLayer);
                c.SourceChanged += (_, e) =>
                {
                    try { if (c.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) appAt = c.Source; } catch { }
                    if (!e.IsNewDocument && ready) Dispatcher.BeginInvoke(AppRoute);   // a route of the app (a new page says it's ready itself)
                };
            }
            await c.AddScriptToExecuteOnDocumentCreatedAsync(Editor);
            Reload();
            Watch();
        }
        catch (Exception ex)
        {
            Paths.Log("canvas: WebView2 failed: " + ex.Message);
            Content = new TextBlock { Text = "Canvases need the Microsoft Edge WebView2 Runtime (it comes with Windows 11).", Margin = new Thickness(16),
                                      Foreground = System.Windows.Media.Brushes.White };
        }
    }

    /// Its name and icon on the window and the taskbar.
    /// The agent's SVG icon: drawn by the page into a PNG, saved next to the canvas, then used.
    public void MakeIcon(string svg) => Run($"__czApi.iconFromSvg({J(svg.Trim())}, 128)");

    /// The person's own image file as the icon (PNG, JPG, ICO, BMP, GIF; an SVG goes through the page).
    public bool UseImageFile(string file)
    {
        try
        {
            if (file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) { MakeIcon(File.ReadAllText(file)); return true; }
            var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(file), System.Windows.Media.Imaging.BitmapCreateOptions.None,
                                                                       System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var frame = dec.Frames.OrderByDescending(f => f.PixelWidth).First();
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frame));
            Directory.CreateDirectory(Path.GetDirectoryName(Ref.IconImagePath)!);
            using (var f = File.Create(Ref.IconImagePath)) enc.Save(f);
            IconImageMade?.Invoke();
            return true;
        }
        catch (Exception ex) { Paths.Log("canvas icon file: " + ex.Message); return false; }
    }

    static System.Windows.Media.ImageSource? LoadPicture(string path)
    {
        try
        {
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;   // no lock on the file
            bi.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            bi.UriSource = new Uri(path);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    public void ApplyLook()
    {
        Title = (Ref.Icon != null && Ref.IconImage == null ? Ref.Icon + "  " : "") + Ref.Title +
                (string.Equals(Page, Ref.Path, StringComparison.OrdinalIgnoreCase) || Page == "" ? "" : " · " + Path.GetFileName(Page)) + " · Canvas";
        if (Ref.IconImage is { } pic && File.Exists(pic) && LoadPicture(pic) is { } img) { Icon = img; return; }
        // a colour without an icon: the title's first letters on that colour
        var text = Ref.Icon is { Length: > 0 } i ? i
                 : Ref.IconColor != null ? new string(Ref.Title.Where(char.IsLetterOrDigit).Take(2).ToArray()).ToUpperInvariant() : null;
        Icon = text is { Length: > 0 } ? IconTile(text, Ref.IconColor) : DockWindow.LoadFace("canvas.ico");
    }

    /// An emoji or letters on a rounded dark tile, for the window and taskbar icon.
    internal static System.Windows.Media.ImageSource IconTile(string text, string? color = null)
    {
        const int size = 64;
        var fill = System.Windows.Media.Color.FromRgb(0x1F, 0x3B, 0x47);
        var edge = System.Windows.Media.Color.FromRgb(0x5C, 0xE1, 0xFF);
        if (color != null && CanvasBoard.NormalColor(color) is { } hex &&
            System.Windows.Media.ColorConverter.ConvertFromString(hex) is System.Windows.Media.Color c)
        {
            fill = c;   // the tile in that colour, a lighter rim of it
            edge = System.Windows.Media.Color.FromRgb((byte)(c.R + (255 - c.R) * 0.45), (byte)(c.G + (255 - c.G) * 0.45), (byte)(c.B + (255 - c.B) * 0.45));
        }
        var v = new System.Windows.Media.DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRoundedRectangle(new System.Windows.Media.SolidColorBrush(fill), new System.Windows.Media.Pen(new System.Windows.Media.SolidColorBrush(edge), 3),
                new Rect(2, 2, size - 4, size - 4), 14, 14);
            var ft = new System.Windows.Media.FormattedText(text.Length > 4 ? text[..4] : text, System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new System.Windows.Media.Typeface("Segoe UI Emoji"), text.Length > 2 ? 22 : 34,
                System.Windows.Media.Brushes.White, 1.0) { TextAlignment = TextAlignment.Center };
            dc.DrawText(ft, new Point(size / 2.0, (size - ft.Height) / 2));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    // ---------- the file (the agent's) and the sketch file (the person's) ----------

    string? known;                 // the file as the page shows it
    string? sketchText;            // the sketches as saved (a JSON list of their HTML)
    FileSystemWatcher? watcher;
    System.Windows.Threading.DispatcherTimer? fileTimer;
    bool fileDirty;
    int loadFailures;
    string SketchPath => Path.ChangeExtension(Page, ".sketch.json");

    /// The file changed on disk (the agent saved it, an editor, an undo): the page follows. While Computah waits for the
    /// agent to apply the user's changes, the page keeps their preview and follows once the agent is done.
    void Watch()
    {
        if (App) { WatchStage(); return; }
        try
        {
            watcher?.Dispose();
            watcher = new FileSystemWatcher(Path.GetDirectoryName(Page)!, Path.GetFileName(Page))
            { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            void Poke() => Dispatcher.BeginInvoke(() =>
            {
                if (closedFlag) return;
                fileTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                fileTimer.Tick -= FileTick; fileTimer.Tick += FileTick;
                fileTimer.Stop(); fileTimer.Start();
            });
            watcher.Changed += (_, _) => Poke(); watcher.Created += (_, _) => Poke(); watcher.Renamed += (_, _) => Poke(); watcher.Deleted += (_, _) => Poke();
            watcher.EnableRaisingEvents = true;
            // the sketch file: another window on the same page changed it
            sketchWatcher?.Dispose();
            sketchWatcher = new FileSystemWatcher(Path.GetDirectoryName(SketchPath)!, Path.GetFileName(SketchPath))
            { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
            void SketchPoke() => Dispatcher.BeginInvoke(() =>
            {
                if (closedFlag) return;
                sketchTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                sketchTimer.Tick -= SketchTick; sketchTimer.Tick += SketchTick;
                sketchTimer.Stop(); sketchTimer.Start();
            });
            sketchWatcher.Changed += (_, _) => SketchPoke(); sketchWatcher.Created += (_, _) => SketchPoke(); sketchWatcher.Renamed += (_, _) => SketchPoke();
            sketchWatcher.EnableRaisingEvents = true;
            // the stylesheets it links (next to it or below): a change is fetched again in place
            cssWatcher?.Dispose();
            cssWatcher = new FileSystemWatcher(root.Length > 0 ? root : Path.GetDirectoryName(Page)!, "*.css")
            { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName, IncludeSubdirectories = true };
            void Css(string name) => Dispatcher.BeginInvoke(() =>
            {
                if (closedFlag || !ready) return;
                cssTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                cssChanged.Add(Path.GetFileName(name));
                cssTimer.Tick -= CssTick; cssTimer.Tick += CssTick;
                cssTimer.Stop(); cssTimer.Start();
            });
            cssWatcher.Changed += (_, e) => Css(e.Name ?? ""); cssWatcher.Created += (_, e) => Css(e.Name ?? ""); cssWatcher.Renamed += (_, e) => Css(e.Name ?? "");
            cssWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Paths.Log("canvas watch: " + ex.Message); }
    }

    string? heldText;
    System.Windows.Threading.DispatcherTimer? stableTimer;
    void StableTick(object? sender, EventArgs e) { stableTimer?.Stop(); if (closedFlag) return; if (inFlight) { fileDirty = true; return; } FileChanged(); }

    // the new sketches are the old ones less those that were waiting on the agent (its answer made them): not a step
    static bool OnlyWaitingGone(string was, string now)
    {
        try
        {
            var a = JsonSerializer.Deserialize<List<string>>(was) ?? new(); var b = JsonSerializer.Deserialize<List<string>>(now) ?? new();
            var kept = a.Where(x => !x.Contains("data-cz-wait")).ToList();
            return kept.Count < a.Count && kept.SequenceEqual(b);
        }
        catch { return false; }
    }

    FileSystemWatcher? sketchWatcher;
    System.Windows.Threading.DispatcherTimer? sketchTimer;
    void SketchTick(object? sender, EventArgs e)
    {
        sketchTimer?.Stop();
        if (closedFlag) return;
        string text;
        try { text = File.Exists(SketchPath) ? File.ReadAllText(SketchPath) : "[]"; JsonDocument.Parse(text).Dispose(); } catch { return; }
        if (text == sketchText) return;   // its own save
        if (sketchText != null && !OnlyWaitingGone(sketchText, text)) Remember(false, sketchText);
        sketchText = text;
        if (ready) Run($"__czApi.sketch({text})");
    }

    FileSystemWatcher? cssWatcher;
    System.Windows.Threading.DispatcherTimer? cssTimer;
    readonly HashSet<string> cssChanged = new(StringComparer.OrdinalIgnoreCase);
    void CssTick(object? sender, EventArgs e)
    {
        cssTimer?.Stop();
        foreach (var n in cssChanged) Run($"__czApi.restyle({J(n)})");
        cssChanged.Clear();
    }

    void FileTick(object? sender, EventArgs e)
    {
        fileTimer?.Stop();
        if (inFlight) { fileDirty = true; return; }
        FileChanged();
    }

    bool gone;   // the page's file isn't there (deleted or renamed): said once, Ctrl+Z brings it back
    HashSet<string> SiteHtml() { try { return Directory.EnumerateFiles(Path.GetDirectoryName(Page)!, "*.htm*").ToHashSet(StringComparer.OrdinalIgnoreCase); } catch { return new(StringComparer.OrdinalIgnoreCase); } }

    bool otherFlight;   // this window opened while another's request on the page was out: its note goes when the answer lands
    void FileChanged()
    {

        if (!File.Exists(Page))
        {
            // an editor's save may delete and write again: only a file still gone a moment later is gone
            var at = Page;
            Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(700);
                if (closedFlag || gone || inFlight || at != Page || File.Exists(Page) || known == null) return;
                gone = true;
                Remember(true, known, LoadSketch());
                Run($"__czApi.status({J(Path.GetFileName(Page) + " was deleted or renamed: Ctrl+Z brings it back.")}, false, 14000, 0, true)");
            });
            return;
        }
        gone = false;
        string text;
        try { text = ReadShared(Page); } catch { return; }
        if (text == known) return;
        // a file that may still be being written (emptied, or its closing tags gone): shown only once it holds still
        // (read again a moment later, the same), so a half save never shows and a file that really is so isn't ignored
        static bool Whole(string t) => IsWhole(t);
        bool partial = known != null && (text.Trim().Length == 0 ? known.Trim().Length > 0 : Whole(known) && !Whole(text));
        if (partial && text != heldText)
        {
            heldText = text;
            stableTimer ??= new System.Windows.Threading.DispatcherTimer();
            // emptied or cut well short: an editor's save in two steps (a formatter) takes a moment; only its closing tags left out: soon
            stableTimer.Interval = TimeSpan.FromMilliseconds(text.Trim().Length == 0 || known != null && text.Length < known.Length * 0.85 ? 2000 : 500);
            stableTimer.Tick -= StableTick; stableTimer.Tick += StableTick;
            stableTimer.Stop(); stableTimer.Start();
            return;
        }
        heldText = null; stableTimer?.Stop();
        if (known != null) { Remember(true, known, inFlight ? LoadSketch() : null, inFlight ? turnCss : null); if (inFlight) turnCss = null; }   // the agent's turn: its step carries the sketches (and the stylesheets)
        Show(text);
    }

    static bool IsWhole(string t) => t.Contains("</html>", StringComparison.OrdinalIgnoreCase) || t.Contains("</body>", StringComparison.OrdinalIgnoreCase);
    // a file caught while being written: emptied, or its closing tags gone
    static bool Partial(string? was, string now) => was != null && (now.Trim().Length == 0 ? was.Trim().Length > 0 : IsWhole(was) && !IsWhole(now));

    static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    /// The page shows this file text: changed in place (scroll, selection and sketches stay), or loaded again when its
    /// scripts changed (they must run again).
    void Show(string text)
    {
        var before = known; known = text;
        if (before == null || !ready || Scripts(before) != Scripts(text)) { Navigate(); return; }
        Run($"__czApi.morph({J(text)})");
    }

    static string Scripts(string html) =>
        // data blocks (JSON) aren't code: a change to them morphs in, no reload
        string.Join("\n", System.Text.RegularExpressions.Regex.Matches(html, @"<script\b(?![^>]*type\s*=\s*[""']application/(ld\+)?json)[\s\S]*?</script>", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Select(m => System.Text.RegularExpressions.Regex.Replace(m.Value, @"\s+", " ")));

    // Ctrl+Z / Ctrl+Y, one history for both: a step is the file before a change to it, or the sketches before a change
    readonly List<(bool page, string text, string? sketch, SortedDictionary<string, string>? css)> undo = new(), redo = new();
    SortedDictionary<string, string>? turnCss;   // the stylesheets before the agent's turn, until a step carries them

    void Remember(bool page, string text, string? sketch = null, SortedDictionary<string, string>? css = null)
    {
        undo.Add((page, text, sketch, css)); redo.Clear();
        long total = undo.Sum(u => (long)u.text.Length);
        while (undo.Count > 1 && (undo.Count > 80 || total > 20_000_000)) { total -= undo[0].text.Length; undo.RemoveAt(0); }
    }

    public async void Undo()
    {
        if (App && queue.Count == 0) { AppUndo(); return; }
        // what hasn't been sent yet is taken back first: everything queued for the element(s) the last change was on
        if (queue.Count > 0)
        {
            sendTimer?.Stop();
            var queued = queue.Select(Rid).Where(x => x != null).ToList();
            var last = queue[^1];
            if (Rid(last) is int r && await Eval($"JSON.stringify(__czApi.revert({r}, {J(queued)}))") is { } raw)
                try { var took = JsonSerializer.Deserialize<int[]>(JsonSerializer.Deserialize<string>(raw) ?? "[]") ?? Array.Empty<int>(); queue.RemoveAll(q => Rid(q) is int x && took.Contains(x)); } catch { }
            if (queue.Count == 0) sendTimer?.Stop(); else { sendTimer?.Stop(); sendTimer?.Start(); }
            ShowWork();
            return;
        }
        Step(undo, redo, "undo");
    }

    static int? Rid(System.Text.Json.Nodes.JsonObject o) => o["rid"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var r) ? r : null;

    bool reverted;   // the user went back in the file's history: the agent hears it with the next request
    public void Redo() { if (App) { AppRedo(); return; } Step(redo, undo, "redo"); }

    void Step(List<(bool page, string text, string? sketch, SortedDictionary<string, string>? css)> from, List<(bool page, string text, string? sketch, SortedDictionary<string, string>? css)> to, string what)
    {
        if (inFlight) { Run($"__czApi.status({J("The agent is still working on your last change: " + what + " works again once it answers.")}, false, 3000)"); return; }
        if (from.Count == 0) { Run($"__czApi.status({J("Nothing to " + what + ".")}, false, 1800)"); return; }
        // a save the canvas hasn't seen yet is the newest step: it is what goes first (never lost)
        try { if (File.Exists(Page) && ReadShared(Page) != known) { FileChanged(); if (from == redo) { Run($"__czApi.status({J("The file just changed: nothing to redo.")}, false, 2500)"); return; } } } catch { }
        var (page, text, sk, css) = from[^1]; from.RemoveAt(from.Count - 1);
        Run("__czApi.clearChips()");
        if (page)
        {
            reverted = true;
            if (known != null) to.Add((true, known, sk != null ? LoadSketch() : null, css != null ? CssTexts() : null));
            // an agent's turn: its own changes go back; what the user's editor or another window saved meanwhile stays
            string? outside = null;
            if (from == undo && known != null && stepRegion.TryGetValue(text, out var reg))
            {
                // another canvas window's turn on this file landed during this one: that one stays
                if (stepStart.TryGetValue(text, out var st0) && TurnsByPath.TryGetValue(Page, out var tl))
                    foreach (var t in tl.Where(t => t.who != this && t.seq > st0).ToList()) if (HtmlSource.ApplyPatch(text, t.before, t.after) is { } t2) text = t2;
                // what else changed in the file during the turn, away from what was asked (an editor's save, the agent's own
                // extra work): it goes back with the turn, and the user is told where (Ctrl+Y brings it back)
                var ls = HtmlSource.OutsideLines(text, known, reg);
                if (ls.Count > 0) outside = (ls.Count == 1 ? "line " : "lines ") + string.Join(", ", ls.Take(6)) + (ls.Count > 6 ? "…" : "");
            }
            try { CanvasBoard.WriteFile(Page, text); gone = false; } catch (Exception ex) { Paths.Log("canvas " + what + ": " + ex.Message); return; }
            // the stylesheets as they were then (the page's watcher shows them again)
            if (css != null)
            {
                var now = CssTexts();
                foreach (var (name, body) in css) if (!now.TryGetValue(name, out var cur) || cur != body) try { File.WriteAllText(name, body); } catch (Exception ex) { Paths.Log("canvas css " + what + ": " + ex.Message); }
            }
            Show(text);
            if (outside != null) Run($"__czApi.status({J("Taken back, with what else changed in the file during that turn, away from your change (" + outside + "). Ctrl+Y brings it all back.")}, false, 12000, 0, true)");
            if (sk != null)
            {
                // the sketches as they were before that turn: an addition waiting then is a plain sketch again
                sk = System.Text.RegularExpressions.Regex.Replace(sk, @"\s+data-cz-wait=\\?""[^""\\]*\\?""", "");
                if (sk != sketchText) { sketchText = sk; WriteSketch(); Run($"__czApi.sketch({sk})"); }
            }
        }
        else
        {
            to.Add((false, sketchText ?? "[]", null, null));
            sketchText = text; WriteSketch();
            Run($"__czApi.sketch({text})");
        }
    }

    string LoadSketch()
    {
        if (sketchText != null) return sketchText;
        try { sketchText = File.Exists(SketchPath) ? File.ReadAllText(SketchPath) : "[]"; JsonDocument.Parse(sketchText).Dispose(); }
        catch { sketchText = "[]"; }
        return sketchText;
    }

    // requests out per file, across windows (a window closed while its agent works still settles the sketch file)
    static readonly Dictionary<string, int> InFlightPaths = new(StringComparer.OrdinalIgnoreCase);
    static void InFlightEnd(string path)
    {
        if (!InFlightPaths.TryGetValue(path, out var n)) return;
        if (n > 1) { InFlightPaths[path] = n - 1; return; }
        InFlightPaths.Remove(path);
        // a window that opened while that request was out stops saying so
        foreach (var w in Opened.ToList())
            if (!w.closedFlag && w.otherFlight && string.Equals(w.Page, path, StringComparison.OrdinalIgnoreCase))
            { w.otherFlight = false; w.Run($"__czApi.status({J("The agent answered: the page shows it.")}, false, 3000, 0, true)"); }
    }
    static readonly List<CanvasWindow> Opened = new();

    /// Sketches kept for an addition waiting on the agent (data-cz-wait): the ones the file now has go; the others are
    /// plain sketches again, or (another window's request still out) wait under a mark no page's turn number matches.
    bool CleanWaiting(string fileText, bool othersWaiting)
    {
        List<string> list;
        try { list = JsonSerializer.Deserialize<List<string>>(LoadSketch()) ?? new(); } catch { return false; }
        var plain = PageWords(fileText);
        bool changed = false;
        for (int i = 0; i < list.Count; i++)
        {
            var h = list[i];
            var m = System.Text.RegularExpressions.Regex.Match(h, @"\sdata-cz-wait=""([^""]*)""");
            if (!m.Success) continue;
            var w = Words(h);
            var src = System.Text.RegularExpressions.Regex.Match(h, @"\ssrc=""([^""]+)""");
            bool made = w.Length >= 2 ? plain.Contains(w, StringComparison.Ordinal) : src.Success && fileText.Contains(src.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            if (made) { list.RemoveAt(i--); changed = true; }
            else if (!othersWaiting) { list[i] = h.Remove(m.Index, m.Length); changed = true; }
            else if (m.Groups[1].Value != "elsewhere") { list[i] = h.Remove(m.Index, m.Length).Insert(m.Index, " data-cz-wait=\"elsewhere\""); changed = true; }
        }
        if (changed) { sketchText = JsonSerializer.Serialize(list); WriteSketch(); }
        return changed;
    }

    void WriteSketch()
    {
        try { if (sketchText == "[]" && !File.Exists(SketchPath)) return; File.WriteAllText(SketchPath, sketchText); }
        catch (Exception ex) { Paths.Log("canvas sketch: " + ex.Message); }
    }

    void SaveSketch(JsonElement m)
    {
        if (!m.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        var json = JsonSerializer.Serialize(items.EnumerateArray().Select(i => i.GetString() ?? "").ToList());
        LoadSketch();
        if (json == sketchText) return;
        if (!(m.TryGetProperty("quiet", out var q) && q.ValueKind == JsonValueKind.True)) Remember(false, sketchText!);
        sketchText = json; WriteSketch();
    }

    /// An older canvas kept its overlays inside the page: they move to the sketch file, and the file loses Computah's layer.
    void Migrate(JsonElement m)
    {
        if (!m.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        var all = JsonSerializer.Deserialize<List<string>>(LoadSketch()) ?? new();
        all.AddRange(items.EnumerateArray().Select(i => i.GetString() ?? "").Where(h => h.Length > 0));
        sketchText = JsonSerializer.Serialize(all); WriteSketch();
        try
        {
            var src = ReadShared(Page);
            if (HtmlSource.Find(src, "__cz_layer") is { } r) src = src[..r.start] + src[r.end..];
            src = System.Text.RegularExpressions.Regex.Replace(src, @"<template data-cz-slot=""[^""]*"">[\s\S]*?</template>", "");
            CanvasBoard.WriteFile(Page, src);
            known = src;
        }
        catch (Exception ex) { Paths.Log("canvas migrate: " + ex.Message); }
    }

    public void Reload()
    {
        if (web.CoreWebView2 == null) return;
        if (App) { NavigateApp(); return; }
        try { var now = ReadShared(Page); if (known != null && now != known) Remember(true, known); known = now; } catch { }
        Navigate();
    }

    const string Host = "canvas.computah";
    // a page that needs an origin (module scripts, root paths) is served from its folder; others load as the file itself
    // (so absolute local pictures keep working)
    bool served;
    string PageUri => served ? $"https://{Host}/" + string.Join("/", Path.GetRelativePath(root, Page).Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString)) : new Uri(Page).AbsoluteUri;
    string root = "";        // the folder served as the site: the page's own, or above it when the page reaches up (../css, /img)
    string? mappedRoot;
    string? navTo;           // a navigation of ours (another page, with its #part)
    string? scrollTo;        // the #part of a page opened by a link: shown once it's ready
    bool restartNote;        // the page reloads for its script: what the user opened in Use mode is gone (said once it's ready)

    static readonly System.Text.RegularExpressions.Regex RefRx = new(@"\b(?:src|href)\s*=\s*[""']([^""'#?]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static List<string> LocalRefs(string? html) => html == null ? new() :
        RefRx.Matches(html).Select(m => m.Groups[1].Value.Trim()).Where(u => u.Length > 0 && !u.Contains(':') && !u.StartsWith("//")).ToList();

    /// The site a page belongs to: its folder, or the folder its ../ paths climb to, or the one its /root paths are in.
    internal static string SiteRoot(string page, string? html)
    {
        var dir = Path.GetDirectoryName(page)!;
        var refs = LocalRefs(html);
        int up = refs.Select(u => { int n = 0; var s = u; while (s.StartsWith("../")) { n++; s = s[3..]; } return n; }).DefaultIfEmpty(0).Max();
        var r = dir;
        for (int i = 0; i < up && Path.GetDirectoryName(r) is { } p; i++) r = p;
        if (refs.FirstOrDefault(u => u.StartsWith("/")) is { } rooted)
        {
            var rel = Uri.UnescapeDataString(rooted.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
            if (!File.Exists(Path.Combine(r, rel)))
            {
                var d = Path.GetDirectoryName(r);
                for (int i = 0; i < 4 && d != null; i++, d = Path.GetDirectoryName(d))
                    if (File.Exists(Path.Combine(d, rel))) { r = d; break; }
            }
        }
        return r;
    }

    /// Pages of the site this page links to (they exist, not itself).
    List<string> LinkedPages(string page, string? html)
    {
        var dir = Path.GetDirectoryName(page)!; var list = new List<string>();
        foreach (var u in LocalRefs(html))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(u, @"\.html?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            try
            {
                var rel = Uri.UnescapeDataString(u).Replace('/', Path.DirectorySeparatorChar);
                var f = Path.GetFullPath(u.StartsWith("/") ? Path.Combine(served ? root : dir, rel.TrimStart(Path.DirectorySeparatorChar)) : Path.Combine(dir, rel));
                if (!string.Equals(f, page, StringComparison.OrdinalIgnoreCase) && File.Exists(f) && !list.Contains(f, StringComparer.OrdinalIgnoreCase)) list.Add(f);
            }
            catch { }
            if (list.Count >= 30) break;
        }
        return list;
    }

    // a file as named to the user and the agent: from the page's folder (css/site.css, ../img/a.png)
    string NameOf(string path) => Path.GetRelativePath(Path.GetDirectoryName(Page)!, path).Replace('\\', '/');

    /// A link the user followed (Use mode): another page of the site opens in this canvas; anything else is said.
    void Follow(string u)
    {
        if (closedFlag) return;
        void Say(string s) => Run($"__czApi.status({J(s)}, false, 6000)");
        int q = u.IndexOfAny(new[] { '?', '#' });
        string bare = q >= 0 ? u[..q] : u, tail = q >= 0 ? u[q..] : "";
        string? path = null; Uri? uri = null;
        if (Uri.TryCreate(bare, UriKind.Absolute, out uri))
        {
            try
            {
                if (uri.IsFile) path = uri.LocalPath;
                else if (served && uri.Host.Equals(Host, StringComparison.OrdinalIgnoreCase))
                    path = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar)));
            }
            catch { }
        }
        if (path == null)
        {
            Say(uri != null && uri.Scheme is "http" or "https" ? $"Links to other sites don't open in the canvas ({uri.Host})." : "That link doesn't open in the canvas.");
            return;
        }
        if (Directory.Exists(path)) path = Path.Combine(path, "index.html");
        var name = NameOf(path);
        var hash = tail.IndexOf('#') is int h and >= 0 ? tail[h..] : "";
        if (string.Equals(path, Page, StringComparison.OrdinalIgnoreCase))
        {
            if (tail.StartsWith('?')) Say($"The canvas shows {name} as the file is: \"{tail.Split('#')[0]}\" isn't applied.");
            else if (hash.Length > 1) Run($"(() => {{ const t = document.getElementById({J(Uri.UnescapeDataString(hash[1..]))}); if (t) t.scrollIntoView(); }})()");
            return;
        }
        if (!File.Exists(path)) { Say($"{name} isn't in the site: there's no such file."); return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(path, @"\.html?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) { Say($"{name} isn't a page: the canvas opens .html pages."); return; }
        if (inFlight || queue.Count > 0) { Say($"{name} opens once the agent has your change: click it again then."); return; }
        GoTo(path, hash);
        Run($"__czApi.status({J("Now showing " + name + ": your changes go to that file. Back (Alt+Left) returns.")}, false, 5000)");
    }

    // each page's own steps back (a page left and come back to keeps them)
    readonly Dictionary<string, (List<(bool page, string text, string? sketch, SortedDictionary<string, string>? css)> undo, List<(bool page, string text, string? sketch, SortedDictionary<string, string>? css)> redo)> pageSteps = new(StringComparer.OrdinalIgnoreCase);

    /// Show another page of the site in this canvas: its file is the one changes go to from now on.
    void GoTo(string path, string hash = "")
    {
        pageSteps[Page] = (undo.ToList(), redo.ToList()); undo.Clear(); redo.Clear();
        if (pageSteps.Remove(path, out var st)) { undo.AddRange(st.undo); redo.AddRange(st.redo); }
        Page = path; known = null; sketchText = null; heldText = null; fileDirty = false; reverted = false; lastTurnBefore = null; gone = false;
        ApplyLook();
        try { known = ReadShared(Page); } catch { }
        scrollTo = hash.Length > 1 ? Uri.UnescapeDataString(hash[1..]) : null;
        NavigateAt(hash);
        Watch();
    }
    static bool NeedsOrigin(string? html) => html != null && System.Text.RegularExpressions.Regex.IsMatch(html, @"type\s*=\s*[""']module[""']|\b(src|href)\s*=\s*[""']/(?!/)|\bfetch\s*\(|<link\b(?=[^>]*\brel\s*=\s*[""']?stylesheet)(?![^>]*\bhref\s*=\s*[""']?(https?:)?//)[^>]*>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    void Navigate() => NavigateAt("");
    // the page, at a #part (a link to another page's section)
    void NavigateAt(string hash)
    {
        if (web.CoreWebView2 == null) return;
        if (App) { NavigateApp(); return; }
        ready = false;
        served = NeedsOrigin(known);
        root = served ? SiteRoot(Page, known) : Path.GetDirectoryName(Page)!;
        if (served && !string.Equals(root, mappedRoot, StringComparison.OrdinalIgnoreCase))
        {
            try { if (mappedRoot != null) web.CoreWebView2.ClearVirtualHostNameToFolderMapping(Host); } catch { }
            try { web.CoreWebView2.SetVirtualHostNameToFolderMapping(Host, root, CoreWebView2HostResourceAccessKind.Allow); mappedRoot = root; } catch (Exception ex) { Paths.Log("canvas host: " + ex.Message); }
        }
        navTo = PageUri + hash;
        web.CoreWebView2.Navigate(navTo);
    }

    // ---------- what the user does becomes a request to the agent ----------

    readonly List<System.Text.Json.Nodes.JsonObject> queue = new();
    static readonly Dictionary<string, int> HintsSeen = new();   // for the app's lifetime, across canvases
    readonly List<string> points = new();
    string? lastTurnBefore;   // the file when the last request went: "Not like that" compares with it                        // what the user pointed at while the chat was open
    bool inFlight;
    System.Windows.Threading.DispatcherTimer? sendTimer;

    static string? Str(System.Text.Json.Nodes.JsonNode? n)
    {
        if (n is not System.Text.Json.Nodes.JsonValue v) return null;
        try { return v.TryGetValue<string>(out var s) ? s : null; }
        catch (InvalidOperationException) { return null; }   // half a character (never sent now, but never a crash)
    }

    /// A change the user made on the canvas: sent with the others after a short pause (a bake, a delete or a typed text
    /// at once). Style changes typed in the panel come per key: one per element and property, the latest value.
    void Queue(string json)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject o) return;
        o.Remove("t");
        bool now = o["now"] is System.Text.Json.Nodes.JsonValue nv && nv.TryGetValue<bool>(out var b) && b;
        var same = Str(o["kind"]) == "style"
            ? queue.FirstOrDefault(q => Str(q["kind"]) == "style" && Str(q["prop"]) == Str(o["prop"]) && q["loc"]?.ToJsonString() == o["loc"]?.ToJsonString())
            : Str(o["kind"]) == "attr"
            ? queue.FirstOrDefault(q => Str(q["kind"]) == "attr" && Str(q["attr"]) == Str(o["attr"]) && q["loc"]?.ToJsonString() == o["loc"]?.ToJsonString())
            : null;
        if (same != null && Str(o["kind"]) == "attr") { same["to"] = Str(o["to"]); same["rid"] = o["rid"]?.DeepClone(); o = same; }
        if (same == null && Str(o["kind"]) == "text" && o["prior"] is System.Text.Json.Nodes.JsonArray pa)
        {
            var prior = pa.Select(x => x is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var pr) ? pr : -1).ToHashSet();
            var first = queue.FirstOrDefault(q => Str(q["kind"]) == "text" && Rid(q) is int qr && prior.Contains(qr));
            if (first != null)
            {
                // the words as the file has them, typed over twice: from the file's words to the newest ones
                var sameRun = Str(first["toRun"]) is { } t1 && Str(o["fromRun"]) == t1;
                first["to"] = o["to"]?.DeepClone(); first["html"] = o["html"]?.DeepClone(); first["rid"] = o["rid"]?.DeepClone();
                if (o["br"] != null) first["br"] = o["br"]!.DeepClone();
                if (sameRun) first["toRun"] = o["toRun"]?.DeepClone(); else { first.Remove("fromRun"); first.Remove("toRun"); }
                same = first;
            }
        }
        if (same != null) { if (Str(o["kind"]) == "style") { same["value"] = Str(o["value"]); same["rid"] = o["rid"]?.DeepClone(); } }   // the first "was" stays
        else queue.Add(o);
        sendTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        sendTimer.Tick -= SendTick; sendTimer.Tick += SendTick;
        sendTimer.Stop();
        var pause = App && !queue.Any(q => Str(q["kind"]) == "style") ? 180 : 1400;
        sendTimer.Interval = TimeSpan.FromMilliseconds(pause);
        if (now) Flush();
        else
        {
            sendTimer.Start();
            if (!App || pause > 200) ShowWork(inFlight ? 0 : pause);
        }
    }

    // the site's other files a turn may change (by full path): its stylesheets, anywhere in the site, and the pages this
    // one links to (a turn that changed only one of them did change something, and a step back takes it back)
    SortedDictionary<string, string> CssTexts()
    {
        var d = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var top = root.Length > 0 ? root : Path.GetDirectoryName(Page)!;
        try
        {
            // a page served from its site (it links stylesheets): the site's tree; a plain file page: the ones beside it
            var opt = new EnumerationOptions { RecurseSubdirectories = served, MaxRecursionDepth = 4, IgnoreInaccessible = true };
            foreach (var f in Directory.EnumerateFiles(top, "*.css", opt).Where(f => !f.Contains(@"\node_modules\") && !f.Contains(@"\.git\")).Take(60))
                try { d[f] = File.ReadAllText(f); } catch { }
        }
        catch { }
        foreach (var f in LinkedPages(Page, known)) try { d[f] = File.ReadAllText(f); } catch { }
        return d;
    }

    // a stylesheet's address in the page (its <link>) as a file
    string? SheetPath(string? href)
    {
        if (string.IsNullOrEmpty(href) || !Uri.TryCreate(href.Split('?', '#')[0], UriKind.Absolute, out var u)) return null;
        try
        {
            if (u.IsFile) return u.LocalPath;
            if (served && u.Host.Equals(Host, StringComparison.OrdinalIgnoreCase)) return Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(u.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar)));
        }
        catch { }
        return null;
    }

    // the site's pages that link a stylesheet (resolved from each page's own folder)
    List<string> PagesLinking(string sheet, IEnumerable<string> pages)
    {
        var r = new List<string>();
        foreach (var p in pages)
        {
            string t; try { t = File.ReadAllText(p); } catch { continue; }
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(t, @"<link\b[^>]*\bhref\s*=\s*[""']([^""'?#]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var u = m.Groups[1].Value; if (u.Contains(':')) continue;
                try
                {
                    var rel = Uri.UnescapeDataString(u).Replace('/', Path.DirectorySeparatorChar);
                    var f = Path.GetFullPath(u.StartsWith("/") ? Path.Combine(root, rel.TrimStart(Path.DirectorySeparatorChar)) : Path.Combine(Path.GetDirectoryName(p)!, rel));
                    if (string.Equals(f, sheet, StringComparison.OrdinalIgnoreCase)) { r.Add(p); break; }
                }
                catch { }
            }
        }
        return r;
    }

    // the same part (its tag and words) in the site's other pages
    static List<string> AlsoIn(System.Text.Json.Nodes.JsonObject it, Dictionary<string, string> pages)
    {
        var tag = Str(it["loc"]?["tag"]); var words = Str(it["fromRun"]) ?? Str(it["from"]) ?? Str(it["loc"]?["text"]);
        if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(words) || words.Trim().Length < 3) return new();
        var w = System.Text.RegularExpressions.Regex.Escape(System.Text.RegularExpressions.Regex.Replace(words.Trim(), @"\s+", " ")).Replace(@"\ ", @"\s+");
        var rx = new System.Text.RegularExpressions.Regex($@"<{System.Text.RegularExpressions.Regex.Escape(tag)}\b[^>]*>\s*(?:<[^>]+>\s*)*{w}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return pages.Where(p => rx.IsMatch(p.Value)).Select(p => p.Key).ToList();
    }

    string? workLine;   // what the agent is doing with the request that's out
    string? flightSummary;
    /// The line at the bottom of the canvas: the request with the agent (and its caption), what goes next, or the pause
    /// before a change goes. A note (Taken back., an answer) shows over it for a while; it is never lost.
    void ShowWork(int bar = 0)
    {
        string? line = null;
        if (inFlight && workLine != null) line = workLine + (queue.Count > 0 ? "\nNext: " + Summary(queue) + " · Ctrl+Z takes it back" : "");
        else if (queue.Count > 0)
        {
            var last = queue[^1];
            var tab = Str(last["kind"]) == "style" && last["all"] is null && last["rule"] is System.Text.Json.Nodes.JsonObject lr && (lr["count"]?.GetValue<int>() ?? 1) > 1
                ? $" · Tab: all {lr["count"]} {Str(lr["sel"])}" : "";
            line = Summary(queue) + " · Ctrl+Z takes it back" + tab;
        }
        Run($"__czApi.status({J(line)}, true, 0, {bar})");
    }

    void SendTick(object? sender, EventArgs e) => Flush();

    async void Flush()
    {
        sendTimer?.Stop();
        if (App) { if (queue.Count > 0) FlushApp(); return; }   // the image changes at once, whatever the agent is doing
        if (inFlight || queue.Count == 0) return;
        if (!File.Exists(Page) && known != null)
        {
            var lost = queue.Select(Rid).Where(x => x != null).ToList(); queue.Clear();
            Run($"__czApi.unpreview(x => {J(lost)}.includes(x), null, false, true)");
            Run($"__czApi.status({J(Path.GetFileName(Page) + " isn't there any more, so the change wasn't sent: Ctrl+Z brings the page back, then make it again.")}, false, 12000, 0, true)");
            ShowWork();
            return;
        }
        var items = queue.ToList(); queue.Clear();
        inFlight = true;   // held while the descriptions are refreshed
        try
        {
            var rids = items.Select(Rid).Where(x => x != null).ToList();
            if (await Eval($"JSON.stringify(__czApi.relocate({J(rids)}), window.__czWhole)") is { } raw &&
                System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(raw) ?? "{}") is System.Text.Json.Nodes.JsonObject fresh)
                foreach (var it in items)
                    if (Rid(it) is int r && fresh[r.ToString()] is System.Text.Json.Nodes.JsonObject f)
                    {
                        if (f["loc"] is System.Text.Json.Nodes.JsonObject l && it["loc"] is System.Text.Json.Nodes.JsonObject ol && Str(it["kind"]) != "add")
                        {
                            var nl = (System.Text.Json.Nodes.JsonObject)l.DeepClone();
                            if (Str(it["kind"]) is "text" or "attr" && ol["text"] != null) nl["text"] = ol["text"]!.DeepClone();   // its words in the file, not the new ones
                            it["loc"] = nl;
                        }
                        if (f["where"] is { } w && it["where"] is System.Text.Json.Nodes.JsonObject ow && ow["pin"] == null && ow["abs"] == null) it["where"] = w.DeepClone();
                    }
        }
        catch (Exception ex) { Paths.Log("canvas relocate: " + ex.Message); }
        inFlight = false;
        string src; try { src = ReadShared(Page); } catch { src = known ?? ""; }
        var sentSrc = src; lastTurnBefore = src;
        var cssBefore = CssTexts(); turnCss = cssBefore;
        var htmlBefore = SiteHtml();
        var sitePages = LinkedPages(Page, src).ToDictionary(p => p, p => cssBefore.TryGetValue(p, out var t) ? t : "", StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            if (it["rule"] is System.Text.Json.Nodes.JsonObject ro && SheetPath(Str(ro["href"])) is { } sp)
            {
                ro["file"] = NameOf(sp);
                if (cssBefore.TryGetValue(sp, out var css))
                {
                    if (HtmlSource.RuleLine(css, Str(ro["sel"])) is int cl) ro["line"] = cl;
                    if (HtmlSource.RuleDecl(css, Str(ro["sel"]), Str(it["prop"])) is { } cd) ro["decl"] = cd;
                }
                var shared = PagesLinking(sp, sitePages.Keys);
                if (shared.Count > 0) ro["shared"] = new System.Text.Json.Nodes.JsonArray(shared.Select(p => (System.Text.Json.Nodes.JsonNode?)NameOf(p)).ToArray());
            }
            if (it["rule"] is System.Text.Json.Nodes.JsonObject ro2) ro2.Remove("href");
            if (Str(it["kind"]) is "text" or "remove" || Str(it["kind"]) == "style" && it["rule"]?["shared"] == null)
            {
                var also = AlsoIn(it, sitePages);
                if (also.Count > 0) it["also"] = new System.Text.Json.Nodes.JsonArray(also.Select(p => (System.Text.Json.Nodes.JsonNode?)NameOf(p)).ToArray());
            }
        }
        int upTo = items.Max(i => i["rid"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var r) ? r : 0);
        string summary, prompt;
        try
        {
            summary = Summary(items);
            prompt = (reverted ? "(The user went back in the file's history since your last change: read the file again before editing.)\n" : "") + IntentPrompt(Ref.Title, Page, items, src);
        }
        catch (Exception ex)
        {
            // never silently lost: the previews go back and the user is told
            Paths.Log("canvas request: " + ex);
            var lost = items.Select(Rid).Where(x => x != null).ToList();
            Run($"__czApi.unpreview(x => {J(lost)}.includes(x), null, false, true)");
            Run($"__czApi.status({J("Computah couldn't write that change as a request: it was taken back. Try again, or say it in the chat.")}, false, 8000)");
            if (queue.Count > 0) Flush();
            return;
        }
        if (ChatSend == null) { Run($"__czApi.status({J("No agent is connected to this canvas: the change is only a preview.")}, false)"); return; }
        inFlight = true; myTurnSeq = ++turnSeq;
        InFlightPaths[Page] = InFlightPaths.GetValueOrDefault(Page) + 1;
        Run("__czApi.sent()");
        flightSummary = summary; workLine = summary + ": asking the agent…";
        ShowWork();
        reverted = false;
        ChatSend(this, null, prompt, summary, new(), reply => Dispatcher.BeginInvoke(async () =>
        {
            inFlight = false; workLine = null;
            InFlightEnd(Page);
            if (!File.Exists(Page) && known != null && !closedFlag)
            {
                fileDirty = false;
                var goneName = Path.GetFileName(Page);
                var movedTo = SiteHtml().Except(htmlBefore, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } }).FirstOrDefault();
                Run($"__czApi.unpreview(r => r <= {upTo}, null, false, true)");
                Remember(true, known, LoadSketch(), turnCss); turnCss = null;
                if (movedTo != null)
                {
                    var movedName = NameOf(movedTo);
                    GoTo(movedTo);
                    Run($"__czApi.status({J($"The agent renamed {goneName} to {movedName}: the canvas shows {movedName} now.")}, false, 14000, 0, true)");
                }
                else
                {
                    gone = true;
                    Run($"__czApi.status({J($"The agent deleted {goneName}: Ctrl+Z brings it back.")}, false, 14000, 0, true)");
                }
                ShowWork();
                if (queue.Count > 0) Flush();
                return;
            }
            for (int w = 0; w < 16; w++)
            {
                string now; try { now = ReadShared(Page); } catch { break; }
                if (!Partial(known, now)) break;
                await Task.Delay(250);
            }
            var missed = await Settle(items, sentSrc, upTo);
            bool cssSame = CssTexts().SequenceEqual(cssBefore);
            bool same; try { same = ReadShared(Page) == sentSrc && cssSame; } catch { same = false; }
            // a turn that changed only a stylesheet is a step back too
            if (turnCss != null && !cssSame && known != null) Remember(true, known, null, turnCss);
            turnCss = null;
            var said = reply.Trim().TrimEnd('.') is "Done" or "" ? null : reply.Trim();
            // the agent asked something back instead (it changed nothing): a question, not a miss
            var asks = said != null && same && said.TrimEnd().EndsWith('?');
            var (fresh, still) = asks ? (0, new List<string>()) : await Check(items, same, sentSrc);
            string words;
            if (asks) words = "The agent asks: " + said + "\nAnswer in the chat (Alt), or make the change again.";
            else if (same) words = "The agent didn't change the file" + (said != null ? ": " + said : ".");
            else
            {
                int n = items.Count, bad = fresh + still.Count;
                words = said ?? (bad > 0 && n > 1 ? $"{Math.Max(0, n - bad)} of {n} done · {bad} not as asked" : bad > 0 ? "Not as asked." : "Done.");
                if (still.Count > 0) words += "\nStill not as asked: " + string.Join("; ", still);
            }
            if (missed.Count > 0) words += "\nNot in the file yet: " + string.Join(", ", missed) + " (your sketch is back; try again or say what you meant)";
            var keep = asks || same || missed.Count > 0 || still.Count > 0 || fresh > 0;
            Run($"__czApi.status({J(words)}, false, {(asks ? 30000 : missed.Count > 0 || still.Count > 0 ? 14000 : 9000)}, 0, {(keep ? "true" : "false")})");
            ShowWork();
            if (queue.Count > 0) Flush();
        }));
    }

    /// The agent is done: the previews of what was sent go, the page is the file again (with whatever it changed).
    /// Additions and new words that aren't in the file come back (the sketch to the sketch layer) and are named.
    async Task<List<string>> Settle(IReadOnlyList<System.Text.Json.Nodes.JsonObject>? items = null, string? sentSrc = null, int upTo = int.MaxValue)
    {
        fileDirty = false;
        var missed = new List<string>(); var back = new List<int>();
        try
        {
            var text = ReadShared(Page);
            if (items != null && sentSrc != null)
                foreach (var it in items)
                {
                    int rid = it["rid"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var r) ? r : 0;
                    if (Str(it["kind"]) == "add")
                    {
                        // the words it starts with, as text (the file may write "&amp;"); a picture or a shape: its tag
                        string plainNow = PageWords(text), plainBefore = PageWords(sentSrc);
                        var html = Str(it["html"]);
                        if (Words(html) is { Length: >= 2 } w) { if (Count(plainNow, w) <= Count(plainBefore, w)) { missed.Add("the new \"" + Shown(html) + "\""); back.Add(rid); } }
                        else if (System.Text.RegularExpressions.Regex.Match(html ?? "", @"^\s*<([a-zA-Z][\w-]*)") is { Success: true } tg &&
                                 System.Text.RegularExpressions.Regex.Matches(text, "<" + tg.Groups[1].Value + @"\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count <=
                                 System.Text.RegularExpressions.Regex.Matches(sentSrc, "<" + tg.Groups[1].Value + @"\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count)
                        { missed.Add("the new " + (tg.Groups[1].Value.ToLowerInvariant() == "img" ? "picture" : "<" + tg.Groups[1].Value.ToLowerInvariant() + ">")); back.Add(rid); }
                    }
                }
            // the window was closed meanwhile: its page can't settle the sketch file, so it's done here (from the file
            // as it is now on disk: another window may have changed it)
            if (closedFlag) { known = text; sketchText = null; CleanWaiting(text, InFlightPaths.ContainsKey(Page)); return missed; }
            if (known != null && text != known)
            {
                if (items != null && sentSrc != null && known == sentSrc && RegionOf(items, sentSrc) is { } reg)
                { if (stepRegion.Count > 30) stepRegion.Clear(); stepRegion[known] = reg; }
                if (items != null)
                {
                    // this turn, for the other windows on the same file; and from when it ran (their turns since stay on its undo)
                    if (!TurnsByPath.TryGetValue(Page, out var tl)) TurnsByPath[Page] = tl = new();
                    if (stepStart.Count > 30) stepStart.Clear(); stepStart[known] = myTurnSeq;
                    tl.Add((this, ++turnSeq, known, text)); if (tl.Count > 20) tl.RemoveAt(0);
                }
                Remember(true, known, LoadSketch(), turnCss); turnCss = null;
            }
            var scriptsChanged = known != null && Scripts(known) != Scripts(text);
            known = text;
            var upToJs = upTo == int.MaxValue ? "Infinity" : upTo.ToString();
            if (scriptsChanged)
            {
                // the sketch file is right before the reload (a sketch the agent added doesn't come back as a sketch)
                if (await Eval($"(() => {{ __czApi.unpreview(r => r <= {upToJs}, {J(back)}, true); __czApi.dropWaiting({upToJs}, {J(back)}); return JSON.stringify(__czApi.sketchItems()); }})()") is { } rawItems)
                    try { var json = JsonSerializer.Deserialize<string>(rawItems) ?? "[]"; if (json != sketchText) { sketchText = json; WriteSketch(); } } catch { }
                if (await Eval("!!window.__czUsed") == "true") restartNote = true;
                Navigate();
            }
            else Run($"__czApi.settle({J(text)}, {upToJs}, {J(back)})");
        }
        catch (Exception ex) { Paths.Log("canvas settle: " + ex.Message); }
        return missed;
    }

    // the lines of the file (as it was when sent) a turn's request is about: its parts, the places named, the rules
    readonly Dictionary<string, HashSet<int>> stepRegion = new();
    readonly Dictionary<string, long> stepStart = new();   // when a remembered turn was sent (other windows' turns since stay)
    static readonly Dictionary<string, List<(CanvasWindow who, long seq, string before, string after)>> TurnsByPath = new(StringComparer.OrdinalIgnoreCase);
    static long turnSeq;
    long myTurnSeq;
    static HashSet<int>? RegionOf(IEnumerable<System.Text.Json.Nodes.JsonObject> items, string src)
    {
        var lines = new HashSet<int>();
        int LineAt(int off) { int n = 0; for (int i = 0; i < off && i < src.Length; i++) if (src[i] == '\n') n++; return n; }
        bool Part(System.Text.Json.Nodes.JsonNode? loc)
        {
            var r = Str(loc?["id"]) is { } id ? HtmlSource.Find(src, id) : HtmlSource.ElementAt(src, Str(loc?["text"]), Str(loc?["tag"]));
            if (r is not { } rr) return false; var (rs0, re0) = rr; r = (rs0, re0);
            for (int l = LineAt(rs0), e = LineAt(Math.Max(rs0, re0 - 1)); l <= e; l++) lines.Add(l);
            return true;
        }
        foreach (var it in items)
        {
            switch (Str(it["kind"]))
            {
                case "style":
                    bool any = Part(it["loc"]);
                    if (it["rule"] is System.Text.Json.Nodes.JsonObject ro && ro["file"] == null && HtmlSource.RuleLine(src, Str(ro["sel"])) is int rl)
                    {
                        int at = 0; for (int i = 1; i < rl && at >= 0; i++) at = src.IndexOf('\n', at) + 1;
                        int close = src.IndexOf('}', Math.Max(0, at)); int last = close < 0 ? rl - 1 : LineAt(close);
                        for (int l = rl - 1; l <= last; l++) lines.Add(l);
                        any = true;
                    }
                    else if (it["rule"]?["file"] != null) any = true;   // a linked stylesheet: its step takes it back
                    if (!any) return null;
                    break;
                case "text":
                    if (!Part(it["loc"]))
                    {
                        if (Str(it["fromRun"]) is { } fr && HtmlSource.FindRun(src, fr) is { } run) { for (int l = run.line - 1; l <= run.endLine - 1; l++) lines.Add(l); }
                        else return null;
                    }
                    break;
                case "attr": case "remove":
                    if (!Part(it["loc"])) return null;
                    break;
                case "move": case "add": case "spot":
                    if (Str(it["kind"]) != "add" && !Part(it["loc"])) return null;
                    var w = it["where"];
                    if (w == null || w["pin"] != null || !(Part(w["ref"]) | Part(w["parent"]))) return null;
                    break;
                default: return null;
            }
        }
        if (lines.Count == 0) return null;
        // the page's own <style> blocks: where an agent puts the rule a change needs
        foreach (System.Text.RegularExpressions.Match st in System.Text.RegularExpressions.Regex.Matches(src, @"<style\b[\s\S]*?</style>", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            for (int l = LineAt(st.Index), e = LineAt(st.Index + st.Length - 1); l <= e; l++) lines.Add(l);
        return lines;
    }

    // a file's words as the page shows them: no comments, scripts or styles, no tags (<strong> inside words), entities
    // decoded, a no-break space a space
    internal static string PageWords(string html)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(html, @"<!--[\s\S]*?-->|<(script|style|template)\b[\s\S]*?</\1\s*>", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t, @"</?(p|div|li|h[1-6]|br|tr|td|th|section|article|header|footer|main|nav|ul|ol|table|blockquote|figure|figcaption|button)\b[^>]*>", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t, "<[^>]*>", "");
        t = System.Net.WebUtility.HtmlDecode(t).Replace('\u00A0', ' ');
        return System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ");
    }

    // the first words of some HTML (what the file should then contain), and how often they're in a text
    static string Words(string? html)
    {
        // the first run of text only: "<h3>Pro</h3><p>Everything" is written as two runs in the file
        foreach (var run in System.Text.RegularExpressions.Regex.Split(html ?? "", "<[^>]+>"))
        {
            var t = System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(run).Replace('\u00A0', ' '), @"\s+", " ").Trim();
            if (t.Length > 0) return t.Length > 24 ? t[..24] : t;
        }
        return "";
    }

    /// The blank page's question answered: the agent writes the whole page (the one time a whole file is right), with the
    /// boxes the user drew as a rough layout.
    void Start(string text, JsonElement rooms)
    {
        if (text.Length == 0) return;
        if (ChatSend == null) { Run($"__czApi.status({J("No agent is connected to this canvas.")}, false)"); return; }
        var sb = new System.Text.StringBuilder();
        sb.Append($"[Computah] Canvas \"{Ref.Title}\" is the empty file {Page}. Read it, then write the page the user describes below into it with your file tools: ");
        sb.Append("a complete HTML document, data-cz-id on its main parts, its look in <style id=\"cz-styles\"> as :root variables and classes, pictures in an assets folder beside it. ");
        if (rooms.ValueKind == JsonValueKind.Array && rooms.GetArrayLength() > 0)
        {
            sb.Append("They drew a rough layout (boxes as % of the page: left, top, width, height); follow it loosely:\n");
            foreach (var r in rooms.EnumerateArray())
                sb.Append($"- \"{r.GetProperty("words").GetString()}\" at {r.GetProperty("x")}%, {r.GetProperty("y")}%, {r.GetProperty("w")}% × {r.GetProperty("h")}%\n");
        }
        sb.Append("Reply in one short sentence.");
        inFlight = true; flightSummary = null; workLine = "Asking the agent to make it…";
        ShowWork();
        ChatSend(this, null, sb.ToString(), text, new(), reply => Dispatcher.BeginInvoke(async () =>
        {
            inFlight = false; workLine = null;
            await Settle();
            Run("__czApi.clearRooms()");
            Run($"__czApi.status({J(reply)}, false, 9000)");
            ShowWork();
        }));
    }

    /// A picture dropped or pasted on the canvas: saved in assets/ beside the page (a real file, never base64 in the
    /// page), then shown as a sketch to place.
    void SaveAsset(string name, string dataUrl, double x, double y)
    {
        try
        {
            int comma = dataUrl.IndexOf(','); if (comma < 0) return;
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            var stem = System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(name), @"[^\w-]+", "-").Trim('-');
            if (stem.Length == 0 || stem == "image") stem = "picture-" + DateTime.Now.ToString("HHmmss");
            var ext = Path.GetExtension(name).ToLowerInvariant(); if (ext is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg")) ext = ".png";
            var dir = Path.Combine(Path.GetDirectoryName(Page)!, "assets");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, stem + ext);
            for (int n = 2; File.Exists(file); n++) file = Path.Combine(dir, $"{stem}-{n}{ext}");
            File.WriteAllBytes(file, bytes);
            double w = 320, h = 0;
            try
            {
                using var ms = new MemoryStream(bytes);
                var f = System.Windows.Media.Imaging.BitmapDecoder.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0];
                w = Math.Min(f.PixelWidth, 480); h = Math.Round(f.PixelHeight * w / Math.Max(f.PixelWidth, 1));
            }
            catch { }
            var rel = "assets/" + Path.GetFileName(file);
            var id = "pic-" + Guid.NewGuid().ToString("N")[..5];
            Run($"__czApi.add({J(id)},{J($"<img src=\"{rel}\" alt=\"\" style=\"display:block;width:{w}px;max-width:100%;height:auto\">")},{J(Math.Round(x - w / 2))},{J(Math.Round(y - (h > 0 ? h : w) / 2))},null,null,false)");
            Run($"__czApi.status({J("Saved as " + rel + " beside the page. Place it where you want it.")}, false, 5000)");
        }
        catch (Exception ex) { Paths.Log("canvas asset: " + ex.Message); Run($"__czApi.status({J("That picture couldn't be saved.")}, false, 4000)"); }
    }
    static int Count(string text, string words) { int n = 0; for (int i = text.IndexOf(words, StringComparison.Ordinal); i >= 0; i = text.IndexOf(words, i + 1, StringComparison.Ordinal)) n++; return n; }

    // what was sent, by request number (for "Ask again")
    readonly Dictionary<int, System.Text.Json.Nodes.JsonObject> sentItems = new();

    /// After the agent's turn: what the page can tell for sure it doesn't show yet (a style value, words, a removal)
    /// gets an "Ask again" chip; a request is asked again once at most, and never by itself.
    async Task<(int fresh, List<string> still)> Check(IReadOnlyList<System.Text.Json.Nodes.JsonObject> items, bool unchanged = false, string? sentSrc = null)
    {
        var still = new List<string>();
        foreach (var it in items) if (Rid(it) is int r) sentItems[r] = it;
        if (items.Count == 0) return (0, still);
        await Task.Delay(300);   // the morph and the glide are done
        if (await Eval($"JSON.stringify(__czApi.check({new System.Text.Json.Nodes.JsonArray(items.Select(i => (System.Text.Json.Nodes.JsonNode)i.DeepClone()).ToArray()).ToJsonString()}))") is not { } raw) return (0, still);
        try
        {
            var asked = items.Where(i => i["again"] != null).Select(Rid).Where(x => x != null).ToHashSet();
            var all = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(raw) ?? "[]") as System.Text.Json.Nodes.JsonArray ?? new();
            var first = new System.Text.Json.Nodes.JsonArray();
            // words the page's script builds, asked to change, with the script as it was: a reload shows the old ones
            if (sentSrc != null && !unchanged)
            {
                string nowSrc; try { nowSrc = ReadShared(Page); } catch { nowSrc = sentSrc; }
                if (Scripts(nowSrc) == Scripts(sentSrc))
                    foreach (var it in items)
                        if (Str(it["kind"]) == "text" && Rid(it) is int tr && Str(it["from"]) is { Length: > 0 } fw && !PageWords(sentSrc).Contains(fw) && HtmlSource.ScriptBuilt(sentSrc, fw) != null &&
                            !all.Any(x => x?["rid"] is System.Text.Json.Nodes.JsonValue xv && xv.TryGetValue<int>(out var xr) && xr == tr))
                            all.Add(new System.Text.Json.Nodes.JsonObject { ["rid"] = tr, ["fact"] = $"the page's script still makes \"{Cut(fw, 40)}\" (only the markup changed: a reload shows the old words)" });
            }
            foreach (var f in all)
                if (f?["rid"] is System.Text.Json.Nodes.JsonValue rv && rv.TryGetValue<int>(out var rid) && asked.Contains(rid)) still.Add(Str(f["fact"]) ?? "not as asked");
                else if (f != null) first.Add(f.DeepClone());
            if (first.Count > 0) Run($"__czApi.again({first.ToJsonString()}, {(unchanged ? "true" : "false")})");
            return (first.Count, still);
        }
        catch { return (0, still); }
    }

    void AskAgain(JsonElement fails)
    {
        foreach (var f in fails.EnumerateArray())
            if (f.TryGetProperty("rid", out var r) && r.TryGetInt32(out var rid) && sentItems.TryGetValue(rid, out var it))
            {
                var again = (System.Text.Json.Nodes.JsonObject)it.DeepClone();
                again["again"] = f.TryGetProperty("fact", out var fact) ? fact.GetString() : "not as asked";
                queue.Add(again);
            }
        if (queue.Count > 0) Flush();
        ShowWork();   // still out: it goes next (the line says so)
    }

    /// A few words for the person: what goes to the agent.
    internal static string Summary(IReadOnlyList<System.Text.Json.Nodes.JsonObject> items)
    {
        var parts = items.Select(i => Str(i["kind"]) switch
        {
            "add" when i["like"] != null => "copy " + Short(i["like"]),
            "add" => (i["where"]?["pin"] != null ? "pin " : "add ") + (Shown(Str(i["html"])) is { Length: > 0 } w ? "\"" + w + "\"" : "a " + (System.Text.RegularExpressions.Regex.Match(Str(i["html"]) ?? "", @"^\s*<([a-zA-Z][\w-]*)") is { Success: true } tg ? (tg.Groups[1].Value.ToLowerInvariant() == "img" ? "picture" : "<" + tg.Groups[1].Value.ToLowerInvariant() + ">") : "part")),
            "move" when InPlace(i) => (Changes(i).Any(c => c.StartsWith("resized")) ? "resize " : "change ") + Short(i["loc"]),
            "move" => "move " + Short(i["loc"]),
            "style" when i["all"] is System.Text.Json.Nodes.JsonValue av && av.TryGetValue<bool>(out var ab) && ab && i["rule"] is System.Text.Json.Nodes.JsonObject ro
                => Str(i["prop"]) + " of all " + ro["count"] + " " + Str(ro["sel"]),
            "style" => Str(i["prop"]) + " of " + Short(i["loc"]),
            "attr" => (Str(i["attr"]) == "alt" ? "description" : Str(i["attr"])) + " of " + Short(i["loc"]),
            "text" => "new text for " + (Str(i["from"]) is { Length: > 0 } fw ? "\"" + Cut(fw, 32) + "\"" : Short(i["loc"])),
            "remove" => "remove " + Short(i["loc"]),
            "spot" => "put " + Short(i["loc"]) + " back where it was placed",
            _ => "a change",
        }).Distinct().ToList();
        var s = string.Join(", ", parts.Take(3)) + (parts.Count > 3 ? $" and {parts.Count - 3} more" : "");
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }

    static string Short(System.Text.Json.Nodes.JsonNode? loc)
    {
        var t = Str(loc?["text"]) ?? "";
        return t.Length > 0 ? "\"" + Cut(t, 32) + "\"" : "the " + (Str(loc?["tag"]) ?? "element");
    }

    // words cut at a word, with … when cut
    static string Cut(string t, int max)
    {
        t = t.Trim(); if (t.Length <= max) return t;
        var c = t[..max]; int sp = c.LastIndexOf(' ');
        return (sp >= max / 2 ? c[..sp] : c).TrimEnd(' ', ',', ';', ':') + "…";
    }

    // the first words of some HTML as the user reads them
    static string Shown(string? html)
    {
        foreach (var run in System.Text.RegularExpressions.Regex.Split(html ?? "", "<[^>]+>"))
        {
            var t = System.Text.RegularExpressions.Regex.Replace(System.Net.WebUtility.HtmlDecode(run).Replace('\u00A0', ' '), @"\s+", " ").Trim();
            if (t.Length > 0) return Cut(t, 40);
        }
        return "";
    }

    static List<string> Changes(System.Text.Json.Nodes.JsonObject it) => it["changes"] is System.Text.Json.Nodes.JsonArray a ? a.Select(x => Str(x) ?? "").ToList() : new();
    // a lifted part put back where it was (resized, restyled): changed in place, not moved
    static bool InPlace(System.Text.Json.Nodes.JsonObject it) => Str(it["kind"]) == "move" && it["where"]?["pin"] == null && it["where"]?["abs"] == null && !Changes(it).Any(c => c.StartsWith("moved"));

    /// The request to the agent: each thing the user did, with the element as it is found in the file (selector, words,
    /// line), and where it goes. The agent edits the file itself; nothing of the page is sent beyond that.
    internal static string IntentPrompt(string title, string path, IReadOnlyList<System.Text.Json.Nodes.JsonObject> items, string src)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[Computah] Canvas \"{title}\" is the file {path}. The user changed it on the canvas: make only these edits, each a small targeted change ");
        sb.Append("with your file tools, using the page's own classes and variables. If one doesn't match the file, skip it and say so. ");
        sb.Append("Lines are from before these edits: find things by their words.\n");
        int n = 0;
        foreach (var it in items)
        {
            sb.Append(++n).Append(". ").Append(Line(it, src));
            // a part the page's script builds: the change goes in the code that makes it (text says where already)
            if (it["loc"]?["built"] is System.Text.Json.Nodes.JsonValue bv && bv.TryGetValue<bool>(out var built) && built && Str(it["kind"]) != "text")
                sb.Append(" It isn't in the markup: make the change in the script's code or data that creates it (or with a CSS rule).");
            // a part the site's other pages have too (a shared nav, a footer): the agent decides, and says
            if (it["also"] is System.Text.Json.Nodes.JsonArray al && al.Count > 0)
                sb.Append($" The same part is also in {string.Join(", ", al.Select(Str))}: if it's the site's shared part, change it there too; say which pages you changed.");
            sb.Append('\n');
        }
        sb.Append("Then reply in one short sentence (the user reads it in a small note on the canvas).");
        return sb.ToString();
    }

    static string Line(System.Text.Json.Nodes.JsonObject it, string src)
    {
        string D(string k) => Describe(it[k], src);
        if (Str(it["again"]) is { } fact)
        {
            var copy = (System.Text.Json.Nodes.JsonObject)it.DeepClone(); copy.Remove("again");
            return $"Asked before and the page doesn't match it yet ({fact}). Check the file, fix it, or say in one sentence why not: " + Line(copy, src);
        }
        switch (Str(it["kind"]))
        {
            case "add":
                if (it["like"] is { } like)
                {
                    var linked = System.Text.RegularExpressions.Regex.IsMatch(Describe(like, src) + (HtmlSource.LineOf(src, Str(like["id"]), Str(like["text"]), Str(like["tag"]), Str(like["cls"])) is int ll ? src.Split('\n')[Math.Min(ll - 1, src.Split('\n').Length - 1)] : ""), @"\b(id|for|aria-describedby|aria-labelledby|aria-controls)\s*=");
                    return $"Add one more {Describe(like, src)} right after it (a copy; the user will change its words):\n{Str(it["html"])}" +
                           (linked ? "\n   The copy has its own ids (ending -2), and its label's for= and aria-* links point at them: keep them unique, so each label stays tied to its own field." : "");
                }
                return $"Add this element {Where(it["where"], src)}:\n{Str(it["html"])}" + (ImgSize(Str(it["html"])) is { } sz ? $"\n   (the picture is shown at {sz})" : "");
            case "spot":
                var dx = it["dx"]?.GetValue<int>() ?? 0; var dy = it["dy"]?.GetValue<int>() ?? 0;
                var off = string.Join(" and ", new[] { dx != 0 ? $"{Math.Abs(dx)}px further {(dx > 0 ? "right" : "left")}" : null, dy != 0 ? $"{Math.Abs(dy)}px {(dy > 0 ? "lower" : "higher")}" : null }.Where(x => x != null));
                return $"Put {D("loc")} back where the user placed it: {Where(it["where"], src)}." + (off.Length > 0 ? $" It ended up {off} than that;" : "") + " change only its own place or margin.";
            case "move":
            {
                var changes = it["changes"] is System.Text.Json.Nodes.JsonArray a ? a.Select(x => Str(x) ?? "").ToList() : new();
                var more = changes.Any(c => !c.StartsWith("moved"));
                var also = changes.Where(c => !c.StartsWith("moved")).ToList();
                if (InPlace(it))
                {
                    var rs = also.Select(c => System.Text.RegularExpressions.Regex.Match(c, @"^resized: \d+×\d+ → (\d+)×(\d+)")).FirstOrDefault(m => m.Success);
                    var rest = also.Where(c => !c.StartsWith("resized")).ToList();
                    var atW = it["vw"] is System.Text.Json.Nodes.JsonValue vwv && vwv.TryGetValue<int>(out var vwi) ? vwi : 0;
                    return (rs != null ? $"Resize {D("loc")} to {rs.Groups[1].Value}×{rs.Groups[2].Value} px (width {rs.Groups[1].Value}px, and min-height: {rs.Groups[2].Value}px rather than a fixed height, so longer words still fit; it stays where it is" +
                                         (atW > 0 ? $"; the canvas window was {atW}px wide: keep it fitting narrower windows, with max-width: 100%)" : ")") : $"Change {D("loc")} where it is")
                           + (rest.Count > 0 ? (rs != null ? "; also: " : ": ") + string.Join("; ", rest) : "") + "." +
                           (rest.Count > 0 && Str(it["made"]) is { } made0 ? $"\n   As they made it:\n{made0}" : "");
                }
                return $"Move {D("loc")} {Where(it["where"], src)}" + (also.Count > 0 ? $"; the user also changed it: {string.Join("; ", also)}" : "") + ". If it then looks cramped next to its new neighbours, adjust only its own margin." +
                       (more && Str(it["made"]) is { } made ? $"\n   As they made it:\n{made}" : "");
            }
            case "style":
                var v = Str(it["value"]);
                var rule = it["rule"] is System.Text.Json.Nodes.JsonObject ro ? ro : null;
                var all = it["all"] is System.Text.Json.Nodes.JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
                var rfile = rule == null ? null : Str(rule["file"]);
                var rline = rule == null ? null : rule["line"] is System.Text.Json.Nodes.JsonValue rlv && rlv.TryGetValue<int>(out var rli) ? rli : rfile == null ? HtmlSource.RuleLine(src, Str(rule["sel"])) : null;
                var ruleAt = rule == null ? "" : $"`{Str(rule["sel"])}`" + (rfile != null ? $" in {rfile}" : "") + (rline is int rl ? $" (line {rl})" : "") + (Str(rule["media"]) is { } md ? (md.StartsWith("@") ? $" inside {md}" : $" inside @media {md}") : "");
                var imp = rule?["imp"] is System.Text.Json.Nodes.JsonValue iv && iv.TryGetValue<bool>(out var ib) && ib;
                var value = string.IsNullOrEmpty(v) ? "the page's own value (remove the override)" : v;
                var ownN = it["own"] is System.Text.Json.Nodes.JsonValue onv && onv.TryGetValue<int>(out var on) ? on : 0;
                var declIn = rfile != null ? Str(rule?["decl"]) : HtmlSource.RuleDecl(src, Str(rule?["sel"]), Str(it["prop"]));
                var sharedBy = rule?["shared"] is System.Text.Json.Nodes.JsonArray sha && sha.Count > 0 ? string.Join(", ", sha.Select(Str)) : null;
                var site = sharedBy == null ? "" : $" {rfile} is also the stylesheet of {sharedBy}: a change to the rule changes those pages too.";
                var picture = it["img"] != null ? " It has a background picture or gradient now, which would cover the colour: remove it (background-image: none) so the colour shows." : "";
                if (rule != null && all)
                    return $"Set {Str(it["prop"])} to {value} in the rule {ruleAt}{(imp ? " (keep its !important)" : "")}: the user wants it for all {(rule["count"]?.GetValue<int>() ?? 1) - ownN} elements using it (it was {Str(it["was"])})" +
                           (ownN > 0 ? $"; {ownN} more match it but have their own {Str(it["prop"])}: leave those" : "") + "." +
                           (declIn is { } decl && !string.IsNullOrEmpty(v) ? $" In the file: `{decl}` becomes `{Str(it["prop"])}: {v}`." : "") + picture +
                           (sharedBy != null ? $" {rfile} is also the stylesheet of {sharedBy}: those pages change too." : "");
                var count = rule?["count"]?.GetValue<int>() ?? 1;
                var anim = Str(it["anim"]) is { } an ? $" An animation (@keyframes {an}) sets its {Str(it["prop"])} over any rule: change the keyframes too (or stop the animation), or the new value won't show." : "";
                picture += anim;
                if (Str(it["logical"]) is { } lg) picture += $" The page also sets its {lg} (a logical side: start is the right in a right-to-left page): if the change goes in a rule, change {lg} too, or it keeps that side.";
                var whence = it["inline"] != null ? $" Its own style attribute sets {Str(it["prop"])}: change it there."
                         : it["mixed"] is System.Text.Json.Nodes.JsonArray mx ? $" Its {Str(it["prop"])} comes from several rules ({string.Join(", ", mx.Select(x => "`" + Str(x) + "`"))}): set it on this element alone."
                         : rule != null && count > 1 ? $" Only this one: the other {count - 1} using {ruleAt} stay as they are (give it a modifier class or its own rule{(imp ? ", with !important: that rule has it" : "")})."
                         : rule != null && sharedBy != null ? $" It comes from the rule {ruleAt}{(imp ? ", with !important" : "")}, used once on this page.{site} For this one only, give it a modifier class or its own rule."
                         : rule != null ? $" It comes from the rule {ruleAt}{(imp ? ", with !important" : "")}, used only here." : "";
                if (rule != null && count > 1 && sharedBy != null) whence += site;
                return $"Set {Str(it["prop"])} to {value} on {D("loc")} (it was {Str(it["was"])}).{whence}{picture}";
            case "attr":
            {
                string aName = Str(it["attr"]) ?? "", af = Str(it["from"]) ?? "", at = Str(it["to"]) ?? "";
                var what = aName == "alt" ? "description (alt)" : aName == "placeholder" ? "placeholder (the hint in the empty field)" : aName;
                static string Q(string v) => v.Replace("&", "&amp;").Replace("\"", "&quot;");
                var key = $"{aName}=\"{Q(af)}\"";
                var aExact = af.Length > 0 && System.Text.RegularExpressions.Regex.Matches(src, System.Text.RegularExpressions.Regex.Escape(key)).Count == 1 ? $" In the file: `{key}` becomes `{aName}=\"{Q(at)}\"`." : "";
                return (at.Length == 0 ? $"Remove the {what} of {D("loc")}" : $"Set the {what} of {D("loc")} to \"{at}\"") + (af.Length > 0 ? $" (it was \"{af}\")." : ".") + aExact;
            }
            case "text":
                var from = Str(it["from"]) ?? ""; var to = Str(it["to"]) ?? "";
                var breaks = it["br"] is System.Text.Json.Nodes.JsonValue bkv && bkv.TryGetValue<bool>(out var bk) && bk;
                if (breaks && Str(it["html"]) is { } bh) to = bh;   // a line break added: the new text is said with it
                var run = !breaks && Str(it["fromRun"]) is { } fr ? HtmlSource.FindRun(src, fr) : null;
                var toRun = Str(it["toRun"]) ?? "";
                if (run is { } f0 && f0.endLine > f0.line && Str(it["fromRun"]) is { } fr2)
                {
                    var fl = fr2.Split('\n'); var tl2 = toRun.Split('\n');
                    var diff = fl.Length == tl2.Length ? Enumerable.Range(0, fl.Length).Where(i => fl[i].Trim() != tl2[i].Trim()).ToList() : new();
                    if (diff.Count == 1 && HtmlSource.FindRun(src, fl[diff[0]]) is { } f1 && f1.endLine == f1.line) { run = f1; toRun = tl2[diff[0]].Trim(); }
                }
                var exact = run is { } f ? $" In the file, line {f.line}{(f.endLine > f.line ? $" (to line {f.endLine})" : "")}: `{f.old}` becomes `{f.before + HtmlSource.Encode(toRun) + f.after}`."
                          : breaks ? ""
                          : HtmlSource.Once(src, from) is int tl && Count(src, from) == 1 ? $" In the file, line {tl}: `{from}` becomes `{to}`."
                          : HtmlSource.ScriptLine(src, from) is int sl ? $" These words come from the page's script data, line {sl}: change that string there (\"{from}\" becomes \"{to}\"), not the markup." : "";
                if (exact == "" && !breaks && from.Length > 0 && !PageWords(src).Contains(from) && HtmlSource.ScriptBuilt(src, from) is int bl)
                    exact = $" These words aren't in the markup: the page's script builds them (line {bl}); change the code that makes them there, so that it shows \"{to}\".";
                var ariaNote = Str(it["aria"]) is { Length: > 0 } ar && to.Length > 0 ? $" Its name for screen readers is its aria-label \"{ar}\": change it to match the new words." : "";
                return (to.Length == 0 ? $"Empty the text of {D("loc")} (it says \"{from}\")." : $"Change the text of {D("loc")} from \"{from}\" to \"{to}\".") + exact + ariaNote +
                       (Str(it["html"]) is { } th ? $" With its markup: {th}" : "");
            case "remove": return $"Remove {D("loc")}.";
            default: return it.ToJsonString();
        }
    }

    static string Where(System.Text.Json.Nodes.JsonNode? w, string src)
    {
        if (w == null) return "where they dropped it";
        if (w["pin"] is System.Text.Json.Nodes.JsonObject pin)
            return $"in the page body (as its last element), pinned exactly where the user dropped it: the layout has no place there, so take it out of " +
                   $"the flow with its own style \"position:absolute; left:{pin["x"]}px; top:{pin["y"]}px; margin:0" +
                   (pin["keepW"] is System.Text.Json.Nodes.JsonValue kw && kw.TryGetValue<bool>(out var keep) && keep ? $"; box-sizing:border-box; width:{pin["w"]}px" : "") + "\" " +
                   (Str(pin["rel"]) is { } rel ? $"(measured from the top-left of the positioned <{rel}>)" : "(page coordinates)") +
                   (pin["vw"] is System.Text.Json.Nodes.JsonValue pvw && pvw.TryGetValue<int>(out var pvi) ? $", where the canvas window was {pvi}px wide (in a narrower window keep it inside the page: a @media rule may place it in the flow there)" : "") +
                   ". Don't put it in the layout instead";
        if (w["abs"] is System.Text.Json.Nodes.JsonObject abs)
            return $"where the user dragged it: it is positioned, so it stays in {Describe(w["parent"], src)} and only its offsets change: " +
                   $"left {abs["wasLeft"]}px → {abs["left"]}px, top {abs["wasTop"]}px → {abs["top"]}px (if it's placed with right/bottom instead, use left/top now). Don't move it in the markup";
        var after = w["after"] is System.Text.Json.Nodes.JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
        var list = w["list"] is System.Text.Json.Nodes.JsonValue lv && lv.TryGetValue<bool>(out var lb) && lb;
        return "in " + Describe(w["parent"], src) +
               (w["ref"] is { } r ? $", right {(after ? "after" : "before")} {Describe(r, src)}" : ", as its first child") +
               (list ? " (as a list item)" : "");
    }

    static string? ImgSize(string? html) =>
        html != null && System.Text.RegularExpressions.Regex.Match(html, @"^\s*<img\b[^>]*\bwidth:\s*(\d+)px") is { Success: true } m ? m.Groups[1].Value + "px wide" : null;

    /// An element as the agent finds it in the file: <tag class> "words" (id), its selector, the line it's on.
    internal static string Describe(System.Text.Json.Nodes.JsonNode? loc, string src)
    {
        if (loc == null) return "the element";
        var tag = Str(loc["tag"]) ?? "element";
        if (tag == "body") return "the page body";
        var cls = Str(loc["cls"]) ?? ""; var text = Str(loc["text"]) ?? ""; var id = Str(loc["id"]); var sel = Str(loc["sel"]);
        var leaf = loc["leaf"] is System.Text.Json.Nodes.JsonValue lf && lf.TryGetValue<bool>(out var lb2) ? lb2 : true;
        if (id != null && src.Length > 0 && HtmlSource.Find(src, id) == null) { id = null; sel = sel != null && sel.StartsWith("[data-cz-id") ? null : sel; }
        var idAttr = Str(loc["idAttr"]) ?? "data-cz-id";
        var s = $"<{tag}{(cls.Length > 0 ? $" class=\"{cls}\"" : "")}>" + (text.Length > 0 ? (leaf ? $" \"{text}\"" : $" containing \"{Cut(text, 40)}\"") : "") + (id != null ? $" ({idAttr}=\"{id}\")" : "");
        if (loc["built"] is System.Text.Json.Nodes.JsonValue bv && bv.TryGetValue<bool>(out var built) && built)
            return s + (sel != null ? $", selector {sel}" : "");   // (the line says the script builds it)
        if (sel != null && id == null) s += $", selector {sel}";
        if (HtmlSource.LineOf(src, id, leaf ? text : null, tag, cls) is int line) s += $", line {line}";
        return s;
    }

    /// The agent's file edit (its old text) is about to land in this canvas's file: outline the smallest part with an id
    /// that holds it, when the old text is there once. Nothing when unsure.
    public void Aim(string oldText)
    {
        if (known == null || oldText.Length < 3) return;
        int at = known.IndexOf(oldText, StringComparison.Ordinal);
        if (at < 0 || known.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0) return;
        string? best = null; int bestLen = int.MaxValue;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(known, @"data-cz-id\s*=\s*""([^""]+)"""))
            if (HtmlSource.Find(known, m.Groups[1].Value) is { } r && r.start <= at && at + oldText.Length <= r.end && r.end - r.start < bestLen) { best = m.Groups[1].Value; bestLen = r.end - r.start; }
        if (best != null) Run($"__czApi.aim({J(best)})");
    }

    /// What the agent is doing during a canvas request (its tool's label), or that it waits for the user's OK.
    public void Caption(string text) { if (!inFlight) return; workLine = (flightSummary != null ? flightSummary + ": " : "") + text; ShowWork(); }

    void Run(string script)
    {
        if (closedFlag) return;   // its page is gone
        if (ready && web.CoreWebView2 != null) _ = web.CoreWebView2.ExecuteScriptAsync(script);
        else pending.Add(script);
    }

    static string J(object? v) => JsonSerializer.Serialize(v);

    // ---------- what the agent asks for ----------

    public void Add(string id, string html, double? x, double? y, double? w, double? h, bool baked) =>
        Run($"__czApi.add({J(id)},{J(html)},{J(x)},{J(y)},{J(w)},{J(h)},{J(baked)})");

    /// The agent's canvas-edit: the element with that id is replaced in the file (a sketch with that id: its content).
    public void Edit(string id, string html)
    {
        if (!Patch(src => HtmlSource.Find(src, id) is { } r ? src[..r.start] + html.Trim() + src[r.end..] : null))
            Run($"__czApi.resketch({J(id)},{J(html)})");
    }

    /// The agent's canvas-remove: from the file, or the sketch with that id.
    public void RemoveElement(string id)
    {
        if (!Patch(src => HtmlSource.Find(src, id) is { } r ? src[..r.start] + src[r.end..] : null))
            Run($"(() => {{ const n = document.querySelector('#__cz_layer > [data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); if (n) {{ n.remove(); }} }})()");
    }

    /// The agent's canvas-style: rules added or replaced by selector in the file's <style id="cz-styles">.
    public async void Styles(string css)
    {
        string src; try { src = ReadShared(Page); } catch { return; }
        var r = HtmlSource.Find(src, "cz-styles");
        var inner = r is { } x ? System.Text.RegularExpressions.Regex.Match(src[x.start..x.end], @"^<style[^>]*>([\s\S]*)</style>$", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value : "";
        if (await Eval($"__czApi.mergeCss({J(inner)},{J(css)})") is not { } raw || JsonSerializer.Deserialize<string>(raw) is not { } merged) return;
        var block = "<style id=\"cz-styles\">" + merged + "</style>";
        Patch(s => r is { } y ? s[..y.start] + block + s[y.end..]
                 : s.Contains("</head>", StringComparison.OrdinalIgnoreCase) ? s.Insert(s.IndexOf("</head>", StringComparison.OrdinalIgnoreCase), block + "\n") : block + s);
    }

    /// A change Computah makes to the file for the agent: written, and shown at once (the watcher then sees no change).
    bool Patch(Func<string, string?> change)
    {
        try
        {
            var src = ReadShared(Page);
            if (change(src) is not { } next) return false;
            if (next == src) return true;
            CanvasBoard.WriteFile(Page, next);
            Remember(true, src);
            Show(next);
            return true;
        }
        catch (Exception ex) { Paths.Log("canvas patch: " + ex.Message); return false; }
    }

    /// A whole new page from the agent: written to the file, then shown.
    public void Replace(string html)
    {
        try { CanvasBoard.WriteFile(Page, html); } catch (Exception ex) { Paths.Log("canvas replace: " + ex.Message); return; }
        FileChanged();
    }

    // ---------- messages from the page ----------

    void OnMessage(string? json)
    {
        if (json == null) return;
        JsonElement m;
        try { m = JsonDocument.Parse(json).RootElement; } catch { return; }
        string? S(string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (S("t"))
        {
            case "ready":
                if (App) { AppReady(); break; }
                ready = true;
                // sketches left waiting by an earlier page or window: made by now, or plain sketches again
                if (!inFlight && queue.Count == 0 && known != null) CleanWaiting(known, InFlightPaths.ContainsKey(Page));   // not its own: those settle as usual
                _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.sketch({LoadSketch()})");
                if (chat != null) _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.pointing(true, {points.Count})");   // the chat is still open: clicks still point
                _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.hintsSeen({J(HintsSeen)})");
                if (known != null) _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.morph({J(known)}, true)");
                if (fileDirty && !inFlight) { fileDirty = false; FileChanged(); }
                if (inFlight || queue.Count > 0) ShowWork();   // reloaded while the agent works: its line is back
                else if (InFlightPaths.ContainsKey(Page)) { otherFlight = true; _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.status({J("A change of this page is still with the agent: its answer shows here when it comes.")}, false, 10000, 0, true)"); }
                if (restartNote) { restartNote = false; _ = web.CoreWebView2.ExecuteScriptAsync($"__czApi.status({J("The page reloaded (its script changed), so what you opened in Use mode (a tab, a menu, a dialog) is closed: Ctrl+E, then open it again.")}, false, 12000, 0, true)"); }
                if (scrollTo != null) { _ = web.CoreWebView2.ExecuteScriptAsync($"setTimeout(() => {{ const t = document.getElementById({J(scrollTo)}); if (t) t.scrollIntoView(); }}, 80)"); scrollTo = null; }
                foreach (var s in pending.ToList()) _ = web.CoreWebView2.ExecuteScriptAsync(s);
                pending.Clear();
                break;
            case "undo": Undo(); break;
            case "stage": if (App) AppAction(S("do"), S("id")); break;
            case "act": if (App) AppAct(S("k"), S("what")); break;
            case "intent": Queue(json); break;
            case "scope":   // Tab in the pause: that style change is for every element sharing its rule
                if (m.TryGetProperty("rid", out var sr) && sr.TryGetInt32(out var srid) && queue.FirstOrDefault(q => q["rid"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<int>(out var x) && x == srid) is { } sq)
                { sq["all"] = true; if (m.TryGetProperty("own", out var so) && so.TryGetInt32(out var sown)) sq["own"] = sown; sendTimer?.Stop(); sendTimer?.Start(); }
                break;
            case "reload": if (m.TryGetProperty("used", out var ru) && ru.ValueKind == JsonValueKind.True) restartNote = true; Navigate(); break;
            case "seen": if (S("key") is { } hk) HintsSeen[hk] = HintsSeen.GetValueOrDefault(hk) + 1; break;
            case "again": if (m.TryGetProperty("fails", out var fl)) AskAgain(fl.Clone()); break;
            case "point": if (S("id") is { } pid && chat != null && !closedFlag) { points.Add(pid); chat.AddPoint(points.Count, S("label") ?? pid); _ = KeepPoint(pid); } break;
            case "start": Start(S("text") ?? "", m.TryGetProperty("rooms", out var rooms) ? rooms.Clone() : default); break;
            case "asset": SaveAsset(S("name") ?? "picture.png", S("data") ?? "", m.TryGetProperty("x", out var ax) ? ax.GetDouble() : 0, m.TryGetProperty("y", out var ay) ? ay.GetDouble() : 0); break;
            case "sketch": SaveSketch(m); break;
            case "migrate": Migrate(m); break;
            case "redo": Redo(); break;
            case "menu":
                ShowMenu(S("id"), m.TryGetProperty("overlay", out var o) && o.ValueKind == JsonValueKind.True, S("label"));
                break;
            case "icon":
                if (S("png") is { } png && png.StartsWith("data:image/png;base64,"))
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Ref.IconImagePath)!);
                        File.WriteAllBytes(Ref.IconImagePath, Convert.FromBase64String(png["data:image/png;base64,".Length..]));
                        IconImageMade?.Invoke();
                    }
                    catch (Exception ex) { Paths.Log("canvas icon: " + ex.Message); }
                }
                else Paths.Log("canvas icon: " + (S("error") ?? "no picture"));
                break;
            case "chat":
                double? P(string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                OpenChat(S("id"), S("label"), P("px"), P("py"), m.TryGetProperty("page", out var pg) && pg.ValueKind == JsonValueKind.True);
                break;
        }
    }

    internal CoreWebView2? Core => web.CoreWebView2;   // tests: real mouse input (DevTools) and screenshots

    // ---------- the computah_canvas tool's checks ----------

    /// Its page has loaded (a canvas just opened: up to `ms`).
    internal async Task<bool> WaitReady(int ms = 5000)
    {
        for (var t = 0; !ready && !closedFlag && t < ms; t += 100) await Task.Delay(100);
        return ready && !closedFlag;
    }

    /// Where an element of this id is: "file" (the page's file), "sketch" (floating), or null (nowhere).
    internal async Task<string?> WhereIs(string id)
    {
        try { if (!App && Page.Length > 0 && HtmlSource.Find(ReadShared(Page), id) != null) return "file"; } catch { }
        await WaitReady(2000);
        return await Eval($"!!document.querySelector('#__cz_layer > [data-cz-id=\"' + CSS.escape({J(id)}) + '\"]')") == "true" ? "sketch" : null;
    }

    /// The selectors of these CSS rules that pick nothing on the page now (null: couldn't tell; ["!"]: none of it
    /// parsed). States (:hover, ::before…) are left out of the test.
    internal async Task<List<string>?> Unmatched(string css)
    {
        if (!await WaitReady(3000)) return null;
        var raw = await Eval("(() => { try { const s = new CSSStyleSheet(); s.replaceSync(" + J(css) + "); const out = []; let n = 0;" +
            " const walk = rules => { for (const r of rules) { if (r.selectorText) { n++; for (const one of r.selectorText.split(',')) {" +
            " const bare = one.replace(/::?[\\w-]+(\\([^)]*\\))?/g, '').trim(); if (!bare) continue;" +
            " try { if (!document.querySelector(bare)) out.push(one.trim()); } catch (e) { out.push(one.trim() + ' (not a valid selector)'); } } }" +
            " else if (r.cssRules) walk(r.cssRules); } }; walk(s.cssRules); return JSON.stringify(n === 0 ? ['!'] : out); } catch (e) { return null; } })()");
        if (raw == null) return null;
        try { return JsonSerializer.Deserialize<List<string>>(JsonSerializer.Deserialize<string>(raw) ?? "null"); } catch { return null; }
    }

    /// The ids (data-cz-id) in the page's file, for a tool result that names what can be edited.
    internal List<string> FileIds()
    {
        try
        {
            if (App || Page.Length == 0) return new();
            return System.Text.RegularExpressions.Regex.Matches(ReadShared(Page), @"data-cz-id\s*=\s*""([^""]+)""").Select(m => m.Groups[1].Value)
                .Where(v => v != "__cz_layer").Distinct().ToList();
        }
        catch { return new(); }
    }

    internal async Task<string?> Eval(string script)
    {
        if (!ready || web.CoreWebView2 == null) return null;
        try
        {
            var raw = await web.CoreWebView2.ExecuteScriptAsync(script);
            return raw == "null" ? null : raw;
        }
        catch { return null; }
    }

    void ShowMenu(string? id, bool overlay, string? label)
    {
        var menu = new ContextMenu();
        void Item(string header, Action a) { var mi = new MenuItem { Header = header }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
        if (id != null)
        {
            menu.Items.Add(new MenuItem { Header = (overlay ? "Overlay: " : "In the page: ") + (label ?? id), IsEnabled = false });
            Item("Ask about this…", () => OpenChat(id, label));
            if (overlay) Item("Bake into the page here  (Ctrl+drop)", () => Run($"__czApi.bake({J(id)})"));
            else
            {
                Item("Lift it out to move it", () => Run($"__czApi.unbake({J(id)})"));
                Item("Edit its text  (double-click)", () => Run($"(() => {{ const n = document.querySelector('[data-cz-id=\"' + CSS.escape({J(id)}) + '\"]'); n && n.dispatchEvent(new MouseEvent('dblclick', {{ bubbles: true }})); }})()"));
            }
            Item("Style…  (S)", () => Run($"__czApi.inspect({J(id)})"));
            Item("Duplicate", () => Run($"__czApi.duplicate({J(id)})"));
            Item("Copy its HTML", async () =>
            {
                if (await Eval($"__czApi.html({J(id)})") is { } raw) try { Clipboard.SetText(JsonSerializer.Deserialize<string>(raw) ?? ""); } catch { }
            });
            menu.Items.Add(new Separator());
            Item("Delete", () => Run($"__czApi.remove({J(id)})"));
            menu.Items.Add(new Separator());
        }
        Item("Ask about the page…  (Ctrl+Alt)", () => OpenChat(null, null, page: true));
        if (App && mirrorState == "off" && agentWayOffer != null) Item("Let my agent find another way to run it", () => AppAction("agentWay", null));
        if (App && mirror is { Prototype.IsWindow: true })
        {
            Item("App window: fill the canvas", () => Run("window.__czFit && __czFit(true)"));
            Item("App window: its own size", () => Run("window.__czFit && __czFit(false)"));
        }
        if (undo.Count > 0) Item("Undo  (Ctrl+Z)", () => Run("__czApi.undo()"));
        if (redo.Count > 0) Item("Redo  (Ctrl+Y)", () => Run("__czApi.redo()"));
        Item("Open the file's folder", () =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{Page}\"") { UseShellExecute = true }); } catch { }
        });
        Item("Reload from the file", async () => { await Eval("__czApi.flush()"); Reload(); });
        menu.Items.Add(new Separator());
        Item("Rename canvas…", () =>
        {
            if (TextPrompt.Ask(this, "Canvas name", Ref.Title) is { } t) LookRequested?.Invoke(t, null);
        });
        Item("Change icon…", () =>
        {
            if (TextPrompt.Ask(this, "Canvas icon", (Ref.Icon ?? "") + (Ref.IconColor != null ? " " + Ref.IconColor : ""),
                               "an image file's path (PNG, JPG, ICO, SVG), or an emoji (Win+.) or one or two letters with a colour if you like: YT red. " +
                               "Or ask Computah to make one.") is { } i)
            {
                var file = i.Trim().Trim('"');
                if (File.Exists(file)) { if (!UseImageFile(file)) TextPrompt.Ask(this, "That image couldn't be read. Press Esc.", ""); }
                else LookRequested?.Invoke(null, i);
            }
            else if (Ref.Icon != null && TextPrompt.Ask(this, "Remove the icon? Type yes", "") is "yes") LookRequested?.Invoke(null, "");
        });
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.PlacementTarget = this;
        menu.Closed += (_, _) => Run("__czApi.select(null)");
        menu.IsOpen = true;
    }

    CanvasChat? chat;
    // what each pointed thing was when it was pointed at (a reload drops the page's ids for unnamed parts)
    readonly Dictionary<string, string> pointAbout = new();
    async Task KeepPoint(string pid) { if (await Eval($"JSON.stringify(__czApi.about({J(pid)}))") is { } raw && raw != "\"null\"" && raw != "null") pointAbout[pid] = raw; }

    /// The small chat at the pointer: what to spawn, change or imagine (about one element, or the whole canvas).
    async void OpenChat(string? id, string? label, double? px = null, double? py = null, bool page = false)
    {
        chat?.Close();
        points.Clear();
        chat = new CanvasChat(Ref.Title, page ? "the page" : label) { Owner = this };
        var c = chat;
        c.Closed += (_, _) => { if (chat == c) { chat = null; points.Clear(); } Run("__czApi.select(null)"); Run("__czApi.pointing(false)"); };
        Run("__czApi.pointing(true)");
        if (App && id != null) _ = MarkNear(id);   // the part's place in the source, as pointed at (a rebuild may draw it again while they type)
        // the element the agent just changed: "Not like that" puts the question with its before and after
        if (id != null && await Eval($"__czApi.recent({J(id)})") == "true" && (lastTurnBefore ?? undo.LastOrDefault(u => u.page).text) is { } beforeFile)
        {
            var aboutRaw = await Eval($"JSON.stringify(__czApi.about({J(id)}))");
            string? fid = null;
            try { fid = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(aboutRaw ?? "\"null\"") ?? "null")?["loc"]?["id"]?.GetValue<string>(); } catch { }
            var was = fid != null && HtmlSource.Find(beforeFile, fid) is { } br ? beforeFile[br.start..br.end] : null;
            var now = fid != null && known != null && HtmlSource.Find(known, fid) is { } nr ? known[nr.start..nr.end] : null;
            c.OfferNotLikeThat(() => c.SendNow("Not like that." + (was != null ? $"\n(Before your last change it was:\n{(was.Length > 2500 ? was[..2500] : was)}\nNow:\n{(now is { Length: > 2500 } ? now[..2500] : now)})\nPut back what it was, or ask me what I want." : " Put back what it was before your last change, or ask me what I want.")));
        }
        c.Send += async (text, images) =>
        {
            if (App) { await MiniChat(c, id, px, py, text, images, page); return; }   // the app canvas: its quick helper first
            var context = await Context(id, px, py);
            if (App) TurnStarts();   // what the agent writes into the project for a chat message: kept or restored
            ChatSend?.Invoke(this, id, context, text, images, reply => Dispatcher.BeginInvoke(async () =>
            {
                c.ShowReply(reply);
                if (App) { await Task.Delay(400); DirectEdits(TurnEnds()); if (!closedFlag) { LoadStage(); PushStage(); } else { projWatcher?.Dispose(); projWatcher = null; } }
            }));
        };
        c.Show();
    }

    /// What the agent gets with a message from the canvas: the file it develops, the element the user means (as found in
    /// the file), where the pointer is, and the sketches (they aren't in the file). No page HTML: it reads the file.
    async Task<string> Context(string? id, double? px = null, double? py = null)
    {
        var src = known ?? "";
        var sb = new System.Text.StringBuilder();
        if (App) sb.Append(AppContextHead());
        else
        {
            sb.Append($"[Computah] Message from canvas \"{Ref.Title}\", which shows the file {Page} live (canvas id \"{Ref.Id}\"). ");
            sb.Append("Change the page by editing that file with your file tools (small edits); the canvas updates when you save. ");
            sb.Append("Floating sketches (not in the file) are added with canvas-add.\n");
        }
        if (reverted) { sb.Append("(The user went back in the file's history since your last change: read the file again before editing.)\n"); reverted = false; }
        if (id != null && await Eval($"JSON.stringify(__czApi.about({J(id)}))") is { } rawEl)
        {
            try
            {
                var el = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(rawEl) ?? "null");
                if (el?["sketch"] is System.Text.Json.Nodes.JsonValue sv && sv.TryGetValue<bool>(out var isSketch) && isSketch)
                    sb.Append($"The user means the sketch \"{id}\" (floating, not in the file):\n{Str(el["html"])}\n");
                else if (el != null) sb.Append($"The user means {Describe(el["loc"], src)}{(App ? Hints(el["loc"]) : "")}.\n");
            }
            catch { }
        }
        if (points.Count > 0)
        {
            sb.Append("The user points at (numbered): ");
            int k = 0;
            foreach (var pid in points.ToList())
            {
                k++;
                var pr = await Eval($"JSON.stringify(__czApi.about({J(pid)}))");
                if (pr is null or "\"null\"" or "null") pr = pointAbout.GetValueOrDefault(pid);
                if (pr == null) { sb.Append($"{k}: (no longer on the page); "); continue; }
                try
                {
                    var pe = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(pr) ?? "null");
                    sb.Append($"{k}: {(pe?["sketch"] is System.Text.Json.Nodes.JsonValue sk2 && sk2.TryGetValue<bool>(out var isSk) && isSk ? "a sketch (not in the file): " + Str(pe["html"]) : Describe(pe?["loc"], src))}; ");
                }
                catch { }
            }
            sb.Append('\n');
        }
        if (px is { } x && py is { } y && await Eval($"JSON.stringify(__czApi.pointInfo({x.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {y.ToString(System.Globalization.CultureInfo.InvariantCulture)}))") is { } rawPt)
        {
            try
            {
                var pt = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Deserialize<string>(rawPt) ?? "null");
                if (pt != null)
                    sb.Append($"The pointer is {(pt["at"] is { } at ? "on " + Describe(at, src) : "on empty space")}; " +
                              $"\"here\" for something new means {Where(pt["where"], src)}.\n");
            }
            catch { }
        }
        if (await Eval("JSON.stringify(__czApi.outline().items.filter(i => i.kind === 'sketch'))") is { } rawS)
        {
            try
            {
                var sk = JsonDocument.Parse(JsonSerializer.Deserialize<string>(rawS) ?? "[]").RootElement;
                if (sk.GetArrayLength() > 0)
                {
                    sb.Append("Sketches on the canvas: ");
                    sb.Append(string.Join("; ", sk.EnumerateArray().Take(20).Select(i => $"{i.GetProperty("id").GetString()} {i.GetProperty("label").GetString()} at {i.GetProperty("x")},{i.GetProperty("y")} {i.GetProperty("w")}×{i.GetProperty("h")}")));
                    sb.Append('\n');
                }
            }
            catch { }
        }
        return sb.ToString().TrimEnd();
    }

    protected override void OnClosed(EventArgs e)
    {
        closedFlag = true; branch?.Close();
        mirror?.Stop();   // the image's dev server (its worktree stays, for next time)
        // a prototype being written or tried: stopped, with the server it started
        prototypeCancel?.Cancel();
        if (serverOf != null && !ReferenceEquals(serverOf, mirror)) serverOf.Stop();
        if (queue.Count > 0) Flush();   // what the user did last still goes to the agent
        stageWatcher?.Dispose(); stageTimer?.Stop();
        if (!(App && inFlight)) projWatcher?.Dispose();   // a turn still out: what the agent writes is still the commit
        watcher?.Dispose(); sketchWatcher?.Dispose(); cssWatcher?.Dispose(); fileTimer?.Stop(); sendTimer?.Stop(); sketchTimer?.Stop(); cssTimer?.Stop(); stableTimer?.Stop();
        chat?.Close();
        base.OnClosed(e);
        try { web.Dispose(); } catch { }
    }
}
