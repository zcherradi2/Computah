using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;

namespace Assist;

/// A message the person scheduled with "/schedule 1h …" or "/schedule 20:00 …" (SessionRecord.Scheduled).
public sealed class ScheduledMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTime At { get; set; }
    public string Text { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.Now;
    /// "tripwire": a fired tripwire waking the agent with what it planned (not something the person typed).
    public string? Kind { get; set; }
}

/// "/schedule <when> <message>": the message is sent later, as if typed then ("/schedule 1h /shift 5m …" starts a shift
/// in an hour). Kept with the session (a restart keeps it); the app's clock sends it, opening the session in the
/// background when its chat is closed. "/schedule" lists what's waiting, "/schedule cancel" cancels it all.
public partial class BubbleWindow
{
    static readonly Regex ScheduleRe = new(@"^\s*/schedule\b\s*(?<rest>[\s\S]*)$", RegexOptions.IgnoreCase);
    static readonly Regex ClockRe = new(@"^(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>am|pm)?(?=\s|$)", RegexOptions.IgnoreCase);

    /// "20:00", "8pm", "8:30 am" → that time today, or tomorrow when it has passed; "1h", "30m", "1h30", "45" → from now.
    internal static DateTime? ParseWhen(string text, DateTime now, out string rest)
    {
        rest = text.Trim();
        var m = ClockRe.Match(rest);
        if (m.Success && (m.Groups["m"].Success || m.Groups["ap"].Success))
        {
            int h = int.Parse(m.Groups["h"].Value), min = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value) : 0;
            if (m.Groups["ap"].Success)
            {
                if (h is < 1 or > 12) return null;
                bool pm = m.Groups["ap"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
                h = h % 12 + (pm ? 12 : 0);
            }
            if (h > 23 || min > 59) return null;
            var at = now.Date + new TimeSpan(h, min, 0);
            if (at <= now) at = at.AddDays(1);
            rest = rest[m.Length..].Trim();
            return at;
        }
        if (ParseDuration(rest, out var after) is { } d) { rest = after; return now + d; }
        return null;
    }

    static string When(DateTime at)
    {
        var left = at - DateTime.Now;
        var inText = left.TotalMinutes < 1 ? "in under a minute" : left.TotalHours < 1 ? $"in {(int)Math.Ceiling(left.TotalMinutes)} min"
                   : $"in {(int)left.TotalHours} h {left.Minutes} min";
        var day = at.Date == DateTime.Today ? "" : at.Date == DateTime.Today.AddDays(1) ? "tomorrow " : at.ToString("ddd ", CultureInfo.InvariantCulture);
        return $"{day}{at:HH:mm} ({inText})";
    }

    /// The bubble's "/schedule" command. True if the text was one (handled here, not sent).
    bool ScheduleCommand(string text)
    {
        var m = ScheduleRe.Match(text);
        if (!m.Success) return false;
        var rest = m.Groups["rest"].Value.Trim();
        Expand();
        var list = Record?.Scheduled;
        if (list == null) { AddNote("This session isn't saved yet: send a first message, then schedule."); return true; }
        if (rest.Length == 0)
        {
            AddNote(list.Count == 0
                ? "Nothing scheduled. \"/schedule 1h <message>\" or \"/schedule 20:00 <message>\" sends it later, as if you typed it then."
                : "Scheduled:\n" + string.Join("\n", list.OrderBy(s => s.At).Select(s => $"• {When(s.At)}: {Short(s.Text)}")) + "\n\"/schedule cancel\" cancels them.");
            return true;
        }
        if (Regex.IsMatch(rest, @"^(cancel|clear|off|none)\b", RegexOptions.IgnoreCase))
        {
            int n = list.Count;
            list.Clear();
            Changed?.Invoke();
            AddNote(n == 0 ? "Nothing was scheduled." : $"Cancelled {n} scheduled message{(n == 1 ? "" : "s")}.");
            return true;
        }
        if (ParseWhen(rest, DateTime.Now, out var message) is not { } at || message.Length == 0)
        {
            AddNote("Write \"/schedule 1h <message>\" (or 30m, 1h30…) or \"/schedule 20:00 <message>\" (or 8pm). " +
                    "The message can be a command too: \"/schedule 1h /shift 5m check the tests\".");
            return true;
        }
        list.Add(new ScheduledMessage { At = at, Text = message });
        Changed?.Invoke();
        AddNote($"Scheduled for {When(at)}: {Short(message)}\nIt is sent as if you typed it then, even if this chat is closed. \"/schedule\" lists, \"/schedule cancel\" cancels.");
        return true;
    }

    static string Short(string s) { s = s.Replace('\n', ' ').Trim(); return s.Length > 120 ? s[..118] + "…" : s; }

    /// The app's clock: a scheduled message is due. False when it can't go now (a reply or actions running, not on a
    /// shift): the app tries again shortly.
    /// How late a scheduled message may still go out by itself.
    internal static readonly TimeSpan LateLimit = TimeSpan.FromMinutes(30);

    public bool RunScheduled(ScheduledMessage s)
    {
        if (closed) return false;
        var text = s.Text.Trim();
        if (!OnShift && (streaming || acting)) return false;
        // a tripwire's wake waits while an approval card waits (sending would expire it) and keeps the phone mode
        if (s.Kind == "tripwire" && (streaming || acting || ApprovalWaiting)) return false;
        if (!IsVisible) RunInBackground();
        if (s.Kind != "tripwire") LocalInput();
        Expand();
        if (DateTime.Now - s.At > LateLimit)
        {
            // missed by a lot: it goes into the message box to send (or not), instead of acting on stale plans
            AddNote($"A scheduled message was missed (set for {s.At:ddd HH:mm}, the PC was asleep or Computah closed). It's in the message box: press Enter to send it now, or clear it.");
            if (Input.Text.Trim().Length == 0) { Input.Text = text; Input.CaretIndex = text.Length; }
            else AddNote(text);
            return true;
        }
        if (s.Kind == "tripwire")
        {
            AddNote("Carrying on, as the agent planned when the tripwire fired.");
            SendShiftNote(text, "Tripwire fired: carrying on with the agent's plan");
            return true;
        }
        AddNote($"Your scheduled message (set at {s.Created:HH:mm}):");
        if (ScheduleCommand(text) || ShiftCommand(text)) return true;           // a command, run as if typed
        if ((streaming || acting) && OnShift) { StepIn(text); return true; }   // on a shift: delivered at the next step
        // a normal message (session context, notes, loop resets), but only its own text: a screenshot or attachments
        // waiting in the bubble are the person's, for their next message, so they're set aside and put back
        var ctx = pendingCtx;
        var waiting = attachments.ToList();
        pendingCtx = null;
        attachments.Clear();
        try { Send(text); }
        finally
        {
            if (pendingCtx == null) pendingCtx = ctx;
            foreach (var a in waiting)
                if (!attachments.Contains(a)) { attachments.Add(a); if (!Attachments.Children.Contains(a.Chip)) Attachments.Children.Add(a.Chip); }
            Attachments.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdatePlaceholder();
        }
        return true;
    }
}
