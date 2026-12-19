using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// Every web page Computah has open in its own browser engine (the Computah browser's tabs, the app canvases' pages),
/// each with an id the agent uses (b1, b2… for browser tabs, c1, c2… for canvases). Through it the agent reads a page
/// as text with numbered parts (no screenshot), clicks and types (trusted input, through the DevTools protocol: the
/// user's keyboard and mouse are never used), runs scripts, and reads the page's network traffic.
public static class WebPages
{
    static readonly ConcurrentDictionary<string, WebPage> pages = new();
    static int nextBrowser, nextCanvas, nextApp;
    static string? lastUsed;

    public static WebPage Add(WebView2 web, string kind, Func<string>? describe = null)
    {
        var id = kind == "canvas" ? "c" + Interlocked.Increment(ref nextCanvas) : "b" + Interlocked.Increment(ref nextBrowser);
        var p = new WebPage(id, kind, web, describe);
        pages[id] = p;
        return p;
    }

    /// A page of an app Computah started with its DevTools port open (an Electron app): a1, a2…
    public static WebPage Add(CdpClient remote, string title, string url, Func<string> describe)
    {
        var id = "a" + Interlocked.Increment(ref nextApp);
        var p = new WebPage(id, remote, title, url, describe);
        pages[id] = p;
        return p;
    }

    public static void Remove(WebPage p) { pages.TryRemove(p.Id, out _); if (lastUsed == p.Id) lastUsed = null; }

    public static IReadOnlyList<WebPage> All => pages.Values.OrderBy(p => p.Kind).ThenBy(p => p.Number).ToList();

    /// The page asked for, or the one used last, or the browser's front tab.
    public static WebPage? Find(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id)) return pages.TryGetValue(id.Trim(), out var p) ? Used(p) : null;
        if (lastUsed != null && pages.TryGetValue(lastUsed, out var l)) return l;
        return BrowserWindow.FrontPage is { } f ? Used(f) : All.FirstOrDefault();
    }

    public static WebPage Used(WebPage p) { lastUsed = p.Id; return p; }
}

public sealed class WebPage
{
    public string Id { get; }
    public string Kind { get; }            // "browser", "canvas" or "app"
    public int Number => int.TryParse(Id[1..], out var n) ? n : 0;
    readonly WebView2? web;                // a page in Computah (a browser tab, a canvas)
    readonly CdpClient? remote;            // or a page of an app it started (its DevTools connection)
    internal string RemoteTitle = "", RemoteUrl = "";
    readonly Func<string>? describe;
    readonly object netGate = new();
    readonly LinkedList<Net> net = new();
    int netSeq;

    sealed class Net
    {
        public int Id; public DateTime At; public string Method = ""; public string Url = ""; public int Status; public string Type = "";
        public string? RequestBody; public string Rid = ""; public string Kind = "";
    }

    internal WebPage(string id, string kind, WebView2 web, Func<string>? describe)
    {
        Id = id; Kind = kind; this.web = web; this.describe = describe;
        web.Dispatcher.Invoke(() =>
        {
            if (web.CoreWebView2 is { } c) Hook((ev, f) => c.GetDevToolsProtocolEventReceiver(ev).DevToolsProtocolEventReceived += (_, e) => f(e.ParameterObjectAsJson));
            else web.CoreWebView2InitializationCompleted += (_, e) => { if (e.IsSuccess && web.CoreWebView2 is { } c2) Hook((ev, f) => c2.GetDevToolsProtocolEventReceiver(ev).DevToolsProtocolEventReceived += (_, a) => f(a.ParameterObjectAsJson)); };
        });
    }

    internal WebPage(string id, CdpClient remote, string title, string url, Func<string> describe)
    {
        Id = id; Kind = "app"; this.remote = remote; this.describe = describe; RemoteTitle = title; RemoteUrl = url;
        Hook((ev, f) => remote.On(ev, f));
    }

    public bool Gone => remote is { Open: false };

