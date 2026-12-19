using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// The Computah browser's chat (Alt on a part of a page) as a branch of the target session (develop.md "Branches";
/// Claude Code chosen): forked from the session's trunk at the first message, continued by the next ones, merged when
/// the browser closes, past 30k tokens of growth or after an hour idle. It acts on the page with the browser tool.
public sealed class BrowserBranch
{
    readonly AgentInfo agent;
    readonly SessionContext ctx;
    readonly SemaphoreSlim gate = new(1, 1);
    string? branchId, branchDir;
    long lastContext, startContext;
    DateTime lastAt = DateTime.MinValue;
    Process? running;

    internal long FirstCacheRead { get; private set; }
    internal string? BranchDir => branchDir;
    internal SessionContext Context => ctx;

    BrowserBranch(AgentInfo agent, SessionContext ctx) { this.agent = agent; this.ctx = ctx; }
    /// The agent it runs on (a cached branch of an agent that's no longer the chosen one is dropped).
    internal string AgentId => agent.Id;
    /// Dropped without its merge call (that would run on an agent the person no longer chose).
    public void Drop() { try { running?.Kill(true); } catch { } }

    /// Null when Claude Code isn't the chosen agent (the session's own chat takes the message).
    public static BrowserBranch? ForChosen(string sessionId, string sessionTitle) =>
        AgentCall.Chosen() is { Id: "claude", Path: not null } a ? new BrowserBranch(a, SessionContext.For(sessionId, sessionTitle)) : null;

    internal const string Head =
        "[Computah branch: the Computah browser] This conversation is a branch of the session for the user's requests from " +
        "the Computah browser: they point at parts of web pages (its tabs are b1, b2…) and ask about them, or ask you to do " +
        "something there. Use the browser tool on the tab named (read it first; aim with its numbered parts or the selector " +
        "given). Reply briefly, in the user's language. When Computah asks you to merge, you write this branch's summary.\n\n";

    /// A message from the browser's chat, carried through (FollowThrough.Carry: the agent's own plan or the time Computah
    /// gives a long request, kept going until it's up; a reply stopping on an offer or a question followed through), the
    /// latest reply shown as it goes. The last reply, or null when the branch couldn't run (the session's chat takes it).
    public async Task<string?> Converse(string context, string text, List<string> images, Action<string> show, Func<bool> open)
    {
        if (await Ask(context + "\n\nThe user, in the Computah browser: " + text + FollowThrough.Reminder, images) is not { } answer) return null;
        Said(text, answer);
        async Task<string?> Step(string m) { var r = await Ask(m, new()); if (r != null) Said(null, r); return r; }
        return Settings.Load().AutoFollowThrough
            ? await FollowThrough.Carry(answer, Step, show, "browser chat", open, request: text)
            : FollowThrough.Shown(answer);
    }

    // each message and reply, in the session's chat as it happens (not only once the branch merges)
    void Said(string? user, string reply) =>
        SessionContext.Said(ctx.Id, "the Computah browser", user, reply, branchDir is { } d ? Path.Combine(d, "transcript.md") : null);

    /// One message: the reply, or null when it couldn't run (the session's chat takes it instead).
    public async Task<string?> Ask(string message, List<string> images)
    {
        await gate.WaitAsync();
        try
        {
            if (branchId != null && CanvasBranch.MergeDue(startContext, lastContext, DateTime.Now - lastAt))
                await MergeCore(lastContext - startContext > CanvasBranch.MergePast ? "it grew by more than " + CanvasBranch.MergePast / 1000 + "k tokens" : "an hour without a request");
            var first = branchId == null;
            var resume = branchId;
            if (first)
            {
                resume = await ctx.Trunk(agent, Settings.Load());
                if (resume == null) return null;
                branchDir = ctx.NewBranchDir("browser");
            }
            var content = new List<object>();
            content.AddRange(images.Select(Img.Block));
            content.Add(new { type = "text", text = (first ? Head : "") + message });
            var r = await ClaudeRun.Ask(agent, Agents.ClaudeArgs(Settings.Load(), resume, Array.Empty<string>(), new[] { ctx.Dir }, fork: first, session: ctx.Id),
                                        Paths.Workspace, content, started: p => running = p, what: "browser branch");
            running = null;
            if (r == null)
            {
                if (first && branchDir != null) { try { Directory.Delete(branchDir, true); } catch { } branchDir = null; }
                return null;
            }
            if (first) startContext = r.FirstContext;
            branchId = r.SessionId; lastContext = r.LastContext; lastAt = DateTime.Now;
            FirstCacheRead = r.FirstCacheRead;
            if (branchDir != null) ctx.Running(branchDir, r.SessionId, "the Computah browser");
            return BranchContext.Without(r.Text).Trim();
        }
        finally { gate.Release(); }
    }

    public async Task Merge(string why)
    {
        await gate.WaitAsync();
        try { await MergeCore(why); } finally { gate.Release(); }
    }

    /// The browser closed: what's running stops, the branch merges (in the background).
    public void Close() { try { running?.Kill(true); } catch { } _ = Merge("the browser was closed"); }

    async Task MergeCore(string why)
    {
        if (branchId == null || branchDir == null) return;
        var id = branchId; var dir = branchDir;
        branchId = null; branchDir = null; lastContext = startContext = 0;
        await ClaudeRun.Ask(agent, Agents.ClaudeArgs(Settings.Load(), id, Array.Empty<string>(), new[] { dir }, session: ctx.Id), Paths.Workspace,
                            ClaudeRun.Text(SessionContext.SummaryRequest(why, Path.Combine(dir, "summary.md"))), what: "browser branch summary");
        await ctx.Merge(agent, dir, id, "the Computah browser");
    }
}
