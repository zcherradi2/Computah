using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Reliability round 11: styling fidelity on real-world CSS. The style panel (S), its swatches and Tab (widen to the
/// rule) on pages styled the way real sites are: utility classes, component classes with modifiers, design tokens and
/// !important, inline styles, shorthands and gradients, inherited and relative units, media queries and dark mode,
/// :hover/:focus, a linked stylesheet next to <style id="cz-styles">.
/// For each: is the preview what the user set, can an agent apply the request the page's own way, is the check after
/// the turn right (no false "Not as asked", no miss), does undo put the page back exactly.
/// The stand-in agents are realistic CSS agents scripted per page (they swap utility classes, add modifier classes and
/// rules, edit the named rule, in the HTML or in the linked .css), plus round 3's literal agent to see that every
/// target in a request is found once. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasRel11Styling
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static readonly string AgentJs = (string)typeof(CanvasRel3Requests).GetField("AgentJs", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    // ---------- harness ----------

    sealed class Ag
    {
        public required CanvasMouse M;
        public string Name = "";
        /// the agent: request number, the request, the file → the new file (null: unchanged). It may write other files.
        public Func<int, string, string, string?> Do = (_, _, _) => null;
        public bool Literal;                 // the literal agent of round 3 applies it instead of Do
        public string? Css;                  // the linked stylesheet's path (when the page has one)
        public int Busy;
        public readonly List<(string summary, string prompt)> Prompts = new();
        public readonly List<string> Log = new(), Fails = new(), Hits = new();
        public void Note(string s) { lock (Log) Log.Add(s); }
        public void Expect(bool ok, string what) { Note((ok ? "   ok: " : "   BUG: ") + what); if (!ok) Fails.Add(what); }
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
                    var src = File.ReadAllText(a.M.Path);
                    // the literal agent always reads it (how it finds the parts); its edit is used only when Literal
                    var raw = await a.M.Js($"({AgentJs})({JsonSerializer.Serialize(src)}, {JsonSerializer.Serialize(ctx)}, 'literal')");
                    using var jd = JsonDocument.Parse(raw);
                    foreach (var h in jd.RootElement.GetProperty("hits").EnumerateArray()) lock (a.Hits) a.Hits.Add($"#{n} {h.GetString()}");
                    foreach (var l in jd.RootElement.GetProperty("log").EnumerateArray()) a.Note($"  [literal #{n}] {l.GetString()}");
                    var now = a.Literal ? jd.RootElement.GetProperty("src").GetString()! : a.Do(n, ctx, src) ?? src;
                    if (now != src) File.WriteAllText(a.M.Path, now);
                    a.Note($"  [agent #{n}] {(now != src ? "edited the file" : "left the file as it was")}");
                    await Task.Delay(250);
                    reply("Done.");
                }
                catch (Exception ex) { a.Note("AGENT ERROR " + ex); reply("Couldn't do it."); }
                finally { Interlocked.Decrement(ref a.Busy); }
            }
        };
    }

    static Ag Scenario(string name, string html, Func<Ag, Task> act, string? css = null, int w = 1000, int h = 760)
    {
        ((System.Collections.IDictionary)typeof(CanvasWindow).GetField("HintsSeen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();
        Ag? a = null; string? cssPath = null;
        CanvasMouse.Run(html, async m =>
        {
            a = new Ag { M = m, Name = name, Css = cssPath };
            var aa = a;
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { aa.Fails.Add("UI ERROR: " + e.Exception.Message); aa.Note("UI ERROR " + e.Exception); e.Handled = true; };
            Wire(a);
            await m.Js(WatchJs);
            try { await act(a); }
            catch (Exception ex) { a.Fails.Add("TEST ERROR " + ex.Message); a.Note("TEST ERROR " + ex); }
            for (int i = 0; i < 40 && Volatile.Read(ref a.Busy) > 0; i++) await Task.Delay(150);
            return "";
        }, w, h, before: css == null ? null : path =>
        {
            // a stylesheet beside the page (named after it, so the harness cleans it up)
            cssPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".site.css");
            File.WriteAllText(cssPath, css);
            File.WriteAllText(path, File.ReadAllText(path).Replace("__CSS__", Path.GetFileName(cssPath)));
        });
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", a!.Log) + "\n\n----- FAILS -----\n" + string.Join("\n", a.Fails) +
            "\n\n----- how the literal agent found things -----\n" + string.Join("\n", a.Hits));
        return a;
    }

    static void Done(Ag a) => Assert.True(a.Fails.Count == 0, a.Name + ":\n" + string.Join("\n", a.Fails));

    // every status line and chip, in order
    const string WatchJs = "(() => { if (window.__r11) return 'had'; const W = window.__r11 = { said: [] }; let cur = {};" +
        "const look = () => { for (const id of ['__cz_status', '__cz_again', '__cz_spotchip', '__cz_hint']) { const n = document.getElementById(id); const t = n && n.isConnected ? n.textContent : null; if (cur[id] !== t) { cur[id] = t; if (t) W.said.push(id.slice(5) + ': ' + t); } } };" +
        "new MutationObserver(look).observe(document.documentElement, { childList: true, subtree: true, characterData: true }); return 'ok'; })()";
    static async Task Clear(Ag a) { await a.M.Js(WatchJs); await a.M.Js("(window.__r11.said = [], 'ok')"); }
    static async Task<List<string>> Said(Ag a) => JsonSerializer.Deserialize<List<string>>(await a.M.Js("JSON.stringify(window.__r11 ? window.__r11.said : [])")) ?? new();
    static bool Miss(List<string> said) => said.Any(s => s.StartsWith("again:") || s.Contains("Not as asked") || s.Contains("not as asked"));
    static Task<string> Pending(Ag a) => a.M.Js("[...document.querySelectorAll('[data-cz-pending]')].map(n => (n.getAttribute('data-t') || n.tagName) + '*' + n.dataset.czPending).join(',') || 'none'");
    static Task<string> Css(Ag a, string sel, string prop) => a.M.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? getComputedStyle(n).getPropertyValue({JsonSerializer.Serialize(prop)}) : 'gone'; }})()");
    static Task<string> StyleAttr(Ag a, string sel) => a.M.Js($"(() => {{ const n = document.querySelector({JsonSerializer.Serialize(sel)}); return n ? String(n.getAttribute('style')) : 'gone'; }})()");

    static async Task Idle(Ag a, int extra = 1500)
    {
        await Task.Delay(1900);
        for (int i = 0; i < 120; i++)
        {
            if (Volatile.Read(ref a.Busy) == 0 && await a.M.Js("document.querySelectorAll('[data-cz-pending]').length") == "0") break;
            await Task.Delay(150);
        }
        await Task.Delay(extra);
    }

    /// the numbered lines of a request
    static List<string> Lines(string prompt) => Regex.Matches(prompt, @"(?ms)^(\d+)\. (.*?)(?=^\d+\. |^Then reply)").Select(m => m.Groups[2].Value.TrimEnd()).ToList();
    static string Req(Ag a, int k) => a.Prompts.Count > k ? string.Join(" | ", Lines(a.Prompts[k].prompt)) : "(no request)";

    // ---------- the hand ----------

    static async Task Pick(CanvasMouse m, string sel) { var b = await m.Box(sel); await m.Click(b.x + 10, b.y + b.h / 2); await Task.Delay(150); }
    static async Task PickBox(CanvasMouse m, string sel) { var b = await m.Box(sel); await m.Click(b.x + b.w - 6, b.y + 4); await Task.Delay(150); }
    static Task Esc(CanvasMouse m) => m.Key("Escape", vk: 27);
    static async Task Undo(CanvasMouse m) { await m.Key("z", "ctrl", "KeyZ", 90); await Task.Delay(300); }
    static async Task Tab(CanvasMouse m) { await m.Key("Tab", code: "Tab", vk: 9); await Task.Delay(200); }
    static Task<string> PanelTitle(CanvasMouse m) => m.Js("(() => { const p = document.getElementById('__cz_insp'); return p && p.isConnected ? p.shadowRoot.querySelector('.t').textContent : 'closed'; })()");
    static async Task OpenPanel(CanvasMouse m) { if (await m.Js("!!document.getElementById('__cz_insp')") != "true") { await m.Key("s", code: "KeyS", vk: 83); await Task.Delay(250); } }
    static async Task<(double x, double y)> FieldAt(CanvasMouse m, string prop)
    {
        var raw = await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); const r = i.getBoundingClientRect(); return r.left + r.width / 2 + ',' + (r.top + r.height / 2); }})()");
        var p = raw.Split(',').Select(double.Parse).ToArray(); return (p[0], p[1]);
    }
    /// a field of the panel set like a hand does: the pointer goes to the panel (hand = true; else it stays where it was,
    /// as for a keyboard user), a text field is typed in and Enter; a colour is picked (its picker's value)
    static async Task Field(CanvasMouse m, string prop, string value, bool hand = true)
    {
        await OpenPanel(m);
        var kind = await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); return i.tagName === 'SELECT' ? 'select' : i.type; }})()");
        var at = await FieldAt(m, prop);
        if (kind == "text")
        {
            if (hand) await m.Click(at.x, at.y); else await m.Js($"(document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]').focus(), 'ok')");
            await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.focus(); i.select(); return 'ok'; }})()");
            await m.Type(value); await m.Key("Enter", vk: 13);
        }
        else
        {
            if (hand) await m.Move(at.x, at.y);
            await m.Js($"(() => {{ const i = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]'); i.value = {JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('input')); i.dispatchEvent(new Event('change')); return 'ok'; }})()");
        }
        await Task.Delay(200);
    }
    /// the swatches under a colour field: their titles (what they set) and what they show
    static Task<string> Swatches(CanvasMouse m, string prop) => m.Js($"(() => {{ const r = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]').closest('.r').nextElementSibling; return r && r.querySelector('.sw') ? [...r.querySelectorAll('.sw i')].map(i => i.title + '=' + i.style.background).join(' ; ') : 'none'; }})()");
    static async Task ClickSwatch(CanvasMouse m, string prop, string title)
    {
        var raw = await m.Js($"(() => {{ const r = document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=\"{prop}\"]').closest('.r').nextElementSibling; const i = r && [...r.querySelectorAll('.sw i')].find(i => i.title === {JsonSerializer.Serialize(title)}); if (!i) return ''; const b = i.getBoundingClientRect(); return (b.left + b.width / 2) + ',' + (b.top + b.height / 2); }})()");
        Assert.False(string.IsNullOrEmpty(raw), "no swatch " + title);
        var p = raw.Split(',').Select(double.Parse).ToArray();
        await m.Click(p[0], p[1]); await Task.Delay(200);
    }
    static Task Emulate(CanvasMouse m, string scheme) => m.W.Core!.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", JsonSerializer.Serialize(new { features = new[] { new { name = "prefers-color-scheme", value = scheme } } }));

    /// a class added to the element with this data-t in the file
    static string AddClass(string src, string t, string cls) => Regex.Replace(src, "(<[a-z0-9]+\\b[^>]*?class=\")([^\"]*)(\"[^>]*data-t=\"" + t + "\")", m => m.Groups[1].Value + m.Groups[2].Value + " " + cls + m.Groups[3].Value, RegexOptions.None);
    static string Rule(string src, string css) => src.Replace("</style>", css + "\n</style>");

    // =====================================================================================================================
    // A. Tailwind-like utility classes: the colour, padding, size and radius come from utilities
    // =====================================================================================================================

    const string UtilPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Util</title><style id="cz-styles">