    // the page's traffic from Chromium's own network events (a response's body is asked for when wanted)
    async void Hook(Action<string, Action<string>> on)
    {
        try
        {
            on("Network.requestWillBeSent", json =>
            {
                try
                {
                    var j = JsonNode.Parse(json);
                    var n = new Net
                    {
                        Id = Interlocked.Increment(ref netSeq), At = DateTime.Now, Rid = (string?)j?["requestId"] ?? "",
                        Method = (string?)j?["request"]?["method"] ?? "", Url = (string?)j?["request"]?["url"] ?? "", Kind = (string?)j?["type"] ?? "",
                    };
                    if ((string?)j?["request"]?["postData"] is { Length: > 0 } pd) n.RequestBody = pd.Length > 4000 ? pd[..4000] + "…" : pd;
                    lock (netGate) { net.AddLast(n); while (net.Count > 400) net.RemoveFirst(); }
                }
                catch { }
            });
            on("Network.responseReceived", json =>
            {
                try
                {
                    var j = JsonNode.Parse(json);
                    var rid = (string?)j?["requestId"];
                    lock (netGate)
                        if (net.LastOrDefault(x => x.Rid == rid) is { } n) { n.Status = (int?)j?["response"]?["status"] ?? 0; n.Type = (string?)j?["response"]?["mimeType"] ?? ""; }
                }
                catch { }
            });
            on("Network.loadingFailed", json =>
            {
                try
                {
                    var j = JsonNode.Parse(json);
                    var rid = (string?)j?["requestId"];
                    lock (netGate) if (net.LastOrDefault(x => x.Rid == rid) is { } n) n.Type = "failed: " + ((string?)j?["errorText"] ?? "");
                }
                catch { }
            });
            await Cdp("Network.enable", new { });
        }
        catch (Exception ex) { Paths.Log("web page network: " + ex.Message); }
    }

    // ---------- on the page's own UI thread ----------

    Task<T> On<T>(Func<Task<T>> f) => web!.Dispatcher.InvokeAsync(f).Task.Unwrap();

    CoreWebView2 Core => web?.CoreWebView2 ?? throw new InvalidOperationException("the page isn't ready yet");

    public string Title => web == null ? RemoteTitle : web.Dispatcher.Invoke(() => web.CoreWebView2?.DocumentTitle ?? "");
    public string Url => web == null ? RemoteUrl : web.Dispatcher.Invoke(() => web.CoreWebView2?.Source ?? web.Source?.ToString() ?? "");
    public string Describe => describe?.Invoke() ?? (Kind == "canvas" ? "an app canvas" : "a Computah browser tab");

