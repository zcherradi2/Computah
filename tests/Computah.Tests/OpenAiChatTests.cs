using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The built-in agent on an OpenAI-compatible API (Venice, OpenRouter, Ollama…): the request translation, the stream
/// parsing, and a whole turn against a local stand-in server.
public class OpenAiChatTests
{
    static JsonArray Wire(params BuiltinSession.Turn[] turns) =>
        JsonSerializer.SerializeToNode(turns.Select(t => BuiltinSession.ToParam(t, false, false, false, out _)).ToList())!.AsArray();

    static BuiltinSession.Turn T(string role, params BuiltinSession.Block[] b) => new() { Role = role, Blocks = b.ToList() };

    [Fact]
    public void Anthropic_messages_become_openai_chat_messages()
    {
        var msgs = Wire(
            T("user", new() { Type = "text", Text = "open notepad" }, new() { Type = "image", Data = "QUJD", MediaType = "image/jpeg" }),
            T("assistant", new() { Type = "thinking", Text = "hmm", Signature = "s" }, new() { Type = "text", Text = "Opening." },
                           new() { Type = "tool_use", Id = "c1", Name = "glob", InputJson = "{\"pattern\":\"*.txt\"}" }),
            T("user", new() { Type = "tool_result", ToolUseId = "c1", Text = "none found", IsError = true }, new() { Type = "text", Text = "also this" }));
        var o = OpenAiChat.Messages("SYS", msgs, images: true);

        Assert.Equal("system", (string?)o[0]!["role"]);
        Assert.Equal("SYS", (string?)o[0]!["content"]);
        var parts = o[1]!["content"]!.AsArray();
        Assert.Equal("text", (string?)parts[0]!["type"]);
        Assert.Equal("data:image/jpeg;base64,QUJD", (string?)parts[1]!["image_url"]!["url"]);
        Assert.Equal("Opening.", (string?)o[2]!["content"]);     // the thinking left out
        var call = o[2]!["tool_calls"]![0]!;
        Assert.Equal("c1", (string?)call["id"]);
        Assert.Equal("glob", (string?)call["function"]!["name"]);
        Assert.Equal("*.txt", (string?)JsonNode.Parse((string)call["function"]!["arguments"]!)!["pattern"]);
        // the result right after the call, then the rest of that user message as plain text
        Assert.Equal("tool", (string?)o[3]!["role"]);
        Assert.Equal("c1", (string?)o[3]!["tool_call_id"]);
        Assert.Equal("Error: none found", (string?)o[3]!["content"]);
        Assert.Equal("user", (string?)o[4]!["role"]);
        Assert.Equal("also this", (string?)o[4]!["content"]);

        // a model without vision: the screenshot becomes a note
        var noImg = OpenAiChat.Messages(null, msgs, images: false);
        Assert.Equal("user", (string?)noImg[0]!["role"]);
        Assert.Contains("can't take images", (string?)noImg[0]!["content"]);
    }

    [Fact]
    public void Tools_become_functions_and_refused_parts_are_recognized()
    {
        var tools = JsonSerializer.SerializeToNode(new[]
        {
            new Anthropic.Models.Messages.ToolUnion(new Anthropic.Models.Messages.Tool { Name = "glob", Description = "find", InputSchema = new() { Properties = new Dictionary<string, JsonElement> { ["pattern"] = JsonSerializer.SerializeToElement(new { type = "string" }) }, Required = ["pattern"] } }),
            new Anthropic.Models.Messages.ToolUnion(new Anthropic.Models.Messages.ToolTextEditor20250728()),
        })!.AsArray();
        var f = OpenAiChat.Tools(tools);
        Assert.Single(f);   // Anthropic's own tool type isn't defined there
        Assert.Equal("glob", (string?)f[0]!["function"]!["name"]);
        Assert.Equal("object", (string?)f[0]!["function"]!["parameters"]!["type"]);

        var p = CustomApis.ToProvider(new CustomApi { Id = "api-venice", Name = "Venice", BaseUrl = "https://api.venice.ai/api/v1", Model = "m" });
        Assert.True(p.OpenAi);
        Assert.False(CustomApis.ToProvider(new CustomApi { Id = "api-x", Name = "X", BaseUrl = "https://api.deepseek.com/anthropic", Model = "m" }).OpenAi);
        var body = OpenAiChat.Body(p, "m", "s", Wire(T("user", new BuiltinSession.Block { Type = "image", Data = "QQ==", MediaType = "image/png" })), tools, false, null, 100, new HashSet<string>());
        Assert.False((bool)body["venice_parameters"]!["include_venice_system_prompt"]!);
        Assert.Equal("images", OpenAiChat.Unaccepted("{\"error\":\"This model does not support image input\"}", body));
        Assert.Equal("tools", OpenAiChat.Unaccepted("{\"error\":\"model does not support tools\"}", body));
        Assert.Equal("stream_options", OpenAiChat.Unaccepted("unknown field stream_options", body));
        Assert.Null(OpenAiChat.Unaccepted("invalid api key", body));
    }

