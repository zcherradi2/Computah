using System;
using System.IO;
using System.Linq;
using System.Text;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The app canvas's image of a project: a git worktree, its elements marked by where they are, edited there exactly,
/// and merged into the repository at Commit.
public class CanvasMirrorTests
{
    static string U(string s) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(s));   // a file as its bytes
    static string Back(string s) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(s));

    [Fact]
    public void Templates_are_marked_where_each_element_is_and_unmarked_exactly()
    {
        var ng = "@Component({\n  selector: 'app-x',\n  template: `\n    <ng-container><h1 class=\"t\">Tableau</h1></ng-container>\n    <!-- <p>old</p> -->\n    <button (click)=\"go()\" [disabled]=\"x > 1\">Go</button>\n  `\n})\nexport class X { a = 1 < 2; }\n";
        var m = CanvasMirror.Marked("src/app/x.ts", ng);
        Assert.Contains("<h1 data-cz-src=\"src/app/x.ts:1\" class=\"t\">", m);
        Assert.Contains("<button data-cz-src=\"src/app/x.ts:2\" (click)", m);
        Assert.Contains("<ng-container>", m);
        Assert.Contains("<!-- <p>old</p> -->", m);
        Assert.Equal(ng, CanvasMirror.Unmarked(m));
        Assert.Equal(m, CanvasMirror.Marked("src/app/x.ts", m));   // marked once

        var jsx = "export function A() {\n  const [s, set] = useState<string>('');\n  for (let i=0; i<n.length; i++) {}\n  return (<div className=\"a\">{s && <span>Hi</span>}<Card title=\"x\" /></div>);\n}\n";
        var mj = CanvasMirror.Marked("src/A.tsx", jsx);
        Assert.Contains("<div data-cz-src=\"src/A.tsx:1\" className", mj);
        Assert.Contains("<span data-cz-src=\"src/A.tsx:2\">", mj);
        Assert.Contains("useState<string>", mj);
        Assert.Contains("i<n.length", mj);
        Assert.Contains("<Card title", mj);   // components: their own file marks their elements
        Assert.Equal(jsx, CanvasMirror.Unmarked(mj));
    }

    [Fact]
    public void A_marked_element_is_edited_exactly_where_it_is()
    {
        var t = CanvasMirror.Marked("a.html", U("<section>\n  <div class=\"k\"><i class=\"ic\"></i> Coûts <b>{{ n }}</b></div>\n  <img src=\"l.png\" alt=\"Logo\">\n  <p>Note</p>\n</section>\n"));
        var div = CanvasMirror.Find("a.html", t, "a.html:2")!;
        Assert.Equal("div", div.Name);
        var t1 = CanvasMirror.SetText(t, div, "Coûts", "Coûts réels")!;
        Assert.Contains("</i> Coûts réels <b", Back(CanvasMirror.Unmarked(t1)));
        Assert.Null(CanvasMirror.SetText(t, div, "n", "m"));   // inside a binding: not its own words
        var img = CanvasMirror.Find("a.html", t1, "a.html:5")!;
        Assert.Equal("img", img.Name);
        var t2 = CanvasMirror.SetAttr(t1, img, "alt", "Logo Volta", false)!;
        Assert.Contains("alt=\"Logo Volta\"", t2);
        var t3 = CanvasMirror.SetStyle(t2, CanvasMirror.Find("a.html", t2, "a.html:2")!, "background-color", "#eef", false)!;
        Assert.Contains("<div style=\"background-color: #eef\" data-cz-src=\"a.html:2\" class=\"k\">", t3);
        var t4 = CanvasMirror.Remove(t3, CanvasMirror.Find("a.html", t3, "a.html:6")!);
        Assert.DoesNotContain("Note", t4);
        Assert.Equal("<section>\n  <div style=\"background-color: #eef\" class=\"k\"><i class=\"ic\"></i> Coûts réels <b>{{ n }}</b></div>\n  <img src=\"l.png\" alt=\"Logo Volta\">\n</section>\n", Back(CanvasMirror.Unmarked(t4)));
        var t5 = CanvasMirror.Duplicate(t4, CanvasMirror.Find("a.html", t4, "a.html:5")!);
        Assert.Equal(2, CanvasMirror.Unmarked(t5).Split("<img").Length - 1);

        var j = CanvasMirror.Marked("B.tsx", "return <div><button className=\"btn\">Go</button></div>;");
        var b = CanvasMirror.Find("B.tsx", j, "B.tsx:2")!;
        Assert.Contains("style={{ color: 'red' }}", CanvasMirror.SetStyle(j, b, "color", "red", true));
        Assert.Contains("className=\"btn big\"", CanvasMirror.SetAttr(j, b, "class", "btn big", true));
    }

    [Fact]
    public void A_part_moved_among_its_neighbours_moves_in_the_source_and_an_aspnet_site_is_served()
    {
        var t = CanvasMirror.Marked("public/index.html", "<header>\n  <nav>\n    <a href=\"/\">Persona</a>\n    <a href=\"/faq\">FAQ</a>\n  </nav>\n</header>\n");
        var logo = CanvasMirror.Find("public/index.html", t, "public/index.html:3")!;
        var moved = CanvasMirror.MoveTo("public/index.html", t, logo, "public/index.html:4", true, false)!;
        Assert.Equal("<header>\n  <nav>\n    <a href=\"/faq\">FAQ</a>\n    <a href=\"/\">Persona</a>\n  </nav>\n</header>\n", CanvasMirror.Unmarked(moved));
        Assert.Null(CanvasMirror.MoveTo("public/index.html", t, logo, "public/other.html:2", true, false));   // another file: not by hand

        var d = Path.Combine(Path.GetTempPath(), "czweb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(d, "src", "Site.Api")); Directory.CreateDirectory(Path.Combine(d, "tests", "Site.Tests"));
        File.WriteAllText(Path.Combine(d, "src", "Site.Api", "Site.Api.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
        File.WriteAllText(Path.Combine(d, "tests", "Site.Tests", "Site.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
        try { Assert.Equal("dotnet watch --non-interactive run --project \"src\\Site.Api\\Site.Api.csproj\" -- --urls http://127.0.0.1:5005", CanvasMirror.DevCommand(d, 5005)); }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void A_small_edit_is_undone_exactly_while_the_next_line_changed_too()
    {
        var v0 = "<PageHeader title=\"Tableau de bord\" />\n<button>Exporter</button>\n";
        var v1 = v0.Replace("Exporter", "Exporter en CSV");            // the user's edit
        var v2 = v1.Replace("Tableau de bord", "Synthèse");             // then the agent's, on the line above
        Assert.Equal(("<PageHeader title=\"Synthèse\" />\n<button>Exporter</button>\n", false), CanvasMirror.Merge(v2, v1, v0));   // git refuses adjacent lines: each change on its own
        // several changes of theirs, apart and next to ours: each made on its own
        var s0 = "a\nb\nc\nd\ne\nf\n"; var ours = s0.Replace("b\n", "B\n"); var theirs = s0.Replace("c\n", "C\n").Replace("f\n", "F\n");
        Assert.Equal(("a\nB\nC\nd\ne\nF\n", false), CanvasMirror.Merge(ours, s0, theirs));
        Assert.True(CanvasMirror.Merge(s0.Replace("c\n", "X\n"), s0, theirs).conflict);   // the same line both ways: someone decides
        Assert.Equal("<PageHeader title=\"Synthèse\" />\n<button>Exporter</button>\n", CanvasMirror.Replay(v2, v1, v0));
        Assert.Null(CanvasMirror.Replay("<p>nothing like it</p>", v1, v0));
    }

    [Fact]
    public void Discarding_an_image_never_goes_through_its_links_into_the_repositorys_packages()
    {
        var root = Path.Combine(Path.GetTempPath(), "czlink-" + Guid.NewGuid().ToString("N")[..8]);
        var mods = Path.Combine(root, "repo", "node_modules", "vite"); Directory.CreateDirectory(mods);
        File.WriteAllText(Path.Combine(mods, "index.js"), "x");
        var image = Path.Combine(root, "image"); Directory.CreateDirectory(Path.Combine(image, "src"));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{Path.Combine(image, "node_modules")}\" \"{Path.Combine(root, "repo", "node_modules")}\"") { CreateNoWindow = true, UseShellExecute = false })!.WaitForExit();
        Assert.True(File.Exists(Path.Combine(image, "node_modules", "vite", "index.js")));
        try
        {
            CanvasMirror.Discard(Path.Combine(root, "repo"), image);   // (not a worktree: git refuses, the folder goes anyway)
            Assert.False(Directory.Exists(image));
            Assert.True(File.Exists(Path.Combine(mods, "index.js")), "the repository's packages are untouched");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void A_workspace_opens_on_the_canvas_by_its_web_front_ends()
    {
        var root = Path.Combine(Path.GetTempPath(), "czui-" + Guid.NewGuid().ToString("N")[..8]);
        void W(string rel, string text) { var f = Path.Combine(root, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, text); }
        try
        {
            // a monorepo: an Angular front end, an admin Vite app two levels down, an ASP.NET API, a library without a dev server
            W("Web/package.json", "{\"dependencies\":{\"@angular/core\":\"21\"},\"devDependencies\":{\"@angular/cli\":\"21\"}}");
            W("apps/admin/package.json", "{\"devDependencies\":{\"vite\":\"6\"}}");
            W("Api/src/Api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
            W("libs/ui/package.json", "{\"name\":\"ui\"}");
            W("Web/node_modules/x/package.json", "{\"scripts\":{\"dev\":\"x\"}}");
            var uis = CanvasMirror.UiFolders(root).Select(d => Path.GetRelativePath(root, d)).ToList();
            Assert.Equal(new[] { @"apps\admin", "Web" }, uis);
            Assert.Equal(new[] { Path.Combine(root, "Web") }, CanvasMirror.UiFolders(Path.Combine(root, "Web")));   // a front end itself
            Assert.Equal(new[] { Path.Combine(root, "Api") }, CanvasMirror.UiFolders(Path.Combine(root, "Api")));   // runs by itself (dotnet)
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task A_dev_server_that_says_it_crashed_and_hangs_is_started_once_more()
    {
        var root = Path.Combine(Path.GetTempPath(), "czserve-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        Directory.CreateDirectory(root);
        void W(string rel, string text) => File.WriteAllText(Path.Combine(root, rel), text);
        try
        {
            W("package.json", "{\"scripts\":{\"dev\":\"node dev.js\"}}");
            W("index.html", "<!doctype html><h1>Hi</h1>");
            // the first start: Angular's words when esbuild dies, then it stays without answering; the second serves
            W("dev.js", "const fs=require('fs');const n=(fs.existsSync('tries')?+fs.readFileSync('tries','utf8'):0)+1;fs.writeFileSync('tries',''+n);"
                + "if(n===1){console.log('An unhandled exception occurred: The service was stopped');setInterval(()=>{},1000);}"
                + "else{const p=+process.argv[process.argv.indexOf('--port')+1];require('http').createServer((q,r)=>r.end('ok')).listen(p,'localhost');}");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(root, "s1", home);
            var steps = new List<string>();
            var started = DateTime.UtcNow;
            var url = await m.Serve(60, s => { lock (steps) steps.Add(s); });
            try
            {
                Assert.StartsWith("http://localhost:", url);
                Assert.Contains(steps, s => s.StartsWith("It failed (") && s.Contains("The service was stopped"));
                Assert.True((DateTime.UtcNow - started).TotalSeconds < 40, "the crash was seen, not waited out");
            }
            finally { m.Stop(); }
        }
        finally
        {
            try { foreach (var d in Directory.GetDirectories(home)) CanvasMirror.Discard(root, d); } catch { }
            try { Directory.Delete(root, true); Directory.Delete(home, true); } catch { }
        }
    }

    [Fact]
    public async Task A_server_left_hanging_by_an_earlier_start_is_stopped_and_its_old_output_never_read_as_new()
    {
        var root = Path.Combine(Path.GetTempPath(), "czleft-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        Directory.CreateDirectory(root);
        void W(string rel, string text) => File.WriteAllText(Path.Combine(root, rel), text);
        try
        {
            W("package.json", "{\"scripts\":{\"dev\":\"node dev.js\"}}");
            W("index.html", "<!doctype html><h1>Hi</h1>");
            W("dev.js", "const p=+process.argv[process.argv.indexOf('--port')+1];require('http').createServer((q,r)=>r.end('ok')).listen(p,'localhost');");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(root, "s2", home);
            // an earlier start that hung after a crash, still writing the output file (as a canvas closed while it hung leaves it)
            var hang = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                "/d /s /c \"node -e \"console.log('An unhandled exception occurred: The service was stopped');setInterval(()=>{},1000)\" > \"" + m.ServerLog + "\" 2>&1\"")
                { WorkingDirectory = m.AppDir, UseShellExecute = false, CreateNoWindow = true })!;
            await Task.Delay(1500);
            var steps = new List<string>();
            var url = await m.Serve(60, s => { lock (steps) steps.Add(s); });
            try
            {
                Assert.StartsWith("http://localhost:", url);
                Assert.Contains(steps, s => s.StartsWith("Stopped "));
                Assert.DoesNotContain(steps, s => s.StartsWith("It failed"));
                Assert.True(hang.HasExited, "the hung server was stopped");
            }
            finally { m.Stop(); try { if (!hang.HasExited) hang.Kill(true); } catch { } }
        }
        finally
        {
            try { foreach (var d in Directory.GetDirectories(home)) CanvasMirror.Discard(root, d); } catch { }
            try { Directory.Delete(root, true); Directory.Delete(home, true); } catch { }
        }
    }

    [Fact]
    public void The_image_is_a_worktree_and_commit_merges_its_difference_into_the_repository()
    {
        var root = Path.Combine(Path.GetTempPath(), "czmirror-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        var app = Path.Combine(root, "app");
        Directory.CreateDirectory(Path.Combine(app, "src"));
        void W(string rel, string text) => File.WriteAllBytes(Path.Combine(root, rel.Replace('/', '\\')), Encoding.UTF8.GetBytes(text));
        string R(string rel) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, rel.Replace('/', '\\'))));
        try
        {
            W("app/package.json", "{\"devDependencies\":{\"vite\":\"5\"}}");
            W("app/src/Page.tsx", "export function Page() {\n  return (\n    <main>\n      <h1>Tableau de bord</h1>\n      <p>Coûts</p>\n    </main>\n  );\n}\n");
            W("app/src/other.ts", "export const a = 1;\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            W("app/src/other.ts", "export const a = 2;\n");                 // uncommitted work: the image starts from it too
            var m = CanvasMirror.Open(app, "c1", home);
            Assert.Equal("export const a = 2;\n", Encoding.UTF8.GetString(File.ReadAllBytes(m.Full("app/src/other.ts"))));
            var page = m.Read("app/src/Page.tsx")!;
            Assert.Contains("<h1 data-cz-src=\"app/src/Page.tsx:2\">", page);
            Assert.Empty(m.Changes());                                       // marks aren't changes
            Assert.Equal("npx vite --port 5000 --strictPort", CanvasMirror.DevCommand(m.AppDir, 5000));

            // the user retypes the title on the canvas: the image's file, exactly there
            var e = CanvasMirror.Find("app/src/Page.tsx", page, "app/src/Page.tsx:2")!;
            m.Write("app/src/Page.tsx", CanvasMirror.SetText(page, e, "Tableau de bord", "Synthèse")!);
            Assert.Contains("Tableau de bord", R("app/src/Page.tsx"));        // the repository untouched
            // meanwhile the user edits another line of the same file in their editor
            W("app/src/Page.tsx", R("app/src/Page.tsx").Replace("export function Page() {", "export function Page(): JSX.Element {"));
            var done = m.Reflect();
            Assert.Single(done);
            Assert.False(done[0].Conflict);
            Assert.Equal("export function Page(): JSX.Element {\n  return (\n    <main>\n      <h1>Synthèse</h1>\n      <p>Coûts</p>\n    </main>\n  );\n}\n", R("app/src/Page.tsx"));
            var prev = m.Advance(done);
            Assert.Empty(m.Changes());
            m.ResetTo(prev);                                                 // a commit restored: pending again
            Assert.Single(m.Changes());
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }

    /// A clash (the user changed the same lines in the project and on the canvas): a dry run writes nothing, a follow says
    /// it (the canvas keeps its own), and the project's side taken as the start lets the next commit write only the canvas's.
    [Fact]
    public void A_clash_is_said_never_half_written_and_merged_from_the_projects_side()
    {
        var root = Path.Combine(Path.GetTempPath(), "czclash-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        void W(string rel, string t) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, t); }
        string R(string rel) => File.ReadAllText(Path.Combine(root, rel.Replace('/', '\\')));
        try
        {
            W("index.html", "<main>\n  <h1>Hello</h1>\n  <p>Small site</p>\n</main>\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(root, "k1", home);
            var page = m.Read("index.html")!;
            m.Write("index.html", page.Replace(">Hello<", ">Hi<"));
            W("index.html", R("index.html").Replace(">Hello<", ">Hey<"));   // the user, in their editor: the same line
            // following it: a clash, said; the canvas keeps its own
            Assert.False(m.Follow("index.html", out _, out _, out var clash));
            Assert.True(clash);
            Assert.Contains(">Hi<", m.Read("index.html"));
            // a dry run: the clash known, nothing written
            var dry = m.Reflect(new[] { "index.html" }, dryRun: true);
            Assert.True(dry.Single().Conflict);
            Assert.Contains(">Hey<", R("index.html"));
            // merged: the project's text is the start; the canvas's copy has both (as the agent makes it); the commit writes it
            m.SetBase(new[] { ("index.html", (string?)R("index.html")) }, "test");
            m.Write("index.html", m.Read("index.html")!.Replace(">Hi<", ">Hey and hi<"));
            var done = m.Reflect(new[] { "index.html" });
            Assert.False(done.Single().Conflict);
            Assert.Contains(">Hey and hi<", R("index.html"));
            Assert.DoesNotContain("data-cz-src", R("index.html"));
            CanvasMirror.Discard(root, m.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }

    /// The canvas reopened after the project changed while it was closed (an edit, a new file, a deletion): the image
    /// takes it all in before it's shown; a change on the lines the canvas also changed is a clash, said.
    [Fact]
    public void A_reopened_canvas_takes_in_what_the_project_did_meanwhile()
    {
        var root = Path.Combine(Path.GetTempPath(), "czreopen-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        void W(string rel, string t) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, t); }
        string R(string rel) => File.ReadAllText(Path.Combine(root, rel.Replace('/', '\\')));
        try
        {
            W("index.html", "<main>\n  <h1>Hello</h1>\n  <p>Small site</p>\n</main>\n");
            W("about.html", "<p>About</p>\n");
            W("old.html", "<p>Old</p>\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(root, "r1", home);
            m.Write("index.html", m.Read("index.html")!.Replace(">Hello<", ">Hi<"));   // the canvas's own change
            // the canvas closed; the project meanwhile: another line, another file, a new one, a deletion, and the same line
            W("index.html", R("index.html").Replace(">Small site<", ">Big site<"));
            W("about.html", "<p>About us</p>\n");
            W("new.html", "<p>New</p>\n");
            File.Delete(Path.Combine(root, "old.html"));
            var again = CanvasMirror.Open(root, "r1", home);
            Assert.Contains(">Hi<", again.Read("index.html"));          // its own change kept
            Assert.Contains(">Big site<", again.Read("index.html"));    // the project's taken in
            Assert.Contains("About us", again.Read("about.html"));
            Assert.Contains("New", again.Read("new.html"));
            Assert.Null(again.Read("old.html"));
            Assert.Empty(again.Clashed);
            Assert.Empty(again.Drifted());
            // the same line changed in the project too: a clash, the canvas's kept
            W("index.html", R("index.html").Replace(">Hello<", ">Hey<"));
            var third = CanvasMirror.Open(root, "r1", home);
            Assert.Equal(new[] { "index.html" }, third.Clashed);
            Assert.Contains(">Hi<", third.Read("index.html"));
            CanvasMirror.Discard(root, third.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }

    /// A pull with one file still held by another program: the others are followed and the start moves with them (none
    /// of the project's text is left looking like the canvas's own change); the held one follows on its next change.
    [Fact]
    public void A_held_file_in_a_pull_never_leaves_the_others_half_followed()
    {
        var root = Path.Combine(Path.GetTempPath(), "czheld-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        void W(string rel, string t) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, t); }
        try
        {
            W("a.html", "<p>A</p>\n"); W("b.html", "<p>B</p>\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(root, "h1", home);
            W("a.html", "<p>A pulled</p>\n"); W("b.html", "<p>B pulled</p>\n");
            List<(string rel, bool took, string? before, string? after, bool clash)> done;
            using (new FileStream(Path.Combine(root, "b.html"), FileMode.Open, FileAccess.Read, FileShare.None))   // (another program holds it)
                done = m.FollowMany(new[] { "b.html", "a.html" });
            Assert.Contains(done, d => d.rel == "a.html" && d.took);
            Assert.Contains("A pulled", m.Read("a.html"));
            Assert.Empty(m.Changes());   // (a.html followed with its start: not the canvas's change)
            Assert.True(m.Follow("b.html"));   // released: it follows now
            Assert.Contains("B pulled", m.Read("b.html"));
            Assert.Empty(m.Changes());
            CanvasMirror.Discard(root, m.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }

    /// The owner's Angular tree: files deeper than Windows' 260 characters, and templates with a byte-order mark that an
    /// editing tool drops: neither is a change, and Commit writes nothing for them (it "committed" 14 such files, again
    /// and again, and the change on the canvas stayed).
    [Fact]
    public void Long_paths_and_a_dropped_byte_order_mark_are_not_changes()
    {
        var root = Path.Combine(Path.GetTempPath(), "czmirror-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        var deep = "app/src/" + string.Join("/", Enumerable.Range(0, 6).Select(i => "a-rather-long-folder-name-for-a-component-" + i)) + "/x.component.html";
        void W(string rel, byte[] b) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(@"\\?\" + f)!); File.WriteAllBytes(@"\\?\" + f, b); }
        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        try
        {
            W("app/package.json", Encoding.UTF8.GetBytes("{\"devDependencies\":{\"vite\":\"5\"}}"));
            W("app/src/card.component.html", bom.Concat(Encoding.UTF8.GetBytes("<div class=\"card\">\n  <p>Coûts</p>\n</div>\n")).ToArray());
            W(deep, Encoding.UTF8.GetBytes("<section>\n  <h2>Deep</h2>\n</section>\n"));
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(Path.Combine(root, "app"), "c2", home);
            Assert.Contains("Deep", m.AtBase(deep));
            Assert.Empty(m.Changes());
            // a tool rewrites the template without its BOM (and changes nothing else)
            var card = m.Read("app/src/card.component.html")!;
            Assert.StartsWith("\u00EF\u00BB\u00BF", card);
            m.Write("app/src/card.component.html", card[3..]);
            Assert.Empty(m.Changes());
            // a real change in it: the project's file gets it with its own BOM kept
            m.Write("app/src/card.component.html", card[3..].Replace("Co\u00C3\u00BBts", "Co\u00C3\u00BBts totaux"));
            var done = m.Reflect();
            Assert.Single(done);
            Assert.True(done[0].Written);
            var repoBytes = File.ReadAllBytes(Path.Combine(root, "app", "src", "card.component.html"));
            Assert.Equal(bom, repoBytes[..3]);
            Assert.Equal("<div class=\"card\">\n  <p>Coûts totaux</p>\n</div>\n", Encoding.UTF8.GetString(repoBytes[3..]));
            m.Advance(done);
            Assert.Empty(m.Changes());
            CanvasMirror.Discard(root, m.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }

    [Fact]
    public void A_commit_of_the_lists_files_reads_their_starts_at_once_and_leaves_the_rest()
    {
        var root = Path.Combine(Path.GetTempPath(), "czmirror-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        void W(string rel, string t) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllBytes(f, Encoding.UTF8.GetBytes(t)); }
        try
        {
            W("app/package.json", "{\"devDependencies\":{\"vite\":\"5\"}}");
            for (var i = 0; i < 40; i++) W($"app/src/c{i}.component.html", $"<div class=\"c{i}\">\n  <p>Part {i}</p>\n</div>\n");
            W("app/src/détail.component.html", "<p>Détail</p>\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            var m = CanvasMirror.Open(Path.Combine(root, "app"), "c3", home);
            // every template marked in the image: none of them a change
            Assert.Empty(m.Changes());
            var starts = m.AtBaseMany(new[] { "app/src/c3.component.html", "app/src/détail.component.html", "app/src/none.html" });
            Assert.Contains("Part 3", starts["app/src/c3.component.html"]);
            Assert.Contains("tail", starts["app/src/détail.component.html"]);
            Assert.Null(starts["app/src/none.html"]);
            // two files changed; the list names one: only it goes to the project, the other stays in the image
            var a = m.Read("app/src/c3.component.html")!; m.Write("app/src/c3.component.html", a.Replace("Part 3", "Part three"));
            var b = m.Read("app/src/c7.component.html")!; m.Write("app/src/c7.component.html", b.Replace("Part 7", "Part seven"));
            var done = m.Reflect(new[] { "app/src/c3.component.html" });
            Assert.Equal("app/src/c3.component.html", Assert.Single(done).Rel);
            Assert.Contains("Part three", File.ReadAllText(Path.Combine(root, "app", "src", "c3.component.html")));
            Assert.Contains("Part 7", File.ReadAllText(Path.Combine(root, "app", "src", "c7.component.html")));
            m.Advance(done);
            Assert.Equal("app/src/c7.component.html", Assert.Single(m.Changes()).rel);   // what the check after a commit finds
            CanvasMirror.Discard(root, m.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }
}
