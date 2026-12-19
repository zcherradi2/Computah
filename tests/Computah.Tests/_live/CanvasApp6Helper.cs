using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 6 scorer: the Alt mini chat on the app canvas, through its own code path (OpenChat → MiniChat → the chosen
/// agent's small model). The test's own data folder chooses Claude Code, so the helper is the real `claude -p --model
/// haiku` one-shot; the parent is the stand-in agent on ChatSend. Set COMPUTAH_R6_HAIKU=1 to run it (it costs a few
/// helper calls).
public class CanvasApp6Helper
{
    static string Reply(CanvasChat ch) => (typeof(CanvasChat).GetField("reply", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(ch) as System.Windows.Controls.TextBlock)?.Text ?? "";

    [Fact]
    public void The_helper_on_the_ERP()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_R6_HAIKU") != "1") return;
        var st = Settings.Load(); st.Agent = "claude"; st.Save();
        App5.Run("r6-helper", async c =>
        {
            var s = c.S; var w = s.W;
            var parentGot = new List<string>();
            s.Agent = async ctx => { parentGot.Add(ctx); await Task.Delay(100); return "(parent) Je regarde le calcul dans le service."; };
            await App5.LogIn(s);
            await s.Shape(true);
            var prompts = new List<string>();

            async Task<(string reply, double secs, int changes, int parents)> Ask(string elJs, string text, string tag)
            {
                var id = "r6" + tag;
                await s.Js($"(() => {{ const n = {elJs}; n.dataset.czId = '{id}'; n.dataset.czLive = '1'; return 'ok'; }})()");
                var b = (await s.Box(elJs))!;
                var label = await s.Js($"({elJs}).textContent.trim().slice(0, 30)");
                // the prompt the helper gets (rebuilt here from the same pieces MiniChat uses)
                var brief = (CanvasBrief)App5.Call(w, "Brief")!;
                var part = await (Task<string>)App5.Call(w, "PartOf", id)!;
                var p = CanvasWindow.MiniPrompt(brief.Text, "(page)", part, "", new List<(string, string)>(), text);
                prompts.Add($"=== {tag}: {text}\n{p}\n");
                App5.Call(w, "OpenChat", id, label, b[0] + b[2] / 2, b[1] + b[3] / 2);
                await Task.Delay(300);
                var ch = App5.Field<CanvasChat>(w, "chat")!;
                int n0 = s.StageNow().Changes.Count, p0 = parentGot.Count, l0 = App5.Field<IList>(w, "miniLog")!.Count;
                var sw = Stopwatch.StartNew();
                ch.SendNow(text);
                await s.Until(async () => { await Task.CompletedTask; return App5.Field<IList>(w, "miniLog")!.Count > l0; }, 120000);
                sw.Stop();
                await Task.Delay(600);
                var r = Reply(ch);
                var now = s.StageNow().Changes;
                s.Note($"HELPER {tag} «{text}» → {sw.Elapsed.TotalSeconds:0.0} s; reply «{r}»; changes {n0}→{now.Count}; parent calls {p0}→{parentGot.Count}");
                if (now.Count > n0) s.Note("   change: " + JsonSerializer.Serialize(now[^1], new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
                if (parentGot.Count > p0) s.Note("   parent got: " + parentGot[^1].Split('\n').Where(l => l.Contains("helper") || l.Contains("The user means")).Aggregate("", (a, x) => a + x + " / "));
                ch.Close(); await Task.Delay(300);
                return (r, sw.Elapsed.TotalSeconds, now.Count - n0, parentGot.Count - p0);
            }

            // 1. the title: blue and a bit bigger
            var h1 = await Ask(App5.Title, "mets-le en bleu et un peu plus grand", "t");
            var look1 = await s.Js("(() => { const t = document.querySelector('.page-title'); const g = getComputedStyle(t); return g.color + ' ' + g.fontSize; })()");
            s.Note("title now: " + look1);
            s.Expect(h1.changes == 1 && !look1.StartsWith("rgb(17, 24, 39)"), "the title shows blue on the canvas: " + look1);
            await s.Shot("r6-h-01-title");

            // 2. one KPI card: rounder, light violet
            var h2 = await Ask(App5.Kpi(1), "arrondis davantage cette carte et donne-lui un fond violet clair", "k");
            var bgs = await s.Js("[...document.querySelectorAll('.kpi')].map(k => getComputedStyle(k).backgroundColor + '/' + getComputedStyle(k).borderTopLeftRadius).join(' | ')");
            s.Note("kpi cards: " + bgs);
            s.Expect(h2.changes == 1, "the card change is on the canvas");
            s.Expect(bgs.Split(" | ").Count(x => !x.StartsWith("rgb(255, 255, 255)")) == 1, "only the card pointed at turns violet: " + bgs);
            await s.Shot("r6-h-02-card");

            // 3. a wrong total: the code's business
            var h3 = await Ask(App5.KpiValue(1), "ce total est faux, il doit inclure les heures sup", "v");
            s.Expect(h3.changes == 0 && h3.parents == 1, "a wrong total goes to the parent, no change on the canvas");

            // 4. delete one note
            var h4 = await Ask(App5.Note(0), "supprime cette note", "n");
            var notes = await s.Js("[...document.querySelectorAll('.note')].map(n => n.textContent.trim() + ':' + getComputedStyle(n).display).join(' | ')");
            s.Note("notes: " + notes);
            s.Expect(h4.changes == 1 && notes.Contains("Données consolidées chaque nuit.:none") && notes.Contains("Les montants sont HT.:block"), "only that note is hidden: " + notes);

            // 5. a question about the page
            var h5 = await Ask(App5.Title, "pourquoi ce titre est en gras ?", "q");
            s.Expect(h5.changes == 0, "a question changes nothing");

            File.WriteAllText(Path.Combine(App5.Dir, "r6-helper-prompts.txt"), string.Join("\n", prompts));
            s.Note("bar: " + await s.BarText());

            // the commit prompt for the helper's changes, and the check on a reload
            string? cp = null;
            s.Agent = async ctx => { cp = ctx; await Task.Delay(100); return "Nothing done (scorer: reading the prompt)."; };
            await s.ClickBox(App1.BarBtn("commit"));
            await s.Until(async () => { await Task.CompletedTask; return cp != null; }, 20000);
            await Task.Delay(1500);
            s.Note("DIFF PROMPT with the helper's changes:\n" + cp);
            // reloaded: do the helper's looks still show?
            await s.Js("location.reload()");
            await Task.Delay(3000);
            var after = await s.Js("(() => { const t = document.querySelector('.page-title'); return getComputedStyle(t).color + ' ' + getComputedStyle(t).fontSize + ' / ' + [...document.querySelectorAll('.kpi')].map(k => getComputedStyle(k).backgroundColor).join(',') + ' / ' + [...document.querySelectorAll('.note')].map(n => getComputedStyle(n).display).join(','); })()");
            s.Note("after a reload: " + after);
            s.Expect(!after.StartsWith("rgb(17, 24, 39)"), "the helper's title look lasts through a reload: " + after);
            await s.Shot("r6-h-03-reloaded");
        }, timeoutS: 360);
    }
}