    [Fact]
    public void Stream_pieces_make_one_turn_with_its_tool_calls()
    {
        var said = new StringBuilder();
        var started = new List<string>();
        var acc = new OpenAiChat.Accumulator(t => said.Append(t), n => started.Add(n), null);
        foreach (var c in new[]
        {
            """{"choices":[{"delta":{"content":"<thi"}}]}""",
            """{"choices":[{"delta":{"content":"nk>plan</think>Sure"}}]}""",
            """{"choices":[{"delta":{"content":", <action type=\"look\"/>"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"glob","arguments":"{\"pat"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"tern\":\"*.cs\"}"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call_b","function":{"name":"grep","arguments":""}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""",
            """{"choices":[],"usage":{"prompt_tokens":1234}}""",
        }) acc.Add(JsonNode.Parse(c), final: false);
        var step = acc.Result();
        Assert.Equal("Sure, <action type=\"look\"/>", said.ToString());   // the reasoning never shown
        Assert.Equal(new[] { "glob", "grep" }, started);
        Assert.Equal("tool_use", step.StopReason);
        Assert.Equal(1234, step.InputTokens);
        var calls = step.Turn.Blocks.Where(b => b.Type == "tool_use").ToList();
        Assert.Equal("{\"pattern\":\"*.cs\"}", calls[0].InputJson);
        Assert.Equal("call_b", calls[1].Id);
        Assert.Equal("{}", calls[1].InputJson);
        Assert.Equal("{\"a\":1}", OpenAiChat.ArgsJson("\"{\\\"a\\\":1}\""));   // double-encoded
        Assert.Contains("_unparsed_arguments", OpenAiChat.ArgsJson("{broken"));
    }

    /// A stand-in OpenAI-compatible server: answers each request with the next scripted reply and keeps the bodies.
    sealed class FakeApi : IDisposable
    {
        readonly HttpListener http = new();
        public readonly ConcurrentQueue<JsonNode> Bodies = new();
        public string Url { get; }
        public FakeApi(Func<int, JsonNode, (int status, string body)> reply)
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
            Url = $"http://127.0.0.1:{port}/v1";
            http.Prefixes.Add($"http://127.0.0.1:{port}/");
            http.Start();
            _ = Task.Run(async () =>
            {
                int n = 0;
                while (http.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await http.GetContextAsync(); } catch { return; }
                    var body = JsonNode.Parse(await new System.IO.StreamReader(ctx.Request.InputStream).ReadToEndAsync())!;
                    Bodies.Enqueue(body);
                    var (status, text) = reply(n++, body);
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = status == 200 ? "text/event-stream" : "application/json";
                    var bytes = Encoding.UTF8.GetBytes(text);
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }
        public void Dispose() { try { http.Stop(); } catch { } }
    }

    static string Sse(params string[] chunks) => string.Concat(chunks.Select(c => "data: " + c + "\n\n")) + "data: [DONE]\n\n";

    [Fact]
    public async Task A_turn_runs_its_tools_on_an_openai_compatible_api()
    {
        using var api = new FakeApi((n, body) =>
        {
            bool hasImage = body["messages"]!.ToJsonString().Contains("image_url");
            if (n == 0 && hasImage) return (400, """{"error":{"message":"This model does not support image input"}}""");
            if (body["messages"]!.AsArray().Any(m => (string?)m!["role"] == "tool"))
                return (200, Sse("""{"choices":[{"delta":{"content":"Found "}}]}""", """{"choices":[{"delta":{"content":"them."},"finish_reason":"stop"}]}"""));
            return (200, Sse("""{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"glob","arguments":"{\"pattern\":\"*.nothing\"}"}}]}}]}""",
                             """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));
        });
        var added = CustomApis.Add("Local test", api.Url, "tiny-model", null);
        try
        {
            var agent = Agents.All().First(a => a.Id == "computah-" + added.Id);
            Assert.True(agent.HasKey);   // a server on this PC needs no key
            using var b = new BuiltinSession(new Settings(), agent, null, new List<string>());
            var text = new StringBuilder();
            var done = new TaskCompletionSource<(bool, string?)>();
            b.Text += t => text.Append(t);
            b.TurnDone += (failed, why) => done.TrySetResult((failed, why));
            b.Send(new List<object> { new { type = "image", source = new { type = "base64", media_type = "image/jpeg", data = "QUJD" } }, new { type = "text", text = "find files" } });
            var (failed, why) = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.False(failed, why);
            Assert.Equal("Found them.", text.ToString().Trim());
            var bodies = api.Bodies.ToList();
            Assert.Equal(3, bodies.Count);   // refused for the image, sent again without it, then the tool's result
            Assert.Equal("tiny-model", (string?)bodies[1]["model"]);
            Assert.Contains(bodies[1]["tools"]!.AsArray(), t => (string?)t!["function"]!["name"] == "glob");
            Assert.DoesNotContain("image_url", bodies[2]["messages"]!.ToJsonString());   // remembered: no image again
            var tool = bodies[2]["messages"]!.AsArray().First(m => (string?)m!["role"] == "tool")!;
            Assert.Equal("call_1", (string?)tool["tool_call_id"]);
        }
        finally { CustomApis.Remove(added.Id); }
        Assert.DoesNotContain(Agents.All(), a => a.Id == "computah-" + added.Id);
    }

    [Fact]
    public void A_control_call_reads_as_steps_in_the_chat()
    {
        Assert.Equal("Click 8 · Type \"hello\" in 5 · Key ctrl+s · Look",
            BuiltinSession.ControlSummary("<action type=\"click\" element=\"8\"/><action type=\"type\" element=\"5\" text=\"hello\"/><action type=\"key\" keys=\"ctrl+s\"/><action type=\"look\"/>"));
        Assert.Equal("Click 640,212", BuiltinSession.ControlSummary("<action type=\"click\" x=\"640\" y=\"212\"/>"));
        Assert.Equal("no tags here", BuiltinSession.ControlSummary("no tags here"));
    }
}
