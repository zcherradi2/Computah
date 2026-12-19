using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// One DevTools protocol connection (a page of an app Computah started): calls answered by id, events to handlers.
public sealed class CdpClient : IDisposable
{
    readonly ClientWebSocket ws = new();
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> waiting = new();
    readonly ConcurrentDictionary<string, List<Action<string>>> handlers = new();
    readonly SemaphoreSlim sending = new(1, 1);
    int seq;
    public bool Open => ws.State == WebSocketState.Open;

    public static async Task<CdpClient> Connect(string wsUrl)
    {
        var c = new CdpClient();
        c.ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await c.ws.ConnectAsync(new Uri(wsUrl), new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        _ = Task.Run(c.Receive);
        return c;
    }

    public void On(string ev, Action<string> f) => handlers.GetOrAdd(ev, _ => new()).Add(f);

    public async Task<JsonNode?> Call(string method, object args)
    {
        if (!Open) throw new InvalidOperationException("the app's page is gone (closed, or the app quit)");
        var id = Interlocked.Increment(ref seq);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = tcs;
        var msg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, method, @params = args }, WebPage.CdpJson));
        await sending.WaitAsync();
        try { await ws.SendAsync(msg, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { sending.Release(); }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(130)));
        waiting.TryRemove(id, out _);
        if (done != tcs.Task) throw new TimeoutException(method + " got no answer");
        return await tcs.Task;
    }

    async Task Receive()
    {
        var buf = new byte[1 << 16];
        var ms = new MemoryStream();
        try
        {
            while (Open)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ms.SetLength(0);
                JsonNode? j; try { j = JsonNode.Parse(text); } catch { continue; }
                if ((int?)j?["id"] is int id && waiting.TryGetValue(id, out var t))
                {
                    if (j!["error"] is { } err) t.TrySetException(new InvalidOperationException((string?)err["message"] ?? "error"));
                    else t.TrySetResult(j["result"]?.DeepClone());
                }
                else if ((string?)j?["method"] is { } m && handlers.TryGetValue(m, out var hs))
                {
                    var p = j!["params"]?.ToJsonString() ?? "{}";
                    foreach (var h in hs.ToList()) try { h(p); } catch { }
                }
            }
        }
        catch { }
        foreach (var t in waiting.Values) t.TrySetException(new InvalidOperationException("the app's page is gone"));
    }

    public void Dispose() { try { ws.Abort(); ws.Dispose(); } catch { } }
}

/// Apps Computah starts itself to reach them fully: an app made on Chromium (Electron: VS Code, Slack, Discord, Teams,
/// Notion, Obsidian…) gets its DevTools port, and each of its windows becomes a page the browser tool works on (a1,
/// a2…: read as text, click, type, scripts, its network). A WPF or WinForms app Computah builds on an app canvas has
/// its hook inside instead (hook\). Any other app is started as it is: the screen and UI Automation reach it.
public static class AppWrapper
{
    sealed class Wrapped
    {
        public Process Proc = null!; public int Port; public string Name = "";
        public readonly Dictionary<string, WebPage> Pages = new();   // DevTools target id → page
    }
    static readonly List<Wrapped> apps = new();

    /// An app made on Chromium: Electron's resources next to its exe, or a known Chromium shell.
    public static bool IsChromiumApp(string exe)
    {
        var dir = Path.GetDirectoryName(exe) ?? "";
        if (Electron(dir)) return true;
        // (its Electron files one folder down: VS Code's <version>\resources\app; a launcher stub's app-<version>: Slack, Discord)
        try { return Directory.EnumerateDirectories(dir).Any(Electron); } catch { return false; }
    }

    static bool Electron(string dir) =>
        File.Exists(Path.Combine(dir, "resources", "app.asar")) || File.Exists(Path.Combine(dir, "resources", "app", "package.json"));

