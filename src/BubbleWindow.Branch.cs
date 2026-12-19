using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Assist;

/// The session's chat as a branch of its trunk (develop.md "Branches"; Claude Code): a new conversation forks the
/// session's trunk (its standing rules and what merged so far, one cached start shared with the canvases' branches);
/// where it would have been compacted it merges instead (its own summary, its exact transcript in the session's
/// folder, the trunk told) and the next message forks a new one.
public partial class BubbleWindow
{
    string? chatBranchDir;                          // the running chat branch's folder (made when it forks)
    Task chatMerging = Task.CompletedTask;          // a merge still writing: the next fork waits for it

    internal const string ChatBranchNote =
        "[Computah branch: the session's chat] This conversation is a branch of the session: the person's own chat with " +
        "you, forked from the session's trunk (its standing rules and the summaries of what merged so far are above). " +
        "The session's folder has each merged branch's summary and exact transcript (INDEX.md lists them): read them when " +
        "a summary isn't enough. When Computah asks you to merge, you write this branch's summary.";

    /// The trunk a new chat forks, asked for when its first message is sent (the session is saved by then). Null: a
    /// conversation of its own (no session, the trunk couldn't be made).
    Func<Task<string?>>? ForkFromTrunk(Settings s)
    {
        if (agent.Id != "claude") return null;
        return async () =>
        {
            await chatMerging;
            if (Record is not { } rec) return null;
            var ctx = Assist.SessionContext.For(rec.Id, rec.Title ?? "");
            var trunk = await ctx.Trunk(agent, s);
            if (trunk != null) chatBranchDir = ctx.NewBranchDir("chat");
            return trunk;
        };
    }

    /// A turn of the chat's branch ended: its transcript in the session's folder is brought up to date and it's listed
    /// as running, so the session's other branches (a canvas's) can read what the chat is about before it merges.
    void BranchTurnDone()
    {
        if (chatBranchDir is not { } dir || Record is not { } rec || SessionId is not { } id || agent.Id != "claude") return;
        var ctx = Assist.SessionContext.For(rec.Id, rec.Title ?? "");
        _ = Task.Run(() => ctx.Running(dir, id, "the session's chat"));
    }

    /// Compacting a Claude Code chat of a saved session merges it instead (the next message forks a new branch). False:
    /// compact as before (another agent, no session, nothing to merge).
    bool MergeChat(string? conversation, string why)
    {
        if (agent.Id != "claude" || Record is not { } rec || conversation == null) return false;
        var ctx = Assist.SessionContext.For(rec.Id, rec.Title ?? "");
        var dir = chatBranchDir ?? ctx.NewBranchDir("chat");
        chatBranchDir = null;
        // its cache gone (an hour without a call): resuming it to write the summary would write all of it again,
        // the helpers model writes it from the text copy instead
        var cold = DateTime.Now - lastCall >= CacheCold;
        var copy = CompactNote(History);
        var s = settings; var paths = Access().ToList();
        var a = agent;
        var before = chatMerging;
        chatMerging = Task.Run(async () =>
        {
            await before;
            try
            {
                var file = Path.Combine(dir, "summary.md");
                if (!cold)
                    await ClaudeRun.Ask(a, Agents.ClaudeArgs(s, conversation, paths, new[] { dir }, session: rec.Id), Paths.Workspace,
                                        ClaudeRun.Text(Assist.SessionContext.SummaryRequest(why, file)), what: "chat summary");
                if (!File.Exists(file) && AgentCall.Chosen() is { } helper &&
                    await AgentCall.AskAsync(helper, Assist.SessionContext.SummaryFromCopy(copy), Roles.Helpers, 1500, "chat summary") is { Length: > 0 } text)
                    File.WriteAllText(file, text.Trim() + "\n", new UTF8Encoding(false));
                await ctx.Merge(a, dir, conversation, "the session's chat", tell: false);
            }
            catch (Exception ex) { Paths.Log("chat merge: " + ex.Message); }
        });
        Paths.Log($"chat merge ({why}{(cold ? ", cold: the summary from the text copy" : "")}): {LogName?.Invoke() ?? "session"} → {dir}");
        return true;
    }

    /// A branch of this session (the browser's chat, a canvas's) said something before merging: shown here as it
    /// happens, so the session reads as one conversation; the user's message marked with where it was written. `act`:
    /// its drawings, window frames and mockups go on screen from here (the browser's chat can't show them); a point at
    /// screen coordinates needs a capture the branch didn't have, so only what needs none. The chat's own agent hears
    /// of the user's message with its next one (the branch's transcript to read when it matters).
    public void MirrorBranch(string where, string? user, string reply, string? transcript, bool act)
    {
        if (closed) return;
        var tags = new System.Collections.Generic.List<HintTag>();
        var shown = FollowThrough.Shown(HintFilter.Strip(reply, tags));
        if (user == null && shown.Length == 0 && (!act || tags.Count == 0)) return;
        if (user != null) AddUserBubble(user.Trim(), "in " + where);
        if (shown.Length > 0) { var streamingInto = current; AddAssistantText(shown); current = streamingInto; }   // (a reply of its own streaming keeps its place)
        if (act)
        {
            var hints = tags.Where(t => t.Name == "hint").ToList();
            if (hints.Count > 0) ShowHints(hints, replay: true, replayMap: null);
            var mocks = tags.Where(t => t.Name == "mockup").ToList();
            if (mocks.Count > 0) ShowMockups(mocks);
        }
        if (user != null)
        {
            var said = shown.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            if (said.Length > 200) said = said[..200] + "…";
            AddNews($"Meanwhile the user wrote in {where} (another branch of this session, not you): \"{(user.Length > 300 ? user[..300] + "…" : user.Trim())}\"" +
                    (said.Length > 0 ? $"; it answered: \"{said}\"" : "") + (transcript != null ? $". Its transcript so far: {transcript}" : "") + ".");
        }
        Scroller.ScrollToEnd();
        Changed?.Invoke();
    }
}
