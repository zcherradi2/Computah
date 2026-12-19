using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 7, real life: an app the real agent made (Angular or React, on its real dev server), shaped on the app canvas by
/// hand and through Alt chats with the real helper (Claude Haiku), the main agent being the real Claude Sonnet with file
/// tools in the project. Commit, check, keep, restore. Set COMPUTAH_R7_ROOT (the app's folder, a git repo) and
/// COMPUTAH_R7_URL (its dev server). Costs real model calls.
public class CanvasApp7Real
{
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();
    static string Reply(CanvasChat ch) => (typeof(CanvasChat).GetField("reply", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(ch) as System.Windows.Controls.TextBlock)?.Text ?? "";

    sealed record Call(string Kind, double Secs, double Cost, int PromptChars, string Result);

    /// the main agent: claude -p (Sonnet), file tools only, in the project
    static Call Claude(string root, string prompt, string model = "sonnet")
    {
        var psi = new ProcessStartInfo("claude", $"-p --model {model} --permission-mode acceptEdits --allowedTools Read,Edit,Write,Glob,Grep --output-format json")
        { WorkingDirectory = root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_SESSION_ID" }) psi.Environment.Remove(k);
        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi)!;
        p.StandardInput.Write(prompt); p.StandardInput.Close();
        var outText = p.StandardOutput.ReadToEnd(); p.WaitForExit(600_000);
        try
        {
            var d = JsonDocument.Parse(outText).RootElement;
            return new Call("parent", sw.Elapsed.TotalSeconds, d.TryGetProperty("total_cost_usd", out var c) ? c.GetDouble() : 0, prompt.Length, d.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "");
        }
        catch { return new Call("parent", sw.Elapsed.TotalSeconds, 0, prompt.Length, "(no answer) " + outText[..Math.Min(300, outText.Length)]); }
    }

    static void Git(string root, string args)
    {
        var p = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd(); p.WaitForExit(30000);
    }
    static string GitOut(string root, string args)
    {
        var p = Process.Start(new ProcessStartInfo("git", args) { WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
        var o = p.StandardOutput.ReadToEnd(); p.WaitForExit(30000); return o.Trim();
    }

    // an element by its own words (the smallest one that says them)
    static string El(string words, string tags = "*") =>
        $"[...document.querySelectorAll('{tags}')].filter(n => !n.closest('[id^=__cz]') && n.textContent.trim() === {JsonSerializer.Serialize(words)}).pop()";
    static string Holder(string words, string re) =>
        $"(() => {{ let n = {El(words)}; while (n && !(typeof n.className === 'string' && /{re}/i.test(n.className))) n = n.parentElement; return n; }})()";

    [Fact]
    public void Shaping_a_real_app_by_hand_and_by_chat()
    {
        var root = Environment.GetEnvironmentVariable("COMPUTAH_R7_ROOT");
        var url = Environment.GetEnvironmentVariable("COMPUTAH_R7_URL");
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || root == null || url == null) return;
        var name = "r7-" + Path.GetFileName(root);
        var st = Settings.Load(); st.Agent = "claude"; st.Save();   // the helper: the chosen agent's small model (Haiku)
        // a fresh image each run (the canvas would find its earlier one again): its links taken out first
        foreach (var line in GitOut(root, "worktree list --porcelain").Split('\n').Where(l => l.StartsWith("worktree ") && l.Contains("/Computah/images/")))
            CanvasMirror.Discard(root, line[9..].Trim().Replace('/', '\\'));
        Git(root, "reset -q --hard " + GitOut(root, "rev-list --max-parents=0 HEAD").Split('\n')[0].Trim()); Git(root, "clean -fdq -e node_modules");   // the app as the agent made it
        foreach (var r in GitOut(root, "for-each-ref refs/computah --format=%(refname)").Split('\n', StringSplitOptions.RemoveEmptyEntries)) Git(root, "update-ref -d " + r.Trim());
        var stage = Path.Combine(Path.GetTempPath(), name + ".stage.json");
        foreach (var f in new[] { stage, Path.ChangeExtension(stage, ".commit.json") }) try { File.Delete(f); } catch { }
        CanvasWindow.AppReloadDelay = 2500; CanvasWindow.WriteDirectly = true;
        var calls = new List<Call>();
        App1.Session? s = null;
        var early = new List<string>();
        var t = new Thread(() =>
        {
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { (s?.Fails ?? early).Add("UI ERROR " + e.Exception.Message); e.Handled = true; };
            async void Go()
            {
                CanvasWindow? w = null;
                try
                {
                    w = new CanvasWindow(new CanvasRef { Id = "app-r7", Title = "Volta ERP", Path = stage, Url = url, Root = root })
                    { Left = -4000, Top = -4000, Width = 1280, Height = 860, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
                    s = new App1.Session { W = w, Dev = null!, Root = root, Stage = stage };
                    var ss = s;
                    w.ChatSend += (win, id, ctx, text, imgs, reply) =>
                    {
                        var commit = text.StartsWith("Commit ") || text == "Ask again";
                        var prompt = commit ? ctx : ctx + "\n" + text;
                        ss.Prompts.Add(prompt);
                        _ = Task.Run(() =>
                        {
                            var c = Claude(root, prompt);
                            lock (calls) calls.Add(c with { Kind = commit ? "commit" : "parent" });
                            ss.Note($"MAIN AGENT ({(commit ? text : "chat")}): {c.Secs:0} s, ${c.Cost:0.000}, prompt {c.PromptChars} chars → {c.Result.Replace("\n", " ")[..Math.Min(400, c.Result.Length)]}");
                            reply(c.Result);
                            Interlocked.Increment(ref ss.Replies);
                        });
                    };
                    w.Show();
                    var t0 = DateTime.UtcNow;
                    await s.Until(async () => await s.Js("typeof __czApi + typeof __czApp") == "objectobject" && App5.Field<string>(w, "mirrorState") is "on" or "off", 300000);
                    s.Note($"canvas ready after {(DateTime.UtcNow - t0).TotalSeconds:0} s: image {App5.Field<string>(w, "mirrorState")} {App5.Field<string>(w, "mirrorWhy")} at {await s.Js("location.href")}");
                    await s.Until(async () => await s.Js($"({El("Chantiers actifs")}) ? 'y' : ''") == "y", 20000);
                    await Task.Delay(1500);
                    await Scenario(s, w, root, calls);
                }
                catch (Exception ex) { s?.Fails.Add("TEST ERROR " + ex); }
                finally
                {
                    try { w?.Close(); } catch { }
                    await Task.Delay(300);
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1800_000);
        var log = s?.Log ?? new(); var fails = (s?.Fails ?? new()).Concat(early).ToList();
        log.Add($"\nMODEL CALLS: main agent {calls.Count} (commit {calls.Count(c => c.Kind == "commit")}, chat {calls.Count(c => c.Kind == "parent")}), ${calls.Sum(c => c.Cost):0.00}, {calls.Sum(c => c.Secs):0} s");
        File.WriteAllText(Path.Combine(Dir, name + ".txt"), string.Join("\n", log) + "\n\nFAILS:\n" + string.Join("\n", fails));
        Assert.True(fails.Count == 0, string.Join("\n", fails) + "\n---\n" + string.Join("\n", log));
    }

    static async Task<(string reply, double secs, int changes)> Alt(App1.Session s, CanvasWindow w, string elJs, string text, string tag, int ms = 300_000)
    {
        var id = "r7" + tag;
        var ok = await s.Js($"(() => {{ const n = {elJs}; if (!n) return 'none'; n.dataset.czId = '{id}'; n.dataset.czLive = '1'; n.scrollIntoView({{block: 'center'}}); return 'ok'; }})()");
        if (ok != "ok") { s.Expect(false, $"[{tag}] the part to point at is on the page"); return ("", 0, 0); }
        await Task.Delay(300);
        var b = (await s.Box(elJs))!;
        var label = await s.Js($"({elJs}).textContent.trim().slice(0, 30)");
        App5.Call(w, "OpenChat", id, label, b[0] + b[2] / 2, b[1] + b[3] / 2);
        await Task.Delay(400);
        var ch = App5.Field<CanvasChat>(w, "chat")!;
        int n0 = s.StageNow().Changes.Count, l0 = App5.Field<IList>(w, "miniLog")!.Count;
        var sw = Stopwatch.StartNew();
        ch.SendNow(text);
        await s.Until(async () => { await Task.CompletedTask; return App5.Field<IList>(w, "miniLog")!.Count > l0; }, ms);
        sw.Stop();
        await Task.Delay(1500);
        var r = Reply(ch);
        var now = s.StageNow().Changes;
        s.Note($"ALT [{tag}] «{text}» → {sw.Elapsed.TotalSeconds:0.0} s; reply «{r}»; image changes {n0}→{now.Count}");
        foreach (var c in now.Skip(n0))
            s.Note($"   change «{c.Label}»: {c.Previews.Count} preview(s), css {(string.IsNullOrEmpty(c.Css) ? "none" : c.Css.Length + " chars")}, source edits {c.Edits.Count}" +
                   string.Concat(c.Edits.Select(e => $"\n      {e.File}: «{Cut(e.Find)}» → «{Cut(e.Replace)}»")));
        await s.Shot($"r7-{tag}");
        ch.Close(); await Task.Delay(300);
        return (r, sw.Elapsed.TotalSeconds, now.Count - n0);
    }
    static string Cut(string x) { x = x.Replace("\r", "").Replace("\n", "⏎"); return x.Length > 140 ? x[..140] + "…" : x; }

    static async Task<string> Verdict(App1.Session s, int ms = 420_000)
    {
        await Task.Delay(1500);
        await s.Until(async () =>
        {
            var b = await s.BarText();
            return !b.Contains("Committing") && !b.Contains("making it") && !b.Contains("rebuilds") &&
                   await s.Js($"({App1.Bar}) && ({App1.Bar}).querySelector('[data-cz-do=keep]:not([disabled]),[data-cz-do=commit]:not([disabled])') ? 'y' : ''") == "y";
        }, ms);
        await Task.Delay(1500);
        return (await s.Status()).Replace("\n", " | ") + " || " + (await s.BarText()).Replace("\n", " | ");
    }

    static async Task<string> Look(App1.Session s, string js) => await s.Js($"(() => {{ try {{ return String({js}); }} catch (e) {{ return 'ERR ' + e.message; }} }})()");

    static string Diff(string root) => GitOut(root, "status --short").Replace("\n", "; ");
    static async Task<string> Bar(App1.Session s) => (await s.BarText()).Replace("\n", " | ");

    static async Task Scenario(App1.Session s, CanvasWindow w, string root, List<Call> calls)
    {
        var m = App5.Field<CanvasMirror>(w, "mirror");
        s.Expect(m != null, "the canvas works on an image of the project (a git worktree): " + App5.Field<string>(w, "mirrorWhy"));
        if (m == null) return;
        s.Note($"image: {m.Dir} served at {m.Url}; marked elements on the page: " + await Look(s, "document.querySelectorAll('[data-cz-src]').length + ' of ' + document.querySelectorAll('body *').length"));
        s.Note("brief:\n" + ((CanvasBrief)App5.Call(w, "Brief")!).Text);
        await s.Shot("r7m-00-start");
        await s.Shape(true);

        // 1. by hand: the title and a button's words, written into the image's source at once
        var title = "[...document.querySelectorAll('h1,h2')].filter(n => !n.closest('[id^=__cz]') && /tableau de bord/i.test(n.textContent)).pop()";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await App1.Retype(s, title, "Tableau de bord des chantiers");
        await s.Until(async () => (await Look(s, "document.querySelector('[data-cz-src] h1, h1') && [...document.querySelectorAll('h1')].some(h => h.textContent.trim() === 'Tableau de bord des chantiers')")) == "true", 8000);
        await App1.Retype(s, El("Exporter", "button"), "Exporter en CSV");
        await Task.Delay(2500);
        s.Note($"by hand ({sw.Elapsed.TotalSeconds:0.0} s): bar «{await Bar(s)}»");
        foreach (var c in s.StageNow().Changes) s.Note($"   «{c.Label}» mark {c.Mark}: " + string.Join(", ", (c.Writes ?? new()).Select(x => x.Path)));
        s.Expect(s.StageNow().Changes.Count(c => c.Writes != null) == 2, "both hand edits were written into the image's source (no agent)");
        s.Expect(Diff(root) == "", "the repository is untouched before Commit: " + Diff(root));
        s.Expect(s.Prompts.Count == 0, "no model call for hand edits");
        await s.Shape(false); await Task.Delay(300);
        s.Expect(await Look(s, $"!!({El("Exporter en CSV", "button")})") == "true", "the image's dev server shows the new button words");
        await s.Shape(true);

        // 2. Alt: one KPI card, a new look (the image shows exactly what the source will be)
        var card = Holder("Chantiers actifs", "card|kpi");
        var a1 = await Alt(s, w, card, "donne à cette carte un fond bleu très clair et une bordure gauche bleue de 4px", "card");
        await Task.Delay(2500);
        var looks = await Look(s, $"(() => {{ const me = {card}; if (!me) return 'gone'; const bg = getComputedStyle(me).backgroundColor; const all = [...document.querySelectorAll('*')].filter(n => !n.closest('[id^=__cz]') && n.className === me.className); return bg + ' — cards with it: ' + all.filter(n => getComputedStyle(n).backgroundColor === bg).length + ' of ' + all.length; }})()");
        s.Note("card look in the image: " + looks);
        s.Expect(Diff(root) == "", "the repository is untouched before Commit (card)");

        // 3. Alt: a new button beside one
        await Alt(s, w, El("Actualiser", "button"), "ajoute un bouton Imprimer juste à côté de celui-ci, dans le même style", "print");
        await Task.Delay(2500);
        s.Expect(await Look(s, $"!!({El("Imprimer", "button")})") == "true", "[print] the image shows the Imprimer button");

        // 4. Alt: complex work
        await Alt(s, w, "document.querySelector('table')", "ajoute une colonne Statut à ce tableau avec un badge coloré : « En cours » en vert, « En retard » en rouge (les chantiers à moins de 50 % sont en retard)", "status");
        await Task.Delay(3000);
        s.Note("table head in the image: " + await Look(s, "[...document.querySelectorAll('th')].map(n => n.textContent.trim()).join(', ')"));
        s.Expect(await Look(s, "[...document.querySelectorAll('th')].some(n => n.textContent.trim() === 'Statut')") == "true", "[status] the image shows the Statut column");
        s.Expect(Diff(root) == "", "the repository is untouched before Commit (status)");

        // 5. ↶ one change: the image's source as it was
        var exp = s.StageNow().Changes.FirstOrDefault(c => c.Label.Contains("Exporter en CSV"));
        if (exp != null)
        {
            App5.Call(w, "Drop", exp.Id);
            await Task.Delay(2500);
            s.Expect(await Look(s, $"!!({El("Exporter", "button")})") == "true", "↶ puts the image's button words back");
        }

        // 6. Commit: the image's difference merged into the repository, no model
        await s.Shot("r7m-05-before-commit");
        var pending = s.StageNow().Changes;
        s.Note($"COMMIT {pending.Count} change(s): " + string.Join("; ", pending.Select(c => c.Label)));
        int p0 = s.Prompts.Count; sw.Restart();
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit is on the bar");
        await s.Until(async () => { await Task.CompletedTask; return Diff(root) != ""; }, 20000);
        await Task.Delay(1500);
        s.Note($"committed in {sw.Elapsed.TotalSeconds:0.0} s; model calls {s.Prompts.Count - p0}; bar «{await Bar(s)}»; note «{(await s.Status()).Replace("\n", " | ")}»");
        s.Expect(s.Prompts.Count == p0, "Commit makes no model call");
        var diff = GitOut(root, "diff");
        File.WriteAllText(Path.Combine(Dir, "r7m-" + Path.GetFileName(root) + "-diff.txt"), diff);
        s.Note("repository: " + Diff(root) + "\n" + GitOut(root, "diff --stat"));
        s.Expect(diff.Contains("Tableau de bord des chantiers"), "the title is in the repository");
        s.Expect(diff.Contains("Imprimer"), "the Imprimer button is in the repository");
        s.Expect(diff.Contains("Statut"), "the Statut column is in the repository");
        s.Expect(!diff.Contains("Exporter en CSV"), "the change taken back isn't");
        s.Expect(!diff.Contains("data-cz-src"), "no image marks in the repository");

        // 7. Restore: the repository as it was, the changes pending in the image again
        s.Expect(await s.ClickBox(App1.BarBtn("restore")), "Restore is on the bar");
        await Task.Delay(2500);
        s.Expect(Diff(root) == "", "Restore puts the repository back exactly: " + Diff(root));
        s.Note("after Restore: bar «" + await Bar(s) + "»");
        s.Expect(s.StageNow().Changes.Count == pending.Count, "the changes are pending in the image again");
        // and committed again, kept
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit again");
        await s.Until(async () => { await Task.CompletedTask; return Diff(root) != ""; }, 20000);
        await Task.Delay(1200);
        if (await s.ClickBox(App1.BarBtn("keep"))) await Task.Delay(800);
        Git(root, "add -A"); Git(root, "-c user.name=t -c user.email=t@t commit -qm r7m-step1");

        // 8. the sites page, by hand; the repository changed meanwhile by the user (another file): followed
        File.AppendAllText(Path.Combine(root, "README.md"), "\nnote\n");
        await App5.Go(s, "/chantiers");
        await s.Until(async () => await s.Js($"({El("Nouveau chantier", "button")}) ? 'y' : ''") == "y", 8000);
        await App1.Retype(s, El("Nouveau chantier", "button"), "Ajouter un chantier");
        await Task.Delay(2500);
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit (sites)");
        await s.Until(async () => { await Task.CompletedTask; return GitOut(root, "diff").Contains("Ajouter un chantier"); }, 20000);
        s.Expect(GitOut(root, "diff").Contains("Ajouter un chantier"), "the sites page's change is in the repository");
        s.Note("repository at the end: " + Diff(root));
        await s.Shot("r7m-08-end");
    }
    static string CanvasWindow_Kind(StageChange c) => c.Intent?["kind"]?.ToString() ?? "?";
}
