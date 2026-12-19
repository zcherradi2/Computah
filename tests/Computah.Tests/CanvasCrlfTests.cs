using System;
using System.IO;
using System.Linq;
using System.Text;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A repository checked out with Windows line endings (Git for Windows' default, core.autocrlf=true: CRLF on disk, LF in
/// git): the canvas's start, its copy and the project must agree, or every commit looks like a clash.
public class CanvasCrlfTests
{
    [Fact]
    public void A_commit_in_a_CRLF_checkout_is_no_clash()
    {
        var root = Path.Combine(Path.GetTempPath(), "czcrlf-" + Guid.NewGuid().ToString("N")[..8]);
        var home = root + "-images";
        void W(string rel, string t) { var f = Path.Combine(root, rel.Replace('/', '\\')); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllBytes(f, Encoding.UTF8.GetBytes(t)); }
        try
        {
            W("app/package.json", "{\"devDependencies\":{\"vite\":\"5\"}}\n");
            W("app/src/main.html", "<div class=\"card\">\n  <p>One</p>\n  <p>Two</p>\n</div>\n");
            W("app/src/other.html", "<section>\n  <h2>Other</h2>\n</section>\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "config core.autocrlf true"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");
            // a fresh checkout, as on a machine with the default: CRLF on disk
            foreach (var f in Directory.GetFiles(Path.Combine(root, "app"), "*", SearchOption.AllDirectories)) File.Delete(f);
            CanvasMirror.Git(root, "checkout -- .");
            Assert.Contains("\r\n", File.ReadAllText(Path.Combine(root, "app", "src", "main.html")));

            var m = CanvasMirror.Open(Path.Combine(root, "app"), "c1", home);
            Assert.Empty(m.Changes());
            Assert.Empty(m.Drifted());
            // the canvas changes a line
            var t = m.Read("app/src/main.html")!;
            m.Write("app/src/main.html", t.Replace("One", "Uno"));
            Assert.Single(m.Changes());
            var done = m.Reflect(new[] { "app/src/main.html" });
            Assert.Single(done);
            Assert.False(done[0].Conflict, "a commit in a CRLF checkout clashed");
            Assert.Equal("<div class=\"card\">\r\n  <p>Uno</p>\r\n  <p>Two</p>\r\n</div>\r\n", File.ReadAllText(Path.Combine(root, "app", "src", "main.html")));
            m.Advance(done);
            Assert.Empty(m.Changes());
            // the project's own edit of another line, after: followed, no clash
            var repoFile = Path.Combine(root, "app", "src", "main.html");
            File.WriteAllText(repoFile, File.ReadAllText(repoFile).Replace("Two", "Dos"));
            var f1 = m.FollowMany(new[] { "app/src/main.html" });
            Assert.False(f1.Single().clash, "the project's edit after a commit clashed");
            // and a project edit of a file the canvas never touched
            var other = Path.Combine(root, "app", "src", "other.html");
            File.WriteAllText(other, File.ReadAllText(other).Replace("Other", "Autre"));
            Assert.False(m.FollowMany(new[] { "app/src/other.html" }).Single().clash, "an untouched file's edit clashed");
            CanvasMirror.Discard(root, m.Dir);
        }
        finally
        {
            try { CanvasMirror.Git(root, $"worktree remove --force \"{Directory.GetDirectories(home).FirstOrDefault()}\""); } catch { }
            foreach (var d in new[] { root, home }) try { foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(d, true); } catch { }
        }
    }
}
