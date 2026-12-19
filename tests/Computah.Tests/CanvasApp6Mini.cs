using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Assist;
using Xunit;
using Xunit.Abstractions;

namespace Computah.Tests;

/// Round 6 scorer: the mini chat's helper answer as a small model really writes it, the keyword filter in English and
/// French, and the brief on a realistic Angular/nx workspace. Failing asserts are product bugs (kept as regressions).
public class CanvasApp6Mini
{
    readonly ITestOutputHelper o;
    public CanvasApp6Mini(ITestOutputHelper o) { this.o = o; }
    static readonly string Dir = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath();

    // ---------- the helper's answer, as Haiku writes it ----------

    [Fact]
    public void A_fenced_answer_is_read()
    {
        var (r, c, p) = CanvasWindow.ParseMini("```json\n{\"reply\":\"Titre en bleu.\",\"change\":{\"label\":\"Titre bleu\",\"note\":\"page-header.component.scss\",\"previews\":[{\"selector\":\"app-dashboard .page-title\",\"style\":{\"color\":\"#1d4ed8\"}}],\"css\":null},\"callParent\":null}\n```");
        Assert.Equal("Titre en bleu.", r); Assert.NotNull(c); Assert.Null(p);
    }

    [Fact]
    public void An_answer_followed_by_a_remark_with_braces_is_still_the_change()
    {
        // small models often add a line after the JSON; a brace in it moves LastIndexOf('}')
        var raw = "{\"reply\":\"Shown in violet.\",\"change\":{\"label\":\"Violet card\",\"note\":\"kpi-card.component.scss\",\"previews\":[{\"selector\":\".kpi\",\"style\":{\"background-color\":\"#f3eefe\"}}],\"css\":null},\"callParent\":null}\n\nNote: at commit, use the `.kpi { }` rule in kpi-card.component.scss.";
        var (r, c, _) = CanvasWindow.ParseMini(raw);
        Assert.NotNull(c);
        Assert.DoesNotContain("\"previews\"", r ?? "");   // never raw JSON in the user's chat
    }

    [Fact]
    public void A_number_in_a_style_is_still_the_change()
    {
        var raw = "{\"reply\":\"Plus gras.\",\"change\":{\"label\":\"Titre en gras\",\"note\":\"page-header.component.scss\",\"previews\":[{\"selector\":\".page-title\",\"style\":{\"font-weight\":700,\"opacity\":1}}],\"css\":null},\"callParent\":null}";
        var (r, c, _) = CanvasWindow.ParseMini(raw);
        Assert.NotNull(c);
        Assert.DoesNotContain("\"previews\"", r ?? "");
    }

    [Fact]
    public void A_cut_off_answer_goes_to_the_parent_not_to_the_user_as_JSON()
    {
        // max tokens reached mid-answer: no closing brace at the end
        var raw = "{\"reply\":\"Je le montre.\",\"change\":{\"label\":\"Cartes KPI arrondies\",\"note\":\"kpi-card.component.scss\",\"previews\":[{\"selector\":\".kpi\",\"style\":{\"border-radius\":\"16px\"}},{\"selector\":\".kpi__value\",\"style\":{\"font-size\":\"24px\"";
        var (r, c, p) = CanvasWindow.ParseMini(raw);
        // either the parent takes it (all null) or a clean reply: never the raw JSON shown as the answer
        Assert.False(r != null && r.Contains("\"previews\""), "the user would read: " + r);
    }

    [Fact]
    public void A_camelCase_style_shows_on_the_canvas()
    {
        // the prompt's example is {"property": "value"}: a JS-minded model writes backgroundColor; the layer uses setProperty
        var raw = "{\"reply\":\"Fond violet.\",\"change\":{\"label\":\"Fond violet\",\"note\":\"x\",\"previews\":[{\"selector\":\".kpi\",\"style\":{\"backgroundColor\":\"#f3eefe\",\"borderRadius\":\"12px\"}}]},\"callParent\":null}";
        var (_, c, _) = CanvasWindow.ParseMini(raw);
        Assert.NotNull(c);
        Assert.All(c!.Previews[0].Style!.Keys, k => Assert.True(k == k.ToLowerInvariant(), "style key the layer can't set: " + k));
    }

    [Fact]
    public void A_change_and_a_call_to_the_parent_both_null_but_a_reply_is_a_reply()
    {
        var (r, c, p) = CanvasWindow.ParseMini("{\"reply\":\"C'est le total des heures du mois.\",\"change\":null,\"callParent\":null}");
        Assert.Equal("C'est le total des heures du mois.", r); Assert.Null(c); Assert.Null(p);
    }

