using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace Assist;

/// A look shown on the app canvas AT ONCE, before its dev server shows the source that makes it (a rebuild can take
/// many seconds): CSS laid over the page. Each bridge goes by itself once the page underneath gives exactly what it
/// gives. A reload keeps the bridges not reached yet. When the source was written (the agent's turn ended) and the
/// page still doesn't give the look after a while, the source doesn't make it: the agent is told what the page shows
/// instead (once, the look staying meanwhile); after that the bridge goes and the canvas shows what the source makes.
public sealed partial class CanvasWindow
{
    sealed class BridgeLook
    {
        public string Id = "", Css = "";
        public DateTime At;
        public long Turn;           // the agent's turn that showed it (0: its source was written already)
        public DateTime? Written;   // when its source was written (the turn ended)
        public bool Retried;
        public bool Quiet;          // a stylesheet's change shown before the rebuild: it goes when the rebuild is in, never to the agent
    }
    readonly List<BridgeLook> bridges = new();
    static readonly TimeSpan BridgeVerify = TimeSpan.FromSeconds(30);
    DispatcherTimer? bridgeTimer;
    int bridgeSeq;
    static readonly TimeSpan BridgeMax = TimeSpan.FromMinutes(3);

    const string BridgeJs = """
        window.__czBridge = window.__czBridge || (() => {
          const all = new Map();   // id -> { el, rules: [{ sel, props }], base, want }
          const rulesOf = css => {
            const sh = new CSSStyleSheet(); try { sh.replaceSync(css); } catch { return []; }
            const out = [];
            for (const r of sh.cssRules) if (r.selectorText) out.push({ sel: r.selectorText, props: [...r.style].filter(p => !p.startsWith('--')) });
            return out;
          };
          const read = rules => rules.map(r => { let ns = []; try { ns = [...document.querySelectorAll(r.sel)].filter(n => !n.closest('#__cz_root,[data-cz-overlay]')).slice(0, 12); } catch {} return ns.map(n => { const s = getComputedStyle(n); return r.props.map(p => s.getPropertyValue(p)).join('|'); }).join('\n'); });
          // the page's own values (every look of the canvas off for a moment: two looks giving the same would each
          // take the other for the page's own, and both go before the page has it; transitions held so nothing
          // animates), and with it
          const measure = b => {
            const hold = document.createElement('style'); hold.textContent = '*,*::before,*::after{transition:none!important}';
            document.documentElement.appendChild(hold); getComputedStyle(document.documentElement).color;
            const els = [...all.values()].map(x => x.el);
            for (const e of els) { e.disabled = true; e.media = 'not all'; }
            const own = read(b.rules);
            for (const e of els) { e.disabled = false; e.media = ''; }
            const want = read(b.rules);
            hold.remove();
            return { own, want };
          };
          return {
            add(id, css) {
              let b = all.get(id);
              if (!b) { const el = document.querySelector('style[data-cz-bridge="' + id + '"]') || document.createElement('style'); el.dataset.czBridge = id; b = { el, rules: [], base: null }; all.set(id, b); }
              // over the page's own rules: every declaration important (the browser's own parser writes it back)
              const sh = new CSSStyleSheet(); try { sh.replaceSync(css); } catch {}
              for (const r of sh.cssRules) if (r.style) for (const p of [...r.style]) r.style.setProperty(p, r.style.getPropertyValue(p), 'important');
              b.el.textContent = [...sh.cssRules].map(r => r.cssText).join('\n');
              (document.head || document.documentElement).appendChild(b.el);
              b.rules = rulesOf(css);
              const m = measure(b); b.base = m.own.some(x => x) ? m.own : null;
            },
            drop(id) { const b = all.get(id); if (b) { b.el.remove(); all.delete(id); } },
            ids() { return [...all.keys()]; },
            // the bridges the page has caught up with (its own values give exactly what the bridge gives)
            settled() {
              const done = [];
              for (const [id, b] of all) {
                if (!b.el.isConnected) (document.head || document.documentElement).appendChild(b.el);
                const m = measure(b);
                if (!m.own.some(x => x)) continue;                       // its parts aren't on this page: nothing to judge
                if (m.own.every((x, i) => x === m.want[i])) done.push(id);
              }
              return done;
            },
            // what the page gives instead of the look, property by property (for the agent)
            facts(id) {
              const b = all.get(id); if (!b) return [];
              const out = [];
              const hold = document.createElement('style'); hold.textContent = '*,*::before,*::after{transition:none!important}';
              document.documentElement.appendChild(hold);
              for (const r of b.rules) {
                let n = null; try { n = [...document.querySelectorAll(r.sel)].find(x => !x.closest('#__cz_root,[data-cz-overlay]')); } catch {}
                if (!n) { out.push(r.sel + ': not on this page'); continue; }
                const want = r.props.map(p => getComputedStyle(n).getPropertyValue(p));
                for (const x of all.values()) { x.el.disabled = true; x.el.media = 'not all'; }
                const own = r.props.map(p => getComputedStyle(n).getPropertyValue(p));
                for (const x of all.values()) { x.el.disabled = false; x.el.media = ''; }
                r.props.forEach((p, i) => { if (own[i] !== want[i]) out.push(r.sel + ' ' + p + ': the page gives ' + own[i] + ', the look is ' + want[i]); });
              }
              hold.remove();
              return out.slice(0, 12);
            }
          };
        })();
        """;

