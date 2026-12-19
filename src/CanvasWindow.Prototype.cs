using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// A project no prototype fits: the user's agent writes one (how to run it, where its elements are, how its server
/// says a rebuild is done), Computah tries it on the image, sends what failed back, and keeps the one that passes.
/// A prototype an agent made for another project is tried here first; one that fails here is fixed (and kept beside).
public sealed partial class CanvasWindow
{
    const int PrototypeTries = 3;
    static readonly TimeSpan AgentTurnMax = TimeSpan.FromMinutes(10);
    CancellationTokenSource? prototypeCancel;
    string? prototypeWhy;      // why the project has no prototype (the agent said it can't be a page, it was stopped…)

    /// The image has a prototype that works on it, or the agent made one. False: prototypeWhy says why not.
    async Task<bool> EnsurePrototype(CanvasMirror m)
    {
        prototypeWhy = null;
        if (m.Prototype == null)
        {
            if (CanvasPrototype.Declined(m.App) is { } no) { prototypeWhy = no; ServerStep("Your agent said before that this project can't be shown as a page: " + no, failed: true); return false; }
            foreach (var (f, why) in CanvasPrototype.Ignored) ServerStep($"A prototype file isn't used ({Path.GetFileName(f)}): {why}");
            return await MakePrototype(m);
        }
        var p = m.Prototype;
        var key = CanvasPrototype.KeyOf(m.App);
        if (p.BuiltIn || p.TriedOn.Contains(key)) return true;
        ServerStep($"Using the prototype \"{p.Name}\" your agent made for another project: trying it on this one first");
        prototypeCancel = new CancellationTokenSource();
        PrototypeTrial.Result r;
        try { r = await Trial(m, p, prototypeCancel.Token); }
        finally { prototypeCancel = null; }
        if (r.Report.Contains("FAILED: stopped")) { m.Stop(); prototypeWhy = "stopped"; return false; }
        Steps(r.Report);
        if (r.Ok) { p.TriedOn.Add(key); try { p.Save(); } catch { } return true; }
        m.Stop();
        return await MakePrototype(m, p, r.Report + "\nTHE SERVER'S LAST OUTPUT:\n" + TailOf(m.ServerLog, 1800));
    }

    async Task<bool> MakePrototype(CanvasMirror m, CanvasPrototype? broken = null, string? why = null)
    {
        if (ChatSend == null) { prototypeWhy = "no agent is connected to write how to run it"; ServerStep("No prototype fits this project, and no agent is connected to write one", failed: true); return false; }
        prototypeCancel = new CancellationTokenSource();
        var stop = prototypeCancel.Token;
        string? feedback = broken != null ? $"THE PROTOTYPE THAT FAILED ON THIS PROJECT (it worked on another):\n{broken.ToJson()}\nWHAT HAPPENED:\n{why}"
                         : why != null ? "COMPUTAH'S OWN WAY TO RUN IT FAILED (write one that works):\n" + why : null;
        try
        {
            for (var attempt = 1; attempt <= PrototypeTries; attempt++)
            {
                if (closedFlag || stop.IsCancellationRequested) { prototypeWhy = "stopped"; return false; }
                var what = attempt == 1 && broken == null ? "Computah doesn't know this kind of project yet: your agent is writing its prototype (how to run it, and where its elements are)"
                         : attempt == 1 ? $"The prototype \"{broken!.Name}\" didn't work here: your agent is fixing it"
                         : $"Your agent is fixing its prototype (try {attempt} of {PrototypeTries})";
                ServerStep(what);
                await Dispatcher.InvokeAsync(() => ShowPreparing(what, cancel: true));
                var reply = await AskAgent(PrototypePrompt(m, feedback, attempt), attempt == 1 ? "Teaching Computah this kind of project" : $"Fixing the project's prototype (try {attempt})", stop);
                if (closedFlag || stop.IsCancellationRequested) { prototypeWhy = "stopped"; ServerStep("Stopped", failed: true); return false; }
                if (reply == null) { prototypeWhy = $"your agent didn't answer in {AgentTurnMax.TotalMinutes:0} minutes"; ServerStep(prototypeWhy, failed: true); return false; }
                if (NotPossible(reply) is { } no)
                {
                    // the agent says it can't be a page: said to the user, remembered for this project (not asked again)
                    prototypeWhy = no;
                    try { CanvasPrototype.Decline(m.App, no); } catch { }
                    ServerStep("Your agent says this project can't be shown as a page: " + no, failed: true);
                    return false;
                }
                var json = PrototypeJson(reply);
                if (json == null) { feedback = "Your answer had neither a ```json block with the prototype nor a line starting NOT POSSIBLE:."; ServerStep("The agent's answer had no prototype: asking again"); continue; }
                var p = CanvasPrototype.Parse(json, out var problem);
                if (p != null) { p.TriedOn.Clear(); p.Verified = null; }   // (where it passed is Computah's to say, never echoed back)
                if (p == null) { feedback = "THE PROTOTYPE YOU GAVE:\n" + json + "\nIT CAN'T BE USED: " + problem; ServerStep("Its prototype can't be used (" + problem + "): asking again"); continue; }
                ServerStep($"Trying the prototype \"{p.Name}\": {p.Run}");
                m.Prototype = p;
                await Task.Run(m.MarkAll);
                var r = await Trial(m, p, stop);
                Steps(r.Report);
                if (stop.IsCancellationRequested) { m.Stop(); m.Prototype = null; prototypeWhy = "stopped"; return false; }
                if (r.Ok)
                {
                    p.Verified = $"{DateTime.Now:yyyy-MM-dd}: " + string.Join("; ", Lines(r.Report));
                    p.TriedOn.Add(CanvasPrototype.KeyOf(m.App));
                    // a fix of one that works on other projects is kept beside it (they keep theirs)
                    try { var f = p.Save(asNew: broken is { TriedOn.Count: > 0 }); ServerStep($"Kept for every project of this kind: {f}", ok: true); }
                    catch (Exception ex) { ServerStep("Couldn't keep it: " + ex.Message); }
                    return true;
                }
                feedback = "THE PROTOTYPE YOU GAVE:\n" + p.ToJson() + "\nCOMPUTAH TRIED IT:\n" + r.Report + "\nTHE SERVER'S LAST OUTPUT:\n" + TailOf(m.ServerLog, 1800);
                m.Stop();
                m.Prototype = null;
            }
            prototypeWhy = $"no working prototype after {PrototypeTries} tries (the Server tab shows what failed)";
            ServerStep($"No working prototype after {PrototypeTries} tries", failed: true);
            return false;
        }
        finally { prototypeCancel = null; }
    }

