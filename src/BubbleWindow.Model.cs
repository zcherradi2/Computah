using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Assist;

/// The header's model chip: this session's own model and effort (SessionRecord.Model/Effort, on top of tray →
/// Models…), how big the conversation is, and compacting it.
public partial class BubbleWindow
{
    long contextTokens;   // what the last model request read (0 = not known yet)
    /// This session's last Continue on the "you moved the mouse" card (ActionRunner.ContinueMemo).
    readonly ActionRunner.ContinueMemo continueMemo = new();

    /// The settings with this session's own model and effort on top (a copy: nobody else's settings change).
    Settings Effective(Settings s)
    {
        if (Record is not { } r || (string.IsNullOrWhiteSpace(r.Model) && string.IsNullOrWhiteSpace(r.Effort))) return s;
        var c = s.Copy();
        if (!string.IsNullOrWhiteSpace(r.Model)) c.Models[agent.Id] = r.Model!.Trim();
        if (!string.IsNullOrWhiteSpace(r.Effort)) c.Thinking[agent.Id] = r.Effort!.Trim();
        return c;
    }

    void InitModelChip()
    {
        // on the press, and handled: the header under it starts dragging the bubble on a press (DragMove), which
        // swallowed the release, so a click on the chip never opened the menu
        ModelChip.MouseLeftButtonDown += (_, e) => { e.Handled = true; OpenModelMenu(); };
        UpdateModelChip();
    }

    void OnContextTokens(long n)
    {
        contextTokens = n;
        if (Record is { } r) r.ContextTokens = n;   // kept with the session: a reopened bubble shows it at once
        UpdateModelChip();
        MidTurnMerge(n);
    }

    // ---------- a long turn merges too (develop.md "Branches") ----------
    // Compacting (= merging the chat's branch) happens before the next message. A long turn (a shift's step, a test run of
    // hours) has none: it grew to the model's whole window (~970k tokens, twice). Past the size, the agent is asked (steered,
    // at its next step) to finish the step it's in and end its turn with where it is; the turn's end merges the branch
    // (its own summary) and the next message forks a new one that carries on. Still going MergeCutAfter later: cut softly.
    int mergeMidTurn;        // 0 no; 1 past the size this turn (asked to wrap up, or about to be); 2 the turn was cut
    bool wrapUpSent;         // the wrap-up request reached it (steered, or with a computah_control result)
    internal const int MergeCutAfter = 40_000;

    internal const string WrapUpNote =
        "[Computah] This conversation (a branch of the session) has grown past its size limit, so it merges into the session " +
        "now and the work carries on in a new branch. Finish only the step you're in, then end your turn at once with a short " +
        "hand-over: what's done, where things are (window, page, values, files), and exactly what's next. The new branch starts " +
        "from the session's summary of this one and that hand-over. Don't start anything new in this turn.";

    internal const string CarryOnNote =
        "[Computah] Carry on with the task from where the last branch stopped (it merged because it grew past the size limit): " +
        "its summary and its last messages are above. Look at the screen again before aiming anything.";

    /// Past the size during a turn: ask the agent to wrap up; much further past it: cut the turn (softly).
    void MidTurnMerge(long n)
    {
        if (!streaming || agent.Id != "claude" || Record == null || session == null || cancelPending) return;
        int limit = Settings.Load().AutoCompactTokens;
        if (limit <= 0 || n < limit) return;
        if (mergeMidTurn == 0)
        {
            mergeMidTurn = 1;
            Paths.Log($"mid-turn merge: {LogName?.Invoke() ?? "session"} at {n} tokens (limit {limit}): asking it to wrap up");
            AddNote($"This branch passed {Tokens(limit)} tokens: it merges into the session at the agent's next stop, and the work carries on in a new branch.");
        }
        TrySendWrapUp();
        if (mergeMidTurn == 1 && n >= limit + MergeCutAfter && session.Cancel())
        {
            mergeMidTurn = 2;
            cancelPending = true;
            Paths.Log($"mid-turn merge: {LogName?.Invoke() ?? "session"} still going at {n} tokens: turn cut");
        }
    }