    /// A look laid over the page now (CSS rules); it goes when the page has caught up. Returns its id.
    internal string Bridge(string css, bool quiet = false)
    {
        if (string.IsNullOrWhiteSpace(css) || !css.Contains('{')) return "";
        var id = "b" + (++bridgeSeq);
        // shown while the agent works: its source comes when the turn ends; otherwise it's written already
        var turn = inFlight && mirror != null && !quiet ? myTurnSeq : 0;
        bridges.Add(new BridgeLook { Id = id, Css = css, At = DateTime.UtcNow, Turn = turn, Written = quiet ? null : turn == 0 ? DateTime.UtcNow : null, Quiet = quiet });
        Run(BridgeJs + $";__czBridge.add({J(id)}, {J(css)})");
        _ = SyncEarlyBridges();
        if (bridgeTimer == null)
        {
            bridgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            bridgeTimer.Tick += async (_, _) => await CheckBridges();
            Closed += (_, _) => bridgeTimer?.Stop();
        }
        bridgeTimer.Start();
        return id;
    }

    /// Every look of the canvas taken away (the agent's empty canvas-style): the page shows what the source makes.
    internal void DropAllBridges()
    {
        foreach (var b in bridges.ToList()) DropBridge(b.Id);
        Run("document.querySelectorAll('style[data-cz-bridge]').forEach(e => e.remove())");
    }

    internal void DropBridge(string id)
    {
        bridges.RemoveAll(b => b.Id == id);
        Run($"window.__czBridge && __czBridge.drop({J(id)}); document.querySelectorAll('style[data-cz-bridge=\"{id}\"]').forEach(e => e.remove())");
        _ = SyncEarlyBridges();
    }

    bool bridgeChecking;
    async System.Threading.Tasks.Task CheckBridges()
    {
        if (bridgeChecking || closedFlag) return;
        if (bridges.Count == 0) { bridgeTimer?.Stop(); return; }
        bridgeChecking = true;
        try
        {
            var raw = await Eval("window.__czBridge ? JSON.stringify(__czBridge.settled()) : '[]'");
            if (raw != null && JsonSerializer.Deserialize<string>(raw) is { } list)
                foreach (var id in JsonSerializer.Deserialize<List<string>>(list) ?? new())
                    // a moment more: a rebuilt stylesheet may come in two steps
                    if (bridges.Any(b => b.Id == id && DateTime.UtcNow - b.At > TimeSpan.FromSeconds(1))) DropBridge(id);
            // written a while ago and the page still doesn't give it: the source doesn't make that look
            foreach (var b in bridges.Where(b => b.Written is { } wt && DateTime.UtcNow - wt > BridgeVerify || DateTime.UtcNow - b.At > BridgeMax).ToList())
                await BridgeMissed(b);
        }
        catch { }
        finally { bridgeChecking = false; }
    }

