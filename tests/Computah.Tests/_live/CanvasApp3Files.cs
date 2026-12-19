using System.IO;
using System.Text;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Round 3 (scorer): the project's files around the commit. A monorepo whose shared lib is outside the canvas's root,
/// a big repo (more files than the project text cache takes), the window closed during the commit turn and reopened,
/// a file with a BOM and CRLF that the agent rewrites plainly. COMPUTAH_LIVE=1 only.
[Collection("webview2")]
public class CanvasApp3Files
{
    static async Task RetypeButton(App1.Session s)
    {
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.ui-btn')", "Exporter (CSV)");
        await App3.Settle(s, 1);
        await s.Shape(false);
    }

    [Fact]
    public void A_shared_lib_outside_the_app_root_is_part_of_the_commit() => App3.Run("r3-e-lib", async c =>
    {
        var s = c.S;
        await RetypeButton(s);
        // the button comes from libs/ui (the monorepo's shared library): the agent changes it there
        s.Agent = async p => { App3.Edit(c.Mono, App3.Button, ">Exporter<", ">Exporter (CSV)<"); await Task.Delay(100); return "Changed the label in libs/ui/src/button.component.html."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        var seen = await App3.Watch(s, x => x.Contains("as you wanted") || x.Contains("didn't change"), 20000);
        await s.Shot("r3-e-01-lib");
        s.Note("canvas root: " + c.Ref.Root);
        s.Expect(!seen.Any(x => x.Contains("didn't change the project")), "the agent's edit of the shared lib is seen (not 'the agent didn't change the project')");
        s.Expect(await App3.HasBtn(s, "restore") == "y", "Keep / Restore are offered for it");
        if (await App3.HasBtn(s, "restore") == "y")
        {
            await s.ClickBox(App1.BarBtn("restore")); await Task.Delay(1200);
            s.Expect(App3.Read(c.Mono, App3.Button) == App3.Files[App3.Button], "Restore puts the lib back");
        }
        s.Expect(await App3.Chips(s) <= 1, $"the change isn't on the canvas twice ({await App3.Chips(s)} chips)");
    }, rootIsApp: true);

    [Fact]
    public void In_a_big_repo_restore_puts_an_edited_file_back_never_deletes_it() => App3.Run("r3-f-big", async c =>
    {
        var s = c.S;
        await Task.Delay(6000);   // the project text cache reads the repo
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 1);
        await s.Shape(false);
        s.Agent = async p => { App3.Edit(c.Mono, App3.Home, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await App3.Watch(s, x => x.Contains("as you wanted") || x.Contains("didn't change"), 20000);
        var commit = File.Exists(Path.ChangeExtension(c.Ref.Path, ".commit.json")) ? File.ReadAllText(Path.ChangeExtension(c.Ref.Path, ".commit.json")) : "(none)";
        s.Note("commit record: " + (commit.Length > 900 ? commit[..900] : commit));
        s.Expect(!commit.Contains("\"before\": null") && commit.Contains("\"before\""), "the commit knows the file as it was (it isn't recorded as a new file)");
        await s.ClickBox(App1.BarBtn("restore")); await Task.Delay(1500);
        var path = App3.P(c.Mono, App3.Home);
        s.Expect(File.Exists(path), "Restore never deletes the user's component file");
        s.Expect(File.Exists(path) && File.ReadAllText(path) == App3.Files[App3.Home], "it is as it was");
        await s.Shot("r3-f-01-restored");
    }, seed: mono =>
    {
        // a big monorepo: generated API clients and icons in libs (6500 small sources, alphabetically after apps/)
        for (int d = 0; d < 13; d++)
            for (int i = 0; i < 500; i++)
                App3.Write(mono, $"libs/api-client/src/models/m{d:00}/model{i:000}.ts", $"export interface Model{d}_{i} {{ id: string; }}\r\n");
    });

    [Fact]
    public void Closing_the_window_during_the_commit_turn_keeps_the_commit() => App3.Run("r3-g-close", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 1);
        await s.Shape(false);
        s.Agent = async p => { await Task.Delay(3000); App3.Edit(c.Mono, App3.Home, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Changed the title."; };
        int r0 = s.Replies;
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await Task.Delay(900);
        await c.CloseIt!();   // the user closes the canvas while the agent works
        await s.Until(() => Task.FromResult(s.Replies > r0), 10000);
        await Task.Delay(1500);
        s.Note("project now: " + App3.Read(c.Mono, App3.Home).Replace("\r\n", " "));
        s.Note("stage after: " + File.ReadAllText(c.Ref.Path).Replace("\n", " ")[..Math.Min(300, File.ReadAllText(c.Ref.Path).Length)]);
        s.Note("commit file: " + File.Exists(Path.ChangeExtension(c.Ref.Path, ".commit.json")));
        await c.Reopen(true);
        await Task.Delay(1500);
        var bar = await s.BarText();
        s.Note("bar after reopening: " + bar.Replace("\n", " | "));
        await s.Shot("r3-g-01-reopened");
        s.Expect(await App3.HasBtn(s, "restore") == "y", "the commit the agent made is there to keep or restore");
        s.Expect(await App3.HasBtn(s, "commit") == "", "the change isn't offered for commit again (the agent would make it twice)");
    });

    [Fact]
    public void Reopening_keeps_the_image_and_a_pending_commit() => App3.Run("r3-h-reopen", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.brand')", "58ELEC Pilotage");
        await App3.Settle(s, 1);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 2);
        await s.Shape(false);
        await c.Reopen(true);
        await Task.Delay(1200);
        s.Expect(await App3.Chips(s) == 2 && await s.Js("document.querySelector('.brand').textContent") == "58ELEC Pilotage", "the image survives closing the window");
        s.Agent = async p => { App3.Edit(c.Mono, App3.Header, "58ELEC Suivi", "58ELEC Pilotage"); App3.Edit(c.Mono, App3.Home, ">Chantiers en cours<", ">Chantiers actifs<"); await Task.Delay(100); return "Done."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await App3.Watch(s, x => x.Contains("as you wanted"), 20000);
        await c.Reopen(true);
        await Task.Delay(1500);
        var bar = await s.BarText();
        s.Note("bar after reopening with a pending commit: " + bar.Replace("\n", " | "));
        s.Expect(await App3.HasBtn(s, "restore") == "y", "the pending commit is still there to keep or restore");
        await s.ClickBox(App1.BarBtn("restore")); await Task.Delay(1500);
        s.Expect(App3.Read(c.Mono, App3.Header) == App3.Files[App3.Header] && App3.Read(c.Mono, App3.Home) == App3.Files[App3.Home], "Restore after reopening is exact");
        await Task.Delay(3000);
        s.Expect(await App3.Chips(s) == 2, "and the changes are back on the image");
        await s.Shot("r3-h-01-restored");
    });

    [Fact]
    public void Restore_is_byte_exact_when_the_agent_rewrote_a_bom_crlf_file() => App3.Run("r3-i-bom", async c =>
    {
        var s = c.S;
        await s.Shape(true);
        await App1.Retype(s, "document.querySelector('.home__title')", "Chantiers actifs");
        await App3.Settle(s, 1);
        await s.Shape(false);
        var path = App3.P(c.Mono, App3.Home);
        var orig = File.ReadAllBytes(path);
        // a plain Write tool: the whole file, LF, no BOM
        s.Agent = async p => { File.WriteAllText(path, App3.Files[App3.Home].Replace("\r\n", "\n").Replace(">Chantiers en cours<", ">Chantiers actifs<"), new UTF8Encoding(false)); await Task.Delay(100); return "Changed the title."; };
        s.Expect(await s.ClickBox(App1.BarBtn("commit")), "Commit");
        await App3.Watch(s, x => x.Contains("as you wanted"), 20000);
        await s.ClickBox(App1.BarBtn("restore")); await Task.Delay(1500);
        var now = File.ReadAllBytes(path);
        s.Note($"bytes before {orig.Length} (BOM {orig[0] == 0xEF}), after restore {now.Length} (BOM {now.Length > 0 && now[0] == 0xEF})");
        s.Expect(now.SequenceEqual(orig), "Restore puts the file back byte for byte (BOM and CRLF)");
    }, seed: mono => File.WriteAllText(App3.P(mono, App3.Home), App3.Files[App3.Home], new UTF8Encoding(true)));
}
