using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;

namespace Assist;

/// Widgets (a demo of where browsing may go): the ▦ button turns the tab in front into a floating page (see
/// BrowserWindow.FloatingPage.cs): its widgets as live mirrors arranged by the agent, the browser out of sight. The
/// widgets are found by a deterministic script (WidgetScript): no model involved, the same page gives the same widgets.
public sealed partial class BrowserWindow
{
    readonly Dictionary<Tab, FloatingPage> floating = new();
    /// The front tab's floating page, if it has one.
    internal FloatingPage? Floating => front != null && floating.TryGetValue(front, out var f) ? f : null;
    internal IReadOnlyList<PartMockup> Widgets => (IReadOnlyList<PartMockup>?)Floating?.Widgets ?? Array.Empty<PartMockup>();
    internal bool WidgetMode => Floating != null;
    /// How the page was split last (tests, the log): selector, kind and place of each widget.
    internal JsonArray? LastWidgets { get; set; }
    internal string? LastError { get; set; }
    internal List<Rect>? LastPlaced => Floating?.Placed;
    internal bool Composing => Floating?.Composing == true;

    /// The ▦ button: the tab in front as a floating page, or (on again) its floating page closed.
    internal async Task ToggleWidgets()
    {
        if (Floating is { } f) { f.End(); return; }
        if (front is not { } tab || tab.Web.CoreWebView2 == null) return;
        var page = new FloatingPage(this, tab);
        floating[tab] = page;
        WidgetButton();
        if (!await page.Start()) page.End();
    }

    internal void Ended(FloatingPage page)
    {
        if (floating.TryGetValue(page.Tab, out var f) && f == page) floating.Remove(page.Tab);
        Away(floating.Values.Any(x => x.Shown));
        WidgetButton();
    }

    /// Tests: a script's result in the front tab (JSON).
    internal async Task<string> EvalForTest(string js) =>
        front?.Web.CoreWebView2 is { } c ? await c.ExecuteScriptAsync(js) : "null";

    // ---------- the browser out of sight while a floating page is up (still drawing: see Options) ----------

    Rect? awayFrom; WindowState awayState;
    /// The browser is out of sight (a floating page is up).
    internal bool BrowserAway { get; private set; }

    internal void Away(bool away)
    {
        if (away == BrowserAway) return;
        BrowserAway = away;
        if (OffScreen) return;
        if (away)
        {
            // the same size off the screens: the page keeps its width, so its widgets stay as they are
            double w = ActualWidth, h = ActualHeight;
            awayState = WindowState;
            awayFrom = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            Width = w; Height = h;
            Left = -32000; Top = 0;
        }
        else if (awayFrom is { } r)
        {
            Left = r.Left; Top = r.Top; Width = r.Width; Height = r.Height;
            WindowState = awayState;
            awayFrom = null;
            Activate();
        }
    }

    System.Windows.Controls.Button? widgetBtn;
    void WidgetButton()
    {
        if (widgetBtn == null) return;
        var on = WidgetMode;
        widgetBtn.Foreground = on ? WidgetOn : Fg;
        widgetBtn.ToolTip = on ? "This tab is a floating page. Click to close it" : WidgetTip;
    }
    static readonly System.Windows.Media.Brush WidgetOn = Frozen(System.Windows.Media.Color.FromRgb(0x5C, 0xE1, 0xFF));
    const string WidgetTip = "Floating page (demo): this tab as live widgets on your screen, arranged by the agent";