    static IEnumerable<string> Lines(string report) => report.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimStart('-', ' ').TrimEnd());
    void Steps(string report) { foreach (var l in Lines(report)) ServerStep(l, failed: l.StartsWith("FAILED")); }

    /// The canvas's "preparing" page with this step (and a Stop button while the agent works).
    void ShowPreparing(string step, bool cancel = false, string cancelDo = "stopPrototype")
    {
        if (closedFlag || web.CoreWebView2 == null) return;
        downShown = true;
        web.CoreWebView2.NavigateToString("<!doctype html><html><head><meta charset=\"utf-8\"><style>body{margin:0;display:grid;place-items:center;height:100vh;background:#1C1D24;color:#E5E7EB;font:15px Segoe UI,sans-serif}div{max-width:560px;padding:24px;line-height:1.5}#st{margin-top:14px;color:#5CE1FF;font-size:13px;min-height:2.6em}small{color:#9CA3AF;font-size:12px}@keyframes p{50%{opacity:.35}}b{animation:p 1.6s infinite}button{margin-top:10px;font:600 12px Segoe UI,sans-serif;border:1px solid #4B5563;border-radius:6px;padding:6px 12px;background:transparent;color:#E5E7EB;cursor:pointer}button:hover{background:#2A2C36}</style></head><body><div><b>Preparing the canvas…</b><br>"
            + System.Net.WebUtility.HtmlEncode(step) + "<div id=\"st\">" + System.Net.WebUtility.HtmlEncode(serverSteps.LastOrDefault().text ?? "") + "</div>"
            + (cancel ? "<button onclick=\"chrome.webview.postMessage(JSON.stringify({t:'stage',do:'" + cancelDo + "'}))\">Stop</button><br>" : "")
            + "<small>The conversation shows the agent's work; the Server tab shows every step and the dev server's output.</small></div></body></html>");
    }

    void StopPrototype() { prototypeCancel?.Cancel(); }

    /// Ask the agent again for a project it said can't be a page (the user's button).
    void PrototypeAgain()
    {
        if (AppRoot.Length > 0) CanvasPrototype.Decline(AppRoot, null);
        mirrorState = ""; mirrorWhy = null; prototypeWhy = null; downShown = false;
        NavigateApp();
    }

    Task<PrototypeTrial.Result> Trial(CanvasMirror m, CanvasPrototype p, CancellationToken stop)
    {
        async Task<string> Js(string script) => await Dispatcher.InvokeAsync(() => web.CoreWebView2?.ExecuteScriptAsync(script) ?? Task.FromResult("null")).Task.Unwrap();
        var attr = CanvasMirror.Attr;
        var appRel = Path.GetRelativePath(m.Repo, m.App).Replace('\\', '/');
        var t = new PrototypeTrial
        {
            AppDir = m.AppDir,
            AppRel = appRel == "." ? "" : appRel,
            Serve = () => m.Serve(step: ServerStep, stop: stop),
            Stop = stop,
            // the page, loaded (its scripts run, its first paint asked for)
            Open = async url =>
            {
                await Dispatcher.InvokeAsync(() => { downShown = false; web.CoreWebView2?.Navigate(url); });
                await Task.Delay(800, stop);
                for (var i = 0; i < 60 && await Js("document.readyState") != "\"complete\""; i++) await Task.Delay(500, stop);
                await Task.Delay(1000, stop);
            },
            LogLength = () => { try { return new FileInfo(m.ServerLog).Length; } catch { return 0; } },
            LogSince = from =>
            {
                try
                {
                    using var fs = new FileStream(m.ServerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length <= from) return "";
                    fs.Seek(Math.Max(from, fs.Length - 8000), SeekOrigin.Begin);
                    return Regex.Replace(new StreamReader(fs).ReadToEnd(), @"\x1B\[[0-9;?]*[ -/]*[@-~]", "");
                }
                catch { return ""; }
            },
            Reload = () => Dispatcher.InvokeAsync(() => web.CoreWebView2?.Reload()).Task,
            Rebuild = m.Rebuild,
            Picture = async () =>
            {
                try
                {
                    return await Dispatcher.InvokeAsync(async () =>
                    {
                        if (web.CoreWebView2 == null) return null;
                        using var ms = new MemoryStream();
                        await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
                        return ms.ToArray();
                    }).Task.Unwrap();
                }
                catch { return null; }
            },
            Blank = png =>
            {
                try
                {
                    var f = System.Windows.Media.Imaging.BitmapFrame.Create(new MemoryStream(png), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    var b = new System.Windows.Media.Imaging.FormatConvertedBitmap(f, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                    int w = b.PixelWidth, h = b.PixelHeight;
                    var px = new byte[w * h * 4];
                    b.CopyPixels(px, w * 4, 0);
                    // every pixel of the page the colour of the first (within a little): nothing painted
                    for (int at = 0; at < px.Length; at += 4)
                        if (Math.Abs(px[at] - px[0]) > 8 || Math.Abs(px[at + 1] - px[1]) > 8 || Math.Abs(px[at + 2] - px[2]) > 8) return false;
                    return true;
                }
                catch { return false; }
            },
            CountMarks = async () => int.TryParse(await Js($"document.querySelectorAll('[{attr}]').length"), out var n) ? n : 0,
            PickText = async () =>
            {
                var r = await Js($$"""
                    (() => { for (const e of document.querySelectorAll('[{{attr}}]')) {
                        const own = [...e.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent.trim()).find(s => s.length >= 2 && s.length <= 60 && /\p{L}/u.test(s));
                        const b = e.getBoundingClientRect();
                        if (own && b.width > 0 && b.height > 0) return { m: e.getAttribute('{{attr}}'), t: own };
                      } return null; })()
                    """);
                try { using var d = JsonDocument.Parse(r); return d.RootElement.ValueKind == JsonValueKind.Object ? (d.RootElement.GetProperty("m").GetString()!, d.RootElement.GetProperty("t").GetString()!) : null; }
                catch { return null; }
            },
            TextOf = async mark =>
            {
                var r = await Js($"document.querySelector('[{attr}=\"' + {J(mark)} + '\"]')?.textContent ?? null");
                try { return JsonSerializer.Deserialize<string?>(r); } catch { return null; }
            },
            Read = m.Read,
            Write = (rel, text) => m.Write(rel, text),
        };
        return t.Run(p);
    }

    /// The agent's answer, or null if it didn't come in time (or the user stopped it).
    async Task<string?> AskAgent(string prompt, string label, CancellationToken stop)
    {
        var done = new TaskCompletionSource<string?>();
        try { ChatSend!(this, null, prompt, label, new(), reply => done.TrySetResult(reply ?? "")); }
        catch (Exception ex) { done.TrySetResult("(couldn't ask: " + ex.Message + ")"); }
        using var reg = stop.Register(() => done.TrySetResult(null));
        var first = await Task.WhenAny(done.Task, Task.Delay(AgentTurnMax));
        return first == done.Task ? await done.Task : null;
    }

    /// "NOT POSSIBLE: why" in the agent's answer (it can't be a page): the why.
    internal static string? NotPossible(string reply)
    {
        var x = Regex.Match(reply, @"^\W*NOT POSSIBLE\W*?:[\s*_`]*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!x.Success || PrototypeJson(reply) != null) return null;
        var why = x.Groups[1].Value.Trim().TrimEnd('*', '_', '`').Trim();
        return why.Length > 400 ? why[..400] + "…" : why;
    }

    /// The prototype in the agent's answer: its last ```json block (or its last {...} that names a run command).
    internal static string? PrototypeJson(string reply)
    {
        var blocks = Regex.Matches(reply, @"```(?:json|jsonc)?\s*\n(.*?)```", RegexOptions.Singleline);
        for (var i = blocks.Count - 1; i >= 0; i--)
            if (blocks[i].Groups[1].Value.Contains("\"run\"", StringComparison.OrdinalIgnoreCase)) return blocks[i].Groups[1].Value.Trim();
        var end = reply.LastIndexOf('}');
        for (var start = reply.LastIndexOf('{', Math.Max(0, end)); start >= 0 && end > start; start = start == 0 ? -1 : reply.LastIndexOf('{', start - 1))
        {
            var s = reply[start..(end + 1)];
            if (!s.Contains("\"run\"", StringComparison.OrdinalIgnoreCase)) continue;
            try { using var _ = JsonDocument.Parse(s, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); return s; } catch { }
        }
        return null;
    }

    static string PrototypePrompt(CanvasMirror m, string? feedback, int attempt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Computah app canvas] Computah doesn't know how to show this kind of project on its canvas yet. Write its PROTOTYPE: how to");
        sb.AppendLine("run it (as a web page on a port Computah gives, or as a desktop app whose window Computah shows), which source files' tags");
        sb.AppendLine("become its elements, how a source change gets onto it, and how its build says it started, finished or failed. Computah");
        sb.AppendLine("tries it (it must come up, and an edit must reach it) and keeps it for every later project of this kind. Be quick: the user is waiting.");
        sb.AppendLine();
        sb.AppendLine("The project (an image of it, a git worktree: read anything here): " + m.AppDir);
        sb.AppendLine("What's in it: " + string.Join(", ", Top(m.AppDir)));
        sb.AppendLine();
        sb.AppendLine("Rules:");
        sb.AppendLine("- Don't change the project's files. A setup the machine needs once (an SDK's web support, the project's packages) you may run now; say it in notes.");
        sb.AppendLine("- If you start the app to check it, stop it before you answer (Computah starts it itself, on its own port).");
        sb.AppendLine("- Computah sets PORT to the port: put {port} in the command where the port goes, unless the app reads PORT itself.");
        sb.AppendLine("- The run command is ONE command of a known tool (npm, dotnet, flutter, python -m …) with its arguments; npx only runs a tool the");
        sb.AppendLine("  project has installed; npm run only a script its package.json has; no inline code (-c, -e).");
        sb.AppendLine("- A web UI (or one with a web target: Flutter's web-server device, Blazor) is kind \"page\": the app itself in a browser.");
        sb.AppendLine("- A desktop UI with no web target (WPF, WinForms, Avalonia, WinUI, MAUI on Windows, Qt, Tk…) is kind \"window\": run starts the");
        sb.AppendLine("  app (dotnet run --project …, python app.py…), no {port} and no url; Computah finds the window it opens and shows it on the");
        sb.AppendLine("  canvas (its picture and its parts by UI Automation). Its marks: [\".xaml\"] for WPF and WinUI, [\".axaml\"] for Avalonia");
        sb.AppendLine("  (Computah gives their controls AutomationProperties.ItemStatus); [] for any other (WinForms, MAUI, Qt…) with a probe.");
        sb.AppendLine("  A change needs a build: rebuild \"restart\", liveReload false (unless its command rebuilds and restarts by itself). Its");
        sb.AppendLine("  build is over when its window is up again: buildStart and buildEnd null; buildError the compiler's error words.");
        sb.AppendLine("- Only a project with no UI at all (a library, a console tool, a service) or one that can't run on this machine gets one");
        sb.AppendLine("  line \"NOT POSSIBLE: <why, in a sentence the user reads>\" and no prototype.");
        sb.AppendLine("- detect: rules only this kind of project meets (its project file and the framework named in it), never a file every project has.");
        sb.AppendLine("- marks: only files whose tags are the page's real elements; [] when the UI is drawn on a canvas (Flutter, games): then give a");
        sb.AppendLine("  probe, an edit of words the first page shows, so Computah can see a change reach the page.");
        sb.AppendLine();
        sb.AppendLine("Answer with the prototype as a ```json block, in this shape:");
        sb.AppendLine(CanvasPrototype.Schema);
        if (feedback != null) { sb.AppendLine(); sb.AppendLine(attempt == 1 ? "IT HAS TO BE FIXED FOR THIS PROJECT:" : $"YOUR TRY {attempt - 1} DIDN'T PASS. Fix it:"); sb.AppendLine(feedback); }
        return sb.ToString();
    }

    // the folder's top: its files and folders (what kind of project it is shows there)
    static IEnumerable<string> Top(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Where(n => n is not null && !n.StartsWith(".git", StringComparison.Ordinal) && n != "node_modules")
                            .OrderBy(n => n).Take(40).Select(n => Directory.Exists(Path.Combine(dir, n!)) ? n + "/" : n!);
        }
        catch { return Array.Empty<string>(); }
    }
}
