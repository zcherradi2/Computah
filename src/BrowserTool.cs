using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Assist;

/// The agent's "browser" tool: the same for every agent (the built-in one calls it directly, Claude Code through
/// Computah's MCP server). It works on WebPages: the Computah browser's tabs and the app canvases' pages.
public static class BrowserTool
{
    public const string Name = "browser";

    public const string Description =
        "Computah's own browser, and the app canvases' pages: full, direct access with no screenshot needed. Use it for any " +
        "web task (not the user's screen and mouse). Pages: b1, b2… are browser tabs (the user sees and uses them too; " +
        "sign-ins stay), c1, c2… are app canvases, a1, a2… are windows of apps started through Computah. Actions: tabs (list " +
        "the pages), open (url, new_tab), launch (path to an app's exe, args: an app made on Chromium, like VS Code, Slack, " +
        "Discord, Teams, Notion, Obsidian, is started with full access to its windows as pages; it must not be running " +
        "already), navigate/back/" +
        "forward/reload, read (the page as text: its usable parts numbered, then its text; selector reads one part, full " +
        "reads more), click (element number from read, or a CSS selector; right, double), type (element or selector, text; " +
        "clear replaces what's there; enter presses Enter after), key (e.g. Enter, Escape, Control+a), eval (js: the body of " +
        "an async function run in the page; return a JSON value), wait (selector or text to appear, ms), network (the " +
        "page's requests: method, status, type, url, POST bodies; filter, since), response (id: a request's response body), " +
        "screenshot (only when how it looks matters), close (a tab), mirror (a browser tab's part, by element or selector, as a " +
        "live mock-up window the user sees and uses: what they do on it happens on the page), mirror_focus (mirror m1…: show " +
        "another part, by element or selector), mirrors (list them), mirror_close (mirror). Input is trusted and never uses the real mouse or " +
        "keyboard. Numbers stay on their parts until the page loads again: read again after a navigation.";