    /// The wrap-up request, steered in at the agent's next step (it only goes in while a tool runs: tried again after each).
    void TrySendWrapUp()
    {
        if (mergeMidTurn != 1 || wrapUpSent || session == null || !streaming || acting) return;
        if (session.Steer(WrapUpNote)) { wrapUpSent = true; Paths.Log("mid-turn merge: wrap-up steered in"); }
    }

    /// With a computah_control result, when steering didn't get it in yet.
    internal string WrapUpForTool()
    {
        if (mergeMidTurn != 1 || wrapUpSent) return "";
        wrapUpSent = true;
        return "\n\n" + WrapUpNote;
    }

    /// The turn that passed the size ended: it merges with the next message (Dispatch → Compact). On a shift the shift's
    /// next step is that message; otherwise Computah sends one to carry on. True when it took over the turn's follow-up.
    bool CarryOnAfterMerge()
    {
        if (mergeMidTurn == 0) return false;
        mergeMidTurn = 0; wrapUpSent = false;
        if (closed || OnShift || acting || HasQueued || stepIns.Count > 0 || sendRequested) return OnShift;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed || streaming || acting || HasQueued || stepIns.Count > 0) return;   // the person spoke meanwhile: that message merges it
            SendShiftNote(CarryOnNote, "Computah: carry on in a new branch");
        });
        return true;
    }

    static string Tokens(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.#}M" : n >= 1000 ? $"{n / 1000.0:0}k" : n.ToString();

    void UpdateModelChip()
    {
        var s = Effective(settings);
        var model = s.ModelFor(agent.Id);
        var effort = s.ThinkingFor(agent.Id);
        // no model chosen: the built-in agent's is known (its provider's default); a CLI agent picks its own
        if (model.Length == 0 && agent.BuiltIn) model = agent.Provider.DefaultModel;
        var parts = new List<string> { model.Length > 0 ? model : "default model" };
        if (effort.Length > 0) parts.Add(effort);
        if (contextTokens > 0) parts.Add(Tokens(contextTokens) + " tokens");
        ModelChip.Text = string.Join(" · ", parts) + " ▾";
        bool own = Record is { } r && (!string.IsNullOrWhiteSpace(r.Model) || !string.IsNullOrWhiteSpace(r.Effort));
        ModelChip.ToolTip =
            (own ? "This session's own model/effort. " : "The model and effort from tray → Models…. ") +
            "Click to change them for this session" +
            (contextTokens > 0
                ? $".\n{contextTokens:N0} tokens: what the agent read for its last request (the whole conversation, screenshots included)" +
                  (agent.Id == "codex" ? "; Codex counts its last turn." : ".") + " Compact makes it small again."
                : ".");
    }

    void OpenModelMenu()
    {
        var menu = new ContextMenu();
        var current = Effective(settings);
        var rec = Record;

        // ---- model ----
        var models = new MenuItem { Header = "Model" };
        var dflt = Settings.Load().ModelFor(agent.Id);
        if (dflt.Length == 0 && agent.BuiltIn) dflt = agent.Provider.DefaultModel;
        models.Items.Add(Pick($"Default ({(dflt.Length > 0 ? dflt : "the agent's own")})", string.IsNullOrWhiteSpace(rec?.Model), () => SetOwn(model: "")));
        var loading = new MenuItem { Header = "Loading the list…", IsEnabled = false };
        models.Items.Add(new Separator());
        models.Items.Add(loading);
        menu.Items.Add(models);
        _ = FillModels(models, loading, current.ModelFor(agent.Id) is { Length: > 0 } cm ? cm : agent.BuiltIn ? agent.Provider.DefaultModel : "");

        // ---- effort ----
        var effort = new MenuItem { Header = "Effort" };
        var now = current.ThinkingFor(agent.Id);
        var dEffort = Settings.Load().ThinkingFor(agent.Id);
        effort.Items.Add(Pick($"Default ({(dEffort.Length > 0 ? dEffort : "the agent's own")})", string.IsNullOrWhiteSpace(rec?.Effort), () => SetOwn(effort: "")));
        effort.Items.Add(new Separator());
        var levels = agent.BuiltIn && agent.Provider.Id == "deepseek" ? new[] { "off", "high" }   // DeepSeek: fast mode, or reasoning
                   : agent.BuiltIn ? new[] { "low", "medium", "high" }
                   : agent.Id == "qwen" ? Array.Empty<string>()
                   : EffortLevels.Levels;
        foreach (var l in levels) effort.Items.Add(Pick(l, now == l, () => SetOwn(effort: l)));
        if (levels.Length == 0) effort.Items.Add(new MenuItem { Header = $"{agent.Name} has no effort setting", IsEnabled = false });
        menu.Items.Add(effort);

        // ---- size ----
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = contextTokens > 0 ? $"Last request: {contextTokens:N0} tokens" : "Size: known after the next reply",
            IsEnabled = false,
        });
        var compact = new MenuItem
        {
            Header = "Compact this conversation",
            ToolTip = "The agent starts over with a text copy of this conversation: earlier screenshots, files it read and command output are left out. Cheaper and faster from then on.",
            IsEnabled = HasConversation,
        };
        compact.Click += (_, _) => CompactNow();
        menu.Items.Add(compact);
        int limit = Settings.Load().AutoCompactTokens;
        var auto = new MenuItem
        {
            Header = $"Compact automatically past {Tokens(limit > 0 ? limit : Settings.AutoCompactDefault)} tokens",
            IsCheckable = true, IsChecked = limit > 0,
            ToolTip = "For every session: when a reply has made the conversation bigger than this, the next message starts the agent " +
                      "over with a text copy of it (a Claude Code chat merges into its session as a branch). A long turn past it (a shift, a " +
                      "long task) wraps up, merges, and carries on in a new branch (set the size as autoCompactTokens in settings.json; " +
                      "Codex compacts itself).",
        };
        auto.Click += (_, _) =>
        {
            var s = Settings.Load();
            s.AutoCompactTokens = s.AutoCompactTokens > 0 ? 0 : Settings.AutoCompactDefault;
            s.Save();
        };
        menu.Items.Add(auto);

        menu.PlacementTarget = ModelChip;
        menu.IsOpen = true;
    }

    static MenuItem Pick(string header, bool on, Action click)
    {
        var m = new MenuItem { Header = header, IsCheckable = true, IsChecked = on };
        m.Click += (_, _) => click();
        return m;
    }

    async System.Threading.Tasks.Task FillModels(MenuItem models, MenuItem loading, string now)
    {
        List<ModelCatalog.Choice> list;
        try { list = await ModelCatalog.ListAsync(agent); } catch { list = new(); }
        models.Items.Remove(loading);
        foreach (var c in list) models.Items.Add(Pick(c.Label, string.Equals(c.Id, now, StringComparison.OrdinalIgnoreCase), () => SetOwn(model: c.Id)));
        // one that isn't listed (typed in Models…, or an alias): still shown, so it can be seen as the current one
        if (now.Length > 0 && !list.Any(c => string.Equals(c.Id, now, StringComparison.OrdinalIgnoreCase)))
            models.Items.Add(Pick(now, true, () => SetOwn(model: now)));
        if (models.Items.Count <= 2) models.Items.Add(new MenuItem { Header = "(no list from this agent: set one in tray → Models…)", IsEnabled = false });
    }

    /// Sets this session's own model or effort ("" = back to the default). The agent picks it up with the next message
    /// (Dispatch restarts it in the same conversation when the model or effort changed).
    void SetOwn(string? model = null, string? effort = null)
    {
        if (Record is not { } r) { AddNote("This session isn't saved yet: send a first message, then pick its model."); return; }
        var before = (Effective(settings).ModelFor(agent.Id), Effective(settings).ThinkingFor(agent.Id));
        if (model != null) r.Model = model.Length == 0 ? null : model;
        if (effort != null) r.Effort = effort.Length == 0 ? null : effort;
        Changed?.Invoke();
        var after = Effective(Settings.Load());
        UpdateModelChip();
        var m = after.ModelFor(agent.Id); var e = after.ThinkingFor(agent.Id);
        if ((m, e) != before)
            AddNote($"This session now uses {(m.Length > 0 ? m : "the default model")}{(e.Length > 0 ? $", effort {e}" : "")}: from your next message on.");
    }

    /// Starts the agent over with a text copy of the conversation (no screenshots, tool output or files read):
    /// the next message carries it. Works the same for every agent.
    void CompactNow()
    {
        if (streaming || acting) { AddNote("It's still working: compact once it has finished."); return; }
        if (!HasConversation) return;
        Compact(auto: false);
    }

    /// Time to compact on its own: the last request was past settings.autoCompactTokens. Not for Codex (its count is a
    /// whole turn's input, not the conversation's size, and it compacts itself).
    bool AutoCompactDue()
    {
        if (contextTokens <= 0 || session == null || !HasConversation || agent.Id == "codex") return false;
        int limit = Settings.Load().AutoCompactTokens;
        return limit > 0 && contextTokens >= limit;
    }

    void Compact(bool auto, string? why = null)
    {
        var conversation = SessionId ?? resumeId;
        DenyPendingApprovals();
        session?.Dispose();
        session = null;
        resumeId = null;
        if (Record is { } rec) rec.AgentSessionId = null;
        // Claude Code: the chat merges into the session (its summary to the trunk, the next message forks a new
        // branch with it) and only the last messages go along as text
        var merged = MergeChat(conversation, why != null ? "a message after an hour away (its cache had expired)" : auto ? "it grew past the compaction size" : "the person compacted it");
        // the copy goes first; notes already waiting for the agent (a shift's step-in, undo news…) stay after it
        pendingReport = (merged ? MergedNote(History) : CompactNote(History)) + (pendingReport != null ? "\n\n" + pendingReport : "");
        // the copy has no mockup HTML (its tags were hidden from the chat): it goes along with it, with where they are
        Board?.NeedHtml();
        if (MockupReport() is { } mocks) pendingReport += "\n\n" + mocks;
        var was = contextTokens;
        contextTokens = 0;
        mergeMidTurn = 0; wrapUpSent = false;
        if (Record is { } r0) r0.ContextTokens = 0;
        UpdateModelChip();
        Changed?.Invoke();
        Paths.Log($"compact ({(why != null ? "canvas, cold" : auto ? "auto" : "by hand")}): {LogName?.Invoke() ?? "session"}, {was} tokens");
        if (merged)
        {
            AddNote((why != null ? why + " " : "") + (auto || why != null ? "This chat merged into the session" : "Merged into the session") +
                    (was > 0 ? $" (it was {was:N0} tokens)" : "") + (auto || why != null ? ": this message" : ": your next message") +
                    " starts a new branch with its summary and the last messages. The whole conversation stays in the session's folder.");
            return;
        }
        if (why != null) { AddNote(why + " Earlier screenshots, files it read and command output are left out."); return; }
        AddNote((auto ? "Compacted automatically" : "Compacted") + (was > 0 ? $" (it was {was:N0} tokens)" : "") +
                (auto ? ": this message starts the agent over" : ": your next message starts the agent over") +
                " with a text copy of this conversation. Earlier screenshots, files it read and command output are left out.");
    }

    /// After a merge: the branch's summary is in the trunk the new one forks; the last few messages go along word for word.
    internal static string MergedNote(IReadOnlyList<Turn> history)
    {
        var turns = history.Where(t => t.Text.Trim().Length > 0).TakeLast(8).ToList();
        var lines = turns.Select(t => (t.User ? "USER: " : "YOU: ") + (t.Text.Length > 1500 ? t.Text[..1500] + " […]" : t.Text));
        return "[Computah] The chat so far merged into the session: its summary is above, with what merged. Its last messages, " +
               "as text (oldest first), to carry on from:\n\n" + string.Join("\n\n", lines);
    }

    internal static string CompactNote(IReadOnlyList<Turn> history)
    {
        var turns = history.Where(t => t.Text.Trim().Length > 0).TakeLast(40).ToList();
        var lines = turns.Select(t => (t.User ? "USER: " : "YOU: ") + (t.Text.Length > 1500 ? t.Text[..1500] + " […]" : t.Text));
        return "[Computah] This conversation was compacted to save tokens: you continue it from this text copy (oldest first" +
               (history.Count(t => t.Text.Trim().Length > 0) > turns.Count ? ", earlier turns left out" : "") + "). Earlier screenshots, files you read and command " +
               "output are gone: look again or re-read a file if you need it.\n\n" + string.Join("\n\n", lines);
    }
}