    // ---------- the keyword filter (true = straight to the parent, no helper call) ----------

    public static IEnumerable<object[]> Routing => new[]
    {
        // a look, pointed at a part: the helper
        new object[] { "mets ce bouton en rouge", true, false },
        new object[] { "make this card violet", true, false },
        new object[] { "supprime cette note", true, false },
        // a look, nothing pointed at: the helper (it knows the page) — plurals and verbs as people type them
        new object[] { "mets tous les titres en majuscules", false, false },
        new object[] { "agrandis les cartes KPI", false, false },
        new object[] { "make the buttons rounder", false, false },
        new object[] { "change the colors of the header", false, false },
        new object[] { "centrer les boutons", false, false },
        new object[] { "masquer les notes", false, false },
        // plainly the code's: the parent, even when a part is named or pointed at
        new object[] { "corrige le bug de ce bouton", true, true },
        new object[] { "le bouton Exporter plante", false, true },
        new object[] { "the export button doesn't work", true, true },
        new object[] { "les erreurs de build", false, true },
        new object[] { "pourquoi ce total est faux ?", true, true },
        new object[] { "bonjour", false, true },
    };

    [Theory, MemberData(nameof(Routing))]
    public void The_filter_routes_english_and_french(string text, bool pointed, bool toParent)
    {
        Assert.Equal(toParent, CanvasWindow.ForParent(text, pointed));
    }

    // ---------- the brief on a realistic Angular 18 nx workspace ----------

