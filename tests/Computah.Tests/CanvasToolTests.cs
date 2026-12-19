using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// computah_canvas: the canvas tags as a tool (built-in agent, and Claude Code through Computah's MCP server). Each tag
/// is checked and what happened comes back in the same turn, so a wrong id or a selector that matches nothing is fixed
/// at once instead of silently doing nothing.
public class CanvasToolTests
{
    static Dispatcher UiThread()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        return ready.Task.Result;
    }

    [Fact]
    public async Task Each_tag_is_checked_and_its_result_comes_back()
    {
        var file = Path.Combine(Path.GetTempPath(), "cz-canvastool-" + Path.GetRandomFileName().Replace(".", "") + ".html");
        File.WriteAllText(file, "<!doctype html><html><head><title>t</title></head><body><div data-cz-id=\"hero\"><h1 class=\"title\">Hi</h1></div></body></html>");
        var rec = new SessionRecord { AgentId = "claude" };
        var ui = UiThread();
        var board = await ui.InvokeAsync(() => CanvasBoard.For(rec));
        Task<(string Text, bool Failed, List<CanvasRef> Opened, List<HintTag> Done)> Run(string tags) => ui.InvokeAsync(() => board.RunTool(tags)).Task.Unwrap();
        try
        {
            // nothing to work on: said, nothing made up
            var none = await Run("<canvas-style canvas=\"nope\">.x { color: red; }</canvas-style>");
            Assert.True(none.Failed);
            Assert.Contains("no canvas \"nope\"", none.Text);
            Assert.Empty(rec.Canvases);
            var noTags = await Run("open the landing page");
            Assert.True(noTags.Failed);
            Assert.Contains("no canvas tags", noTags.Text);
            var missingFile = await Run("<canvas-open path=\"C:\\nowhere\\x.html\" title=\"X\"/>");
            Assert.Contains("write the HTML file first", missingFile.Text);

            // open: the canvas's id and its parts come back
            var open = await Run($"<canvas-open path=\"{file}\" title=\"Landing\"/>");
            Assert.False(open.Failed, open.Text);
            var c = Assert.Single(rec.Canvases);
            Assert.Contains($"canvas \"{c.Id}\"", open.Text);
            Assert.Contains("hero", open.Text);
            Assert.Single(open.Opened);

            // an element that isn't there: not done, and the ids that are
            var ghost = await Run($"<canvas-edit canvas=\"{c.Id}\" id=\"ghost\"><p>x</p></canvas-edit>");
            Assert.True(ghost.Failed);
            Assert.Contains("no element with data-cz-id=\"ghost\"", ghost.Text);
            Assert.Contains("ids in the file: hero", ghost.Text);

            // one that is: changed in the file
            var edit = await Run($"<canvas-edit canvas=\"{c.Id}\" id=\"hero\"><div data-cz-id=\"hero\"><h1 class=\"title\">Hello</h1></div></canvas-edit>");
            Assert.False(edit.Failed, edit.Text);
            Assert.Contains("Hello", File.ReadAllText(file));
            Assert.Single(edit.Done);

            // a look: written, and the selectors that pick nothing are named
            var style = await Run($"<canvas-style canvas=\"{c.Id}\">.title {{ color: red; }} .nothing-here {{ color: blue; }} .title:hover {{ color: green; }}</canvas-style>");
            Assert.Contains("canvas-style: written", style.Text);
            Assert.Contains(".nothing-here", style.Text);
            Assert.DoesNotContain(".title", style.Text.Split("match nothing").Last());
            Assert.DoesNotContain(".title:hover", style.Text);   // a state isn't tested: its element is there
            var junk = await Run($"<canvas-style canvas=\"{c.Id}\">this is not css</canvas-style>");
            Assert.Contains("none of it parsed", junk.Text);

            // several in one call: each says what happened, a bad one doesn't stop the rest
            var two = await Run($"<canvas-remove canvas=\"{c.Id}\" id=\"nope\"/><canvas-add canvas=\"{c.Id}\" id=\"badge\" x=\"10\" y=\"10\" w=\"80\" h=\"30\"><b>New</b></canvas-add>");
            Assert.True(two.Failed);
            Assert.Contains("canvas-remove: NOT done", two.Text);
            Assert.Contains("canvas-add: sketch \"badge\"", two.Text);
        }
        finally
        {
            await ui.InvokeAsync(() => CanvasBoard.Drop(rec.Id));
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            try { File.Delete(file); } catch { }
        }
    }

    [Fact]
    public async Task Claude_Codes_call_reaches_its_chat_and_the_agents_are_told_and_allowed()
    {
        var list = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        Assert.Contains(BuiltinSession.CanvasToolName, list!.ToJsonString());
        string Call(string tags) => System.Text.Json.JsonSerializer.Serialize(new
        { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = BuiltinSession.CanvasToolName, arguments = new { tags } } });
        var session = "p-canvas-" + Guid.NewGuid().ToString("N")[..6];
        var none = await McpServer.Answer(JsonNode.Parse(Call("<canvas-open id=\"x\"/>")), session);
        Assert.Contains("no Computah chat or canvas open", none!.ToJsonString());
        string? got = null;
        Task<(string, bool)> Run(string t) { got = t; return Task.FromResult(("canvas-open: canvas \"x\" shows C:\\x.html.", false)); }
        McpServer.RegisterCanvas(session, Run);
        try
        {
            var r = await McpServer.Answer(JsonNode.Parse(Call("<canvas-open id=\"x\"/>")), session);
            Assert.Equal("<canvas-open id=\"x\"/>", got);
            Assert.Contains("shows C:", r!.ToJsonString());
            Assert.Contains("\"isError\":false", r.ToJsonString());
        }
        finally { McpServer.UnregisterCanvas(session, Run); }

        // told to use it (Claude Code: its MCP name), and allowed without a prompt
        var s = new Settings();
        var prompt = Agents.ClaudePrompt(s);
        Assert.Contains("goes through the mcp__computah__computah_canvas tool", prompt);
        Assert.Contains("mcp__computah__" + BuiltinSession.CanvasToolName, Agents.ClaudeArgs(s, null, Array.Empty<string>()));
        Assert.Contains("goes through the computah_canvas tool", Prompts.WithCanvasTool(Prompts.Build(s)));
    }
}