    // every new page of the app (a hot reload loads the page again): the looks are on it before its first paint, not
    // after the canvas's own scripts come (that gap showed the old look for seconds)
    string? earlyBridgeScript;
    async System.Threading.Tasks.Task SyncEarlyBridges()
    {
        if (web.CoreWebView2 == null) return;
        try
        {
            if (earlyBridgeScript != null) { web.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(earlyBridgeScript); earlyBridgeScript = null; }
            if (bridges.Count == 0) return;
            var list = J(bridges.Select(b => new[] { b.Id, b.Css }).ToList());
            var js = "(() => { const L = " + list + "; const put = () => { for (const [id, css] of L) { if (document.querySelector('style[data-cz-bridge=\"' + id + '\"]')) continue; " +
                     "const el = document.createElement('style'); el.dataset.czBridge = id; const sh = new CSSStyleSheet(); try { sh.replaceSync(css); } catch {} " +
                     "for (const r of sh.cssRules) if (r.style) for (const p of [...r.style]) r.style.setProperty(p, r.style.getPropertyValue(p), 'important'); " +
                     "el.textContent = [...sh.cssRules].map(r => r.cssText).join(' '); document.documentElement.appendChild(el); } }; " +
                     "if (document.documentElement) put(); else new MutationObserver((_, o) => { if (document.documentElement) { o.disconnect(); put(); } }).observe(document, { childList: true }); })();";
            earlyBridgeScript = await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(js);
        }
        catch { }
    }

    // a page loaded again (its server reloaded it): the bridges not reached yet go back over it
    void BridgesOnReady()
    {
        if (bridges.Count == 0) return;
        var sb = new StringBuilder(BridgeJs);
        foreach (var b in bridges) sb.Append($";__czBridge.add({J(b.Id)}, {J(b.Css)})");
        Run(sb.ToString());
        bridgeTimer?.Start();
    }

    /// The agent's turn ended: the looks it showed are in its source now (to be seen on the page).
    void BridgesWritten(long turn)
    {
        foreach (var b in bridges.Where(b => b.Turn == turn && turn != 0)) b.Written = DateTime.UtcNow;
    }

    // the source was written and the page doesn't give the look: the agent once (what the page gives instead), then the source's
    async System.Threading.Tasks.Task BridgeMissed(BridgeLook b)
    {
        if (b.Quiet) { DropBridge(b.Id); return; }
        var facts = new List<string>();
        var raw = await Eval($"window.__czBridge ? JSON.stringify(__czBridge.facts({J(b.Id)})) : '[]'");
        try { if (raw != null && JsonSerializer.Deserialize<string>(raw) is { } fl) facts = JsonSerializer.Deserialize<List<string>>(fl) ?? new(); } catch { }
        if (facts.Count == 0 || facts.All(f => f.EndsWith("not on this page"))) { if (DateTime.UtcNow - b.At > BridgeMax) DropBridge(b.Id); return; }
        if (!b.Retried && b.Turn != 0 && mirror != null && !inFlight && ChatSend != null)
        {
            b.Retried = true; b.Written = null;
            AppSay("The page doesn't show that look from the source yet: the agent is fixing it (the canvas keeps showing it meanwhile).", 9000);
            var prompt = MirrorHead() +
                "The look you showed on the canvas is NOT what the page gives from the source you wrote (the dev server has rebuilt it):\n- " + string.Join("\n- ", facts) +
                "\nYour look: " + b.Css.Trim() + "\nFind why (a rule that doesn't reach the element: a component's scoped styles, a more specific or later rule, the wrong file or element) " +
                "and change the source so the page gives exactly that look. Reply in one short sentence.";
            MirrorTurn(prompt, "Make the look real", null, null, started: s => b.Turn = s, small: true);
            return;
        }
        DropBridge(b.Id);
        AppSay("The source doesn't give that look (" + facts[0] + "): the canvas shows what the source makes.", 12000);
    }