    /// Finds a page's widgets. Deterministic: the same page (and window size) gives the same widgets.
    ///
    /// Meaningful things: controls (buttons, links, fields), media (images, svg, video, canvas) and text. A frame: an
    /// element that sets itself apart (its own background or picture, a border or shadow, a landmark or card tag, a
    /// role, or one of three or more look-alike siblings: cards in a grid, items in a list). A widget is a frame with
    /// something meaningful in it, unless two or more frames inside it hold most of what it has (then it's only a
    /// layout and those are the widgets). Meaningful things outside any frame are grouped by the nearest block that
    /// isn't too big. The page's own background color (the one behind most of the view) tells widgets from empty space:
    /// a big block that is mostly that color, with little text or anything else in it, is no widget; what's in it is.
    /// Bars the page sticks to the view (fixed, sticky, or outside the part that scrolls) are marked fixed. Only what's
    /// in view, at most 40, in page order.
    internal const string WidgetScript = """
        window.__czWidgets = window.__czWidgets || (() => {
          const MEANING = 'button,a[href],input:not([type=hidden]),select,textarea,img,svg,video,canvas,picture,iframe,' +
                          '[role=button],[role=link],[role=checkbox],[role=switch],[role=tab],[role=img],[role=slider],[contenteditable=""],[contenteditable=true]';
          const FRAME_TAGS = new Set(['NAV','HEADER','FOOTER','ASIDE','ARTICLE','SECTION','FORM','FIGURE','DIALOG','TABLE','LI','FIELDSET','DETAILS','BLOCKQUOTE','PRE']);
          const FRAME_ROLES = new Set(['dialog','region','navigation','banner','contentinfo','complementary','form','search','listitem','article','group','toolbar','tabpanel','menu']);
          const SKIP = new Set(['SCRIPT','STYLE','NOSCRIPT','TEMPLATE','HEAD','META','LINK']);
          let vw = innerWidth, vh = innerHeight, meanings = new Map(), styles = new Map();
          const st = el => { let s = styles.get(el); if (!s) { s = getComputedStyle(el); styles.set(el, s); } return s; };
          const rect = el => el.getBoundingClientRect();
          function visible(el) {
            const s = st(el);
            if (s.display === 'none' || s.visibility === 'hidden' || +s.opacity < 0.05) return false;
            const r = rect(el);
            return r.width >= 4 && r.height >= 4;
          }
          const alpha = c => { const m = /rgba?\(([^)]+)\)/.exec(c); if (!m) return c === 'transparent' ? 0 : 1; const p = m[1].split(/[ ,\/]+/).filter(Boolean); return p.length > 3 ? parseFloat(p[3]) : 1; };
          function bgOf(el) { for (let n = el; n && n.nodeType === 1; n = n.parentElement) { const b = st(n).backgroundColor; if (alpha(b) > 0.05) return b; } return 'rgb(255, 255, 255)'; }
          const rgb = c => { const m = /rgba?\(([^)]+)\)/.exec(c || ''); if (!m) return [255, 255, 255]; const p = m[1].split(/[ ,\/]+/).filter(Boolean).map(parseFloat); return [p[0], p[1], p[2]]; };
          const near = (a, b) => { const x = rgb(a), y = rgb(b); return Math.abs(x[0] - y[0]) + Math.abs(x[1] - y[1]) + Math.abs(x[2] - y[2]) <= 18; };
          // the page's own background: the color behind most of the view (what's empty space, not a widget)
          let PAGE_BG = 'rgb(255, 255, 255)';
          function pageBg() {
            const votes = new Map();
            for (let i = 1; i < 8; i++) for (let j = 1; j < 6; j++) {
              const el = document.elementFromPoint(vw * i / 8, vh * j / 6); if (!el) continue;
              const c = bgOf(el); votes.set(c, (votes.get(c) || 0) + 1);
            }
            let best = document.body ? bgOf(document.body) : PAGE_BG, n = 0;
            for (const [c, k] of votes) if (k > n) { best = c; n = k; }
            return best;
          }
          // a look of its own: a color that isn't the page's, a picture, a shadow
          const own = el => { const s = st(el); return alpha(s.backgroundColor) > 0.05 && !near(s.backgroundColor, PAGE_BG) || s.backgroundImage !== 'none' || !!s.boxShadow && s.boxShadow !== 'none'; };
          // how much of it is something (text, controls, pictures, boxes of their own color) rather than the page's
          // empty background
          let inks = new Map();
          function ink(el) {
            if (inks.has(el)) return inks.get(el);
            const r = rect(el), area = Math.max(1, r.width * r.height);
            let sum = 0, n = 0;
            const add = q => { sum += Math.max(0, Math.min(q.right, r.right) - Math.max(q.left, r.left)) * Math.max(0, Math.min(q.bottom, r.bottom) - Math.max(q.top, r.top)); };
            const walk = e => {
              for (const c of e.childNodes) {
                if (++n > 800) return;
                if (c.nodeType === 3) { if (c.textContent.trim()) { const g = document.createRange(); g.selectNodeContents(c); for (const q of g.getClientRects()) add(q); } continue; }
                if (c.nodeType !== 1 || SKIP.has(c.tagName)) continue;
                const s = st(c);
                if (s.display === 'none' || s.visibility === 'hidden') continue;
                if (c.matches(MEANING) || own(c)) { add(rect(c)); continue; }
                walk(c);
              }
            };
            walk(el);
            const k = Math.min(1, sum / area);
            inks.set(el, k);
            return k;
          }
          // a big block that is mostly empty page (a wide wrapper with a little in it): its contents are the widgets
          const sparse = el => { const r = rect(el); return r.width * r.height > 60000 && !own(el) && ink(el) < 0.3; };
          // the page's scroller: the document, or (an app that scrolls inside) its biggest scrolling element
          const DOC = () => document.scrollingElement || document.documentElement;
          const scrollable = el => /(auto|scroll|overlay)/.test(st(el).overflowY) && el.scrollHeight > el.clientHeight + 40;
          let SC = null;
          function findScroller() {
            const d = DOC();
            if (d.scrollHeight > innerHeight + 4 && st(document.documentElement).overflowY !== 'hidden' && (!document.body || st(document.body).overflowY !== 'hidden')) return d;
            let best = null, ba = 0, n = 0;
            for (const el of document.body ? document.body.getElementsByTagName('*') : []) {
              if (++n > 6000) break;
              if (el.clientHeight < 100) continue;
              const a = el.clientWidth * el.clientHeight;
              if (a <= ba || a < innerWidth * innerHeight * 0.25) continue;
              if (scrollable(el)) { best = el; ba = a; }
            }
            return best || d;
          }
          const sc = () => (SC && SC.isConnected) ? SC : (SC = findScroller());
          const isDoc = s => s === DOC();
          function where() {
            const s = sc();
            return isDoc(s) ? { sy: scrollY, vh: innerHeight, ph: DOC().scrollHeight, el: false } : { sy: s.scrollTop, vh: s.clientHeight, ph: s.scrollHeight, el: true };
          }
          // the page stuck it to the view (a fixed or sticky bar), or it's outside the part that scrolls
          function fixedOf(el) {
            const s = sc();
            if (!isDoc(s) && !s.contains(el)) return true;
            for (let n = el; n && n !== document.body && n !== s; n = n.parentElement) { const p = st(n).position; if (p === 'fixed' || p === 'sticky') return true; }
            return false;
          }
          // its place on the page (the scroller's content), whatever the scroll
          function pageOf(r, el) {
            const s = sc();
            if (isDoc(s)) return { dx: r.left + scrollX, dy: r.top + scrollY };
            if (!s.contains(el)) return { dx: r.left, dy: r.top };
            const q = s.getBoundingClientRect();
            return { dx: r.left, dy: r.top - q.top + s.scrollTop };
          }
          // something inside it scrolls on its own (a chat, a long menu): the wheel over it is its
          function scrollsInside(el) {
            const s = sc(), w = document.createTreeWalker(el, NodeFilter.SHOW_ELEMENT);
            let n = 0;
            for (let e = el; e && n < 400; e = w.nextNode(), n++) if (e !== s && e.clientHeight >= 60 && scrollable(e)) return true;
            return false;
          }
          function directText(el) {
            for (const n of el.childNodes) if (n.nodeType === 3 && n.textContent.trim().length >= 2) return true;
            return false;
          }
          // how many meaningful things are inside (it included), shown ones only. An element with no size of its own
          // still shows what overflows it (YouTube's video sits in a 0 px tall box), unless it clips.
          function meaning(el) {
            if (meanings.has(el)) return meanings.get(el);
            let n = 0;
            const s = st(el);
            if (!SKIP.has(el.tagName) && s.display !== 'none' && s.visibility !== 'hidden' && +s.opacity >= 0.05) {
              const sized = visible(el), clips = s.overflow !== 'visible' && s.display !== 'contents';
              if (el.matches(MEANING)) n = sized ? 1 : 0;           // a control or a picture counts once, whatever is in it
              else if (sized || !clips) {
                if (sized && directText(el)) n++;
                for (const c of el.children) n += meaning(c);
              }
            }
            meanings.set(el, n);
            return n;
          }
          // a player: a video (or canvas, or embedded frame) filling most of it: one widget, however big
          function player(el) {
            const r = rect(el); if (r.width < 160 || r.height < 90) return false;
            for (const v of el.querySelectorAll('video,canvas,iframe')) {
              // inside it and filling it (a glow drawn far past its box, like YouTube's ambient canvas, isn't its player)
              // A video by its size (one not playing yet may be drawn off its box); a canvas or frame where it is, and
              // never one hanging off the page's sides (decoration)
              const q = v.getBoundingClientRect(), a = r.width * r.height, qa = q.width * q.height;
              if (!visible(v) || qa > a * 1.3) continue;
              if (v.tagName === 'VIDEO') { if (qa >= a * 0.6) return true; continue; }
              if (q.left < -8 || q.right > document.documentElement.clientWidth + 8) continue;
              const over = Math.max(0, Math.min(q.right, r.right) - Math.max(q.left, r.left)) * Math.max(0, Math.min(q.bottom, r.bottom) - Math.max(q.top, r.top));
              if (over >= a * 0.6) return true;
            }
            return false;
          }
          // a card: one of several look-alikes tall enough to hold things (a video in a list of videos): whole
          // (card-sized: an article's sections look alike too, and they are no cards)
          const card = el => { const r = rect(el); return el.tagName !== 'TR' && r.height >= 64 && r.height <= vh * 0.5 && r.width <= vw * 0.5 && lookAlikes(el); };
          // three or more siblings of its kind and size: cards in a grid, rows of a list
          function lookAlikes(el) {
            const p = el.parentElement; if (!p) return false;
            const r = rect(el);
            let same = 0;
            for (const s of p.children) {
              if (s.tagName !== el.tagName) continue;
              const q = rect(s);
              // rows and tabs: the same height (their widths follow their words); cards: the same size
              if ((r.height < 64 || Math.abs(q.width - r.width) <= r.width * 0.25 + 4) && Math.abs(q.height - r.height) <= r.height * 0.6 + 4) same++;
            }
            return same >= 3;
          }
          function framed(el) {
            if (FRAME_TAGS.has(el.tagName) || FRAME_ROLES.has((el.getAttribute('role') || '').toLowerCase())) return true;
            const s = st(el);
            if (s.backgroundImage !== 'none') return true;
            if (alpha(s.backgroundColor) > 0.05 && el.parentElement && s.backgroundColor !== bgOf(el.parentElement)) return true;
            const sides = ['Top','Right','Bottom','Left'].filter(k => parseFloat(s['border' + k + 'Width']) > 0 && alpha(s['border' + k + 'Color']) > 0.1 && s['border' + k + 'Style'] !== 'none').length;
            if (sides >= 3) return true;
            if (s.boxShadow && s.boxShadow !== 'none') return true;
            // a card: one of several look-alikes, tall enough to hold things (rows are their list's, not widgets)
            return el.tagName !== 'TR' && rect(el).height >= 64 && lookAlikes(el);
          }
          // a list: three or more look-alike rows (items, menu entries, tabs, table rows): one widget, however long
          // (the rows hold most of what it has: a few rows in a big block don't make it a list)
          function list(el) {
            let rows = 0, held = 0;
            for (const c of el.children) if (meaning(c) > 0 && rect(c).height < 64 && lookAlikes(c)) { rows++; held += meaning(c); }
            return rows >= 3 && held >= meaning(el) * 0.6;
          }
          // the part in view
          function seen(el) {
            const r = rect(el);
            return Math.max(0, Math.min(r.right, vw) - Math.max(r.left, 0)) * Math.max(0, Math.min(r.bottom, vh) - Math.max(r.top, 0));
          }
          // how big it is on the screen when in view (its width in the window, its height up to the window's): the
          // same wherever the page is scrolled, so the split doesn't change as it scrolls
          function size(el) {
            const r = rect(el);
            return Math.max(0, Math.min(r.right, vw) - Math.max(r.left, 0)) * Math.min(r.height, vh);
          }
          const small = el => size(el) <= vw * vh * 0.5;
          const fits = el => { const r = rect(el); return r.width >= 24 && r.height >= 16; };
          const candidate = el => meaning(el) > 0 && !el.matches(MEANING) && fits(el) && (player(el) || list(el) || small(el) && framed(el));   // a lone control or picture isn't a frame
          // the outermost candidates inside el (not el)
          function inner(el, out = []) {
            for (const c of el.children) {
              if (SKIP.has(c.tagName) || meaning(c) === 0) continue;
              if (candidate(c)) out.push(c); else inner(c, out);
            }
            return out;
          }
          // el's own widgets, into out
          function split(el, out) {
            const kids = inner(el);
            const held = kids.reduce((n, k) => n + meaning(k), 0);
            if (el !== document.body && candidate(el) && (player(el) || list(el) || !sparse(el) && (card(el) || !(kids.length >= 2 && held >= meaning(el) * 0.7)))) { out.push(el); return; }
            // a layout: its frames are widgets, and what's outside them is grouped by block
            for (const c of el.children) {
              if (SKIP.has(c.tagName) || meaning(c) === 0) continue;
              if (candidate(c) || inner(c).length > 0) split(c, out);
              else loose(c, out);
            }
          }
          // meaningful things with no frame: the block holding them, or smaller pieces when it's too big
          function loose(el, out) {
            if (fits(el) && small(el) && !sparse(el)) { out.push(el); return; }
            const kids = [...el.children].filter(c => !SKIP.has(c.tagName) && meaning(c) > 0);
            if (kids.length === 0) { if (fits(el)) out.push(el); return; }
            for (const c of kids) loose(c, out);
          }
          function selector(el) {
            const parts = [];
            for (let n = el; n && n.nodeType === 1; n = n.parentElement) {
              if (n.id && document.querySelectorAll('#' + CSS.escape(n.id)).length === 1) { parts.unshift('#' + CSS.escape(n.id)); break; }
              let s = n.tagName.toLowerCase();
              const p = n.parentElement;
              if (p) { const same = [...p.children].filter(c => c.tagName === n.tagName); if (same.length > 1) s += ':nth-of-type(' + (same.indexOf(n) + 1) + ')'; }
              parts.unshift(s);
              if (n === document.body || n === document.documentElement) break;
            }
            return parts.join(' > ');
          }
          function kind(el) {
            const q = s => el.matches(s) || el.querySelector(s);
            if (player(el)) return 'media';
            if (q('input,select,textarea,[contenteditable=true]')) return 'form';
            const links = el.querySelectorAll('a[href]').length;
            if (el.matches('nav,[role=navigation]') || links >= 3 && (el.innerText || '').length < links * 40) return 'navigation';
            if (q('video,canvas')) return 'media';
            if (q('img,svg,picture')) return q('button,a[href]') ? 'card' : 'picture';
            if (q('button,a[href],[role=button]')) return 'controls';
            return 'text';
          }
          function label(el) {
            const name = (el.getAttribute('aria-label') || el.querySelector('h1,h2,h3,h4,legend,figcaption,strong,b')?.innerText || el.innerText || el.getAttribute('alt') || '').trim().replace(/\s+/g, ' ');
            return name.length > 40 ? name.slice(0, 40) + '…' : name;
          }
          let shown = [];
          return {
            // the widgets in view (all: the whole page's, without their parts)
            // mode: none, the ones in view (at most 40, with their parts); 'page', the whole page's (at most 60, with
            // parts); true, the whole page's without parts (the signature). x, y: in the view; dx, dy: on the page.
            detect(all) {
              vw = innerWidth; vh = innerHeight; meanings = new Map(); styles = new Map(); inks = new Map(); SC = null;
              PAGE_BG = pageBg();
              const found = [];
              if (document.body) split(document.body, found);
              const done = new Set();
              return found.filter(el => {
                if (done.has(el)) return false; done.add(el);
                if (all) return true;
                const r = rect(el), v = seen(el);
                return v > 0 && (v >= r.width * r.height * 0.5 || v >= vw * vh * 0.25);   // mostly in view, or filling much of it
              }).slice(0, all === true ? 300 : all ? 60 : 40).map((el, i) => {
                const r = rect(el), p = pageOf(r, el);
                const w = { id: 'w' + (i + 1), sel: selector(el), kind: kind(el), label: label(el), tag: el.tagName.toLowerCase(), x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height), dx: Math.round(p.dx), dy: Math.round(p.dy) };
                if (fixedOf(el)) w.fixed = true;
                if (all === true) return w;
                if (scrollsInside(el)) w.scrolls = true;
                // what it could be split into (the agent's choice): its frames, else its meaningful children
                let kids = inner(el);
                if (kids.length < 2) kids = [...el.children].filter(c => !SKIP.has(c.tagName) && meaning(c) > 0 && fits(c));
                if (kids.length >= 2) w.parts = kids.slice(0, 8).map((c, j) => {
                  const q = rect(c), cp = pageOf(q, c);
                  return { id: w.id + '.' + (j + 1), sel: selector(c), kind: kind(c), label: label(c), x: Math.round(q.left), y: Math.round(q.top), w: Math.round(q.width), h: Math.round(q.height), dx: Math.round(cp.dx), dy: Math.round(cp.dy) };
                });
                return w;
              });
            },
            // what the page holds, whatever is in view: changes when its content does, not when it scrolls
            signature() {
              return this.detect(true).map(w => w.sel + '|' + w.kind + '|' + Math.round(w.w / 40) + 'x' + Math.round(w.h / 40)).join(' ¦ ');
            },
            // what happened since: changes to the page (not to the outlines) and scrolls, with when the last was
            state() {
              if (!this.watching) {
                this.watching = true; this.m = 0; this.mAt = 0; this.s = 0; this.sAt = 0;
                new MutationObserver(list => {
                  // (the outlines coming and going are no change to the page)
                  if (list.every(r => r.type === 'childList' && [...r.addedNodes, ...r.removedNodes].every(n => n.nodeType === 1 && n.hasAttribute('data-cz-outline')))) return;
                  this.m++; this.mAt = Date.now();
                }).observe(document.documentElement, { childList: true, subtree: true, characterData: true });
                // clicks and keys: a change right after one is the person's doing, not the scroll's
                this.iAt = 0;
                const acted = () => { this.iAt = Date.now(); };
                for (const t of ['click', 'keydown', 'change', 'submit']) addEventListener(t, acted, { capture: true, passive: true });
                const scrolled = () => { this.s++; this.sAt = Date.now(); };
                addEventListener('scroll', scrolled, { capture: true, passive: true });
                addEventListener('resize', scrolled, { passive: true });
              }
              const at = where();
              return { href: location.href, m: this.m, mAt: this.mAt, s: this.s, sAt: this.sAt, iAt: this.iAt, now: Date.now(), ready: document.readyState,
                       sy: at.sy, vh: at.vh, vw: innerWidth, ph: at.ph, el: at.el };
            },
            // the page's scroller to y, eased in the page (each frame a step closer: a smooth scroll whatever the
            // steps asked); a new y meanwhile only moves the goal. Answers the goal (clamped) and the furthest y.
            glide(y) {
              const s = sc(), doc = isDoc(s), max = Math.max(0, s.scrollHeight - (doc ? innerHeight : s.clientHeight));
              this.gy = Math.max(0, Math.min(max, y));
              if (!this.gliding) {
                this.gliding = true;
                let last = performance.now(), still = 0, was = NaN;
                const get = () => doc ? scrollY : s.scrollTop;
                const set = v => doc ? scrollTo({ top: v, behavior: 'instant' }) : s.scrollTo({ top: v, behavior: 'instant' });
                const step = now => {
                  const cur = get(), d = this.gy - cur, dt = Math.min(64, Math.max(1, now - last)); last = now;
                  still = Math.abs(cur - was) < 0.01 ? still + 1 : 0; was = cur;
                  if (Math.abs(d) < 0.6 || still > 3) { set(this.gy); this.gliding = false; return; }
                  set(cur + d * (1 - Math.exp(-dt / 90)));
                  requestAnimationFrame(step);
                };
                requestAnimationFrame(step);
              }
              return { y: this.gy, max };
            },
            // where these are on the page now (null: not there): a saved layout's widgets found again
            boxes(sels) {
              styles = new Map();
              return sels.map(q => {
                let el = null; try { el = document.querySelector(q); } catch { }
                if (!el || !visible(el)) return null;
                const r = rect(el), p = pageOf(r, el);
                return { dx: Math.round(p.dx), dy: Math.round(p.dy), w: Math.round(r.width), h: Math.round(r.height), fixed: fixedOf(el) };
              });
            },
            // the page's look: its background, what scrolls
            look() {
              vw = innerWidth; vh = innerHeight; styles = new Map();
              const s = sc();
              return { bg: pageBg(), scroller: isDoc(s) ? 'the page' : selector(s) };
            },
            // why an element is (or isn't) a widget: the rules, for tests and probes
            why(sel) {
              const el = document.querySelector(sel); if (!el) return null;
              const kids = inner(el);
              return { meaning: meaning(el), player: player(el), list: list(el), card: card(el), small: small(el), framed: framed(el), ink: ink(el), sparse: sparse(el), fixed: fixedOf(el),
                       candidate: candidate(el), inner: kids.length, held: kids.reduce((n, k) => n + meaning(k), 0) };
            },
            // the nearest container of all these (a merge): its selector, or null (none, or only the whole page)
            common(sels) {
              const els = sels.map(s => { try { return document.querySelector(s); } catch { return null; } }).filter(Boolean);
              if (els.length === 0) return null;
              let a = els[0];
              while (a && !els.every(e => a.contains(e))) a = a.parentElement;
              return !a || a === document.body || a === document.documentElement ? null : selector(a);
            },
            // dashed outlines of the widgets found (the moment before they come apart)
            outline(on) {
              shown.forEach(b => b.remove()); shown = [];
              if (!on) return;
              for (const w of this.detect()) {
                const b = document.createElement('div');
                b.setAttribute('data-cz-outline', '');
                b.style.cssText = `position:fixed;left:${w.x}px;top:${w.y}px;width:${w.w}px;height:${w.h}px;border:2px dashed #5ce1ff;` +
                                  'background:rgba(92,225,255,.07);border-radius:6px;box-sizing:border-box;pointer-events:none;z-index:2147483646';
                document.documentElement.appendChild(b); shown.push(b);
              }
            },
          };
        })();
        """;
}
