using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The app canvas's journal of what the user did, the project brief, and the mini chat's helper (its routing and answer).
public class CanvasMiniTests
{
    [Theory]
    [InlineData("make this red", "auto", "#EF4444")]
    [InlineData("Make it blue.", "auto", "#2563EB")]
    [InlineData("make the text green", "color", "#16A34A")]
    [InlineData("background #0af", "background-color", "#0af")]
    [InlineData("change the border to orange", "border-color", "#F97316")]
    [InlineData("rouge", "auto", "#EF4444")]
    [InlineData("bold", "font-weight", "700")]
    public void A_plain_look_is_made_without_a_model(string text, string prop, string value)
    {
        Assert.Equal((prop, value), CanvasWindow.QuickLook(text));
    }

    [Theory]
    [InlineData("return this to original", true)]
    [InlineData("Return it to the original.", true)]
    [InlineData("undo this", true)]
    [InlineData("undo", true)]
    [InlineData("reset", true)]
    [InlineData("put it back", true)]
    [InlineData("back to original", true)]
    [InlineData("revert this", true)]
    [InlineData("make it as it was", true)]
    [InlineData("make this red", false)]
    [InlineData("return the user to the login page after saving", false)]
    [InlineData("make this longer", false)]
    public void Back_to_how_it_was_is_known_without_a_model(string text, bool revert)
    {
        Assert.Equal(revert, CanvasWindow.IsRevert(text));
    }

    [Theory]
    [InlineData("make this red and move it left")]
    [InlineData("make this red, bigger")]
    [InlineData("make this look like the header")]
    [InlineData("make this the project red")]
    [InlineData("red buttons everywhere on every page of the app please")]
    public void Anything_more_goes_to_the_helper(string text)
    {
        Assert.Null(CanvasWindow.QuickLook(text));
    }

    [Fact]
    public void The_journal_folds_noise_and_gives_each_change_its_trail_and_the_path()
    {
        var j = new List<CanvasWindow.Act>();
        void L(string r, string k, string w) => CanvasWindow.Log(j, new CanvasWindow.Act(r, k, w));
        L("/dashboard", "route", "/dashboard");
        L("/dashboard", "click", "Exporter");
        L("/sites", "route", "/sites");
        L("/chantiers/12", "route", "/chantiers/12");            // /sites passed through without doing anything: folded
        L("/chantiers/12", "open", "Modifier");
        L("/chantiers/12", "field", "Quantité");
        L("/chantiers/12", "field", "Quantité");                   // the same field again: once
        L("/chantiers/12", "tab", "Coûts");
        L("/chantiers/12", "tab", "Coûts");                        // the same step twice: once
        Assert.Equal(new[] { "opened “Modifier”", "tab “Coûts”" }, CanvasWindow.TrailOf(j, "/chantiers/12"));   // structure only: no field names, no displayed data
        Assert.Equal("/dashboard → /chantiers/12", CanvasWindow.PathOf(j));
        Assert.Null(CanvasWindow.TrailOf(j, "/elsewhere"));
        Assert.DoesNotContain(j, a => a.Route == "/sites");
    }