    /// A helper's previews as CSS (the looks: styles, hidden), for a bridge.
    internal static string PreviewCss(IEnumerable<StagePreview> previews, string? css)
    {
        var sb = new StringBuilder();
        foreach (var p in previews)
        {
            if (string.IsNullOrWhiteSpace(p.Selector)) continue;
            var decl = new List<string>();
            if (p.Style != null) decl.AddRange(p.Style.Where(kv => kv.Key.Length > 0).Select(kv => $"{kv.Key}:{kv.Value}"));
            if (p.Hide == true) decl.Add("display:none");
            if (decl.Count > 0) sb.Append(p.Selector).Append('{').Append(string.Join(";", decl)).Append("}\n");
        }
        if (!string.IsNullOrWhiteSpace(css)) sb.Append(css);
        return sb.ToString();
    }

    // ---------- a plain look asked for in the canvas's chat: made at once, no model ----------

    static readonly Dictionary<string, string> Colours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#EF4444", ["blue"] = "#2563EB", ["green"] = "#16A34A", ["yellow"] = "#EAB308", ["orange"] = "#F97316",
        ["purple"] = "#9333EA", ["violet"] = "#7C3AED", ["pink"] = "#EC4899", ["teal"] = "#0D9488", ["cyan"] = "#06B6D4",
        ["indigo"] = "#4F46E5", ["gray"] = "#6B7280", ["grey"] = "#6B7280", ["black"] = "#111827", ["white"] = "#FFFFFF",
        ["brown"] = "#92400E", ["navy"] = "#1E3A8A",
        ["rouge"] = "#EF4444", ["bleu"] = "#2563EB", ["vert"] = "#16A34A", ["jaune"] = "#EAB308", ["noir"] = "#111827",
        ["blanc"] = "#FFFFFF", ["gris"] = "#6B7280", ["rose"] = "#EC4899",
    };

    /// "make this red", "make the text blue", "background #0af", "bold": the one style it means (prop, value; "color"
    /// may be the background or the words: auto). Null when it's anything more.
    internal static (string prop, string value)? QuickLook(string text)
    {
        var t = text.Trim().TrimEnd('.', '!').Trim().ToLowerInvariant();
        if (t.Length > 48 || Regex.IsMatch(t, @"\b(and|then|also|but|et|puis)\b|[,;]")) return null;
        if (Regex.IsMatch(t, @"^(please\s+)?(make\s+(it|this|that)\s+)?(bold|gras)$")) return ("font-weight", "700");
        // the last word is the colour; every other word one of a few plain ones (anything else: more than a look)
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return null;
        var c = words[^1];
        string? value = Regex.IsMatch(c, "^#[0-9a-f]{3,8}$") ? c : Colours.TryGetValue(c, out var hex) ? hex : null;
        if (value == null) return null;
        var plain = new HashSet<string> { "please", "make", "turn", "color", "colour", "paint", "set", "change", "it", "this", "that", "the", "its",
                                          "to", "in", "text", "words", "font", "background", "bg", "border", "button", "title", "link", "heading", "label", "icon" };
        var rest = words[..^1];
        if (rest.Any(w => !plain.Contains(w))) return null;
        var prop = rest.Any(w => w is "text" or "words" or "font") ? "color"
                 : rest.Any(w => w is "background" or "bg") ? "background-color"
                 : rest.Contains("border") ? "border-color" : "auto";
        return (prop, value);
    }
}
