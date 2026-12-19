using System.Linq;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A source file's change said as edits of the page (shown at once, before the dev server's rebuild).
public class SurfaceTests
{
    const string F = "Web/src/app/devis/devis.component.html";
    static string M(int n) => $" data-cz-src=\"{F}:{n}\"";

    [Fact]
    public void A_template_change_is_classes_styles_words_an_element_out_and_a_plain_one_in()
    {
        var before =
            $"<div{M(1)} class=\"bar\">\n" +
            $"  <button{M(2)} class=\"cust-button cust-button--success\" (click)=\"add()\"><i{M(3)} class=\"icon-plus\"></i> Nouveau devis</button>\n" +
            $"  <span{M(4)} style=\"color: red; margin: 4px\">Total</span>\n" +
            $"  <p{M(5)}>Old hint</p>\n" +
            "</div>\n";
        var after =
            $"<div{M(1)} class=\"bar\">\n" +
            $"  <button{M(2)} class=\"cust-button cust-button--danger big\" (click)=\"add()\"><i{M(3)} class=\"icon-plus\"></i> Créer un devis</button>\n" +
            $"  <span{M(4)} style=\"color: #F53C56; margin: 4px; font-weight: 700\">Total HT</span>\n" +
            "  <small class=\"hint\">Brouillon</small>\n" +
            "</div>\n";
        var r = Surface.Diff(F, before, after);
        var cls = Assert.Single(r.Ops, o => o.Kind == "class");
        Assert.Equal($"{F}:2", cls.Mark);
        Assert.Equal(new[] { "cust-button--danger", "big" }, cls.Add);
        Assert.Equal(new[] { "cust-button--success" }, cls.Remove);
        var words = r.Ops.Where(o => o.Kind == "text").ToList();
        Assert.Contains(words, o => o.Mark == $"{F}:2" && o.Index == 0 && o.Value == "Créer un devis");
        Assert.Contains(words, o => o.Mark == $"{F}:4" && o.Value == "Total HT");
        var st = Assert.Single(r.Ops, o => o.Kind == "style");
        Assert.Equal("#F53C56", st.Set!["color"]);
        Assert.Equal("700", st.Set["font-weight"]);
        Assert.False(st.Set.ContainsKey("margin"));
        Assert.Contains(r.Ops, o => o.Kind == "hide" && o.Mark == $"{F}:5");
        var ins = Assert.Single(r.Ops, o => o.Kind == "insert");
        Assert.Equal($"{F}:4", ins.Mark);
        Assert.Equal("after", ins.Where);
        Assert.Equal("<small class=\"hint\">Brouillon</small>", ins.Html);
        Assert.False(r.Partial);
    }

    [Fact]
    public void Marks_only_and_bindings_are_not_shown_before_the_rebuild()
    {
        var before = "<div class=\"bar\">\n  <b>Hi</b>\n</div>\n";
        var marked = $"<div{M(1)} class=\"bar\">\n  <b{M(2)}>Hi</b>\n</div>\n";
        Assert.True(Surface.Diff(F, before, marked).Empty);
        var bound = $"<div{M(1)} class=\"bar\" [class.on]=\"x\">\n  <b{M(2)}>Hi {{{{ name }}}}</b>\n</div>\n";
        var r = Surface.Diff(F, marked, bound);
        Assert.Empty(r.Ops);
        Assert.True(r.Partial);
        // a component put in: the rebuild
        var comp = $"<div{M(1)} class=\"bar\">\n  <b{M(2)}>Hi</b>\n  <app-badge></app-badge>\n</div>\n";
        var rc = Surface.Diff(F, marked, comp);
        Assert.DoesNotContain(rc.Ops, o => o.Kind == "insert");
        Assert.True(rc.Partial);
        // an unmarked tag that was there already (ng-container) is not new
        var ng = $"<div{M(1)} class=\"bar\">\n  <ng-container *ngIf=\"x\"><b{M(2)}>Hi</b></ng-container>\n</div>\n";
        Assert.DoesNotContain(Surface.Diff(F, ng, ng.Replace(">Hi<", ">Hey<")).Ops, o => o.Kind == "insert");
    }

