using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// An app canvas's requests as a branch of its session (develop.md "Branches"; Claude Code chosen): its mini chat, the
/// changes made by hand and "make the look real" run in a conversation forked from the session's trunk (the trunk's
/// cached start shared, not the session's whole conversation). Follow-ups continue it. It merges (its summary to the
/// trunk and the session's chat, its exact transcript to the session's folder) when the canvas commits or closes, past
/// 30k tokens, or after an hour idle; the next request forks a new one.
public sealed class CanvasBranch
{
    internal const long MergePast = 30_000;
    static readonly TimeSpan MergeAfter = TimeSpan.FromMinutes(55);

    readonly AgentInfo agent;
    readonly SessionContext ctx;
    readonly string canvasId, title;
    readonly SemaphoreSlim gate = new(1, 1);   // a request or a merge, one at a time
    string? branchId, branchDir;
    long lastContext, startContext;   // the size of its last call; its first call (the trunk and its first message)
    DateTime lastAt = DateTime.MinValue;
    Process? running;

    // the last request (for the log and the tests)
    internal long FirstContext { get; private set; }
    internal long FirstCacheRead { get; private set; }
    internal long LastContext => lastContext;
    internal int LastCalls { get; private set; }
    internal double LastCost { get; private set; }
    internal string? BranchDir => branchDir;
    internal SessionContext Context => ctx;

    CanvasBranch(AgentInfo agent, SessionContext ctx, string canvasId, string title) { this.agent = agent; this.ctx = ctx; this.canvasId = canvasId; this.title = title; }
    internal string AgentId => agent.Id;
    public void Drop() { try { running?.Kill(true); } catch { } }

    /// The canvas's branch maker; null when Claude Code isn't the chosen agent or the canvas has no session (the
    /// session's agent takes its requests as before).
    public static CanvasBranch? ForChosen(string? sessionId, string sessionTitle, string canvasId, string title) =>
        sessionId != null && AgentCall.Chosen() is { Id: "claude", Path: not null } a ? new CanvasBranch(a, SessionContext.For(sessionId, sessionTitle), canvasId, title) : null;

    /// Whether the branch merges before the next request: grown by more than 30k tokens since it forked (it starts with
    /// the trunk's ~35k: Claude Code's own prompt and Computah's instructions), or its cache gone.
    internal static bool MergeDue(long started, long lastContext, TimeSpan idle) => lastContext - started > MergePast || idle > MergeAfter;

    /// What a new branch is told first (its own first message, after the trunk's).
    internal string Head(string imageDir) =>
        $"[Computah branch: the app canvas \"{title}\" ({canvasId})] This conversation is a branch of the session for this " +
        "canvas's requests: the user points at parts of their running app and asks for changes. Work in the canvas's " +
        $"image of the project, {imageDir}: edits are allowed there (and nowhere else in the project). Make the smallest " +
        "edit, in the project's own conventions; read only what you need. You can look at the canvas with the browser " +
        "tool (its page is in the tool's tabs). Reply in one short sentence, in the user's language. When Computah asks " +
        "you to merge, you write this branch's summary.\n\n";

    /// One request: its reply (canvas-style tags taken out and handed to `style` as they come), or null when it
    /// couldn't run (the caller sends it to the session's agent instead).
    public async Task<string?> Ask(string message, List<string> images, string imageDir, Action<string> style)
    {
        await gate.WaitAsync();
        try
        {
            if (branchId != null && MergeDue(startContext, lastContext, DateTime.Now - lastAt))
                await MergeCore(lastContext - startContext > MergePast ? "it grew by more than " + MergePast / 1000 + "k tokens" : "an hour without a request");
            var first = branchId == null;
            string? resume = branchId;
            if (first)
            {
                resume = await ctx.Trunk(agent, Settings.Load());
                if (resume == null) return null;
                branchDir = ctx.NewBranchDir("canvas " + title);
            }
            var content = new List<object>();
            content.AddRange(images.Select(Img.Block));
            content.Add(new { type = "text", text = (first ? Head(imageDir) : "") + message });
            var r = await ClaudeRun.Ask(agent, Agents.ClaudeArgs(Settings.Load(), resume, Array.Empty<string>(), new[] { imageDir, ctx.Dir }, fork: first, session: ctx.Id), Paths.Workspace, content,
                                        text => { foreach (var css in Styles(text)) style(css); }, p => running = p, what: $"canvas branch ({title})");
            running = null;
            if (r == null)
            {
                if (first && branchDir != null) { try { Directory.Delete(branchDir, true); } catch { } branchDir = null; }
                return null;
            }
            if (first) startContext = r.FirstContext;
            branchId = r.SessionId; lastContext = r.LastContext; lastAt = DateTime.Now;
            FirstContext = r.FirstContext; FirstCacheRead = r.FirstCacheRead; LastCalls = r.Calls; LastCost = r.Cost;
            if (branchDir != null) ctx.Running(branchDir, r.SessionId, $"canvas \"{title}\"");   // its siblings can read it now
            return Untagged(r.Text).Trim();
        }
        finally { gate.Release(); }
    }

    /// The canvas committed (or another clear end): the branch merges; the next request forks a new one.
    public async Task Merge(string why)
    {
        await gate.WaitAsync();
        try { await MergeCore(why); } finally { gate.Release(); }
    }

    /// The canvas closed: what's running stops, the branch merges (in the background: the canvas is gone).
    public void Close() { try { running?.Kill(true); } catch { } _ = Merge("the canvas was closed"); }

    async Task MergeCore(string why)
    {
        if (branchId == null || branchDir == null) return;
        var id = branchId; var dir = branchDir;
        branchId = null; branchDir = null; lastContext = startContext = 0;
        var summary = Path.Combine(dir, "summary.md");
        // the branch writes its own summary while its conversation is still cached (cheap now, not in an hour)
        await ClaudeRun.Ask(agent, Agents.ClaudeArgs(Settings.Load(), id, Array.Empty<string>(), new[] { dir }, session: ctx.Id), Paths.Workspace,
                            ClaudeRun.Text(SessionContext.SummaryRequest(why, summary)),
                            what: $"canvas branch summary ({title})");
        await ctx.Merge(agent, dir, id, $"canvas \"{title}\"");
    }

    static readonly Regex StyleTag = new(@"<canvas-style\b[^>]*?(?:/>|>(?<css>[\s\S]*?)</canvas-style>)", RegexOptions.IgnoreCase);
    /// The canvas-style tags' bodies in a text ("" for an empty one: the looks taken away).
    internal static IEnumerable<string> Styles(string text) => StyleTag.Matches(text).Select(m => m.Groups["css"].Value.Trim());
    internal static string Untagged(string text) => BranchContext.Without(StyleTag.Replace(text, ""));
}