*,::before,::after{box-sizing:border-box;border:0 solid #e5e7eb;margin:0;padding:0}
body{font-family:Segoe UI,sans-serif;background:#f8fafc;color:#0f172a;line-height:1.5}
.bg-blue-600{--tw-bg-opacity:1;background-color:rgb(37 99 235 / var(--tw-bg-opacity))}
.bg-red-600{--tw-bg-opacity:1;background-color:rgb(220 38 38 / var(--tw-bg-opacity))}
.hover\:bg-blue-700:hover{--tw-bg-opacity:1;background-color:rgb(29 78 216 / var(--tw-bg-opacity))}
.text-white{--tw-text-opacity:1;color:rgb(255 255 255 / var(--tw-text-opacity))}
.p-4{padding:1rem}.px-4{padding-left:1rem;padding-right:1rem}.py-2{padding-top:.5rem;padding-bottom:.5rem}
.px-8{padding-left:2rem;padding-right:2rem}.py-4{padding-top:1rem;padding-bottom:1rem}
.rounded{border-radius:.25rem}.rounded-lg{border-radius:.5rem}.text-xl{font-size:1.25rem;line-height:1.75rem}
.flex{display:flex}.gap-4{gap:1rem}.m-6{margin:1.5rem}.font-semibold{font-weight:600}.text-2xl{font-size:1.5rem}
</style></head><body>
<header class="bg-blue-600 text-white p-4" data-t="hdr"><h1 class="text-2xl font-semibold" data-t="h1">Acme</h1></header>
<div class="flex gap-4 m-6" data-t="row">
<button class="bg-blue-600 hover:bg-blue-700 text-white px-4 py-2 rounded" data-t="b1">Save changes</button>
<button class="bg-blue-600 hover:bg-blue-700 text-white px-4 py-2 rounded" data-t="b2">Share</button>
<button class="bg-blue-600 hover:bg-blue-700 text-white px-4 py-2 rounded" data-t="b3">Export</button>
</div></body></html>
""";

    [Fact]
    public void A_utility_classes()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("A-utility", UtilPage, async a =>
        {
            var m = a.M; int k;
            // the agent swaps utilities, the way one styles a Tailwind page
            a.Do = (n, p, src) =>
                p.Contains("to #dc2626") ? src.Replace("bg-blue-600 hover:bg-blue-700 text-white px-4 py-2 rounded\" data-t=\"b1\"", "bg-red-600 text-white px-4 py-2 rounded\" data-t=\"b1\"")
                : p.Contains("to 16px 32px") ? src.Replace("px-4 py-2 rounded\" data-t=\"b2\"", "px-8 py-4 rounded\" data-t=\"b2\"")
                : p.Contains("to 1.25rem") ? src.Replace("rounded\" data-t=\"b3\"", "rounded text-xl\" data-t=\"b3\"")
                : p.Contains("in the rule `.rounded`") ? src.Replace("py-2 rounded\" data-t", "py-2 rounded-lg\" data-t").Replace("py-4 rounded\" data-t", "py-4 rounded-lg\" data-t").Replace("rounded text-xl\"", "rounded-lg text-xl\"")
                : null;

            // 1. fill of one button (from bg-blue-600, shared with 2 buttons and the header)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=b1]"); a.Note("selected: " + await PanelTitle(m));
            await Field(m, "background-color", "#dc2626");
            var prev = await Css(a, "[data-t=b1]", "background-color"); var other = await Css(a, "[data-t=b2]", "background-color");
            await m.Shot("A-1-preview");
            a.Expect(prev == "rgb(220, 38, 38)" && other == "rgb(37, 99, 235)", $"1 fill: the preview is the colour set, on that button only ({prev}; b2 {other})");
            await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            a.Expect(req.Contains("`.bg-blue-600`") && req.Contains("Only this one"), "1 fill: the request names the utility .bg-blue-600 and says only this one: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=b1]", "background-color") == "rgb(220, 38, 38)", "1 fill: a utility swapped (bg-red-600) is Done, no false Not as asked");

            // 2. padding (px-4 py-2 give it, no single rule)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=b2]"); await Field(m, "padding", "16px 32px");
            prev = await Css(a, "[data-t=b2]", "padding");
            a.Expect(prev == "16px 32px", "2 padding: the preview is what was typed: " + prev);
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("2 request: " + req);
            said = await Said(a); a.Note("2 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=b2]", "padding") == "16px 32px", "2 padding: utilities swapped (px-8 py-4): Done");
            // the button's padding comes from px-4 / py-2 (longhands), not from the reset `*, ::before, ::after { padding:0 }`
            a.Expect(!req.Contains("`*, ::before, ::after`") && !said.Any(s => s.Contains("sharing *")), "2 padding: the request and the Tab hint don't name the universal reset (padding:0 on every element) as the button's rule: " + req + " / " + string.Join(" / ", said.Where(s => s.StartsWith("hint"))));

            // 2b. Tab after that padding change: what does the preview widen to?
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=b1]"); await Field(m, "padding", "12px 24px"); await Esc(m); await m.Move(900, 700); await Tab(m);
            var padded = await m.Js("[...document.querySelectorAll('body *')].filter(n => !n.closest('[id^=__cz_]') && getComputedStyle(n).paddingTop === '12px').map(n => n.dataset.t || n.tagName).join(',')");
            await m.Shot("A-2b-tab-reset");
            a.Note("2b Tab preview: padding 12px on " + padded);
            await Idle(a);
            req = Req(a, k); a.Note("2b request: " + req);
            a.Expect(!req.Contains("`*, ::before, ::after`"), "2b Tab: widening a button's padding doesn't ask to change the universal reset rule for every element on the page: " + req + " (preview padded: " + padded + ")");
            // put the page back for the next steps (the agent did nothing for this one)
            await Clear(a);

            // 3. font size in rem
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=b3]"); await Field(m, "font-size", "1.25rem");
            prev = await Css(a, "[data-t=b3]", "font-size");
            a.Expect(prev == "20px", "3 rem: the preview is 1.25rem = 20px: " + prev);
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("3 request: " + req);
            said = await Said(a); a.Note("3 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=b3]", "font-size") == "20px", "3 rem: text-xl added: Done");

            // 4. radius, Tab: all three buttons (.rounded)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=b3]"); await Field(m, "border-radius", "8px"); await Esc(m); await Tab(m);
            var radii = await m.Js("[...document.querySelectorAll('button')].map(b => getComputedStyle(b).borderTopLeftRadius).join(',')");
            await m.Shot("A-4-tab");
            a.Expect(radii == "8px,8px,8px", "4 Tab: all three buttons show 8px: " + radii);
            await Idle(a);
            req = Req(a, k); a.Note("4 request: " + req);
            a.Expect(req.Contains("`.rounded`") && req.Contains("all 3"), "4 Tab: the request is for the rule .rounded, all 3: " + req);
            said = await Said(a); a.Note("4 said: " + string.Join(" / ", said));
            radii = await m.Js("[...document.querySelectorAll('button')].map(b => getComputedStyle(b).borderTopLeftRadius).join(',')");
            a.Expect(!Miss(said) && radii == "8px,8px,8px", "4 Tab: rounded → rounded-lg on all three: Done (" + radii + ")");
            await m.Shot("A-4-after");
        });
        Done(a);
    }

    // =====================================================================================================================
    // B. Bootstrap-like component classes with modifiers and :hover / :focus states
    // =====================================================================================================================

    const string BootPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Boot</title><style id="cz-styles">
body{font:16px/1.5 Segoe UI,sans-serif;margin:0;padding:24px;background:#fff;color:#212529}
.btn{display:inline-block;padding:.375rem .75rem;font-size:1rem;border:1px solid transparent;border-radius:.375rem;background-color:transparent;color:#212529;cursor:pointer}
.btn-primary{color:#fff;background-color:#0d6efd;border-color:#0d6efd}
.btn-primary:hover{background-color:#0b5ed7;border-color:#0a58ca}
.btn-lg{padding:.5rem 1rem;font-size:1.25rem;border-radius:.5rem}
.btn-outline-secondary{color:#6c757d;border-color:#6c757d}
.btn-outline-secondary:hover{color:#fff;background-color:#6c757d}
.toolbar{display:flex;gap:12px;align-items:center;margin-bottom:24px}
.form-control{display:block;width:300px;padding:.375rem .75rem;border:1px solid #dee2e6;border-radius:.375rem;font-size:1rem}
.form-control:focus{border-color:#86b7fe;outline:0;box-shadow:0 0 0 .25rem rgba(13,110,253,.25)}
</style></head><body>
<div class="toolbar" data-t="bar">
<button class="btn btn-primary" data-t="p1">Save</button>
<button class="btn btn-primary btn-lg" data-t="p2">Publish now</button>
<button class="btn btn-outline-secondary" data-t="s1">Cancel</button>
</div>
<input class="form-control" data-t="i1" placeholder="Your email">
</body></html>
""";

    [Fact]
    public void B_component_classes_and_states()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("B-bootstrap", BootPage, async a =>
        {
            var m = a.M; int k;
            a.Do = (n, p, src) =>
            {
                // a modifier class of its own for one; the named rule for all (as the request says)
                if (p.Contains("background-color to #198754") && !p.Contains("in the rule"))
                    return Rule(AddClass(src, "p1", "btn-go"), ".btn-primary.btn-go{background-color:#198754;border-color:#198754}");
                var r = Regex.Match(p, @"Set ([a-z-]+) to (.+?) in the rule `([^`]+)`");
                if (r.Success)
                {
                    var sel = Regex.Escape(r.Groups[3].Value); var prop = r.Groups[1].Value; var v = r.Groups[2].Value;
                    return Regex.Replace(src, "(\n" + sel + @"\{[^}]*?)(?<![\w-])" + Regex.Escape(prop) + @":[^;}]*", "$1" + prop + ":" + v);
                }
                var o = Regex.Match(p, @"Set ([a-z-]+) to (.+?) on <input");
                if (o.Success) return src.Replace("data-t=\"i1\"", $"data-t=\"i1\" style=\"{o.Groups[1].Value}:{o.Groups[2].Value}\"");
                return null;
            };

            // 1. a keyboard user: click the button (the pointer stays on it, :hover applies), S, set Fill
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=p1]");
            var hov = await m.Js("document.querySelector('[data-t=p1]').matches(':hover')");
            a.Note("1 pointer on p1, :hover = " + hov + ", fill now " + await Css(a, "[data-t=p1]", "background-color"));
            await Field(m, "background-color", "#198754", hand: false);
            await m.Shot("B-1-preview");
            await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            a.Expect(req.Contains("`.btn-primary`") && !req.Contains(":hover`"), "1 hover: the rule named is .btn-primary (what the button looks like at rest), not its :hover rule: " + req);
            a.Expect(req.Contains("it was rgb(13, 110, 253)"), "1 hover: 'it was' is the button's colour at rest, not its hover colour: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said), "1 hover: modifier class (.btn-primary.btn-go) is Done");
            await m.Move(900, 700); await Task.Delay(200);
            a.Expect(await Css(a, "[data-t=p1]", "background-color") == "rgb(25, 135, 84)", "1: green at rest after the turn: " + await Css(a, "[data-t=p1]", "background-color"));

            // 2. border shorthand widened with Tab: .btn has border:1px solid transparent, the modifiers set border-color
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=s1]"); await Field(m, "border", "2px solid #111827"); await Esc(m);
            await m.Move(900, 700); await Tab(m);
            var pv = await m.Js("['p1','p2','s1'].map(t => getComputedStyle(document.querySelector('[data-t='+t+']')).borderTopColor + ' ' + getComputedStyle(document.querySelector('[data-t='+t+']')).borderTopWidth).join(' | ')");
            a.Note("2 preview borders: " + pv);
            await m.Shot("B-2-tab-preview");
            await Idle(a);
            req = Req(a, k); a.Note("2 request: " + req);
            said = await Said(a); a.Note("2 said: " + string.Join(" / ", said));
            var got = await m.Js("['p1','p2','s1'].map(t => getComputedStyle(document.querySelector('[data-t='+t+']')).borderTopColor + ' ' + getComputedStyle(document.querySelector('[data-t='+t+']')).borderTopWidth).join(' | ')");
            a.Note("2 after: " + got);
            await m.Shot("B-2-after");
            a.Expect(got == pv || Miss(said), $"2 Tab border: what the agent did as asked (`.btn` border) looks like the preview, or the check says it doesn't (preview {pv}; now {got}; said {string.Join(" / ", said)})");

            // 3. the input: clicked (focused?) and its border set: the rule is .form-control, not :focus
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=i1]");
            a.Note("3 input focused = " + await m.Js("document.activeElement && document.activeElement.dataset ? String(document.activeElement.dataset.t) : 'none'") + ", :focus = " + await m.Js("document.querySelector('[data-t=i1]').matches(':focus')"));
            await Field(m, "border", "2px solid #dc2626"); await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("3 request: " + req);
            a.Expect(!req.Contains(":focus"), "3 focus: the request doesn't name the :focus rule: " + req);
            said = await Said(a); a.Note("3 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said), "3: Done");
        });
        Done(a);
    }

    // =====================================================================================================================
    // C. design tokens (CSS variables, swatches), !important, an inline style already there
    // =====================================================================================================================

    const string TokenPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Tokens</title><style id="cz-styles">
