using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The computah_control tool (built-in agent): action tags run through the bubble's pipeline and their result comes back
/// as the tool's result inside the agent's turn, like any other tool's, instead of a new message after the reply.
[Collection("settings file")]
public class ControlToolTests
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void The_instructions_send_actions_through_the_tool_only_when_it_is_there()
    {
        var s = new Settings { Control = "on" };
        var plain = Prompts.Build(s, "") + "\n\n" + Prompts.BuiltinTools("C:\\w", new[] { "C:\\w" }, new[] { "C:\\w" });
        Assert.Contains("These tags ARE your click and type ability", plain);
        var withTool = Prompts.WithControlTool(plain);
        Assert.DoesNotContain("These tags ARE your click and type ability", withTool);
        Assert.Contains("computah_control tool: its input is the action tags", withTool);
        Assert.Contains("keyboard actions go through the computah_control tool", withTool);
        Assert.Contains("<action type=\"click\" element=\"24\"/>", withTool);   // the tag reference stays: it's the tool's input
    }

    static List<string> ToolNames(BuiltinSession b) =>
        ((System.Collections.IEnumerable)typeof(BuiltinSession).GetMethod("Tools", F)!.Invoke(b, null)!).Cast<object>()
            .Select(t => System.Text.Json.JsonSerializer.Serialize(t)).ToList();

    [Fact]
    public void The_tool_is_offered_with_control_on_and_a_screen_to_act_on()
    {
        var agent = Agents.All().First(a => a.BuiltIn);
        static Task<BuiltinSession.ControlResult> Ok(string _) => Task.FromResult(new BuiltinSession.ControlResult("", new(), false));
        using (var on = new BuiltinSession(new Settings { Control = "on" }, agent, null, new List<string>()) { Control = Ok })
            Assert.Contains(ToolNames(on), t => t.Contains(BuiltinSession.ControlToolName));
        using (var off = new BuiltinSession(new Settings { Control = "off" }, agent, null, new List<string>()) { Control = Ok })
            Assert.DoesNotContain(ToolNames(off), t => t.Contains(BuiltinSession.ControlToolName));
        using (var none = new BuiltinSession(new Settings { Control = "on" }, agent, null, new List<string>()))
            Assert.DoesNotContain(ToolNames(none), t => t.Contains(BuiltinSession.ControlToolName));
    }

    [Fact]
    public async Task Claude_Codes_call_reaches_its_own_chat_and_gets_the_screen_back()
    {
        var list = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        Assert.Contains(list!["result"]!["tools"]!.AsArray(), t => (string?)t!["name"] == BuiltinSession.ControlToolName);

        string Call(string actions) => System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call",
            @params = new { name = BuiltinSession.ControlToolName, arguments = new { actions } },
        });
        var session = "test-" + Guid.NewGuid().ToString("N");
        // no chat open for that session: nothing runs
        var none = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"look\"/>")), session);
        Assert.True((bool)none!["result"]!["isError"]!);

        string? got = null;
        Task<BuiltinSession.ControlResult> Run(string a, CancellationToken _)
        {
            got = a;
            return Task.FromResult(new BuiltinSession.ControlResult("[Computah] I ran your actions.", new List<object>
            {
                new { type = "image", source = new { type = "base64", media_type = "image/jpeg", data = "AAAA" } },
                new { type = "text", text = "1 button \"Save\"" },
            }, false));
        }
        McpServer.RegisterControl(session, Run);
        try
        {
            var r = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"click\" element=\"1\"/><action type=\"look\"/>")), session);
            Assert.Equal("<action type=\"click\" element=\"1\"/><action type=\"look\"/>", got);
            var content = r!["result"]!["content"]!.AsArray();
            Assert.False((bool)r["result"]!["isError"]!);
            Assert.Equal("[Computah] I ran your actions.", (string?)content[0]!["text"]);
            Assert.Equal("image", (string?)content[1]!["type"]);
            Assert.Equal("image/jpeg", (string?)content[1]!["mimeType"]);
            Assert.Equal("1 button \"Save\"", (string?)content[2]!["text"]);
            // another session's calls don't land in this chat
            var other = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"look\"/>")), "someone-else");
            Assert.True((bool)other!["result"]!["isError"]!);
        }
        finally { McpServer.UnregisterControl(session, Run); }

        // two chats of one session: the newest takes the calls, and the other one closing doesn't cut off the first
        string? reached = null;
        Task<BuiltinSession.ControlResult> First(string a, CancellationToken _) { reached = "first"; return Task.FromResult(new BuiltinSession.ControlResult("ok", new(), false)); }
        Task<BuiltinSession.ControlResult> Second(string a, CancellationToken _) { reached = "second"; return Task.FromResult(new BuiltinSession.ControlResult("ok", new(), false)); }
        McpServer.RegisterControl(session, First);
        McpServer.RegisterControl(session, Second);
        try
        {
            await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"look\"/>")), session);
            Assert.Equal("second", reached);
            McpServer.UnregisterControl(session, Second);
            var still = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"look\"/>")), session);
            Assert.Equal("first", reached);
            Assert.False((bool)still!["result"]!["isError"]!);
        }
        finally { McpServer.UnregisterControl(session, First); McpServer.UnregisterControl(session, Second); }

        // a call with no address never reaches a chat, even when only one is open (it may be another session's)
        McpServer.RegisterControl(session, First);
        try
        {
            reached = null;
            var none2 = await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(Call("<action type=\"look\"/>")), null);
            Assert.True((bool)none2!["result"]!["isError"]!);
            Assert.Null(reached);
        }
        finally { McpServer.UnregisterControl(session, First); }
    }

    [Fact]
    public async Task Claude_Code_cancelling_the_call_reaches_the_chat_that_runs_it()
    {
        var session = "p-test-" + Guid.NewGuid().ToString("N")[..8];
        var waiting = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        async Task<BuiltinSession.ControlResult> Run(string a, CancellationToken gone)
        {
            waiting.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, gone); } catch (OperationCanceledException) { cancelled.TrySetResult(); }
            return new BuiltinSession.ControlResult("[Computah] Nothing ran: the call was cancelled.", new(), true);
        }
        McpServer.RegisterControl(session, Run);
        try
        {
            var call = McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 41, method = "tools/call",
                @params = new { name = BuiltinSession.ControlToolName, arguments = new { actions = "<action type=\"click\" element=\"1\"/>" } },
            })), session);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // another session's cancel for the same request id doesn't touch it
            await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":41}}"""), "p-other");
            await Task.Delay(100);
            Assert.False(cancelled.Task.IsCompleted);
            await McpServer.Answer(System.Text.Json.Nodes.JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":41}}"""), session);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var r = await call.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True((bool)r!["result"]!["isError"]!);
        }
        finally { McpServer.UnregisterControl(session, Run); }
    }

    [Fact]
    public void Claude_Code_starts_with_the_tool_its_own_address_and_the_tool_instructions()
    {
        var s = new Settings { Control = "on" };
        var args = Agents.ClaudeArgs(s, null, Array.Empty<string>(), session: "rec-1");
        var config = File.ReadAllText(args[args.IndexOf("--mcp-config") + 1]);
        Assert.Contains("?s=rec-1", config);
        // a chat's own Claude Code: its process's key, so its calls reach that chat even with others of the session open
        var own = Agents.ClaudeArgs(s, null, Array.Empty<string>(), session: "rec-1", mcpKey: "p-abc123");
        var ownFile = own[own.IndexOf("--mcp-config") + 1];
        Assert.Contains("?s=p-abc123", File.ReadAllText(ownFile));
        Assert.NotEqual(args[args.IndexOf("--mcp-config") + 1], ownFile);
        Assert.Contains("mcp__computah__" + BuiltinSession.ControlToolName, args);
        var prompt = File.ReadAllText(args[args.IndexOf("--append-system-prompt-file") + 1]);
        Assert.Contains("You operate the computer with the mcp__computah__computah_control tool", prompt);
        Assert.DoesNotContain("These tags ARE your click and type ability", prompt);
    }

    [Fact]
    public async Task A_batch_from_the_tool_runs_and_its_result_comes_back_to_the_tool()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        var lastGood = typeof(Settings).GetField("lastGood", BindingFlags.NonPublic | BindingFlags.Static)!;
        var keep = lastGood.GetValue(null);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            var st = before != null ? Settings.Load() : new Settings();
            st.Control = "on";
            st.UltraTrust = false;
            st.SecondMouse = false;
            st.Save();

            var done = new TaskCompletionSource<(BuiltinSession.ControlResult none, BuiltinSession.ControlResult ran, bool sentNothing)>();
            var t = new Thread(() =>
            {
                BubbleWindow? w = null;
                try
                {
                    var s = Settings.Load();
                    w = new BubbleWindow(s, Agents.ById("claude") ?? Agents.Resolve(s)!) { Left = -4000, Top = -4000, ShowActivated = false };
                    w.Record = new SessionRecord { AgentId = "claude", Name = "Control tool test" };
                    w.Show();
                    var win = w;
                    win.Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            var none = await win.ControlFromTool("just words, no tags");
                            var ran = await win.ControlFromTool("<action type=\"wait\" ms=\"20\"/>");
                            var queue = (System.Collections.IList)typeof(BubbleWindow).GetField("queue", F)!.GetValue(win)!;
                            done.TrySetResult((none, ran, queue.Count == 0));
                        }
                        catch (Exception ex) { done.TrySetException(ex); }
                        finally { win.Close(); Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
                    });
                    Dispatcher.Run();
                }
                catch (Exception ex) { done.TrySetException(ex); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            var (noTags, result, sentNothing) = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(noTags.Failed);
            Assert.Contains("no <action", noTags.Text);
            Assert.False(result.Failed, result.Text);
            Assert.Contains("Ran your actions", result.Text);
            Assert.Contains("look", result.Text);          // told how to see the screen next time
            Assert.True(sentNothing);                      // nothing went out as a new message: it's the tool's result
        }
        finally
        {
            lastGood.SetValue(null, keep);
            if (before == null) { if (File.Exists(f)) File.Delete(f); } else File.WriteAllText(f, before);
        }
    }
}