    [Fact]
    public void A_components_stylesheet_reaches_its_own_elements_only()
    {
        var before = "$danger: #F53C56;\n.toolbar {\n  display: flex;\n  .export { background: #16A34A; color: white; }\n  &:hover { opacity: 1; }\n}\n@media (max-width: 600px) { .toolbar { display: block; } }\n";
        var after = "$danger: #F53C56;\n.toolbar {\n  display: flex;\n  .export { background: $danger; color: white; } // the danger colour\n  &:hover { opacity: .9; }\n}\n@media (max-width: 600px) { .toolbar { display: grid; } }\n";
        var r = Surface.Diff("Web/src/app/devis/devis.component.scss", before, after, F);
        Assert.Contains($".toolbar .export:is([data-cz-src^=\"{F}:\"]){{background:#F53C56}}", r.Css);
        Assert.Contains($".toolbar:hover:is([data-cz-src^=\"{F}:\"]){{opacity:.9}}", r.Css);
        Assert.Contains($"@media (max-width: 600px){{.toolbar:is([data-cz-src^=\"{F}:\"]){{display:grid}}}}", r.Css);
        Assert.DoesNotContain("color:white", r.Css);
        // a global stylesheet: as it is
        var g = Surface.Diff("Web/src/styles.css", ".export { background: green; }", ".export { background: #F53C56; }\n.export::before { content: \"+\"; }");
        Assert.Contains(".export{background:#F53C56}", g.Css);
        Assert.Contains(".export::before{content:\"+\"}", g.Css);
        // :host is the rebuild's
        Assert.Null(Surface.Scope(":host .a", F));
        Assert.Equal($".a::before:is([data-cz-src^=\"{F}:\"])".Replace("::before:is", ":is").Replace("\"])", "\"])::before"), Surface.Scope(".a::before", F));
    }

    [Fact]
    public void The_rebuild_is_in_when_its_server_says_it_finished_not_when_it_goes_quiet()
    {
        // the owner's app: seconds of silence between the start of a build and its end
        Assert.False(CanvasWindow.BuildDone("Component update sent to client(s).\n> Changes detected. Rebuilding...\n√ Changes detected. Rebuilding...\n"));
        Assert.True(CanvasWindow.BuildDone("> Changes detected. Rebuilding...\n\u001b[32mmain.js\u001b[39m | 388.00 kB\nApplication bundle generation complete. [5.818 seconds]\n\nComponent update sent to client(s).\n"));
        Assert.True(CanvasWindow.BuildDone("> Changes detected. Rebuilding...\nNo output file changes.\n"));
        // it failed: not in (the page keeps the change)
        Assert.False(CanvasWindow.BuildDone("> Changes detected. Rebuilding...\nX [ERROR] TS2322: Type 'string' is not assignable\n"));
        // Vite, webpack, a server that says nothing of its builds
        Assert.True(CanvasWindow.BuildDone("12:01:02 [vite] hmr update /src/App.vue\n"));
        Assert.False(CanvasWindow.BuildDone("<i> [webpack-dev-server] ...\nwebpack compiling...\n"));
        Assert.True(CanvasWindow.BuildDone("127.0.0.1 - - [05/Dec/2026 22:10:01] \"GET / HTTP/1.1\" 200 -\n"));
    }

    [Fact]
    public void A_string_the_code_shows_is_changed_where_the_page_shows_it()
    {
        var before = "export class DevisComponent {\n  title = 'Gestion commerciale';\n  cls = 'btn';\n  run() { return this.api.get('/api/devis'); }\n}\n";
        var after = "export class DevisComponent {\n  title = 'Gestion des devis';\n  cls = 'btn';\n  run() { return this.api.get('/api/devis'); }\n}\n";
        var r = Surface.Diff("Web/src/app/devis/devis.component.ts", before, after);
        var lit = Assert.Single(r.Ops);
        Assert.Equal("literal", lit.Kind);
        Assert.Equal("Gestion commerciale", lit.From);
        Assert.Equal("Gestion des devis", lit.To);
        Assert.False(r.Partial);
        // logic changed: the rebuild
        var logic = Surface.Diff("Web/src/app/devis/devis.component.ts", before, before.Replace("return this.api", "if (!this.ok) return; return this.api"));
        Assert.Empty(logic.Ops);
        Assert.True(logic.Partial);
        // a class list or a key is not words
        var keys = Surface.Diff("Web/src/app/devis/devis.component.ts", before, before.Replace("'btn'", "'btn btn-danger'"));
        Assert.Empty(keys.Ops);
    }
}