:root{--brand:#2563eb;--accent:#f59e0b;--surface:#ffffff;--ink:#0f172a;--muted:#64748b;--radius:10px;--primary:var(--brand);--ok:oklch(62% .17 150)}
body{font:15px Segoe UI,sans-serif;margin:0;padding:24px;background:#f1f5f9;color:var(--ink)}
.cards{display:grid;grid-template-columns:repeat(3,1fr);gap:16px}
.card{background:var(--surface);border-radius:var(--radius);padding:16px;color:var(--ink)}
.card h3{margin:0 0 6px;font-size:17px}
.card p{margin:0;color:var(--muted)}
.badge{display:block;width:max-content;margin-top:8px;padding:2px 10px;border-radius:999px;background:#16a34a !important;color:#fff;font-size:12px}
.pill{display:inline-block;padding:2px 8px;border-radius:999px;background:#e0e7ff;color:#3730a3;font-size:12px}
.note{background:#e0f2fe;padding:12px;margin-top:16px;border-radius:8px}
</style></head><body>
<div class="cards" data-t="cards">
<div class="card" data-t="c1"><h3>Starter</h3><p>For one person.</p><div class="badge" data-t="bd">Popular</div></div>
<div class="card" data-t="c2"><h3>Team</h3><p>For five people. <span class="pill" data-t="pl">New</span></p></div>
<div class="card" data-t="c3"><h3>Company</h3><p>For everyone.</p></div>
</div>
<div class="note" style="background:#fef3c7" data-t="n1">Prices exclude VAT.</div>
<div class="note" data-t="n2">Cancel anytime.</div>
</body></html>
""";

    [Fact]
    public void C_tokens_important_inline()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("C-tokens", TokenPage, async a =>
        {
            var m = a.M; int k;
            a.Do = (n, p, src) =>
            {
                // a plausible slip: a modifier class whose rule loses to .card (written before it, same specificity)
                if (p.Contains("to var(--accent)")) return AddClass(src, "c1", "accent").Replace(".card{", ".accent{background:var(--accent)}\n.card{");
                if (p.Contains("to #fde68a")) return AddClass(src, "c2", "warm").Replace(".card{", ".warm{background:#fde68a}\n.card{");
                // the badge: its own rule edited, the page's way
                if (p.Contains("to #7c3aed")) return src.Replace("background:#16a34a !important", "background:#7c3aed !important");
                // the note: a modifier class, as the request asks for "only this one"
                if (p.Contains("to #dcfce7")) return Rule(AddClass(src, "n1", "note-ok"), ".note.note-ok{background:#dcfce7}");
                return null;
            };

            // 0. undo in the pause puts an inline style back exactly
            await Clear(a); k = a.Prompts.Count;
            var n1Before = await StyleAttr(a, "[data-t=n1]");
            await Pick(m, "[data-t=n1]"); await Field(m, "background-color", "#fee2e2"); await Field(m, "border-radius", "2px"); await Esc(m);
            await Undo(m); await Undo(m);
            await Task.Delay(2200);
            var n1After = await StyleAttr(a, "[data-t=n1]");
            a.Expect(n1After == n1Before && a.Prompts.Count == k, $"0 undo: the inline style is back exactly ({n1Before} → {n1After}), nothing sent ({a.Prompts.Count - k})");

            // 1. a swatch (a token) on the first card; the agent's rule loses to .card
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=c1]"); a.Note("1 selected: " + await PanelTitle(m));
            await OpenPanel(m);
            var sws = await Swatches(m, "background-color"); a.Note("1 swatches: " + sws);
            a.Note("   tokens in the page: --brand --accent --surface --ink --muted (hex), --primary (alias of --brand), --ok (oklch): the alias and oklch ones are " + (sws.Contains("--primary") || sws.Contains("--ok") ? "offered" : "not offered"));
            await ClickSwatch(m, "background-color", "var(--accent)");
            var prev = await Css(a, "[data-t=c1]", "background-color");
            await m.Shot("C-1-swatch-preview");
            a.Expect(prev == "rgb(245, 158, 11)", "1 swatch: the preview is the token's colour: " + prev);
            await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            a.Expect(req.Contains("`.card`") && said.Any(s => s.Contains("Tab")), "1 token rule: the fill comes from .card { background: var(--surface) } shared by 3 cards: the request says only this one, and Tab is offered: " + req);
            var now = await Css(a, "[data-t=c1]", "background-color"); a.Note("1 after: " + now);
            await m.Shot("C-1-after");
            a.Expect(now == "rgb(245, 158, 11)" || Miss(said), $"1 token: the card is still white ({now}) and the verdict says so (said: {string.Join(" / ", said)})");

            // 2. the same slip with a plain colour: the control
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=c2]"); await Field(m, "background-color", "#fde68a"); await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("2 request: " + req);
            said = await Said(a); a.Note("2 said: " + string.Join(" / ", said));
            now = await Css(a, "[data-t=c2]", "background-color");
            a.Expect(now == "rgb(253, 230, 138)" || Miss(said), $"2 hex (control): still white ({now}) and said: {string.Join(" / ", said)}");

            // 2b. an inline-block pill (a tag, a chip) clicked: is the pill selected?
            await Esc(m); await Pick(m, "[data-t=pl]"); await OpenPanel(m);
            var pt = await PanelTitle(m); a.Note("2b clicked the pill, panel: " + pt);
            a.Expect(pt.StartsWith("span"), "2b pill: a click on an inline-block pill selects the pill (to style it), not its paragraph or card: " + pt);
            await Esc(m); await Esc(m);

            // 3. !important on the badge's colour
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=bd]"); a.Note("3 selected: " + await PanelTitle(m));
            await Field(m, "background-color", "#7c3aed");
            prev = await Css(a, "[data-t=bd]", "background-color");
            await m.Shot("C-3-important-preview");
            a.Expect(prev == "rgb(124, 58, 237)", "3 !important: the preview shows the colour set (violet), not the rule's !important green: " + prev);
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("3 request: " + req);
            a.Expect(req.Contains("!important") || req.Contains("`.badge`"), "3 !important: the request says where the colour is set (.badge, !important) so an inline style or a class isn't tried in vain: " + req);
            said = await Said(a); a.Note("3 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=bd]", "background-color") == "rgb(124, 58, 237)", "3: the rule edited: Done, violet");

            // 4. an element whose fill is in its style attribute, sharing .note: "only this one: a modifier class"
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=n1]"); await Field(m, "background-color", "#dcfce7");
            prev = await Css(a, "[data-t=n1]", "background-color");
            a.Expect(prev == "rgb(220, 252, 231)", "4 inline: preview " + prev);
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("4 request: " + req);
            a.Expect(Regex.IsMatch(req, "style attribute|style=|inline"), "4 inline: the request says its fill is set in its own style attribute (a modifier class can't beat it): " + req);
            said = await Said(a); a.Note("4 said: " + string.Join(" / ", said));
            now = await Css(a, "[data-t=n1]", "background-color"); a.Note("4 after: " + now);
            await m.Shot("C-4-after");
        });
        Done(a);
    }

    // =====================================================================================================================
    // D. shorthands and gradients, inherited properties, em and % units
    // =====================================================================================================================

    const string ShortPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Short</title><style id="cz-styles">
body{font:16px Segoe UI,sans-serif;margin:0;padding:24px;background:#fff;color:#111}
.hero{background:linear-gradient(135deg,#6366f1,#ec4899);color:#fff;padding:32px;border-radius:12px}
.hero h1{margin:0;font-size:28px}
.panel{font-size:20px;color:#334155;margin-top:20px;padding:16px;border:1px solid #cbd5e1}
.panel p{font-size:.8em;margin:8px 0}
.wrap{width:600px;margin-top:20px;background:#f1f5f9}
.col{width:400px;height:40px;background:#94a3b8}
</style></head><body>
<section class="hero" data-t="hero"><h1>Launch week</h1></section>
<div class="panel" data-t="panel"><p data-t="pp1">First paragraph of the panel.</p><p data-t="pp2">Second one.</p></div>
<div class="wrap" data-t="wrap"><div class="col" data-t="col"></div></div>
</body></html>
""";

    [Fact]
    public void D_shorthands_inherited_units()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("D-shorthand", ShortPage, async a =>
        {
            var m = a.M; int k;
            a.Literal = true;   // inline styles, as written in the request

            // 1. Fill on a gradient hero
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=hero]"); a.Note("1 selected: " + await PanelTitle(m));
            await OpenPanel(m);
            a.Note("1 the Fill field shows " + await m.Js("document.getElementById('__cz_insp').shadowRoot.querySelector('[data-prop=background-color]').value") + " for the gradient");
            await Field(m, "background-color", "#111827");
            var img = await Css(a, "[data-t=hero]", "background-image");
            await m.Shot("D-1-gradient-preview");
            a.Expect(img == "none", "1 gradient: after Fill #111827 the hero looks dark (the gradient on top would hide the fill): background-image " + img);
            await Esc(m); await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            img = await Css(a, "[data-t=hero]", "background-image");
            await m.Shot("D-1-after");
            a.Expect(img == "none" || Miss(said), $"1 gradient: after the turn the hero still shows its gradient ({img}) and the verdict is {string.Join(" / ", said)}");

            // 2. font-size 1em on a paragraph whose parent is 20px (it is .8em = 16px now): the preview shows 20px
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=pp1]"); await Field(m, "font-size", "1em");
            var fs = await Css(a, "[data-t=pp1]", "font-size");
            await m.Shot("D-2-em-preview");
            a.Note("2 preview font-size " + fs + ", pending " + await Pending(a));
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("2 request: " + req);
            a.Expect(fs != "20px" || a.Prompts.Count > k, $"2 em: the preview shows 1em = 20px ({fs}) and a request goes ({a.Prompts.Count - k} sent)");
            fs = await Css(a, "[data-t=pp1]", "font-size");
            a.Note("2 after the turn: " + fs + ", said " + string.Join(" / ", await Said(a)));
            a.Expect(fs == "20px" || Miss(await Said(a)), "2 em: what the user saw (20px) is what the page has after, or a verdict says not: " + fs);

            // 3. width 50% of a 600px column (300px)
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=col]"); await Field(m, "width", "50%");
            var w = await Css(a, "[data-t=col]", "width");
            a.Expect(w == "300px", "3 %: preview 50% of its 600px parent: " + w);
            await Esc(m); await Idle(a);
            req = Req(a, k); a.Note("3 request: " + req);
            said = await Said(a); a.Note("3 said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=col]", "width") == "300px", "3 %: Done, 300px");

            // 4. width back to its 400px: typed as 66.6667% is the same... and 400px of a body-wide probe: 40% of 1000 = 400?
            // the value the user sets equals the old one only relative to the body: e.g. a % of the body that happens to be 400px
            var bodyW = double.Parse(await m.Js("String(document.body.clientWidth - 48)"), System.Globalization.CultureInfo.InvariantCulture);
            a.Note("4 body content width " + bodyW);

            // 5. inherited: the panel's text colour (its paragraphs inherit it)
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=panel]"); await Field(m, "color", "#dc2626");
            var pc = await Css(a, "[data-t=pp2]", "color");
            a.Expect(pc == "rgb(220, 38, 38)", "5 inherited: the paragraphs show the panel's new colour: " + pc);
            await Esc(m); await Idle(a);
            said = await Said(a); a.Note("5 request: " + Req(a, k) + "\n   said: " + string.Join(" / ", said));
            a.Expect(!Miss(said) && await Css(a, "[data-t=pp2]", "color") == "rgb(220, 38, 38)", "5 inherited: Done");
        });
        Done(a);
    }

    // =====================================================================================================================
    // E. media queries (by width, prefers-color-scheme) and tokens redefined for dark mode
    // =====================================================================================================================

    const string MediaPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Media</title><style id="cz-styles">