    [Fact]
    public void The_diff_prompt_says_where_each_change_is_and_how_it_was_reached()
    {
        var it = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{"kind":"text","from":"Coûts","to":"Coûts réels","loc":{"tag":"h3","text":"Coûts","sel":"app-dialog h3"}}""")!;
        var p = CanvasWindow.CommitPrompt("58ELEC", "http://localhost:4200/chantiers/12", @"C:\repo", new[]
        {
            new StageChange { Id = "a", Label = "x", Intent = it, Route = "/chantiers/12", Trail = new() { "opened “Modifier”", "tab “Coûts”" } },
        }, null, "/dashboard → /chantiers/12");
        Assert.Contains("They went through /dashboard → /chantiers/12.", p);
        Assert.Contains("On /chantiers/12, reached by: opened “Modifier” → tab “Coûts”.", p);
    }

    [Fact]
    public void The_commit_prompt_says_where_each_change_is_in_the_source_so_the_agent_edits_in_place()
    {
        var root = @"C:\repo";
        var files = new Dictionary<string, string>
        {
            [@"C:\repo\src\app\releve\couts.component.html"] = "<section>\n  <h3>Coûts</h3>\n  <p class=\"note\">Données consolidées chaque nuit.</p>\n</section>\n",
            [@"C:\repo\src\app\releve\couts.component.spec.ts"] = "expect(h3.textContent).toBe('Coûts');",   // tests aren't the source of the page
            [@"C:\repo\src\app\dashboard\kpi.component.scss"] = ".kpi {\n  padding: 8px;\n  &__label { color: #555; }\n}\n.kpi-wide { }\n",
            [@"C:\repo\src\assets\i18n\fr.json"] = "{ \"EXPORT\": \"Exporter\" }",
            [@"C:\repo\src\app\a.html"] = "<b>Total</b>", [@"C:\repo\src\app\b.html"] = "<b>Total</b> <i>Totaux</i>",
        };
        StageChange C(string id, string json) => new() { Id = id, Label = id, Intent = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)! };
        var changes = new[]
        {
            C("t", """{"kind":"text","from":"Coûts","to":"Coûts réels","loc":{"tag":"h3","text":"Coûts","sel":"h3"}}"""),
            C("i", """{"kind":"text","from":"Exporter","to":"Exporter en CSV","loc":{"tag":"button","text":"Exporter","sel":"button"}}"""),
            C("s", """{"kind":"style","prop":"color","value":"red","was":"#555","rule":{"sel":".kpi .kpi__label"},"loc":{"tag":"span","sel":"span"}}"""),
            C("k", """{"kind":"style","prop":"padding","value":"12px","was":"8px","loc":{"tag":"div","cls":"kpi ng-star-inserted","sel":"div"}}"""),
            C("m", """{"kind":"text","from":"Total","to":"Somme","loc":{"tag":"b","text":"Total","sel":"b"}}"""),
            C("n", """{"kind":"text","from":"Chargé 12 lignes","to":"x","loc":{"tag":"p","text":"Chargé 12 lignes","sel":"p"}}"""),   // data the app loads: nowhere
        };
        foreach (var k in files.Keys.ToList()) files[k] = CanvasWindow.Bytes(files[k]);   // as Computah keeps them: their bytes
        var pl = CanvasWindow.Places(changes, files, root);
        Assert.Equal(" Source: src/app/releve/couts.component.html:2 has \"Coûts\": that's the edit.", pl["t"]);
        Assert.Contains("src/assets/i18n/fr.json:1", pl["i"]);
        Assert.Contains("translation", pl["i"]);
        Assert.Equal(" Its rule .kpi__label: src/app/dashboard/kpi.component.scss:3.", pl["s"]);
        Assert.Equal(" Its rule .kpi: src/app/dashboard/kpi.component.scss:1.", pl["k"]);   // not .kpi-wide, not .kpi__label's &
        Assert.Contains("src/app/a.html:1, src/app/b.html:1", pl["m"]);                          // not "Totaux"
        Assert.False(pl.ContainsKey("n"));
        var p = CanvasWindow.CommitPrompt("58ELEC", "http://localhost:4200/releve", root, changes, null, null, pl);
        Assert.Contains("couts.component.html:2", p);
        Assert.Contains("Don't explore the project", p);
        Assert.Contains("already in the project: reuse them", p);
    }

    [Fact]
    public void What_is_certainly_one_edit_in_the_source_Computah_writes_itself_and_the_rest_goes_to_the_agent()
    {
        var files = new Dictionary<string, string>
        {
            [@"C:\repo\src\app\couts.component.html"] = "<section>\n  <h3 title=\"Coûts du mois\">Coûts</h3>\n  <p>{{ 'Total' }} Heures</p>\n  <img alt=\"Logo\">\n</section>\n",
            [@"C:\repo\src\assets\i18n\fr.json"] = "{ \"EXPORT\": \"Exporter\", \"HINT\": \"Exporter le mois\" }",
            [@"C:\repo\src\app\status.ts"] = "if (s === 'Payé') { }",
            [@"C:\repo\src\app\other.html"] = "<b>Payé</b>",
        };
        foreach (var k in files.Keys.ToList()) files[k] = CanvasWindow.Bytes(files[k]);
        StageChange C(string id, string json, int others = 0) => new()
        {
            Id = id, Label = id, Intent = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!,
            Previews = new() { new StagePreview { Selector = "x", Others = others > 0 ? others : null } },
        };
        var changes = new List<StageChange>
        {
            C("t", """{"kind":"text","from":"Coûts","to":"Coûts réels","loc":{"tag":"h3"}}"""),            // template text, once: written
            C("i", """{"kind":"text","from":"Exporter","to":"Exporter en CSV","loc":{"tag":"button"}}"""),  // a translation's whole value: written
            C("a", """{"kind":"attr","attr":"alt","from":"Logo","to":"Logo 58ELEC","loc":{"tag":"img"}}"""),
            C("p", """{"kind":"text","from":"Payé","to":"Réglé","loc":{"tag":"b"}}"""),                     // also in code (logic): the agent's
            C("h", """{"kind":"text","from":"Heures","to":"Jours","loc":{"tag":"p"}}""", others: 2),         // shown elsewhere too: the agent's
            C("x", """{"kind":"text","from":"Chargé","to":"<b>x</b>","loc":{"tag":"p"}}"""),                // markup: the agent's
            C("s", """{"kind":"style","prop":"color","value":"red","loc":{"tag":"h3"}}"""),                 // styles: the agent's
        };
        var (wrote, done) = CanvasWindow.Direct(changes, files);
        Assert.Equal(new[] { "t", "i", "a" }, done.Select(c => c.Id));
        string U(string path) => System.Text.Encoding.UTF8.GetString(System.Text.Encoding.Latin1.GetBytes(wrote[path]));
        Assert.Equal("<section>\n  <h3 title=\"Coûts du mois\">Coûts réels</h3>\n  <p>{{ 'Total' }} Heures</p>\n  <img alt=\"Logo 58ELEC\">\n</section>\n", U(@"C:\repo\src\app\couts.component.html"));
        Assert.Equal("{ \"EXPORT\": \"Exporter en CSV\", \"HINT\": \"Exporter le mois\" }", U(@"C:\repo\src\assets\i18n\fr.json"));
        Assert.Equal(2, wrote.Count);

        // an Angular inline template and JSX text are the component's markup too; a string in code is not
        var code = new Dictionary<string, string>
        {
            [@"C:\repo\src\app\dashboard.ts"] = "@Component({\n  selector: 'app-dashboard',\n  template: `\n    <h1>Tableau de bord</h1>\n    <button (click)=\"x()\">Exporter</button>\n  `\n})\nexport class Dashboard { label = 'Alertes'; }\n",
            [@"C:\repo\src\pages\Chantiers.tsx"] = "export function Chantiers() {\n  return <div><button className=\"btn\">\n    Nouveau chantier\n  </button></div>;\n}\n",
        };
        var more = new List<StageChange>
        {
            C("ng", """{"kind":"text","from":"Tableau de bord","to":"Tableau de bord des chantiers","loc":{"tag":"h1"}}"""),
            C("jsx", """{"kind":"text","from":"Nouveau chantier","to":"Ajouter un chantier","loc":{"tag":"button"}}"""),
            C("code", """{"kind":"text","from":"Alertes","to":"Alarmes","loc":{"tag":"span"}}"""),
        };
        var (w2, d2) = CanvasWindow.Direct(more, code);
        Assert.Equal(new[] { "ng", "jsx" }, d2.Select(c => c.Id));
        Assert.Contains("<h1>Tableau de bord des chantiers</h1>", w2[@"C:\repo\src\app\dashboard.ts"]);
        Assert.Contains("label = 'Alertes'", w2[@"C:\repo\src\app\dashboard.ts"]);
        Assert.Contains("    Ajouter un chantier\n", w2[@"C:\repo\src\pages\Chantiers.tsx"]);

        // the same words in the nav too: the one in the part's own component (React, from its fibers), the nav's left
        var two = new Dictionary<string, string>
        {
            [@"C:\repo\src\pages\Dashboard.tsx"] = "return <PageHeader><h1>Tableau de bord</h1></PageHeader>;",
            [@"C:\repo\src\components\TopBar.tsx"] = "return <nav><a href=\"/\">Tableau de bord</a></nav>;",
        };
        var t2 = C("t2", """{"kind":"text","from":"Tableau de bord","to":"Synthèse","loc":{"tag":"h1","src":{"names":["PageHeader","Dashboard","RenderedRoute"]}}}""", others: 1);
        var (w3, d3) = CanvasWindow.Direct(new[] { t2 }, two);
        Assert.Single(d3);
        Assert.Equal(new[] { @"C:\repo\src\pages\Dashboard.tsx" }, w3.Keys);
        // as the editor really sends it: the changed run, the Angular dev build's class name
        var ng = new Dictionary<string, string>
        {
            [@"C:\repo\src\app\app.ts"] = "template: `<a routerLink=\"/\">Tableau de bord</a>`",
            [@"C:\repo\src\app\pages\dashboard\dashboard.ts"] = "template: `\n  <button class=\"btn\"><i class=\"icon\"></i> Exporter</button>\n  <h1>Tableau de bord</h1>`",
        };
        var r1 = C("r1", """{"kind":"text","from":"Exporter","to":"Exporter en CSV","html":"<i class=\"icon\"></i> Exporter en CSV","fromRun":" Exporter","toRun":" Exporter en CSV","loc":{"tag":"button"}}""");
        var r2 = C("r2", """{"kind":"text","from":"Tableau de bord","to":"Synthèse","fromRun":"Tableau de bord","toRun":"Synthèse","loc":{"tag":"h1","src":{"names":["_Dashboard"]}}}""", others: 1);
        var (w4, d4) = CanvasWindow.Direct(new[] { r1, r2 }, ng);
        Assert.Equal(new[] { "r1", "r2" }, d4.Select(c => c.Id));
        Assert.Contains("<i class=\"icon\"></i> Exporter en CSV</button>", w4[@"C:\repo\src\app\pages\dashboard\dashboard.ts"]);
        Assert.Contains("<h1>Synth", w4[@"C:\repo\src\app\pages\dashboard\dashboard.ts"]);
        Assert.False(w4.ContainsKey(@"C:\repo\src\app\app.ts"));
        var t3 = C("t3", """{"kind":"text","from":"Tableau de bord","to":"Synthèse","loc":{"tag":"h1","src":{"names":["Widget"]}}}""", others: 1);
        Assert.Empty(CanvasWindow.Direct(new[] { t3 }, two).done);   // no telling which: the agent's
    }

    [Fact]
    public void A_change_that_came_with_its_source_edit_is_committed_as_it_is_without_the_model_again()
    {
        var files = new Dictionary<string, string>
        {
            [@"C:\repo\src\app\kpi.component.scss"] = CanvasWindow.Bytes(".kpi { background: $paper; }\n"),
            [@"C:\repo\src\app\kpi.component.html"] = CanvasWindow.Bytes("<div class=\"kpi\">Coûts</div>\n<div class=\"kpi\">Heures</div>\n"),
        };
        var (_, helper, _) = CanvasWindow.ParseMini("""
            {"reply":"Violet.","change":{"label":"Violet card","previews":[{"selector":".kpi","style":{"background":"#f3eefe"}}],
            "edits":[{"file":"src/app/kpi.component.scss","find":".kpi { background: $paper; }","replace":".kpi { background: $paper; }\n.kpi--violet { background: #f3eefe; }"},
                     {"file":"src/app/kpi.component.html","find":"<div class=\"kpi\">Coûts</div>","replace":"<div class=\"kpi kpi--violet\">Coûts</div>"}]},"callParent":null}
            """);
        Assert.Equal(2, helper!.Edits.Count);
        helper.Id = "v";
        // an edit whose text isn't in the file once: none of that change is written (the agent gets it)
        var stale = new StageChange { Id = "w", Label = "w", Previews = new() { new StagePreview { Selector = ".kpi" } },
            Edits = new() { new StageEdit { File = "src/app/kpi.component.html", Find = "<div class=\"card\">", Replace = "<div class=\"card big\">" } } };
        var (wrote, done) = CanvasWindow.Direct(new[] { helper, stale }, files, @"C:\repo");
        Assert.Equal(new[] { "v" }, done.Select(c => c.Id));
        string U(string p) => System.Text.Encoding.UTF8.GetString(System.Text.Encoding.Latin1.GetBytes(wrote[p]));
        Assert.Equal("<div class=\"kpi kpi--violet\">Coûts</div>\n<div class=\"kpi\">Heures</div>\n", U(@"C:\repo\src\app\kpi.component.html"));
        Assert.Contains(".kpi--violet { background: #f3eefe; }", U(@"C:\repo\src\app\kpi.component.scss"));
        Assert.Contains("\"edits\"", CanvasWindow.MiniPrompt("", "p", "", "", new List<(string, string)>(), "x"));
    }

    [Fact]
    public void Plainly_not_a_look_goes_to_the_parent_without_a_helper_call()
    {
        Assert.True(CanvasWindow.ForParent("why does this total come out wrong?", pointed: true));
        Assert.True(CanvasWindow.ForParent("fix the bug in the export", pointed: true));
        Assert.True(CanvasWindow.ForParent("what does this app do", pointed: false));
        Assert.False(CanvasWindow.ForParent("make this card violet", pointed: true));
        Assert.False(CanvasWindow.ForParent("mets ce titre en gras", pointed: true));
        Assert.False(CanvasWindow.ForParent("rename it to Synthèse", pointed: true));
    }

    [Fact]
    public void The_helpers_answer_is_a_change_a_reply_or_a_call_to_the_parent()
    {
        var (r1, c1, p1) = CanvasWindow.ParseMini("""Sure. {"reply":"Shown in violet.","change":{"label":"Violet card","note":"a kpi--violet modifier in kpi-card.component.scss","previews":[{"selector":".kpi","style":{"background-color":"#f3eefe"}}],"css":null},"callParent":null}""");
        Assert.Equal("Shown in violet.", r1);
        Assert.Equal("Violet card", c1!.Label);
        Assert.Equal("#f3eefe", c1.Previews[0].Style!["background-color"]);
        Assert.Null(p1);
        var (_, c2, p2) = CanvasWindow.ParseMini("""{"reply":"Passing it on.","change":{"label":"x","previews":[{"selector":".a","text":"b"}]},"callParent":{"why":"the total is computed in the service","summary":"the user wants VAT included"}}""");
        Assert.Null(c2);   // a call to the parent never shows a change
        Assert.Equal("the total is computed in the service", p2!.Value.why);
        var (r3, c3, p3) = CanvasWindow.ParseMini("It's the monthly total of hours.");
        Assert.Equal("It's the monthly total of hours.", r3);
        Assert.Null(c3); Assert.Null(p3);
        Assert.Equal((null, null, null), CanvasWindow.ParseMini(null));
    }

    [Fact]
    public void The_brief_is_made_from_the_projects_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "czbrief-" + Path.GetRandomFileName());
        void W(string rel, string text) { var p = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W("package.json", """{ "name": "58elec-web", "dependencies": { "@angular/core": "^17.3.0", "@ngx-translate/core": "15" }, "devDependencies": { } }""");
        W("src/app/app.routes.ts", "export const routes = [ { path: 'releve', component: ReleveComponent }, { path: 'chantiers/:id', component: ChantierComponent } ];");
        W("src/app/releve/couts/couts.component.ts", "@Component({ selector: 'app-couts-main-oeuvre', templateUrl: './couts.component.html' })\nexport class CoutsMainOeuvreComponent {}");
        W("src/styles/_variables.scss", "$brand: #47a2c1;\n$ink: #1f2937;\n");
        W("src/assets/i18n/fr.json", "{}");
        W("node_modules/x/y.component.ts", "@Component({ selector: 'nope' }) export class Nope {}");
        var b = CanvasBrief.Make(root, "58ELEC");
        Assert.Contains("Angular 17.3.0", b.Text);
        Assert.Contains("ngx-translate", b.Text);
        Assert.Contains("/releve → ReleveComponent", b.Text);
        Assert.Contains("<app-couts-main-oeuvre> src/app/releve/couts/couts.component", b.Text);
        Assert.Contains("$brand: #47a2c1", b.Text);
        Assert.Contains("src/assets/i18n/fr.json", b.Text);
        Assert.DoesNotContain("nope", b.Text);
        Assert.Equal(new[] { "src/app/releve/couts/couts.component.ts" }, b.FilesFor(new[] { "CoutsMainOeuvreComponent", "app-couts-main-oeuvre", "app-root" }));
        var prompt = CanvasWindow.MiniPrompt(b.Text, "http://localhost:4200/releve", "<div class=\"kpi\">", "", new List<(string, string)>(), "make it violet");
        Assert.Contains("callParent", prompt);
        Assert.Contains("You never edit files", prompt);
        Directory.Delete(root, true);
    }
}