    /// A DevTools protocol call; its JSON answer.
    public Task<JsonNode?> Cdp(string method, object args) =>
        remote != null ? remote.Call(method, args)
        : On(async () => JsonNode.Parse(await Core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args, CdpJson))));

    // a missing value is left out: Chromium refuses a null where it wants a string ("text": null for Escape, Ctrl+A)
    internal static readonly JsonSerializerOptions CdpJson = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    // an app's page: a navigation by the protocol, then its document complete (at most 30 s)
    async Task RemoteGo(Func<Task> go)
    {
        await go();
        await Task.Delay(300);
        for (var i = 0; i < 100; i++)
        {
            try { if ((string?)await Eval("return document.readyState") == "complete") break; } catch { }
            await Task.Delay(300);
        }
        try { var r = await Eval("return [document.title, location.href]"); RemoteTitle = (string?)r?[0] ?? RemoteTitle; RemoteUrl = (string?)r?[1] ?? RemoteUrl; } catch { }
    }

    /// A script run in the page as the body of an async function (its return value comes back as JSON).
    public async Task<JsonNode?> Eval(string body, int timeoutMs = 20000)
    {
        var r = await Cdp("Runtime.evaluate", new { expression = "(async () => {\n" + body + "\n})()", awaitPromise = true, returnByValue = true, timeout = timeoutMs, userGesture = true });
        if (r?["exceptionDetails"] is { } ex)
            throw new InvalidOperationException((string?)ex["exception"]?["description"] ?? (string?)ex["text"] ?? "the script failed");
        return r?["result"]?["value"]?.DeepClone();
    }

    public Task Navigate(string url) => remote != null ? RemoteGo(() => Cdp("Page.navigate", new { url })) : On(async () => { await Loaded(() => Core.Navigate(url)); return 0; });
    public Task Back() => remote != null ? RemoteGo(() => Eval("history.back(); return 0")) : On(async () => { if (Core.CanGoBack) await Loaded(() => Core.GoBack()); return 0; });
    public Task Forward() => remote != null ? RemoteGo(() => Eval("history.forward(); return 0")) : On(async () => { if (Core.CanGoForward) await Loaded(() => Core.GoForward()); return 0; });
    public Task Reload() => remote != null ? RemoteGo(() => Cdp("Page.reload", new { })) : On(async () => { await Loaded(() => Core.Reload()); return 0; });

    // a navigation started by `go`, waited for (at most 30 s: a page that never finishes loading is used as it is)
    async Task Loaded(Action go)
    {
        var done = new TaskCompletionSource();
        void On(object? s, CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult();
        Core.NavigationCompleted += On;
        try { go(); await Task.WhenAny(done.Task, Task.Delay(30000)); }
        finally { Core.NavigationCompleted -= On; }
    }

    public Task<byte[]> Screenshot() => remote != null
        ? remote.Call("Page.captureScreenshot", new { format = "png" }).ContinueWith(t => Convert.FromBase64String((string?)t.Result?["data"] ?? ""))
        : On(async () =>
    {
        using var ms = new MemoryStream();
        await Core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
        return ms.ToArray();
    });

    // ---------- reading ----------

    /// The page as the agent reads it: its address and title, its parts it can use (numbered: click and type take the
    /// number), then its text.
    public async Task<string> Read(string? within, bool full)
    {
        var res = await Eval(ReadJs + $"\nreturn czRead({JsonSerializer.Serialize(within)}, {(full ? "true" : "false")});");
        if (res == null) return "(nothing came back)";
        RemoteTitle = (string?)res["title"] ?? RemoteTitle; RemoteUrl = (string?)res["url"] ?? RemoteUrl;
        var sb = new StringBuilder();
        sb.Append("Page ").Append(Id).Append(": ").Append((string?)res["title"]).Append('\n').Append((string?)res["url"]).Append("\n\n");
        if (res["els"] is JsonArray els && els.Count > 0)
        {
            sb.Append("Parts (click or type by number):\n");
            foreach (var e in els) sb.Append((string?)e).Append('\n');
            sb.Append('\n');
        }
        sb.Append("Text:\n").Append((string?)res["text"]);
        if ((bool?)res["cut"] == true) sb.Append("\n… (cut: read again with full, or with a selector for one part)");
        return sb.ToString();
    }

    const string ReadJs = """
        function czRead(within, full) {
          window.__czN = window.__czN || 0;
          const root = within ? document.querySelector(within) : (document.body || document.documentElement);
          if (!root && within) throw new Error('nothing matches ' + within);
          if (!root) return { title: document.title, url: location.href, els: [], text: '(nothing on the page yet: it is still loading)', cut: false };
          const seen = el => { const r = el.getBoundingClientRect(); if (r.width < 1 || r.height < 1) return false; const s = getComputedStyle(el); return s.visibility !== 'hidden' && s.display !== 'none' && s.opacity !== '0'; };
          const name = el => (el.getAttribute('aria-label') || el.innerText || el.value || el.getAttribute('title') || el.getAttribute('alt') || el.getAttribute('placeholder') || '').replace(/\s+/g, ' ').trim().slice(0, 80);
          const sel = 'a[href],button,input:not([type=hidden]),textarea,select,[role=button],[role=link],[role=checkbox],[role=radio],[role=tab],[role=menuitem],[role=option],[role=switch],[role=combobox],[role=textbox],[contenteditable=""],[contenteditable=true],summary,[onclick]';
          const els = [];
          const max = full ? 1500 : 300;
          for (const el of root.querySelectorAll(sel)) {
            if (els.length >= max) break;
            if (!seen(el)) continue;
            if (!el.dataset.czN) el.dataset.czN = String(++window.__czN);
            const tag = el.tagName.toLowerCase(), role = el.getAttribute('role');
            let kind = role || (tag === 'a' ? 'link' : tag === 'input' ? 'input ' + (el.type || 'text') : tag);
            let line = '[' + el.dataset.czN + '] ' + kind + ' "' + name(el) + '"';
            if (tag === 'input' || tag === 'textarea') { if (el.type === 'checkbox' || el.type === 'radio') line += el.checked ? ' checked' : ' unchecked'; else if (el.type !== 'password') line += ' value="' + String(el.value).slice(0, 120) + '"'; if (el.name) line += ' name=' + el.name; }
            if (tag === 'select') line += ' value="' + (el.selectedOptions[0] ? el.selectedOptions[0].text : '') + '" options: ' + [...el.options].slice(0, 20).map(o => o.text.trim()).join(' | ');
            if (tag === 'a') { const h = el.getAttribute('href'); if (h && !h.startsWith('javascript:')) line += ' -> ' + h.slice(0, 160); }
            if (el.disabled) line += ' disabled';
            if (el.getAttribute('aria-expanded')) line += ' expanded=' + el.getAttribute('aria-expanded');
            els.push(line);
          }
          const limit = full ? 60000 : 8000;
          let text = (root.innerText || '').replace(/[ \t]+/g, ' ').replace(/\n\s*\n+/g, '\n').trim();
          const cut = text.length > limit || els.length >= max;
          return { title: document.title, url: location.href, els, text: text.slice(0, limit), cut };
        }
        """;

    // ---------- acting (trusted input through the DevTools protocol, never the real mouse or keyboard) ----------

    internal static string Target(string? element, string? selector) =>
        !string.IsNullOrWhiteSpace(element) ? $"[data-cz-n=\"{element.Trim().TrimStart('[').TrimEnd(']')}\"]" :
        !string.IsNullOrWhiteSpace(selector) ? selector! : throw new ArgumentException("give element (a number from read) or selector");

    // the part scrolled into view: its middle on the page (CSS pixels)
    async Task<(double x, double y, string what)> Locate(string target)
    {
        var r = await Eval($$"""
            const el = document.querySelector({{JsonSerializer.Serialize(target)}});
            if (!el) throw new Error('no part matches: ' + {{JsonSerializer.Serialize(target)}} + ' (read the page again: numbers come from read)');
            el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
            const b = el.getBoundingClientRect();
            return { x: b.left + b.width / 2, y: b.top + b.height / 2, what: (el.tagName.toLowerCase() + ' "' + (el.innerText || el.value || el.getAttribute('aria-label') || '').trim().slice(0, 60) + '"') };
            """);
        return ((double?)r?["x"] ?? 0, (double?)r?["y"] ?? 0, (string?)r?["what"] ?? "");
    }

    public async Task<string> Click(string? element, string? selector, bool right = false, int count = 1, Func<string, Task<bool>>? confirm = null)
    {
        var (x, y, what) = await Locate(Target(element, selector));
        // "Send", "Pay", "Delete" on a page with the person's sign-ins: the same card as such a click on the screen
        if (confirm != null && ActionSafety.IsOutward(what) && !await confirm(what))
            return "Not clicked: " + what + ".";
        var button = right ? "right" : "left";
        await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
        for (var i = 1; i <= count; i++)
        {
            await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = i });
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = i });
        }
        await Task.Delay(150);
        return "Clicked " + what + ".";
    }

    public async Task<string> Type(string? element, string? selector, string text, bool clear, bool enter)
    {
        var target = Target(element, selector);
        await Eval($$"""
            const el = document.querySelector({{JsonSerializer.Serialize(target)}});
            if (!el) throw new Error('no part matches: ' + {{JsonSerializer.Serialize(target)}});
            el.scrollIntoView({ block: 'center', behavior: 'instant' });
            el.focus();
            if ({{(clear ? "true" : "false")}}) { if (el.select) el.select(); else { const r = document.createRange(); r.selectNodeContents(el); const s = getSelection(); s.removeAllRanges(); s.addRange(r); } }
            else if (el.setSelectionRange && typeof el.value === 'string') { try { el.setSelectionRange(el.value.length, el.value.length); } catch (e) { } }
            return true;
            """);
        if (clear && text.Length == 0) await Key("Delete");
        if (text.Length > 0) await Cdp("Input.insertText", new { text });
        if (enter) await Key("Enter");
        await Task.Delay(100);
        return "Typed" + (enter ? " and pressed Enter" : "") + ".";
    }

    static readonly Dictionary<string, (string code, int vk, string? text)> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = ("Enter", 13, "\r"), ["Tab"] = ("Tab", 9, null), ["Escape"] = ("Escape", 27, null), ["Backspace"] = ("Backspace", 8, null),
        ["Delete"] = ("Delete", 46, null), ["ArrowUp"] = ("ArrowUp", 38, null), ["ArrowDown"] = ("ArrowDown", 40, null),
        ["ArrowLeft"] = ("ArrowLeft", 37, null), ["ArrowRight"] = ("ArrowRight", 39, null), ["Home"] = ("Home", 36, null), ["End"] = ("End", 35, null),
        ["PageUp"] = ("PageUp", 33, null), ["PageDown"] = ("PageDown", 34, null), ["Space"] = ("Space", 32, " "),
    };

    /// A key pressed in the page (to what has the page's focus). Modifiers: "Control+a", "Shift+Tab".
    public async Task<string> Key(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var key = parts.Length > 0 ? parts[^1] : "";
        var mods = 0;
        foreach (var m in parts[..^1])
            mods |= m.ToLowerInvariant() switch { "alt" => 1, "control" or "ctrl" => 2, "meta" or "cmd" => 4, "shift" => 8, _ => 0 };
        string code; int vk; string? text;
        if (Keys.TryGetValue(key, out var k)) (code, vk, text) = k;
        else if (key.Length == 1) { var c = char.ToUpperInvariant(key[0]); code = char.IsLetter(c) ? "Key" + c : char.IsDigit(c) ? "Digit" + c : ""; vk = c; text = mods is 0 or 8 ? key : null; }
        else throw new ArgumentException("unknown key: " + key);
        await Cdp("Input.dispatchKeyEvent", new { type = text != null ? "keyDown" : "rawKeyDown", key = key.Length == 1 ? key : code, code, windowsVirtualKeyCode = vk, modifiers = mods, text });
        await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key = key.Length == 1 ? key : code, code, windowsVirtualKeyCode = vk, modifiers = mods });
        return "Pressed " + combo + ".";
    }

    public async Task<string> Wait(string? selector, string? text, int ms)
    {
        ms = Math.Clamp(ms <= 0 ? 10000 : ms, 100, 60000);
        if (selector == null && text == null) { await Task.Delay(ms); return "Waited."; }
        var r = await Eval($$"""
            const sel = {{JsonSerializer.Serialize(selector)}}, txt = {{JsonSerializer.Serialize(text)}};
            const end = Date.now() + {{ms}};
            while (Date.now() < end) {
              if ((!sel || document.querySelector(sel)) && (!txt || (document.body && document.body.innerText.includes(txt)))) return true;
              await new Promise(r => setTimeout(r, 150));
            }
            return false;
            """, ms + 5000);
        return (bool?)r == true ? "It's there." : "Not there after " + ms + " ms.";
    }

    // ---------- network ----------

    public string Network(string? filter, int since)
    {
        List<Net> list;
        lock (netGate) list = net.Where(n => n.Id > since && (string.IsNullOrEmpty(filter) || n.Url.Contains(filter, StringComparison.OrdinalIgnoreCase) || n.Type.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        if (list.Count == 0) return since > 0 ? "No requests since #" + since + "." : "No requests seen" + (filter != null ? " matching " + filter : "") + ".";
        var sb = new StringBuilder();
        foreach (var n in list.TakeLast(150))
            sb.Append('#').Append(n.Id).Append(' ').Append(n.At.ToString("HH:mm:ss")).Append(' ').Append(n.Method).Append(' ').Append(n.Status).Append(' ')
              .Append(n.Type.Length > 0 ? n.Type + " " : "").Append(n.Url.Length > 300 ? n.Url[..300] + "…" : n.Url)
              .Append(n.RequestBody is { Length: > 0 } b ? "\n    body: " + b.Replace("\n", " ") : "").Append('\n');
        if (list.Count > 150) sb.Insert(0, $"(the last 150 of {list.Count})\n");
        return sb.ToString();
    }

    public async Task<string> ResponseBody(int id)
    {
        Net? n; lock (netGate) n = net.FirstOrDefault(x => x.Id == id);
        if (n == null) return "No request #" + id + " (see network).";
        JsonNode? r;
        try { r = await Cdp("Network.getResponseBody", new { requestId = n.Rid }); }
        catch (Exception ex) { return $"#{n.Id}: its body can't be read ({ex.Message.Split('\n')[0]}): it may be gone (the page loaded again) or have none."; }
        var body = (string?)r?["body"] ?? "";
        if ((bool?)r?["base64Encoded"] == true) body = n.Type.StartsWith("image/") || n.Type.Contains("octet") ? $"({Convert.FromBase64String(body).Length} bytes of {n.Type})" : Encoding.UTF8.GetString(Convert.FromBase64String(body));
        var cut = body.Length > 200_000;
        return $"#{n.Id} {n.Method} {n.Status} {n.Url}\n\n" + (cut ? body[..200_000] + "\n… (cut at 200,000 characters)" : body);
    }
}