    /// What to start: a launcher stub (Squirrel's: Discord, Slack) hands its start on without the DevTools port, so the
    /// real exe in its newest app-<version> folder is started instead.
    internal static string RealExe(string exe)
    {
        var dir = Path.GetDirectoryName(exe) ?? "";
        if (Electron(dir)) return exe;
        var real = Directory.EnumerateDirectories(dir, "app-*").Where(Electron)
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d)[4..], out var v) ? v : new Version(0, 0))
            .Select(d => Path.Combine(d, Path.GetFileName(exe))).FirstOrDefault(File.Exists);
        return real ?? exe;
    }

    /// The app started through Computah; what the agent can now reach in it.
    public static async Task<string> Launch(string exe, string? args)
    {
        exe = Environment.ExpandEnvironmentVariables(exe.Trim().Trim('"'));
        if (!File.Exists(exe)) return "No such program: " + exe;
        var name = Path.GetFileNameWithoutExtension(exe);
        if (!IsChromiumApp(exe))
        {
            Process.Start(new ProcessStartInfo(exe, args ?? "") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
            return $"Started {name}. It isn't made on Chromium, so it has no page access: work with it on screen (its parts come with the screenshot), or, if it's a WPF or WinForms app whose source you have, open its app canvas.";
        }
        // one that's already running only hands the new start to itself (and keeps no DevTools port): it must be closed first
        var running = Process.GetProcessesByName(name).Where(p => { try { return string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase); } catch { return false; } }).ToList();
        lock (apps) if (apps.Any(a => !a.Proc.HasExited && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))) return name + " is already running through Computah. " + BrowserTool.Tabs();
        // (a second copy on its own profile is its own app: VS Code and most Electron apps run one per user-data-dir)
        if (running.Count > 0 && args?.Contains("--user-data-dir") != true) return $"{name} is already running (not through Computah): it can only be reached once it's started by Computah. Ask the user to close it (all its windows, and its icon by the clock), then launch it again.";
        var port = FreePort();
        exe = RealExe(exe);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) };
        psi.ArgumentList.Add($"--remote-debugging-port={port}");
        psi.ArgumentList.Add("--remote-allow-origins=http://127.0.0.1");
        if (!string.IsNullOrWhiteSpace(args)) foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        var w = new Wrapped { Proc = proc, Port = port, Name = name };
        lock (apps) apps.Add(w);
        // its DevTools answering, and its windows: at most 30 s
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(500);
            if (await Sync(w, http) > 0) break;
            if (proc.HasExited && i > 6 && w.Pages.Count == 0)
                return $"{name} started but gave no DevTools access (it may have handed the start to a copy already running, or it turns that access off).";
        }
        _ = Task.Run(() => Follow(w));
        return w.Pages.Count == 0 ? $"Started {name}, but no window of it is reachable yet: try tabs in a moment." : $"Started {name} through Computah. " + BrowserTool.Tabs();
    }

    // its windows followed while it runs: a new one becomes a page, a closed one goes
    static async Task Follow(Wrapped w)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var misses = 0;
        while (misses < 5)
        {
            await Task.Delay(2000);
            try { await Sync(w, http); misses = 0; } catch { misses++; }
        }
        foreach (var p in w.Pages.Values) WebPages.Remove(p);
        lock (apps) apps.Remove(w);
    }

    static async Task<int> Sync(Wrapped w, HttpClient http)
    {
        JsonArray? list;
        try { list = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{w.Port}/json/list")) as JsonArray; } catch { if (w.Pages.Count > 0 && !AnyAlive(w)) throw; return 0; }
        if (list == null) return 0;
        var seen = new HashSet<string>();
        foreach (var t in list)
        {
            if ((string?)t?["type"] != "page") continue;
            var tid = (string?)t["id"] ?? ""; seen.Add(tid);
            var title = (string?)t["title"] ?? ""; var url = (string?)t["url"] ?? "";
            if (w.Pages.TryGetValue(tid, out var have)) { if (!have.Gone) { have.RemoteTitle = title; have.RemoteUrl = url; continue; } WebPages.Remove(have); w.Pages.Remove(tid); }
            if ((string?)t["webSocketDebuggerUrl"] is not { } wsUrl) continue;
            try
            {
                var c = await CdpClient.Connect(wsUrl);
                var name = w.Name;
                w.Pages[tid] = WebPages.Add(c, title, url, () => $"a window of {name} (started through Computah)");
            }
            catch (Exception ex) { Paths.Log("app wrapper connect: " + ex.Message); }
        }
        foreach (var gone in w.Pages.Keys.Where(k => !seen.Contains(k)).ToList()) { WebPages.Remove(w.Pages[gone]); w.Pages.Remove(gone); }
        return w.Pages.Count;
    }

    /// (tests) every app started here ended, with what it started.
    internal static void StopAll() { lock (apps) foreach (var w in apps) try { w.Proc.Kill(true); } catch { } }

    static bool AnyAlive(Wrapped w) { try { return !w.Proc.HasExited || Process.GetProcessesByName(w.Name).Length > 0; } catch { return false; } }

    static IEnumerable<string> SplitArgs(string s) =>
        System.Text.RegularExpressions.Regex.Matches(s, "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }
}