/// The judge's verdict never holds the next request up: one that comes after the next request started is dropped.
public class LateVerdictTests
{
    [Fact]
    public async Task A_verdict_after_the_next_request_is_dropped_one_before_it_merges()
    {
        var agent = Agents.All().First(a => a.BuiltIn);
        using var b = new BuiltinSession(new Settings { ContextBranches = true }, agent, null, new List<string>());
        var history = (List<BuiltinSession.Turn>)typeof(BuiltinSession).GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b)!;
        var serialField = typeof(BuiltinSession).GetField("turnSerial", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var apply = typeof(BuiltinSession).GetMethod("ApplyLateVerdict", BindingFlags.Instance | BindingFlags.NonPublic)!;
        BuiltinSession.Turn T(string role, string s) => new() { Role = role, Blocks = new() { new BuiltinSession.Block { Type = "text", Text = s } } };
        var c = b.Ctx!;
        var t1 = c.Begin("add CSV export", history.Count);
        history.Add(T("user", "add CSV export")); history.Add(T("assistant", "Done. <turn-summary>export ✓</turn-summary>"));
        c.Add(t1, new[] { "export ✓" }, Array.Empty<string>());
        var t2 = c.Begin("now the settings page", history.Count);
        int at2 = history.Count;
        history.Add(T("user", "now the settings page")); history.Add(T("assistant", "Opened."));

        // the next request started before the verdict came: dropped, the branch as it was
        var late = new TaskCompletionSource<(bool, string)>();
        var serial = (int)serialField.GetValue(b)!;
        var dropped = (Task)apply.Invoke(b, new object[] { late.Task, c, t2, at2, serial })!;
        serialField.SetValue(b, serial + 1);
        late.SetResult((true, "cd 0"));
        await dropped;
        Assert.Equal(2, c.S.Turns.Count);
        Assert.Equal(4, history.Count);

        // in time: the turns before that request merge
        var onTime = new TaskCompletionSource<(bool, string)>();
        var merged = (Task)apply.Invoke(b, new object[] { onTime.Task, c, t2, at2, serial + 1 })!;
        onTime.SetResult((true, "cd 0"));
        await merged;
        Assert.Single(c.S.Turns);
        Assert.Contains("export ✓", string.Join("\n", history.SelectMany(h => h.Blocks).Select(x => x.Text)));
    }

    [Fact]
    public void The_judge_has_time_for_a_cold_start()
    {
        // Claude Code's judge starts a fresh claude -p: it isn't cut off at 10 s any more (nothing waits on it)
        Assert.True(BranchContext.JudgeWait >= TimeSpan.FromSeconds(45));
    }
}
