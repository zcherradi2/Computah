using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 5 (scorer): the session's findings, one by one (2/2): what a reopened canvas says, a Vite-style build error,
/// and an over-eager agent that deletes a file. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp5Repro2
{
    static async Task<string> Reads(App1.Session s) => (await s.Status()).Replace("\n", " | ") + " || " + (await s.BarText()).Replace("\n", " | ");

    /// Two changes; a slow agent makes one; the window is closed while it works and opened again after the build: the
    /// commit is recorded, but never checked: "✓ In the project … as you wanted?".
    [Fact]
    public void Reopened_after_a_commit_closed_mid_turn_it_is_checked() => App5.Run("r5-r-reopen-midturn", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Export, "Exporter (CSV)");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await App5.Retype(s, App5.Refresh, "Rafraîchir");
        await App5.Time(s, async () => await App5.Chips(s) >= 2, 5000);
        s.Agent = async p => { await Task.Delay(4000); App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<"); return "Renamed the export button."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await Task.Delay(1500);
        await c.Close!();
        await Task.Delay(7000);
        await c.Reopen();
        await Task.Delay(4000);
        var r = await Reads(s);
        s.Note($"reopened: {r}; Actualiser reads «{await App5.Text(s, App5.Refresh)}»");
        await s.Shot("r5-r-reopen-midturn");
        s.Expect(!r.Contains("✓") && !r.Contains("as you wanted"), "the reopened canvas doesn't say ✓ … as you wanted? for a commit it never checked (Rafraîchir isn't in the app): " + r);
        s.Expect(r.Contains("Rafra"), "it names what isn't in the app: " + r);
    }, timeoutS: 120);

    /// A partial commit ("Not in the app yet: X") — the window closed and opened again: the missing list isn't kept,
    /// so the bar says ✓.
    [Fact]
    public void Reopened_after_not_in_the_app_yet_still_says_so() => App5.Run("r5-r-reopen-missing", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Export, "Exporter (CSV)");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await App5.Retype(s, App5.Refresh, "Rafraîchir");
        await App5.Time(s, async () => await App5.Chips(s) >= 2, 5000);
        s.Agent = async p => { await Task.Delay(400); App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<"); return "Renamed the export button."; };
        var v = await App5.CommitAndWait(c);
        s.Note("verdict: " + v);
        s.Expect(v.Contains("Not in the app yet"), "the missing change is named: " + v);
        await c.Reopen();
        await Task.Delay(3500);
        var r = await Reads(s);
        s.Note("reopened: " + r);
        await s.Shot("r5-r-reopen-missing");
        s.Expect(r.Contains("Not in the app yet") && !r.Contains("✓"), "after a reopen it still says what isn't in the app (not ✓): " + r);
    }, timeoutS: 120);

    /// Angular 17+ / Vite's error overlay: its shadow root starts with ~3 kB of <style>. buildError() takes the shadow
    /// root's textContent: the note (300 chars) and Ask again's prompt (1200) get CSS, not the error.
    [Fact]
    public void A_vite_build_error_reads_as_the_error() => App5.Run("r5-r-overlay", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Export, "Exporter (CSV)");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        s.Agent = async p => { await Task.Delay(400); App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<"); App5.Edit(c.Root, App5.Dash, "  <div class=\"kpis\"></div>\r\n", "  <div class=\"kpis\"></div>\r\n  <div class=\"totals\">\r\n"); return "Renamed the export button."; };
        var v = await App5.CommitAndWait(c);
        var note = await s.Status();
        s.Note("note: " + note);
        await s.Shot("r5-r-overlay");
        s.Expect(note.Contains("doesn't build"), "the broken build is said");
        s.Expect(note.Contains("NG5002"), "the note shows the dev server's error, not the overlay's CSS: " + note);
        string? sent = null;
        s.Agent = async p => { sent = p; await Task.Delay(300); App5.Edit(c.Root, App5.Dash, "  <div class=\"totals\">\r\n", ""); return "Fixed."; };
        if (await s.ClickBox(App1.BarBtn("again"))) { await App5.Verdict(c); s.Note("ASK AGAIN PROMPT:\n" + sent); s.Expect(sent != null && sent.Contains("NG5002"), "Ask again sends the error itself to the agent"); }
    }, timeoutS: 120, setup: d => d.OverlayCss = ViteCss);

    /// An over-eager agent deletes a file it wasn't asked to touch; Restore must put it back.
    [Fact]
    public void Restore_puts_back_a_file_the_agent_deleted() => App5.Run("r5-r-deleted", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, "[...document.querySelectorAll('.kpi__label')].find(n => n.textContent.trim() === 'Heures saisies')", "Heures pointées");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        var before = App5.Print(c.Root);
        s.Agent = async p => { await Task.Delay(400); App5.Edit(c.Root, App5.DashTs, "'Heures saisies'", "'Heures pointées'"); File.Delete(App5.P(c.Root, App5.Spec)); return "Renamed the KPI and removed an outdated spec."; };
        var v = await App5.CommitAndWait(c);
        s.Note("verdict: " + v);
        s.Expect(v.Contains("spec"), "the bar or note names the file the agent deleted: " + v);
        s.Expect(await s.ClickBox(App1.BarBtn("restore")), "Restore");
        await s.Until(async () => { await Task.Yield(); return App5.Diff(before, App5.Print(c.Root)).Length == 0; }, 5000);
        var d = App5.Diff(before, App5.Print(c.Root));
        var r = await Reads(s);
        s.Note("after Restore: " + r + " / diff " + d);
        await s.Shot("r5-r-deleted");
        s.Expect(d.Length == 0, "Restore puts the deleted spec back: " + d + " / " + r);
    }, timeoutS: 120);

    /// ng serve dies right after the agent's commit (it happens: a file it can't watch, an OOM) and comes back 12 s
    /// later: while it's down, the canvas must not judge the commit.
    [Fact]
    public void The_dev_server_down_after_a_commit_is_said_not_judged() => App5.Run("r5-r-down", async c =>
    {
        var s = c.S;
        await App5.LogIn(s);
        await s.Shape(true);
        await App5.Retype(s, App5.Export, "Exporter (CSV)");
        await App5.Time(s, async () => await App5.Chips(s) >= 1, 5000);
        await App1.Pick(s, App5.Refresh); await App1.PanelColor(s, "background-color", "#047857");
        await App5.Time(s, async () => await App5.Chips(s) >= 2, 6000);
        await Task.Delay(1500);
        c.Dev.BuildMs = 1500;
        s.Agent = async p => { await Task.Delay(400); App5.Edit(c.Root, App5.Dash, ">Exporter<", ">Exporter (CSV)<"); c.Dev.Stop(); return "Renamed the export button; the refresh button's colour isn't done yet."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        var seen = await App3.Watch(s, _ => false, 12000);
        c.Dev.Start();
        seen.AddRange(await App3.Watch(s, now => now.Contains("Keep") && !now.Contains("rebuilds"), 30000));
        await Task.Delay(1500);
        var r = await Reads(s);
        s.Note("end: " + r);
        await s.Shot("r5-r-down");
        var judged = seen.FirstOrDefault(x => x.Contains("as you wanted") || x.Contains("shows what you made") || x.Contains("✓"));
        s.Expect(judged == null || !seen.TakeWhile(x => x != judged).Any() || r.Contains("Not in the app yet"), "no ✓ while the colour isn't in the app: " + judged);
        s.Expect(r.Contains("Not in the app yet") && r.Contains("background"), "once the server is back, the missing colour is named: " + r);
    }, timeoutS: 120);

    // the start of Vite 5's overlay template (its <style>), as the shadow root holds it before the message
    const string ViteCss = ":host{position:fixed;top:0;left:0;width:100%;height:100%;z-index:99999;--monospace:'SFMono-Regular',Consolas,'Liberation Mono',Menlo,Courier,monospace;--red:#ff5555;--yellow:#e2aa53;--purple:#cfa4ff;--cyan:#2dd9da;--dim:#c9c9c9;--window-background:#181818;--window-color:#d8d8d8}" +
        ".backdrop{position:fixed;z-index:99999;top:0;left:0;width:100%;height:100%;overflow-y:scroll;margin:0;background:rgba(0,0,0,0.66)}.window{font-family:var(--monospace);line-height:1.5;max-width:80vw;color:var(--window-color);box-sizing:border-box;margin:30px auto;padding:2.5vh 4vw;position:relative;background:var(--window-background);border-radius:6px 6px 8px 8px;box-shadow:0 19px 38px rgba(0,0,0,0.30),0 15px 12px rgba(0,0,0,0.22);overflow:hidden;border-top:8px solid var(--red);direction:ltr;text-align:left}" +
        "pre{font-family:var(--monospace);font-size:16px;margin-top:0;margin-bottom:1em;overflow-x:scroll;scrollbar-width:none}pre::-webkit-scrollbar{display:none}pre.frame::-webkit-scrollbar{display:block;height:5px}pre.frame::-webkit-scrollbar-thumb{background:#999;border-radius:5px}pre.frame{scrollbar-width:thin}.message{line-height:1.3;font-weight:600;white-space:pre-wrap}.message-body{color:var(--red)}.plugin{color:var(--purple)}.file{color:var(--cyan);margin-bottom:0;white-space:pre-wrap;word-break:break-all}" +
        ".frame{color:var(--yellow)}.stack{font-size:13px;color:var(--dim)}.tip{font-size:13px;color:#999;border-top:1px dotted #999;padding-top:13px;line-height:1.8}code{font-size:13px;font-family:var(--monospace);color:var(--yellow)}.file-link{text-decoration:underline;cursor:pointer}kbd{line-height:1.5;font-family:ui-monospace,Menlo,Monaco,Consolas,'Liberation Mono','Courier New',monospace;font-size:0.75rem;font-weight:700;background-color:rgb(38,40,44);color:rgb(166,167,171);padding:0.15rem 0.3rem;border-radius:0.25rem;border-width:0.0625rem 0.0625rem 0.1875rem;border-style:solid;border-color:rgb(54,57,64);border-image:initial}";
}
