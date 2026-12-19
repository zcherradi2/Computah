using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// Computah's own MCP server (streamable HTTP, on this machine only, at a secret path): how an agent that runs as its
/// own program (Claude Code) gets Computah's tools: the browser, and the mouse and keyboard (computah_control, run by
/// the chat the agent belongs to: its address carries that session's id). One JSON answer per request; no events.
public static class McpServer
{
    static HttpListener? listener;
    internal static event Action<string>? Seen;   // (tests: what an agent asked)
    static string? url;
    static readonly object gate = new();

    /// Each chat's computah_control: the session record id (in its config's address) → the chats that run the steps,
    /// newest last. A session can have more than one chat open (another window of it, a chat reopened): the newest
    /// still open takes the calls, and one closing never cuts off the others.
    static readonly Dictionary<string, List<Func<string, CancellationToken, Task<BuiltinSession.ControlResult>>>> controls = new();
    /// computah_control calls in progress, by (address, request id): Claude Code's notifications/cancelled ends one.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> pending = new();
    /// How long a call waits for the person's answer on a card: Claude Code's HTTP client gives up on a request that
    /// long without an answer (it would then cancel; if it doesn't, the card mustn't outlive the call).
    internal static TimeSpan AnswerWait = TimeSpan.FromSeconds(270);
    internal static void RegisterControl(string session, Func<string, CancellationToken, Task<BuiltinSession.ControlResult>> run)
    {
        lock (controls)
        {
            if (!controls.TryGetValue(session, out var l)) controls[session] = l = new();
            l.Remove(run); l.Add(run);
        }
    }
    internal static void UnregisterControl(string session, Func<string, CancellationToken, Task<BuiltinSession.ControlResult>> run)
    {
        lock (controls)
            if (controls.TryGetValue(session, out var l) && l.Remove(run) && l.Count == 0) controls.Remove(session);
    }
    /// Each chat's computah_canvas, by the same addresses.
    static readonly Dictionary<string, List<Func<string, Task<(string Text, bool Failed)>>>> canvases = new();
    internal static void RegisterCanvas(string session, Func<string, Task<(string Text, bool Failed)>> run)
    {
        lock (canvases)
        {
            if (!canvases.TryGetValue(session, out var l)) canvases[session] = l = new();
            l.Remove(run); l.Add(run);
        }
    }
    internal static void UnregisterCanvas(string session, Func<string, Task<(string Text, bool Failed)>> run)
    {
        lock (canvases)
            if (canvases.TryGetValue(session, out var l) && l.Remove(run) && l.Count == 0) canvases.Remove(session);
    }
    /// A chat of that address, or (a session's run with no chat open: a canvas's branch) its session's canvases.
    static Func<string, Task<(string Text, bool Failed)>>? CanvasFor(string? session)
    {
        if (session == null) return null;
        lock (canvases) if (canvases.TryGetValue(session, out var l) && l.Count > 0) return l[^1];
        if (session.StartsWith("p-") || System.Windows.Application.Current is not { } app) return null;
        return text => app.Dispatcher.InvokeAsync(async () =>
        {
            if (CanvasBoard.Existing(session) is not { } b) return ("[Computah] Nothing done: this session has no canvases open.", true);
            var r = await b.RunTool(text);
            return (r.Text, r.Failed);
        }).Task.Unwrap();
    }

    static Func<string, CancellationToken, Task<BuiltinSession.ControlResult>>? ControlFor(string? session)
    {
        // (no address: no chat. Every chat's own Claude Code has its process's address)
        if (session == null) return null;
        lock (controls) return controls.TryGetValue(session, out var l) && l.Count > 0 ? l[^1] : null;
    }

    /// Its address (started the first time it's asked for).
    public static string Url
    {
        get
        {
            lock (gate)
            {
                if (url != null) return url;
                var secret = Guid.NewGuid().ToString("N");
                for (var i = 0; i < 20; i++)
                {
                    var port = new Random().Next(43000, 59000);
                    var l = new HttpListener();
                    l.Prefixes.Add($"http://127.0.0.1:{port}/{secret}/");
                    try { l.Start(); } catch { continue; }
                    listener = l; url = $"http://127.0.0.1:{port}/{secret}/mcp";
                    _ = Task.Run(Loop);
                    return url;
                }
                throw new InvalidOperationException("no free port for Computah's MCP server");
            }
        }
    }

