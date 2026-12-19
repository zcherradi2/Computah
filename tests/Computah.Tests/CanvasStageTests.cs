using System.IO;
using System.Linq;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The app canvas's stage: staged edits are written into the project all or none, exactly, and restored exactly.
public class CanvasStageTests
{
    static string Tmp()
    {
        var d = Path.Combine(Path.GetTempPath(), "czstage-" + Path.GetRandomFileName());
        Directory.CreateDirectory(d);
        return d;
    }
    static string? Read(string p) => File.Exists(p) ? File.ReadAllText(p) : null;
    static void Write(string p, string t) => File.WriteAllText(p, t);

    static StageChange Change(string id, params (string file, string find, string replace)[] edits) =>
        new() { Id = id, Label = id, Edits = edits.Select(e => new StageEdit { File = e.file, Find = e.find, Replace = e.replace }).ToList() };

    [Fact]
    public void Parse_reads_the_agents_file_gives_ids_and_reports_bad_json()
    {
        var (s, err) = CanvasStage.Parse("""{"changes":[{"label":"Violet card","edits":[{"file":"a.scss","find":"x","replace":"y"}]},{"id":"t","label":"t"},{"id":"t"}]}""");
        Assert.Null(err);
        Assert.Equal(new[] { "Violet card", "t", "t-2" }, s!.Changes.Select(c => c.Id));
        Assert.Equal("t", s.Changes[2].Label);
        var (bad, why) = CanvasStage.Parse("{\"changes\": [ {\"id\": \"a\", } ");
        Assert.Null(bad);
        Assert.NotNull(why);
        Assert.Empty(CanvasStage.Parse("  ").stage!.Changes);
    }

    [Fact]
    public void Commit_writes_all_edits_in_order_keeping_line_endings_and_restore_puts_them_back()
    {
        var root = Tmp();
        Write(Path.Combine(root, "card.html"), "<div class=\"kpi\">\r\n  <span>Coût moyen / jour</span>\r\n</div>\r\n");
        Directory.CreateDirectory(Path.Combine(root, "styles"));
        Write(Path.Combine(root, "styles", "card.scss"), ".kpi {\n  color: red;\n}\n");
        var changes = new[]
        {
            Change("violet", ("card.html", "<div class=\"kpi\">\n  <span>Coût moyen", "<div class=\"kpi kpi--moyenne\">\n  <span>Coût moyen"),
                             ("styles/card.scss", ".kpi {", ".kpi--moyenne { background: #f3eefe; }\n.kpi {")),
            Change("words", ("card.html", "Coût moyen / jour", "Coût moyen par jour")),
        };
        var (commit, problem) = CanvasStage.Commit(root, changes, Read, Write);
        Assert.Null(problem);
        Assert.Equal("<div class=\"kpi kpi--moyenne\">\r\n  <span>Coût moyen par jour</span>\r\n</div>\r\n", File.ReadAllText(Path.Combine(root, "card.html")));
        Assert.StartsWith(".kpi--moyenne { background: #f3eefe; }\n.kpi {", File.ReadAllText(Path.Combine(root, "styles", "card.scss")));
        Assert.Equal(2, commit!.Files.Count);

        var (ok, moved) = CanvasStage.Restore(commit, Read, Write, File.Delete);
        Assert.True(ok); Assert.Empty(moved);
        Assert.Equal("<div class=\"kpi\">\r\n  <span>Coût moyen / jour</span>\r\n</div>\r\n", File.ReadAllText(Path.Combine(root, "card.html")));
        Assert.Equal(".kpi {\n  color: red;\n}\n", File.ReadAllText(Path.Combine(root, "styles", "card.scss")));
    }

