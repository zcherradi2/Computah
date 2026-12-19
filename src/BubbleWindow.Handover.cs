using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Assist;

/// Hand a session over to another agent (Codex hit its usage limit → DeepSeek carries on). The new agent can't resume
/// the old one's conversation, so it gets Computah's copy of it (the visible turns), and keeps everything else the
/// session has: workspaces, playgrounds, decisions, a running shift. A shift paused on the old agent's limit resumes.
public partial class BubbleWindow
{
    /// The agent changed (the app saves the session's new agent id).
    public event Action<AgentInfo>? AgentChanged;

    void InitHandover()
    {
        AgentLabel.Cursor = Cursors.Hand;
        AgentLabel.ToolTip = "Right-click: continue this conversation with another agent";
        AgentLabel.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = new ContextMenu();
            var head = new MenuItem { Header = "Continue this conversation with…", IsEnabled = false };
            menu.Items.Add(head);
            foreach (var a in Agents.Detect().Where(a => a.Id != agent.Id && (a.BuiltIn ? a.HasKey : a.Installed)))
            {
                var item = new MenuItem { Header = a.Name };
                var chosen = a;
                item.Click += (_, _) =>
                {
                    // picking an agent here chooses it: only the chosen agent runs (every session, every helper)
                    var s = Settings.Load(); s.Agent = chosen.Id; s.Save();
                    HandOver(chosen, continueNow: lastTurnError != null); // it failed: go on at once
                };
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 1) menu.Items.Add(new MenuItem { Header = "(no other agent is set up)", IsEnabled = false });
            menu.PlacementTarget = AgentLabel;
            menu.IsOpen = true;
        };
    }

    /// The person's chosen agent isn't this session's: hand it over before anything runs (null: fine, go on), or say
    /// why nothing can run (no usable agent chosen).
    internal string? UseChosenAgent()
    {
        var chosenId = Settings.Load().Agent;
        if (chosenId == agent.Id) return null;
        if (AgentCall.Chosen() is not { } chosen)
            return $"Not sent: this conversation used {agent.Name}, and the agent you chose isn't set up (tray → Choose agent).";
        HandOver(chosen, continueNow: false, resumeShift: false);
        return null;
    }

    /// Switches this session to another agent, giving it the conversation so far. Returns what to tell the person.
    /// resumeShift: false when the caller is about to send something anyway (the switch happens on the way).
    public string HandOver(AgentInfo to, bool continueNow = false, bool resumeShift = true)
    {
        if (closed) return "That session is closed.";
        if (to.Id == agent.Id) return $"It already uses {to.Name}.";
        var from = agent.Name;
        // stop what the old agent was doing (its reply is cut off; the shift, if any, keeps running)
        CancelNudge();
        if (streaming || turnDonePending) CutReply();
        if (acting) { loopStop?.Stop(); stopRequested = true; }
        session?.Dispose();
        session = null;
        agent = to;
        resumeId = null;                              // the new agent starts its own conversation…
        if (Record is { } rec) { rec.AgentId = to.Id; rec.AgentSessionId = null; rec.Model = null; rec.Effort = null; }   // its model was the old agent's
        settings = Settings.Load();
        AgentLabel.Text = to.Name;
        contextTokens = 0;
        if (Record is { } r0) r0.ContextTokens = 0;
        UpdateModelChip();
        AddReport(HandoverNote(from, History));       // …seeded with Computah's copy of this one
        AddNote($"Continuing with {to.Name} (handed over from {from}): only the agent you chose runs.");
        AgentChanged?.Invoke(to);
        Changed?.Invoke();
        if (OnShift && resumeShift)
        {
            if (shiftPausedUntil != null)
            {
                shiftPausedUntil = null;
                shiftWaiting = null;
                SaveShift();
                UpdateShiftChip();
            }
            shiftErrors = 0;
            lastShiftStepFailed = false;
            ShiftNext(false);                         // the shift carries on right away with the new agent
            return $"Now continuing with {to.Name}; the shift carries on.";
        }
        if (continueNow && !streaming && !acting)
        {
            lastTurnError = null;
            Dispatch(new List<object> { new { type = "text", text = "[Computah] Continue with the task now." } }, "", $"Handed over to {to.Name}");
            return $"Now continuing with {to.Name}: it picks up the task from the conversation so far.";
        }
        return $"Now continuing with {to.Name}. It has the conversation so far and gets it with your next message.";
    }

    /// The conversation so far, for an agent taking over (the last turns, long ones shortened).
    internal static string HandoverNote(string from, IReadOnlyList<Turn> history)
    {
        var turns = history.Where(t => t.Text.Trim().Length > 0).TakeLast(40).ToList();
        var lines = turns.Select(t => (t.User ? "USER: " : $"{from.ToUpperInvariant()}: ") +
                                      (t.Text.Length > 1500 ? t.Text[..1500] + " […]" : t.Text));
        return $"[Computah] You are taking over this conversation from another agent ({from}), which can't continue it. " +
               "Here is the conversation so far (oldest first" + (history.Count > turns.Count ? ", earlier turns left out" : "") + "). " +
               "Carry on from where it stopped: check the current state of the work first (files, what's on screen) rather " +
               "than trusting its last report.\n\n" + string.Join("\n\n", lines);
    }
}
