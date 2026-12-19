using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 4 (scorer): is the bar readable and out of the way with 1, 5 and 15 changes, in a 600 px window and a big
/// one, on a dark app, on an RTL page? Judged by measures and by eye (shots). COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp4Look
{
    static string Item(int i) => $"document.querySelectorAll('.item')[{i}]";

    // the bar's box, what covers its Commit button's middle, and whether the mode pill sits on it
    static async Task Measure(App1.Session s, string tag)
    {
        var (top, h, w, vw, vh) = await App4.BarBox(s);
        var go = await s.Js($"(() => {{ const r = {App1.Bar}; const b = r && (r.querySelector('[data-cz-do=commit]') || r.querySelector('[data-cz-do=keep]')); if (!b) return 'no button'; const q = b.getBoundingClientRect(); const x = q.left + q.width / 2, y = q.top + q.height / 2; const top = document.elementFromPoint(x, y); const inner = r.elementFromPoint(x, y); return (q.bottom <= innerHeight && q.top >= 0 ? 'in view' : 'OUT OF VIEW') + '; on top: ' + (top ? (top.id || top.tagName) : '-') + '/' + (inner ? (inner.dataset && inner.dataset.czDo || inner.tagName) : '-'); }})()");
        var pill = await s.Js($"(() => {{ const p = document.getElementById('__cz_mode'); const b = {App1.Bar} && {App1.Bar}.querySelector('.bar'); if (!p || !b) return '-'; const a = p.getBoundingClientRect(), c = b.getBoundingClientRect(); return a.right > c.left && a.left < c.right && a.bottom > c.top && a.top < c.bottom ? 'OVERLAPS the bar' : 'clear'; }})()");
        var note = await s.Js($"(() => {{ const t = document.getElementById('__cz_status'); const b = {App1.Bar} && {App1.Bar}.querySelector('.bar'); if (!t || !t.isConnected || !b || !t.getClientRects().length) return '-'; const a = t.getBoundingClientRect(), c = b.getBoundingClientRect(); return a.bottom > c.top + 1 && a.right > c.left && a.left < c.right ? 'OVERLAPS the bar' : 'clear'; }})()");
        s.Note($"{tag}: viewport {vw}×{vh}; bar {w:0}×{h:0} at top {top:0} = {(vh > 0 ? h / vh * 100 : 0):0}% of the height; button {go}; mode pill {pill}; note {note}");
        s.Expect(vh == 0 || h / vh <= 0.25, $"{tag}: the bar covers at most a quarter of the app ({(vh > 0 ? h / vh * 100 : 0):0}%)");
        s.Expect(go.StartsWith("in view") && (go.EndsWith("/commit") || go.EndsWith("/keep")) && go.Contains("__cz_app/"), $"{tag}: the button is in view and nothing sits on it ({go})");
        s.Expect(pill != "OVERLAPS the bar", $"{tag}: the Use/Shape pill doesn't sit on the bar");
        await s.Shot("r4-look-" + tag);
    }

    async Task Narrow(App1.Session s, string tag, bool back = true)
    {
        var w0 = s.W.Width;
        s.W.Width = 600; await Task.Delay(700);
        await Measure(s, tag + "-600");
        if (back) { s.W.Width = w0; await Task.Delay(700); }
    }

    [Fact]
    public void The_bar_with_1_5_15_changes_wide_and_narrow() => App4.Run("r4-d-bar", App4.Light, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        for (int i = 0; i < 15; i++)
        {
            await App4.Retype(s, Item(i), $"Chantier de {new[] { "Lyon", "Grenoble", "Annecy", "Chambéry", "Valence", "Vienne", "Bourgoin", "Voiron", "Albertville", "Aix-les-Bains", "Thonon", "Annemasse", "Roanne", "Mâcon", "Bourg" }[i]} (phase 2)");
            if (i == 0 || i == 4 || i == 14)
            {
                await App4.Time(s, async () => await App4.Chips(s) >= i + 1, 8000);
                await Task.Delay(400);
                s.Note($"{i + 1} change(s): {await App4.Chips(s)} chips");
                await Measure(s, $"{i + 1}-1100");
                await Narrow(s, $"{i + 1}");
            }
        }
        // the 15 committed: what the bar says then
        s.Agent = async p =>
        {
            var t = App4.Read(c.Root, App4.Tpl);
            var names = new[] { "Lyon", "Grenoble", "Annecy", "Chambéry", "Valence", "Vienne", "Bourgoin", "Voiron", "Albertville", "Aix-les-Bains", "Thonon", "Annemasse", "Roanne", "Mâcon", "Bourg" };
            var words = new[] { "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf", "dix", "onze", "douze", "treize", "quatorze", "quinze" };
            for (int i = 0; i < 15; i++) t = t.Replace($">Chantier n°{words[i]}<", $">Chantier de {names[i]} (phase 2)<");
            App4.Write(c.Root, App4.Tpl, t); await Task.Delay(100); return "Renamed the 15 sites.";
        };
        await s.ClickBox(App1.BarBtn("commit"));
        var ask = await App4.Time(s, async () => (await s.BarText()).Contains("as you wanted"), 30000);
        s.Note($"15 committed → 'as you wanted?' {ask} ms");
        await Measure(s, "15-committed-1100");
        await Narrow(s, "15-committed", back: false);
    }, buildMs: 600, height: 760);

    [Fact]
    public void On_a_dark_app() => App4.Run("r4-e-dark", App4.Dark, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App4.Retype(s, "document.querySelector('.title')", "Chantiers actifs");
        await App4.Retype(s, "document.querySelector('.lead')", "Les chantiers de la semaine, par équipe");
        await App4.Time(s, async () => await App4.Chips(s) >= 2, 8000);
        await Task.Delay(500);
        await Measure(s, "dark-1100");
        var looks = await s.Js($"(() => {{ const b = {App1.Bar}.querySelector('.bar'); const m = {App1.Bar}.querySelector('.mark'); return 'bar bg ' + getComputedStyle(b).backgroundColor + ', shadow ' + getComputedStyle(b).boxShadow + ', border ' + getComputedStyle(b).borderTopWidth + '; page bg ' + getComputedStyle(document.body).backgroundColor + '; mark bg ' + (m ? getComputedStyle(m).backgroundColor : '-'); }})()");
        s.Note(looks);
    }, buildMs: 600);

    [Fact]
    public void On_an_rtl_page() => App4.Run("r4-f-rtl", App4.Rtl, async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App4.Retype(s, "document.querySelector('.title')", "الورشات النشطة");
        await App4.Time(s, async () => await App4.Chips(s) >= 1, 8000);
        await App4.Retype(s, "document.querySelector('.export')", "تصدير CSV");
        await App4.Time(s, async () => await App4.Chips(s) >= 2, 8000);
        await Task.Delay(500);
        // where each ↶ sits against its part's words
        var where = await s.Js($"(() => [...{App1.Bar}.querySelectorAll('.mark')].map(m => {{ const q = m.getBoundingClientRect(); const id = m.dataset.id; return Math.round(q.left) + ',' + Math.round(q.top); }}).join(' ; '))()");
        var words = await s.Js("(() => ['.title', '.export'].map(x => { const e = document.querySelector(x); const g = document.createRange(); g.selectNodeContents(e); const r = g.getBoundingClientRect(); return x + ' words ' + Math.round(r.left) + '..' + Math.round(r.right) + ' y ' + Math.round(r.top); }).join(' ; '))()");
        s.Note($"marks at {where}; {words}; bar text: {(await s.BarText()).Replace("\n", " | ")}");
        await Measure(s, "rtl-1100");
        await Narrow(s, "rtl", back: false);
    }, buildMs: 600);
}