:root{--bg:#ffffff;--card:#f8fafc;--line:#e2e8f0}
@media (prefers-color-scheme: dark){:root{--bg:#0b1120;--card:#1e293b;--line:#334155}}
body{font:16px Segoe UI,sans-serif;margin:0;padding:24px;background:var(--bg)}
.title{font-size:40px;margin:0 0 12px}
@media (max-width:600px){.page .title{font-size:24px}}
.tile{background:#e2e8f0;padding:16px;margin:8px 0;border-radius:8px}
@media (prefers-color-scheme: dark){.page .tile{background:#334155;color:#fff}}
</style></head><body>
<div class="page" data-t="page">
<h2 class="title" data-t="t1">Plans</h2>
<h2 class="title" data-t="t2">Questions</h2>
<div class="tile" data-t="x1">Monthly</div>
<div class="tile" data-t="x2">Yearly</div>
</div>
</body></html>
""";

    [Fact]
    public void E_media_queries_and_dark_mode()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("E-media", MediaPage, async a =>
        {
            var m = a.M; int k;
            // the agent edits the rule the request names (the first one written with that selector)
            a.Do = (n, p, src) =>
            {
                var r = Regex.Match(p, @"Set ([a-z-]+) to (.+?) in the rule `([^`]+)`");
                if (r.Success)
                {
                    var sel = Regex.Escape(r.Groups[3].Value); var prop = r.Groups[1].Value; var v = r.Groups[2].Value;
                    var re = new Regex("((?:^|[{}\n])" + sel + @"\{[^}]*?)(?<![\w-])" + Regex.Escape(prop) + @":[^;}]*");
                    return re.Replace(src, "$1" + prop + ":" + v, 1);
                }
                return null;
            };
            await Emulate(m, "light"); await Task.Delay(300);

            // 1. a title (rule .title applies; .page .title applies only under 600px)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=t1]"); await Field(m, "font-size", "48px"); await Esc(m); await m.Move(900, 700); await Tab(m);
            var both = await m.Js("[...document.querySelectorAll('.title')].map(t => getComputedStyle(t).fontSize).join(',')");
            a.Expect(both == "48px,48px", "1 Tab: both titles show 48px: " + both);
            await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            a.Expect(req.Contains("in the rule `.title`"), "1 media: Tab widens to the rule that gives the size at this width, .title (not the max-width:600px .page .title): " + req);
            both = await m.Js("[...document.querySelectorAll('.title')].map(t => getComputedStyle(t).fontSize).join(',')");
            a.Note("1 after: " + both);
            await m.Shot("E-1-after");

            // 2. a tile in light mode: its fill is .tile's (the dark rule .page .tile doesn't apply)
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=x1]"); await Field(m, "background-color", "#fde68a"); await Esc(m); await m.Move(900, 700); await Tab(m);
            await Idle(a);
            req = Req(a, k); a.Note("2 request: " + req);
            said = await Said(a); a.Note("2 said: " + string.Join(" / ", said));
            a.Expect(req.Contains("in the rule `.tile`"), "2 light: the rule named is .tile, not the dark-mode .page .tile: " + req);
            var tiles = await m.Js("[...document.querySelectorAll('.tile')].map(t => getComputedStyle(t).backgroundColor).join(',')");
            a.Note("2 after: " + tiles);
            a.Expect(tiles == "rgb(253, 230, 138),rgb(253, 230, 138)" || Miss(said), "2 light: the tiles are yellow or the check says not: " + tiles);
            await m.Shot("E-2-after");

            // 3. dark mode: the swatches of the tokens redefined for dark show the light value?
            await Emulate(m, "dark"); await Task.Delay(400);
            await Clear(a); k = a.Prompts.Count;
            await Pick(m, "[data-t=x2]"); await OpenPanel(m);
            var sws = await Swatches(m, "background-color"); a.Note("3 dark swatches: " + sws);
            var bg = await m.Js("getComputedStyle(document.body).backgroundColor");
            a.Note("3 body in dark: " + bg);
            await m.Shot("E-3-dark-panel");
            a.Expect(!sws.Contains("var(--bg)=rgb(255, 255, 255)"), "3 dark: the swatch of var(--bg) shows the colour it gives now (dark), not the light value: " + sws);
            await Esc(m); await Esc(m);
            await Emulate(m, "light"); await Task.Delay(300);
        });
        Done(a);
    }

    // =====================================================================================================================
    // F. a linked stylesheet and <style id="cz-styles">; a selector shared by elements that look different
    // =====================================================================================================================

    const string LinkPage = """
<!doctype html><html><head><meta charset="utf-8"><title>Linked</title>
<link rel="stylesheet" href="__CSS__">
<style id="cz-styles">
body{font:15px Segoe UI,sans-serif;margin:0;padding:24px;background:#f8fafc}
.card.featured{background:#fef9c3;border-color:#facc15}
</style></head><body>
<div class="card" data-t="k1"><h3>Basic</h3><p>For trying it out.</p></div>
<div class="card featured" data-t="k2"><h3>Pro</h3><p>Our most popular plan.</p></div>
<div class="card" data-t="k3"><h3>Team</h3><p>For your whole team.</p></div>
</body></html>
""";
    const string LinkCss = """
.card{background:#ffffff;border:1px solid #e5e7eb;padding:16px;border-radius:8px;margin:12px 0}
.card h3{margin:0 0 4px;font-size:18px}
.card p{margin:0;color:#475569}
""";

    [Fact]
    public void F_linked_stylesheet_shared_selector()
    {
        if (!CanvasMouse.Live) return;
        var a = Scenario("F-linked", LinkPage, async a =>
        {
            var m = a.M; int k;
            // the agent finds `.card` in the stylesheet and edits it there (the HTML is unchanged)
            a.Do = (n, p, src) =>
            {
                var r = Regex.Match(p, @"Set ([a-z-]+) to (.+?) in the rule `([^`]+)`");
                if (r.Success && a.Css != null)
                {
                    var css = File.ReadAllText(a.Css);
                    var re = new Regex("((?:^|\n)" + Regex.Escape(r.Groups[3].Value) + @"\{[^}]*?)(?<![\w-])(background|" + Regex.Escape(r.Groups[1].Value) + @"):[^;}]*");
                    File.WriteAllText(a.Css, re.Replace(css, "$1" + r.Groups[1].Value + ":" + r.Groups[2].Value, 1));
                    a.Note("  [agent] site.css now: " + File.ReadAllText(a.Css).Split('\n')[0]);
                }
                else if (a.Css != null && p.Contains("containing \"Basic\""))
                {
                    // "only this one": a rule of its own, written next to the page's other card rules (in the stylesheet)
                    var v = Regex.Match(p, @"Set ([a-z-]+) to (.+?) on ");
                    File.AppendAllText(a.Css, $"body > .card:first-of-type{{{v.Groups[1].Value}:{v.Groups[2].Value}}}\n");
                    a.Note("  [agent] site.css: added body > .card:first-of-type");
                }
                return null;
            };
            var access = await m.Js("[...document.styleSheets].map(sh => { try { return (sh.href ? 'link' : 'style') + ':' + sh.cssRules.length; } catch (e) { return (sh.href ? 'link' : 'style') + ':' + e.name; } }).join(' ')");
            a.Note("stylesheets the page script can read: " + access);
            a.Expect(!access.Contains("SecurityError"), "the canvas can read the linked stylesheet's rules (ruleFor, Tab, tokens): " + access);

            // 0. Tab then Ctrl+Z in the pause: every card back exactly, nothing sent
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=k1]"); await Field(m, "background-color", "#fee2e2"); await Esc(m); await m.Move(900, 700); await Tab(m);
            var pv0 = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            await Undo(m); await Task.Delay(2200);
            var attrs = await m.Js("[...document.querySelectorAll('.card')].map(c => String(c.getAttribute('style'))).join(',')");
            a.Expect(attrs == "null,null,null" && a.Prompts.Count == k, $"0 Tab + undo: all cards as they were ({pv0} → styles {attrs}), nothing sent ({a.Prompts.Count - k})");

            // 1. Tab: the fill for all .card — the featured one keeps its own fill (.card.featured)
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=k1]"); await Field(m, "background-color", "#ecfeff"); await Esc(m); await m.Move(900, 700); await Tab(m);
            var pv = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            await m.Shot("F-1-tab-preview");
            a.Note("1 preview: " + pv);
            await Idle(a, 2500);
            var req = Req(a, k); a.Note("1 request: " + req);
            a.Expect(Regex.IsMatch(req, @"\.site\.css|stylesheet"), "1 linked: the request says the rule is in the linked stylesheet (its file): " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            var got = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            a.Note("1 after: " + got);
            await m.Shot("F-1-after");
            a.Expect(got.StartsWith("rgb(236, 254, 255)"), "1 linked: the agent's stylesheet edit shows on the canvas: " + got);
            a.Expect(!said.Any(s => s.Contains("didn't change") || s.Contains("Not done")), "1 linked: an edit made in the stylesheet isn't called 'didn't change the file': " + string.Join(" / ", said));
            a.Expect(got == pv || Miss(said), $"1 shared selector: the result looks like the preview (featured card included) or the verdict says what differs (preview {pv}; now {got})");

            // 2. Ctrl+Z after the turn: the page as it was (the stylesheet too)
            await Clear(a);
            await Undo(m); await Task.Delay(1500);
            var undone = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            said = await Said(a); a.Note("2 undo said: " + string.Join(" / ", said) + "; cards " + undone + "; css " + File.ReadAllText(a.Css!).Split('\n')[0]);
            a.Expect(undone.StartsWith("rgb(255, 255, 255)"), "2 undo: Ctrl+Z takes the agent's stylesheet change back: " + undone);
        }, css: LinkCss);
        Done(a);
    }

    // =====================================================================================================================
    // G. a selector shared by elements that look different (.card and .card.featured), all in <style id="cz-styles">
    // =====================================================================================================================

    [Fact]
    public void G_shared_selector_tab()
    {
        if (!CanvasMouse.Live) return;
        var html = Regex.Replace(LinkPage, @"<link[^>]*>\s*", "").Replace("<style id=\"cz-styles\">", "<style id=\"cz-styles\">" + LinkCss);
        var a = Scenario("G-shared", html, async a =>
        {
            var m = a.M; int k;
            // the agent edits the rule the request names, exactly as quoted
            a.Do = (n, p, src) =>
            {
                var r = Regex.Match(p, @"Set ([a-z-]+) to (.+?) in the rule `([^`]+)`");
                if (!r.Success) return null;
                var re = new Regex("((?:^|[\\n>])" + Regex.Escape(r.Groups[3].Value) + @"\{[^}]*?)(?<![\w-])(background|" + Regex.Escape(r.Groups[1].Value) + @"):[^;}]*");
                return re.Replace(src, "$1" + r.Groups[1].Value + ":" + r.Groups[2].Value, 1);
            };
            await Clear(a); k = a.Prompts.Count;
            await PickBox(m, "[data-t=k1]"); await Field(m, "background-color", "#ecfeff"); await Esc(m); await m.Move(900, 700); await Tab(m);
            var pv = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            await m.Shot("G-1-tab-preview");
            a.Note("1 preview: " + pv);
            await Idle(a);
            var req = Req(a, k); a.Note("1 request: " + req);
            var said = await Said(a); a.Note("1 said: " + string.Join(" / ", said));
            var got = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            a.Note("1 after: " + got);
            await m.Shot("G-1-after");
            a.Expect(got == pv || Miss(said), $"1 shared selector: the result looks like the Tab preview (the featured card too) or the verdict says what differs (preview {pv}; now {got}; said {string.Join(" / ", said)})");

            // 2. undo after the turn: the file as it was
            await Clear(a);
            await Undo(m); await Task.Delay(1500);
            var back = await m.Js("[...document.querySelectorAll('.card')].map(c => getComputedStyle(c).backgroundColor).join(',')");
            a.Note("2 undo: " + back + " / said " + string.Join(" / ", await Said(a)));
            var file = File.ReadAllText(m.Path);
            a.Expect(back == "rgb(255, 255, 255),rgb(254, 249, 195),rgb(255, 255, 255)" && file == html, "2 undo: the page and the file are back exactly: " + back + (file == html ? "" : " (file differs)"));
        });
        Done(a);
    }
}