    public static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            action = new { type = "string", @enum = new[] { "tabs", "open", "launch", "navigate", "back", "forward", "reload", "read", "click", "type", "key", "eval", "wait", "network", "response", "screenshot", "close", "mirror", "mirror_focus", "mirrors", "mirror_close" } },
            page = new { type = "string", description = "b1, c1… (default: the page used last, or the browser's front tab)" },
            url = new { type = "string" },
            path = new { type = "string", description = "launch: the app's exe" },
            args = new { type = "string", description = "launch: its arguments" },
            new_tab = new { type = "boolean", description = "open: in a new tab (default true)" },
            element = new { type = "string", description = "A part's number from read" },
            selector = new { type = "string", description = "A CSS selector (instead of element; for read: one part of the page)" },
            text = new { type = "string", description = "type: the words; wait: text to wait for" },
            clear = new { type = "boolean" },
            enter = new { type = "boolean" },
            key = new { type = "string" },
            js = new { type = "string" },
            ms = new { type = "integer" },
            filter = new { type = "string", description = "network: only urls or types containing this" },
            since = new { type = "integer", description = "network: only requests after this #" },
            id = new { type = "integer", description = "response: the request's #" },
            full = new { type = "boolean" },
            right = new { type = "boolean" },
            @double = new { type = "boolean" },
            mirror = new { type = "string", description = "mirror_focus, mirror_close: the mirror (m1, m2…)" },
        },
        required = new[] { "action" },
    });

    /// The action done; its text (and a picture for screenshot).
    /// `approve` (title, detail, is it a launch): the session's card for what may not be undone (a click on "Send",
    /// starting a program); null when allowed, else what to tell the agent. Null where there is no card to show
    /// (Claude Code through MCP): then only safe launches run.
    public static async Task<(string text, byte[]? png, bool failed)> Run(JsonElement input, Func<string, string, bool, Task<string?>>? approve = null)
    {
        string? S(string n) => input.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool B(string n, bool d = false) => input.TryGetProperty(n, out var v) ? v.ValueKind == JsonValueKind.True || v.ValueKind != JsonValueKind.False && d : d;
        int I(string n) => input.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
        var action = S("action") ?? "";
        try
        {
            if (action == "tabs") return (Tabs(), null, false);
            if (action == "mirrors") return (await BrowserWindow.MirrorsForAgent(), null, false);
            if (action is "mirror_focus" or "mirror_close")
            {
                if (string.IsNullOrWhiteSpace(S("mirror"))) return (action + " needs mirror (m1, m2…). " + await BrowserWindow.MirrorsForAgent(), null, true);
                if (action == "mirror_close") return (await BrowserWindow.MirrorCloseForAgent(S("mirror")!.Trim()), null, false);
                if (string.IsNullOrWhiteSpace(S("element")) && string.IsNullOrWhiteSpace(S("selector"))) return ("mirror_focus needs element or selector.", null, true);
                return (await BrowserWindow.MirrorFocusForAgent(S("mirror")!.Trim(), WebPage.Target(S("element"), S("selector"))), null, false);
            }
            if (action == "open")
            {
                var url = S("url");
                if (string.IsNullOrWhiteSpace(url)) return ("open needs url.", null, true);
                var p = WebPages.Used(await BrowserWindow.OpenForAgent(url, B("new_tab", true)));
                return ($"Opened in {p.Id}: {p.Title}\n{p.Url}\n(read it to see its parts)", null, false);
            }
            if (action == "launch")
            {
                if (string.IsNullOrWhiteSpace(S("path"))) return ("launch needs path (the app's exe).", null, true);
                // starting a program is running a command: the same OK as one (it went around it before)
                if (approve != null)
                {
                    if (await approve("Start this program?", ("\"" + S("path")!.Trim().Trim('"') + "\" " + (S("args") ?? "")).Trim(), true) is { } no)
                        return (no, null, true);
                }
                else if (LaunchRefused(S("path")!, S("args")) is { } why) return (why, null, true);
                return (await AppWrapper.Launch(S("path")!, S("args")), null, false);
            }
            var page = WebPages.Find(S("page"));
            if (page == null) return (S("page") is { } want ? $"No page {want}. " + Tabs() : "No page is open: open one (action open, url).", null, true);
            switch (action)
            {
                case "navigate":
                    if (string.IsNullOrWhiteSpace(S("url"))) return ("navigate needs url.", null, true);
                    await page.Navigate(S("url")!); return ($"{page.Id}: {page.Title}\n{page.Url}", null, false);
                case "back": await page.Back(); return ($"{page.Id}: {page.Title}\n{page.Url}", null, false);
                case "forward": await page.Forward(); return ($"{page.Id}: {page.Title}\n{page.Url}", null, false);
                case "reload": await page.Reload(); return ($"{page.Id} loaded again: {page.Title}", null, false);
                case "read": return (await page.Read(S("selector"), B("full")), null, false);
                case "click":
                {
                    string? refused = null;
                    var said = await page.Click(S("element"), S("selector"), B("right"), B("double") ? 2 : 1,
                        approve == null || Settings.Load().UltraTrust ? null : async what => (refused = await approve("Click " + what + " in the browser?", page.Title + " — " + page.Url, false)) == null);
                    return (refused ?? said, null, refused != null);
                }
                case "type": return (await page.Type(S("element"), S("selector"), S("text") ?? "", B("clear"), B("enter")), null, false);
                case "key": return (await page.Key(S("key") ?? S("text") ?? "Enter"), null, false);
                case "eval":
                {
                    var js = S("js");
                    if (string.IsNullOrWhiteSpace(js)) return ("eval needs js.", null, true);
                    // (an expression alone is returned as it is)
                    if (!js.Contains("return") && !js.Contains(';') && !js.Contains('\n')) js = "return (" + js + ");";
                    var r = await page.Eval(js, Math.Clamp(I("ms") <= 0 ? 20000 : I("ms"), 100, 120000));
                    var t = r == null ? "undefined" : r.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    return (t.Length > 60000 ? t[..60000] + "\n… (cut)" : t, null, false);
                }
                case "wait": return (await page.Wait(S("selector"), S("text"), I("ms")), null, false);
                case "network": return (page.Network(S("filter"), I("since")), null, false);
                case "response": return (await page.ResponseBody(I("id")), null, false);
                case "mirror":
                    if (page.Kind != "browser") return ("Mirrors are of the Computah browser's tabs (b1, b2…).", null, true);
                    if (string.IsNullOrWhiteSpace(S("element")) && string.IsNullOrWhiteSpace(S("selector"))) return ("mirror needs element or selector.", null, true);
                    return (await BrowserWindow.MirrorForAgent(page.Id, WebPage.Target(S("element"), S("selector"))), null, false);
                case "screenshot": var png = await page.Screenshot(); return ($"{page.Id}: {page.Title}", png, false);
                case "close":
                    if (page.Kind == "app") { await page.Eval("window.close(); return 0"); return ("Asked " + page.Id + " to close.", null, false); }
                    if (page.Kind != "browser") return ("Only a browser tab or an app's window can be closed here.", null, true);
                    return (await BrowserWindow.CloseForAgent(page.Id) ? "Closed " + page.Id + "." : "No such tab.", null, false);
                default: return ($"Unknown action \"{action}\".", null, true);
            }
        }
        catch (Exception ex) { return ("Error: " + ex.Message, null, true); }
    }

    /// Without a card to ask (Claude Code through MCP): only a Chromium app (what launch is for: its pages become
    /// reachable), with nothing in its arguments but its own profile folder (Chromium has flags that start other
    /// programs), or null when it may run.
    internal static string? LaunchRefused(string path, string? args)
    {
        var exe = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (!AppWrapper.IsChromiumApp(exe))
            return "Not started: from here only apps made on Chromium can be launched (their pages become reachable). Ask the user to start it.";
        if (!string.IsNullOrWhiteSpace(args) && !System.Text.RegularExpressions.Regex.IsMatch(args.Trim(), @"^--user-data-dir=(""[^""]*""|\S+)$"))
            return "Not started: from here launch takes no arguments but --user-data-dir=FOLDER.";
        return null;
    }

    public static string Tabs()
    {
        var all = WebPages.All;
        if (all.Count == 0) return "No pages are open (open one with action open).";
        var sb = new StringBuilder("Pages:\n");
        foreach (var p in all) sb.Append(p.Id).Append("  ").Append(p.Describe).Append(": ").Append(p.Title).Append("  ").Append(p.Url).Append('\n');
        return sb.ToString();
    }

    /// A screenshot for an agent that can't take pictures in a tool's answer: kept as a file it can open.
    public static string SavePng(byte[] png)
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-browser");
        Directory.CreateDirectory(dir);
        foreach (var old in new DirectoryInfo(dir).GetFiles("*.png").Where(f => f.CreationTimeUtc < DateTime.UtcNow.AddHours(-2))) try { old.Delete(); } catch { }
        var f = Path.Combine(dir, $"page-{DateTime.Now:HHmmss-fff}.png");
        File.WriteAllBytes(f, png);
        return f;
    }
}
