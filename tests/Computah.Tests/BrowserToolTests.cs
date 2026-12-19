using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Assist;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Xunit;

namespace Computah.Tests;

/// The agent's browser tool on a real page (WebView2, a local server): read with numbers, type, click, wait, eval,
/// the network and a response's body, a key, a screenshot; and the same through Computah's MCP server.
public class BrowserToolTests
{
    const string Html = """
        <!doctype html><html><head><title>Shop test</title></head><body>
        <h1>Find a thing</h1>
        <form id="f"><input name="q" placeholder="What?"><button type="button" id="go">Go</button></form>
        <span id="echo"></span><p id="out"></p><p id="sub"></p>
        <script>
          const q = document.querySelector('input');
          q.addEventListener('input', () => document.getElementById('echo').textContent = 'echo:' + q.value);
          document.getElementById('go').addEventListener('click', async () => {
            const r = await fetch('/api?x=' + encodeURIComponent(q.value)); const j = await r.json();
            document.getElementById('out').textContent = 'got ' + j.ok;
          });
          document.getElementById('f').addEventListener('submit', e => { e.preventDefault(); document.getElementById('sub').textContent = 'sent ' + q.value; });
        </script></body></html>
        """;

    static JsonElement A(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task The_agent_reads_types_clicks_and_sees_the_network_without_a_screenshot()
    {
        var port = new Random().Next(42000, 48000);
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext c; try { c = await server.GetContextAsync(); } catch { return; }
                var api = c.Request.Url!.AbsolutePath == "/api";
                var b = Encoding.UTF8.GetBytes(api ? JsonSerializer.Serialize(new { ok = c.Request.QueryString["x"] }) : Html);
                c.Response.ContentType = api ? "application/json" : "text/html";
                await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
            }
        });

        var ready = new TaskCompletionSource<(WebPage page, Window win, Dispatcher d)>();
        var dataDir = Path.Combine(Path.GetTempPath(), "czbrowser-" + Guid.NewGuid().ToString("N")[..8]);
        var t = new Thread(() =>
        {
            var w = new Window { Width = 900, Height = 700, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            var web = new WebView2();
            w.Content = web;
            w.Show();
            Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, dataDir));
                    var p = WebPages.Add(web, "browser");
                    await p.Navigate($"http://127.0.0.1:{port}/");
                    ready.TrySetResult((p, w, Dispatcher.CurrentDispatcher));
                }
                catch (Exception ex) { ready.TrySetException(ex); }
            });
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        var (page, win, disp) = await ready.Task.WaitAsync(TimeSpan.FromSeconds(60));
        try
        {
            var id = page.Id;
            var (read, _, f1) = await BrowserTool.Run(A(new { action = "read", page = id }));
            Assert.False(f1, read);
            Assert.Contains("Shop test", read);
            Assert.Contains("Find a thing", read);
            var input = System.Text.RegularExpressions.Regex.Match(read, @"\[(\d+)\] input text").Groups[1].Value;
            var go = System.Text.RegularExpressions.Regex.Match(read, @"\[(\d+)\] button ""Go""").Groups[1].Value;
            Assert.True(input.Length > 0 && go.Length > 0, read);

            // typed: the page's own input handler ran (trusted input)
            await BrowserTool.Run(A(new { action = "type", page = id, element = input, text = "lamp" }));
            var (echo, _, _) = await BrowserTool.Run(A(new { action = "eval", page = id, js = "document.getElementById('echo').textContent" }));
            Assert.Contains("echo:lamp", echo);

            // clicked: its fetch went out, its answer is on the page
            await BrowserTool.Run(A(new { action = "click", page = id, element = go }));
            var (waited, _, _) = await BrowserTool.Run(A(new { action = "wait", page = id, text = "got lamp", ms = 8000 }));
            Assert.Equal("It's there.", waited);

            // the network: the request, then its body
            var (net, _, _) = await BrowserTool.Run(A(new { action = "network", page = id, filter = "/api" }));
            Assert.Contains("GET 200", net);
            Assert.Contains("/api?x=lamp", net);
            var reqId = int.Parse(System.Text.RegularExpressions.Regex.Match(net, @"#(\d+)").Groups[1].Value);
            var (body, _, _) = await BrowserTool.Run(A(new { action = "response", page = id, id = reqId }));
            Assert.Contains("\"ok\":\"lamp\"", body);

            // replaced and Enter: the form's submit
            await BrowserTool.Run(A(new { action = "type", page = id, element = input, text = "desk", clear = true, enter = true }));
            var (sub, _, _) = await BrowserTool.Run(A(new { action = "wait", page = id, text = "sent desk", ms = 5000 }));
            Assert.Equal("It's there.", sub);

            // a screenshot when asked
            var (_, png, _) = await BrowserTool.Run(A(new { action = "screenshot", page = id }));
            Assert.True(png is { Length: > 100 } && png[1] == 'P' && png[2] == 'N' && png[3] == 'G');

            // the same tool through the MCP server (Claude Code's way in)
            var list = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
            Assert.Equal("browser", (string?)list!["result"]!["tools"]![0]!["name"]);
            var call = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"browser","arguments":{"action":"read","page":"PAGE"}}}""".Replace("PAGE", id)));
            Assert.Contains("Shop test", (string?)call!["result"]!["content"]![0]!["text"]);
            Assert.Equal(false, (bool?)call["result"]!["isError"]);
            var tabs = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"browser","arguments":{"action":"tabs"}}}"""));
            Assert.Contains(id, (string?)tabs!["result"]!["content"]![0]!["text"]);
            Assert.Null(await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")));
        }
        finally
        {
            WebPages.Remove(page);
            await disp.InvokeAsync(() => { win.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); });
            server.Stop();
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    [Fact]
    public async Task The_MCP_server_answers_over_HTTP_at_its_secret_address_only()
    {
        var url = McpServer.Url;
        Assert.StartsWith("http://127.0.0.1:", url);
        using var http = new System.Net.Http.HttpClient();
        var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url)
        {
            Content = new System.Net.Http.StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.ParseAdd("application/json, text/event-stream");
        var r = await http.SendAsync(req);
        Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
        var j = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("computah", (string?)j["result"]!["serverInfo"]!["name"]);
        Assert.Equal("2025-06-18", (string?)j["result"]!["protocolVersion"]);
        var note = await http.PostAsync(url, new System.Net.Http.StringContent("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.Accepted, note.StatusCode);
        // another path on the same port: nothing (the secret is the path)
        var port = new Uri(url).Port;
        var wrong = await http.PostAsync($"http://127.0.0.1:{port}/mcp", new System.Net.Http.StringContent("{}"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, wrong.StatusCode);
        Assert.Contains(url, File.ReadAllText(McpServer.ConfigFile()));
    }

    [Fact]
    public void An_app_made_on_Chromium_is_told_by_its_resources()
    {
        var d = Path.Combine(Path.GetTempPath(), "czapp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(d, "electron", "resources")); File.WriteAllText(Path.Combine(d, "electron", "resources", "app.asar"), "");
            Directory.CreateDirectory(Path.Combine(d, "stub", "app-1.2.3", "resources")); File.WriteAllText(Path.Combine(d, "stub", "app-1.2.3", "resources", "app.asar"), "");
            Directory.CreateDirectory(Path.Combine(d, "plain"));
            Directory.CreateDirectory(Path.Combine(d, "code", "661626d0e7", "resources", "app")); File.WriteAllText(Path.Combine(d, "code", "661626d0e7", "resources", "app", "package.json"), "{}");
            Assert.True(AppWrapper.IsChromiumApp(Path.Combine(d, "code", "Code.exe")));
            Directory.CreateDirectory(Path.Combine(d, "stub", "app-1.10.0", "resources")); File.WriteAllText(Path.Combine(d, "stub", "app-1.10.0", "resources", "app.asar"), "");
            File.WriteAllText(Path.Combine(d, "stub", "app-1.2.3", "Slack.exe"), ""); File.WriteAllText(Path.Combine(d, "stub", "app-1.10.0", "Slack.exe"), "");
            Assert.Equal(Path.Combine(d, "stub", "app-1.10.0", "Slack.exe"), AppWrapper.RealExe(Path.Combine(d, "stub", "Slack.exe")));
            Assert.Equal(Path.Combine(d, "electron", "Code.exe"), AppWrapper.RealExe(Path.Combine(d, "electron", "Code.exe")));
            Assert.True(AppWrapper.IsChromiumApp(Path.Combine(d, "electron", "Code.exe")));
            Assert.True(AppWrapper.IsChromiumApp(Path.Combine(d, "stub", "Slack.exe")));
            Assert.False(AppWrapper.IsChromiumApp(Path.Combine(d, "plain", "notepad.exe")));
        }
        finally { try { Directory.Delete(d, true); } catch { } }
    }

    /// A page of another program reached through its DevTools port (as an Electron app started through Computah is):
    /// read, type, click and the network work on it as on a browser tab. (Edge, headless, stands in for the app.)
    [Fact]
    public async Task A_page_of_an_app_reached_by_its_DevTools_port_is_used_like_a_tab()
    {
        var edge = new[] { @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe" }.FirstOrDefault(File.Exists);
        if (edge == null) return;   // (no Chromium on this machine)
        var port = new Random().Next(42000, 48000);
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext c; try { c = await server.GetContextAsync(); } catch { return; }
                var api = c.Request.Url!.AbsolutePath == "/api";
                var b = Encoding.UTF8.GetBytes(api ? JsonSerializer.Serialize(new { ok = c.Request.QueryString["x"] }) : Html);
                c.Response.ContentType = api ? "application/json" : "text/html";
                await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
            }
        });
        var dev = port + 1;
        var profile = Path.Combine(Path.GetTempPath(), "czedge-" + Guid.NewGuid().ToString("N")[..8]);
        var psi = new System.Diagnostics.ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var a in new[] { "--headless=new", $"--remote-debugging-port={dev}", $"--user-data-dir={profile}", "--no-first-run", "about:blank" }) psi.ArgumentList.Add(a);
        var proc = System.Diagnostics.Process.Start(psi)!;
        WebPage? page = null; CdpClient? cdp = null;
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            string? ws = null;
            for (var i = 0; i < 60 && ws == null; i++)
            {
                await Task.Delay(500);
                try { ws = (JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{dev}/json/list")) as JsonArray)?.FirstOrDefault(t => (string?)t!["type"] == "page")?["webSocketDebuggerUrl"]?.ToString(); } catch { }
            }
            Assert.NotNull(ws);
            cdp = await CdpClient.Connect(ws!);
            page = WebPages.Add(cdp, "", "about:blank", () => "a test app's window");
            Assert.StartsWith("a", page.Id);
            await Task.Delay(300);   // (its network watch on)
            await BrowserTool.Run(A(new { action = "navigate", page = page.Id, url = $"http://127.0.0.1:{port}/" }));
            var (read, _, f) = await BrowserTool.Run(A(new { action = "read", page = page.Id }));
            Assert.False(f, read);
            Assert.Contains("Shop test", read);
            var input = System.Text.RegularExpressions.Regex.Match(read, @"\[(\d+)\] input text").Groups[1].Value;
            var go = System.Text.RegularExpressions.Regex.Match(read, @"\[(\d+)\] button ""Go""").Groups[1].Value;
            await BrowserTool.Run(A(new { action = "type", page = page.Id, element = input, text = "chair" }));
            await BrowserTool.Run(A(new { action = "click", page = page.Id, element = go }));
            var (waited, _, _) = await BrowserTool.Run(A(new { action = "wait", page = page.Id, text = "got chair", ms = 8000 }));
            Assert.Equal("It's there.", waited);
            var (net, _, _) = await BrowserTool.Run(A(new { action = "network", page = page.Id, filter = "/api" }));
            Assert.Contains("/api?x=chair", net);
            var reqId = int.Parse(System.Text.RegularExpressions.Regex.Match(net, @"#(\d+)").Groups[1].Value);
            var (body, _, _) = await BrowserTool.Run(A(new { action = "response", page = page.Id, id = reqId }));
            Assert.Contains("\"ok\":\"chair\"", body);
            var (tabs, _, _) = await BrowserTool.Run(A(new { action = "tabs" }));
            Assert.Contains(page.Id + "  a test app's window: Shop test", tabs);
        }
        finally
        {
            if (page != null) WebPages.Remove(page);
            cdp?.Dispose();
            try { proc.Kill(true); proc.WaitForExit(5000); } catch { }
            server.Stop();
            try { Directory.Delete(profile, true); } catch { }
        }
    }
}
