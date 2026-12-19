using System.Collections.Generic;

namespace Assist;

/// Powers that introduce themselves: while the message box is empty, its placeholder names one at the moment it's
/// useful ("Hold Ctrl+Alt+A and talk to cut in" while a reply is written). Each tip shows at most twice ever, counted
/// once per bubble. No tips while the person is being onboarded, on a shift, or driving from the phone.
static class Tips
{
    public const int MaxShows = 2;

    public readonly record struct State(bool Replying, bool VoiceOn, bool ReplayableNumbers, bool ApprovalMarks, bool TurnChangedFiles,
                                        bool Onboarding, bool OnShift, bool Remote);

    /// The tip to show now (its id and text), or null. In priority order: what's on screen right now first.
    public static (string Id, string Text)? Next(State s, IReadOnlyDictionary<string, int> seen, ISet<string> shownHere)
    {
        if (s.Onboarding || s.OnShift || s.Remote) return null;
        var candidates = new List<(string, string)>();
        if (s.ApprovalMarks) candidates.Add(("approval-marks", "The Step marks show where it will act"));
        if (s.ReplayableNumbers) candidates.Add(("numbers", "Click a ① in the reply to see it again"));
        if (s.TurnChangedFiles) candidates.Add(("undo-turn", "Undo this turn takes back all its edits"));
        if (s.Replying && s.VoiceOn) candidates.Add(("steer", "Hold Ctrl+Alt+A and talk to cut in"));
        foreach (var (id, text) in candidates)
            if (shownHere.Contains(id) || (seen.TryGetValue(id, out var n) ? n : 0) < MaxShows) return (id, text);
        return null;
    }
}