    [Fact]
    public void Nothing_is_written_when_one_edit_does_not_apply()
    {
        var root = Tmp();
        Write(Path.Combine(root, "a.ts"), "const a = 1;\nconst b = 1;\n");
        Write(Path.Combine(root, "b.ts"), "x\n");
        var (commit, problem) = CanvasStage.Commit(root, new[] { Change("ok", ("b.ts", "x", "y")), Change("twice", ("a.ts", "= 1;", "= 2;")) }, Read, Write);
        Assert.Null(commit);
        Assert.Contains("2 times", problem);
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(root, "b.ts")));
        Assert.Contains("isn't in a.ts", CanvasStage.Problem(root, Change("gone", ("a.ts", "const c", "const d")), Read));
        Assert.Contains("isn't in the project folder", CanvasStage.Problem(root, Change("out", ("..\\evil.ts", "a", "b")), Read));
        Assert.Contains("doesn't exist", CanvasStage.Problem(root, Change("nofile", ("nope.ts", "a", "b")), Read));
    }

    [Fact]
    public void A_change_already_in_the_project_is_said_and_a_new_file_is_made_and_removed_on_restore()
    {
        var root = Tmp();
        Write(Path.Combine(root, "a.css"), ".x { color: blue; }\n");
        Assert.Contains("already in a.css", CanvasStage.Problem(root, Change("done", ("a.css", ".x { color: red; }", ".x { color: blue; }")), Read));
        var (commit, problem) = CanvasStage.Commit(root, new[] { Change("new", ("parts/badge.css", "", ".badge { color: teal; }\n")) }, Read, Write);
        Assert.Null(problem);
        Assert.True(File.Exists(Path.Combine(root, "parts", "badge.css")));
        Assert.True(CanvasStage.Restore(commit!, Read, Write, File.Delete).ok);
        Assert.False(File.Exists(Path.Combine(root, "parts", "badge.css")));
    }

    [Fact]
    public void Restore_refuses_when_a_file_changed_since_the_commit()
    {
        var root = Tmp();
        var f = Path.Combine(root, "a.html");
        Write(f, "<b>Hi</b>\n");
        var (commit, _) = CanvasStage.Commit(root, new[] { Change("w", ("a.html", "Hi", "Hello")) }, Read, Write);
        Write(f, "<b>Hello</b>\n<i>the user's own edit</i>\n");
        var (ok, moved) = CanvasStage.Restore(commit!, Read, Write, File.Delete);
        Assert.False(ok);
        Assert.Equal(new[] { f }, moved);
        Assert.Contains("the user's own edit", File.ReadAllText(f));
    }

    [Fact]
    public void Writing_and_reading_the_stage_and_commit_round_trip()
    {
        var s = new StageFile { Changes = { new StageChange { Id = "a", Label = "A", Css = ".x{color:red}", Previews = { new StagePreview { Selector = ".x", Text = "Hé <b>" } }, Edits = { new StageEdit { File = "x.html", Find = "a\"b", Replace = "c" } } } } };
        var back = CanvasStage.Parse(CanvasStage.Write(s)).stage!;
        Assert.Equal("Hé <b>", back.Changes[0].Previews[0].Text);
        Assert.Equal("a\"b", back.Changes[0].Edits[0].Find);
        Assert.Contains("Hé <b>", CanvasStage.Write(s));   // readable for the agent (no \u escapes)
        var c = new StageCommit { Changes = s.Changes, Files = { new StageFileState { Path = "p", Before = null, After = "x" } } };
        Assert.Null(CanvasStage.ReadCommit(CanvasStage.WriteCommit(c))!.Files[0].Before);
    }

    [Fact]
    public void Actions_become_previews_computed_by_computah_and_one_diff_prompt_at_commit()
    {
        System.Text.Json.Nodes.JsonObject J(string j) => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(j)!;
        var text = J("""{"kind":"text","rid":1,"from":"Coût moyen / jour","to":"Coût moyen par jour","loc":{"tag":"span","cls":"kpi__label","text":"Coût moyen / jour","sel":"app-card > div > span","src":{"comps":["app-card"],"names":["CardComponent"]}}}""");
        var pv = CanvasWindow.PreviewOf(text)!.Value;
        Assert.Equal("app-card > div > span", pv.previews[0].Selector);
        Assert.Equal("Coût moyen par jour", pv.previews[0].Text);
        var style = J("""{"kind":"style","prop":"background-color","value":"rgb(243, 238, 254)","was":"rgb(255, 255, 255)","loc":{"tag":"div","sel":"app-card > div"}}""");
        Assert.Equal("rgb(243, 238, 254)", CanvasWindow.PreviewOf(style)!.Value.previews[0].Style!["background-color"]);
        var all = J("""{"kind":"style","prop":"color","value":"red","all":true,"rule":{"sel":".kpi__label"},"loc":{"tag":"span","sel":"x"}}""");
        Assert.Equal(".kpi__label { color: red !important; }", CanvasWindow.PreviewOf(all)!.Value.css);
        var rm = J("""{"kind":"remove","loc":{"tag":"div","sel":"main > div:nth-of-type(2)"}}""");
        Assert.True(CanvasWindow.PreviewOf(rm)!.Value.previews[0].Hide);
        var mv = J("""{"kind":"move","loc":{"tag":"div","sel":".a"},"where":{"parent":{"sel":"main"},"ref":{"sel":".b"},"after":false},"changes":["moved"]}""");
        Assert.Equal(".b", CanvasWindow.PreviewOf(mv)!.Value.previews[0].Before);
        var add = J("""{"kind":"add","html":"<span class=\"badge\">Nouveau</span>","where":{"parent":{"sel":"header"},"ref":{"sel":"header > h1"},"after":true}}""");
        var ap = CanvasWindow.PreviewOf(add)!.Value.previews[0];
        Assert.Equal("header > h1", ap.After); Assert.Contains("Nouveau", ap.Insert);
        Assert.Null(CanvasWindow.PreviewOf(J("""{"kind":"text","from":"a","to":"b","loc":{"tag":"span"}}""")));   // no selector: the editor's own preview stays

        var p = CanvasWindow.CommitPrompt("58ELEC", "http://localhost:4200/releve", @"C:epo\Web", new[]
        {
            new StageChange { Id = "a", Label = "words", Intent = text },
            new StageChange { Id = "b", Label = "Violet card", Note = "a kpi--moyenne modifier in couts.component.scss", Css = ".kpi { background: #f3eefe }" },
        });
        Assert.Contains("Make the identical effect in the project's source", p);
        Assert.Contains("from \"Coût moyen / jour\" to \"Coût moyen par jour\"", p);
        Assert.Contains("component CardComponent", p);
        Assert.Contains("2. Violet card: a kpi--moyenne modifier", p);
        Assert.Contains("#f3eefe", p);
    }
}
