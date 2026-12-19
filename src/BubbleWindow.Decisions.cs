using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Assist;

/// Decisions Responsible made for the person during a shift. Each one is applied so it can be swapped later (one
/// place in the work, named by its id), saved with the session, and waits for review: the amber chip in the header
/// (and the ghost's hover card) opens a card where the person keeps each answer or types the one they want. Apply
/// sends the changes to the agent, which swaps them in and re-checks.
public partial class BubbleWindow
{
    readonly List<Decision> localDecisions = new();
    /// New decisions (the app posts them to Telegram).
    public event Action<List<Decision>>? DecisionsMade;   // a bubble without a session record (tests)
    List<Decision> Decisions => Record?.Decisions ?? localDecisions;
    public int PendingDecisions => Decisions.Count(d => d.Status == "pending");

    /// Responsible's new decisions: numbered, saved, shown. Returns the lines the worker is told.
    internal List<Decision> AddDecisions(IEnumerable<ResponsibleDecision> made)
    {
        var added = new List<Decision>();
        int n = Decisions.Count;
        foreach (var d in made)
        {
            var dec = new Decision { Id = $"D{++n}", Question = d.Question, Answer = d.Answer, Why = d.Why, Confidence = d.Confidence, At = d.At, Category = d.Category };
            Decisions.Add(dec);
            added.Add(dec);
        }
        if (added.Count > 0) { UpdateDecisionsChip(); Changed?.Invoke(); DecisionsMade?.Invoke(added); }
        return added;
    }

    /// What the worker is told about new decisions: apply each so it's easy to swap later.
    static string DecisionInstructions(List<Decision> ds) =>
        ds.Count == 0 ? "" :
        "\nDecisions made for them (they will review these and may change some; apply each one so it can be swapped later " +
        "without rework: keep it in ONE place, such as a constant, a setting, a default or a clearly marked spot, and mark it " +
        "with its id in a comment where code is involved, e.g. \"Decision D2\"):\n" +
        string.Join("\n", ds.Select(d => $"- {d.Id}: {d.Question} -> {d.Answer}"));

    void UpdateDecisionsChip()
    {
        if (DecisionsChip == null) return;
        // always there: muted when nothing waits, amber with the count when Responsible decided something for you
        int n = PendingDecisions;
        DecisionsChip.Visibility = Visibility.Visible;
        DecisionsText.Text = n == 0 ? "Decisions" : n == 1 ? "1 decision to review" : $"{n} decisions to review";
        DecisionsText.Foreground = n > 0 ? Frozen(Color.FromRgb(0xFF, 0xC1, 0x5C)) : Muted;
        DecisionsChip.Background = n > 0 ? Frozen(Color.FromArgb(0x33, 0xFF, 0xC1, 0x5C)) : Frozen(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    }

    /// The Decisions button: the app opens the Decisions window for this session.
    public event Action? DecisionsRequested;
    void Decisions_Click(object sender, MouseButtonEventArgs e) { e.Handled = true; DecisionsRequested?.Invoke(); }
    public void ShowDecisionReview() => DecisionsRequested?.Invoke();

    public void RefreshDecisions() { UpdateDecisionsChip(); Changed?.Invoke(); }

    /// An answer that came from Telegram while the shift runs: the agent hears it at its next step (a change), or
    /// with the next message (kept).
    public void ReceiveRemoteAnswer(Decision d)
    {
        UpdateDecisionsChip();
        if (d.Status == "changed")
        {
            d.Delivered = true;
            stepIns.Add("(Answered from Telegram.)\n" + CorrectionMessage(new List<Decision> { d }, new List<Decision>()));
            Expand();
            AddUserBubble($"{d.Id} → {d.NewAnswer}", "your answer from Telegram");
            if (!streaming && !acting) { CancelNudge(); DeliverStepIns(); }
        }
        else AddReport($"[Computah] The person kept decision {d.Id} ({d.Question} -> {d.Answer}), answered from Telegram.");
        Changed?.Invoke();
    }

    /// /keepall from Telegram: the decisions are kept; a session on shift hears it with its next message.
    public void ReceiveKeptAll(List<Decision> ds)
    {
        UpdateDecisionsChip();
        if (OnShift) AddReport("[Computah] The person kept these decisions Responsible made (answered from Telegram): " + string.Join(", ", ds.Select(d => d.Id)) + ".");
        Changed?.Invoke();
    }

    /// /notifyAgent: send every changed decision not yet given to the agent, starting it in the background if needed.
    /// Returns how many were sent.
    public int ApplyPendingCorrections()
    {
        var changed = Decisions.Where(d => d.Status == "changed" && !d.Delivered).ToList();
        if (changed.Count == 0 || closed) return 0;
        var kept = Decisions.Where(d => d.Status == "accepted").ToList();
        foreach (var d in changed) d.Delivered = true;
        UpdateDecisionsChip();
        Changed?.Invoke();
        if (!IsVisible) RunInBackground();
        Dispatch(new List<object> { new { type = "text", text = CorrectionMessage(changed, kept) } }, "", $"From Telegram: {changed.Count} change(s) to apply");
        return changed.Count;
    }

    /// The person's answers: different from Responsible's = changed (with the new answer), same or empty = kept.
    /// reviewed: the person went through them one by one (false for "keep all").
    internal static (List<Decision> Changed, List<Decision> Kept) Mark(IEnumerable<(Decision D, string Text)> answers, bool reviewed = true)
    {
        var changed = new List<Decision>();
        var kept = new List<Decision>();
        foreach (var (d, text) in answers)
        {
            var want = text.Trim();
            if (want.Length > 0 && want != d.Answer) { d.Status = "changed"; d.NewAnswer = want; changed.Add(d); }
            else { d.Status = "accepted"; kept.Add(d); }
            d.Reviewed = reviewed || d.Status == "changed";   // a change is always a real look
        }
        return (changed, kept);
    }

    internal static string CorrectionMessage(List<Decision> changed, List<Decision> kept) =>
        "[Computah] The person reviewed the decisions Responsible made in their place.\n" +
        (kept.Count > 0 ? "Kept as they are: " + string.Join(", ", kept.Select(d => d.Id)) + ".\n" : "") +
        "Changed (apply these now):\n" +
        string.Join("\n", changed.Select(d => $"- {d.Id} ({d.Question}): Responsible chose \"{d.Answer}\"; they want \"{d.NewAnswer}\".")) +
        "\nSwap each changed decision where you applied it (look for its id), update anything that depended on it, re-run your " +
        "checks (tests, a real run), and report briefly what you changed for each id.";
}