    static string Nx()
    {
        var root = Path.Combine(Path.GetTempPath(), "czbrief6-" + Path.GetRandomFileName().Replace(".", ""));
        void W(string rel, string text) { var p = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
        W("package.json", """{ "name": "@erp/source", "private": true, "dependencies": { "@angular/core": "~18.2.0", "@angular/material": "18.2.0", "@ngx-translate/core": "^15.0.0", "rxjs": "7" }, "devDependencies": { "nx": "19.8.0", "@nx/angular": "19.8.0" } }""");
        W("nx.json", "{}");
        W("apps/erp/project.json", "{}");
        W("apps/erp/src/app/app.routes.ts", """
            import { Route } from '@angular/router';
            export const appRoutes: Route[] = [
              { path: '', pathMatch: 'full', redirectTo: 'dashboard' },
              { path: 'login', loadComponent: () => import('./auth/login.component').then(m => m.LoginComponent) },
              {
                path: '', component: ShellComponent, canActivate: [authGuard],
                children: [
                  { path: 'dashboard', loadComponent: () => import('@erp/dashboard').then((m) => m.DashboardComponent), title: 'Tableau de bord' },
                  { path: 'chantiers', loadChildren: () => import('@erp/chantiers').then((m) => m.CHANTIERS_ROUTES) },
                  { path: 'releve', loadComponent: () => import('@erp/releve') },
                ],
              },
              { path: '**', component: NotFoundComponent },
            ];
            """);
        W("libs/chantiers/src/lib/chantiers.routes.ts", """
            export const CHANTIERS_ROUTES: Routes = [
              { path: '', component: ChantierListComponent },
              { path: ':id', loadComponent: () => import('./chantier-detail/chantier-detail.component').then(m => m.ChantierDetailComponent),
                children: [ { path: 'couts', component: CoutsComponent } ] },
            ];
            """);
        W("apps/erp/src/app/shell/shell.component.ts", "@Component({\n  selector: 'erp-shell',\n  standalone: true,\n  imports: [RouterOutlet, PageHeaderComponent],\n  templateUrl: './shell.component.html',\n})\nexport class ShellComponent {}");
        W("apps/erp/src/app/auth/login.component.ts", "@Component({ selector: 'erp-login', standalone: true, template: `<form>…</form>` })\nexport default class LoginComponent {}");
        W("libs/dashboard/src/lib/dashboard.component.ts", "@Component({ selector: 'erp-dashboard', standalone: true, templateUrl: './dashboard.component.html', styleUrl: './dashboard.component.scss' })\nexport class DashboardComponent {}");
        W("libs/chantiers/src/lib/chantier-detail/chantier-detail.component.ts", "@Component({ selector: 'erp-chantier-detail', standalone: true, templateUrl: './chantier-detail.component.html' })\nexport class ChantierDetailComponent {}");
        W("libs/chantiers/src/lib/couts/couts.component.ts", "@Component({ selector: 'erp-couts', standalone: true, templateUrl: './couts.component.html' })\nexport class CoutsComponent {}");
        // Angular 20 naming (no .component suffix)
        W("libs/shared/ui/src/lib/page-header/page-header.ts", "@Component({ selector: 'erp-page-header', templateUrl: './page-header.html' })\nexport class PageHeader {}");
        for (int i = 0; i < 140; i++)
            W($"libs/feature-{i % 7}/src/lib/widget-{i}/widget-{i}.component.ts", $"@Component({{ selector: 'erp-widget-{i}', standalone: true, templateUrl: './widget-{i}.component.html' }})\nexport class Widget{i}Component {{}}");
        W("libs/shared/theme/src/_variables.scss", "$brand: #1d4ed8;\n$muted: #6b7280;\n$radius: 8px;\n");
        W("apps/erp/src/styles.scss", "@use 'theme';\n:root { --erp-brand: #1d4ed8; --erp-surface: #ffffff; }\n");
        W("apps/erp/public/i18n/fr.json", "{}");
        W("apps/erp/public/i18n/en.json", "{}");
        W("node_modules/@angular/core/x.component.ts", "@Component({ selector: 'nope' }) export class Nope {}");
        W(".nx/cache/123/apps/erp/x.component.ts", "@Component({ selector: 'cached-nope' }) export class CachedNope {}");
        W("dist/apps/erp/main.js", "");
        return root;
    }

    [Fact]
    public void The_brief_of_an_nx_workspace_is_right()
    {
        var root = Nx();
        try
        {
            var b = CanvasBrief.Make(root, "58ELEC");
            File.WriteAllText(Path.Combine(Dir, "r6-brief-nx.md"), b.Text);
            o.WriteLine(b.Text); o.WriteLine($"{b.Text.Length} chars");
            Assert.Contains("Angular 18.2.0", b.Text);
            Assert.Contains("/dashboard → DashboardComponent", b.Text);
            Assert.DoesNotContain("cached-nope", b.Text);                          // nx's cache is not the project
            Assert.Contains("/chantiers/:id", b.Text);                              // a lazy child route under its parent
            Assert.DoesNotMatch(@"(^|[ :;])/:id →", b.Text);                                // never a route without its parent's path
            Assert.Equal(new[] { "libs/shared/ui/src/lib/page-header/page-header.ts" }, b.FilesFor(new[] { "erp-page-header" }));   // Angular 20 file names
            Assert.Contains("--erp-brand", b.Text);                                 // the app's CSS variables
            Assert.True(b.Text.Length < 4000, "brief length " + b.Text.Length);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void The_brief_of_the_app_folder_alone_still_says_what_it_is()
    {
        // the agent opened the canvas with root = the app (apps/erp), as `<canvas-open root>` on an nx app would
        var root = Nx();
        try
        {
            var b = CanvasBrief.Make(Path.Combine(root, "apps", "erp"), "58ELEC");
            o.WriteLine(b.Text);
            Assert.Contains("Angular", b.Text);
            Assert.NotEmpty(b.FilesFor(new[] { "erp-dashboard" }));   // a lib's component (outside the app folder)
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---------- what a helper call carries ----------

    [Fact]
    public void A_typical_helper_call_is_small()
    {
        var root = Nx();
        try
        {
            var b = CanvasBrief.Make(root, "58ELEC");
            var part = "<h2 class=\"page-title\"> \"Tableau de bord\", selector app-dashboard section.row app-page-header header h2 (component PageHeaderComponent in DashboardComponent; inside <app-page-header> in <app-dashboard>); its component's files: libs/shared/ui/src/lib/page-header/page-header.component.ts.\nIts HTML: <h2 _ngcontent-ng-c3=\"\" class=\"page-title\">Tableau de bord</h2>\nIts look: color rgb(17, 24, 39), background rgba(0, 0, 0, 0), font 22px 700, padding 0px, border 0px none rgb(17, 24, 39), radius 0px";
            var p = CanvasWindow.MiniPrompt(b.Text, "http://localhost:4200/dashboard (reached by: tab “Coûts”)", part, "“Pilotage” (was “Tableau de bord”); Colour on the KPI card", new List<(string, string)> { ("mets-le en bleu", "Titre en bleu.") }, "et un peu plus grand");
            File.WriteAllText(Path.Combine(Dir, "r6-mini-prompt.txt"), p);
            o.WriteLine($"{p.Length} chars, ~{p.Length / 3.6:0} tokens (brief {b.Text.Length} chars)");
            Assert.True(p.Length < 12000);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