    /// The --mcp-config file for Claude Code (written anew: the address changes with each run of Computah).
    static readonly object configLock = new();
    /// session: the chat's record id, so its computah_control calls reach that chat (one file per session).
    /// A process's own key (Claude Code started by a chat: its calls reach that chat, whatever else is open) goes
    /// in a folder of its own, old ones cleared.
    public static string ConfigFile(string? session = null)
    {
        var perProcess = session != null && session.StartsWith("p-");
        var dir = perProcess ? Path.Combine(Db.DataDir, "mcp") : Db.DataDir;
        if (perProcess && !pruned)
        {
            pruned = true;
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var old in new DirectoryInfo(dir).GetFiles("mcp-computah-p-*.json").Where(x => x.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-2)))
                    try { old.Delete(); } catch { }
            }
            catch { }
        }
        if (perProcess) Directory.CreateDirectory(dir);
        var name = session == null ? "mcp-computah.json" : $"mcp-computah-{Safe(session)}.json";
        var f = Path.Combine(dir, name);
        var url = Url + (session == null ? "" : "?s=" + Uri.EscapeDataString(session));
        var json = new JsonObject { ["mcpServers"] = new JsonObject { ["computah"] = new JsonObject { ["type"] = "http", ["url"] = url } } }.ToJsonString();
        // written only when it changed, and two starts at once never fail on it: a start without Computah's tools
        // would also not share its trunk's cached prompt (the tools are part of it)
        lock (configLock)
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(f) && File.ReadAllText(f) == json) return f;
                    File.WriteAllText(f, json);
                    return f;
                }
                catch (IOException) when (i < 5) { System.Threading.Thread.Sleep(50); }
            }
        }
    }

    static bool pruned;

    static string Safe(string s) => new(s.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_').Take(64).ToArray());

    static async Task Loop()
    {
        while (listener is { IsListening: true } l)
        {
            HttpListenerContext ctx;
            try { ctx = await l.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => Serve(ctx));
        }
    }

    static async Task Serve(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.HttpMethod != "POST" || !ctx.Request.Url!.AbsolutePath.EndsWith("/mcp")) { ctx.Response.StatusCode = ctx.Request.HttpMethod == "GET" ? 405 : 404; ctx.Response.Close(); return; }
            string body; using (var r = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
            var answer = await Answer(JsonNode.Parse(body), ctx.Request.QueryString["s"]);
            if (answer == null) { ctx.Response.StatusCode = 202; ctx.Response.Close(); return; }
            var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch (Exception ex) { Paths.Log("mcp server: " + ex.Message); try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { } }
    }

    /// A JSON-RPC message answered (null: a notification, nothing to say).
    internal static async Task<JsonNode?> Answer(JsonNode? msg, string? session = null)
    {
        if (msg is JsonArray batch)
        {
            var all = new JsonArray();
            foreach (var m in batch) if (await Answer(m, session) is { } a) all.Add(a);
            return all.Count > 0 ? all : null;
        }
        var id = msg?["id"]?.DeepClone();
        var method = (string?)msg?["method"];
        Seen?.Invoke(method ?? "");
        if (method == "notifications/cancelled" && msg?["params"]?["requestId"] is { } cancelled)
            foreach (var (k, stop) in pending)
                if (k.StartsWith(session + "|" + cancelled.ToJsonString() + "|")) try { stop.Cancel(); } catch { }
        if (id == null) return null;   // (notifications/initialized and the like)
        JsonNode Result(JsonNode r) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = r };
        JsonNode Error(int code, string m) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = m } };
        switch (method)
        {
            case "initialize":
                return Result(new JsonObject
                {
                    ["protocolVersion"] = (string?)msg?["params"]?["protocolVersion"] ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "computah", ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0" },
                });
            case "ping": return Result(new JsonObject());
            case "tools/list":
                return Result(new JsonObject
                {
                    ["tools"] = new JsonArray(
                        new JsonObject { ["name"] = BrowserTool.Name, ["description"] = BrowserTool.Description, ["inputSchema"] = JsonNode.Parse(BrowserTool.Schema.GetRawText()) },
                        new JsonObject { ["name"] = BuiltinSession.ControlToolName, ["description"] = BuiltinSession.ControlDescription, ["inputSchema"] = JsonNode.Parse(BuiltinSession.ControlSchema) },
                        new JsonObject { ["name"] = BuiltinSession.CanvasToolName, ["description"] = BuiltinSession.CanvasDescription, ["inputSchema"] = JsonNode.Parse(BuiltinSession.CanvasSchema) },
                        new JsonObject { ["name"] = ListenTool.Name, ["description"] = ListenTool.Description, ["inputSchema"] = JsonNode.Parse(ListenTool.Schema.GetRawText()) }),
                });
            case "tools/call":
            {
                var name = (string?)msg?["params"]?["name"];
                if (name == BuiltinSession.ControlToolName)
                {
                    var key = session + "|" + id.ToJsonString() + "|" + Guid.NewGuid().ToString("N");
                    using var cts = new CancellationTokenSource(AnswerWait);
                    pending[key] = cts;
                    try { return Result(await Control((string?)msg?["params"]?["arguments"]?["actions"] ?? "", session, cts.Token)); }
                    finally { pending.TryRemove(key, out _); }
                }
                if (name == BuiltinSession.CanvasToolName)
                {
                    var said = new JsonArray();
                    (string Text, bool Failed) r;
                    if (CanvasFor(session) is not { } run) r = ("[Computah] This conversation has no Computah chat or canvas open, so nothing was done.", true);
                    else
                        try { r = await run((string?)msg?["params"]?["arguments"]?["tags"] ?? ""); }
                        catch (Exception ex) { r = ("[Computah] The canvas tags failed: " + ex.Message, true); }
                    said.Add(new JsonObject { ["type"] = "text", ["text"] = r.Text });
                    return Result(new JsonObject { ["content"] = said, ["isError"] = r.Failed });
                }
                if (name == ListenTool.Name)
                {
                    var key = session + "|" + id.ToJsonString() + "|" + Guid.NewGuid().ToString("N");
                    using var cts = new CancellationTokenSource(AnswerWait);
                    pending[key] = cts;
                    try
                    {
                        var la = msg?["params"]?["arguments"] is JsonObject lo ? JsonSerializer.SerializeToElement(lo) : JsonSerializer.SerializeToElement(new { });
                        var (lt, lf) = await ListenTool.Run(la, cts.Token, session);
                        return Result(new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = lt }), ["isError"] = lf });
                    }
                    finally { pending.TryRemove(key, out _); }
                }
                if (name != BrowserTool.Name) return Error(-32602, "unknown tool: " + name);
                var args = msg?["params"]?["arguments"] is JsonObject o ? JsonSerializer.SerializeToElement(o) : JsonSerializer.SerializeToElement(new { });
                var (text, png, failed) = await BrowserTool.Run(args);
                var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
                if (png != null) content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" });
                return Result(new JsonObject { ["content"] = content, ["isError"] = failed });
            }
            default: return Error(-32601, "method not found: " + method);
        }
    }

    /// computah_control: the steps run in the agent's own chat; the result and the screen after them come back as
    /// the tool's content (text, then the screenshot images and the element list).
    static async Task<JsonNode> Control(string actions, string? session, CancellationToken gone = default)
    {
        var content = new JsonArray();
        if (ControlFor(session) is not { } run)
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = "[Computah] This conversation has no Computah chat open to act in, so nothing ran." });
            return new JsonObject { ["content"] = content, ["isError"] = true };
        }
        BuiltinSession.ControlResult r;
        try { r = await run(actions, gone); }
        catch (Exception ex) { r = new("[Computah] The actions failed: " + ex.Message, new(), true); }
        content.Add(new JsonObject { ["type"] = "text", ["text"] = r.Text });
        foreach (var b in r.Blocks)
        {
            var e = JsonSerializer.SerializeToElement(b);
            var type = e.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "text") content.Add(new JsonObject { ["type"] = "text", ["text"] = e.GetProperty("text").GetString() ?? "" });
            else if (type == "image" && e.TryGetProperty("source", out var src))
                content.Add(new JsonObject { ["type"] = "image", ["data"] = src.GetProperty("data").GetString() ?? "",
                                             ["mimeType"] = src.TryGetProperty("media_type", out var mt) ? mt.GetString() ?? "image/jpeg" : "image/jpeg" });
        }
        return new JsonObject { ["content"] = content, ["isError"] = r.Failed };
    }
}
