using System;
using System.Collections.Generic;

namespace Assist;

/// Messages sent to this session from Telegram (/computah [code] message). The person is away from the computer, so
/// the agent is told to answer in text; every reply it finishes is posted back to the group (AssistantReplied) until
/// the person types in the bubble again.
public partial class BubbleWindow
{
    /// The conversation is being driven from Telegram: finished replies go back there.
    public bool RemoteDriven { get; private set; }

    /// A finished reply (or an error), for Telegram.
    public event Action<string>? AssistantReplied;

    /// <send-to-phone screenshot="1|current|all"/> or <send-to-phone path="..."/>: the app sends it to Telegram.
    public event Action<HintTag>? SendToPhone;

    /// What a message from Telegram carries: answer in text, or (they sent a voice note, and replies are spoken) as
    /// a person talks, since the reply goes back as a voice note.
    static string RemoteNote => TelegramControl.SpeakReplies ? RemoteVoiceNote : RemoteTextNote;

    internal const string RemoteVoiceNote =
        "[Computah] Sent from Telegram as a voice note: the user is away from the computer, and your reply goes back to them as a " +
        "voice note (said by Computah's voice, with the text under it). Answer the way a person talks: a few short sentences, the " +
        "most useful thing first, no lists, headings or links. Hints, file cards and drawings won't reach them. Work on your own as " +
        "far as your permissions allow. To send them a screenshot or a file, write <send-to-phone screenshot=\"current\"/> (or a " +
        "monitor number, or \"all\") or <send-to-phone path=\"C:\\full\\path\\file.ext\" caption=\"...\"/> in your reply: Computah " +
        "sends it straight to their Telegram. Never use Telegram, email or other apps on the screen to send things to them.";

    const string RemoteTextNote =
        "[Computah] Sent from Telegram: the user is away from the computer and reads your replies on their phone. Answer in text, " +
        "briefly; hints, file cards and drawings won't reach them. Work on your own as far as your permissions allow. " +
        "To send them a screenshot or a file, write <send-to-phone screenshot=\"current\"/> (or a monitor number, or \"all\") or " +
        "<send-to-phone path=\"C:\\full\\path\\file.ext\" caption=\"...\"/> in your reply: Computah sends it straight to their Telegram. " +
        "Never use Telegram, email or other apps on the screen to send things to them.";

    /// A message from Telegram. Busy: it waits for the next step (shown in the bubble now). Returns false if closed.
    public bool SendRemote(string text)
    {
        if (closed) return false;
        // "run" approves the action card it was told about (any other words expire it, as at the PC)
        if (IsRemoteRun(text) && remoteRun is { } run && ApprovalWaiting)
        {
            AddUserBubble(text, "from Telegram");
            run();
            AssistantReplied?.Invoke("▶ Running it.");
            return true;
        }
        if (IsRemoteRun(text) && remoteAllow is { } allow)
        {
            AddUserBubble(text, "from Telegram");
            remoteAllow = null;
            allow();
            AssistantReplied?.Invoke("▶ Allowed.");
            return true;
        }
        RemoteDriven = true;
        if (!IsVisible) RunInBackground();
        if (ResponsibleThinking) CancelNudge(); // their word wins: drop the stand-in's answer in progress
        if (streaming || acting)
        {
            if (Steer(SteerHeader + "\n" + text + "\n\n" + RemoteNote, text, "from Telegram, taken in at the agent's next step")) return true;
            stepIns.Add(text);
            Expand();
            AddUserBubble(text, "from Telegram, delivered at the agent's next step");   // (it records the turn in History)
            Changed?.Invoke();
            return true;
        }
        CancelNudge();
        pendingReport = pendingReport != null ? pendingReport + "\n\n" + RemoteNote : RemoteNote;
        Send(text);
        return true;
    }

    /// The reply that runs a waiting action card from the phone: "run" (or /run), nothing else.
    internal static bool IsRemoteRun(string text) => System.Text.RegularExpressions.Regex.IsMatch(text, @"^\s*/?run\s*[.!]?\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// A Telegram command acted on this session: its replies go back there (and it may run in the background).
    public void SendRemoteFlag()
    {
        RemoteDriven = true;
        if (!IsVisible) RunInBackground();
    }

    /// The person typed in the bubble: replies stay here again.
    void LocalInput() => RemoteDriven = false;

    void ReportReply(string text)
    {
        if (RemoteDriven && text.Trim().Length > 0) AssistantReplied?.Invoke(HintFilter.WithoutNumerals(text).Trim());
    }

    /// Messages that came in while the agent worked, outside a shift (on a shift ShiftNext delivers them).
    void DeliverWaitingMessages()
    {
        if (OnShift || stepIns.Count == 0 || streaming || acting || HasQueued || closed) return;
        var words = PersonWords();   // the person's own words: a request
        var text = stepIns.Count == 1 && stepIns[0].StartsWith("[Computah] The user INTERRUPTED") ? stepIns[0]
                 : "[Computah] The user sent this while you were working:\n" + string.Join("\n\n", stepIns) + (RemoteDriven ? "\n\n" + RemoteNote : "");
        // on a call: the spoken-reply note goes with their words whichever way they come (and what was waiting to be said)
        if (OnCall) text = CallSaidNote + "\n\n" + text;
        if (pendingReport != null) { text = pendingReport + "\n\n" + text; pendingReport = null; }
        stepIns.Clear();
        heldInterrupt = null;
        autoTurns = 0; blocksThisRound = blockStepsThisRound = 0; turnNo++;
        Dispatch(new List<object> { new { type = "text", text } }, "", "Telegram message delivered", words);
    }
}
