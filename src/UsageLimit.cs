using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Assist;

/// "You've hit your usage limit … try again at Dec 21st, 2026 7:38 PM", "rate limit exceeded, try again in 3 hours",
/// HTTP 429…: an agent that can't work until a given time. A shift pauses until then instead of retrying.
static class UsageLimit
{
    static readonly Regex Limit = new(@"usage limit|rate[ -]?limit|quota|limit (reached|exceeded|will reset)|hit your limit|\b\d+-hour limit|weekly limit|" +
                                      @"too many requests|\b429\b|upgrade to (plus|pro)|out of (credits|messages)", RegexOptions.IgnoreCase);
    // Claude Code: "Claude AI usage limit reached|1764356400" (the reset as unix seconds)
    static readonly Regex Epoch = new(@"\|\s*(?<s>\d{10})\b");
    // "Your limit will reset at 7pm (Europe/Paris)", "resets 7pm", "resets at 19:30"
    static readonly Regex ResetsAt = new(@"resets?\s+(?:at\s+)?(?<t>\d{1,2}(?::\d{2})?\s*(?:[ap]\.?m\.?)?)(?![\d:])", RegexOptions.IgnoreCase);
    // every "N unit" after "in": "in 1 hour 30 minutes", "in 5h", "in 2h 15m"
    static readonly Regex Part = new(@"(?<n>\d+(?:\.\d+)?)\s*(?<u>seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d)(?![a-z])", RegexOptions.IgnoreCase);
    static readonly Regex At = new(@"try again (?:at|after|on)\s+(?<t>[^.\n]+?)(?:\.\s|\.$|\n|$)", RegexOptions.IgnoreCase);
    static readonly Regex In = new(@"(?:try again|retry|resets?|available)\s+in\s+(?:about\s+)?(?<d>(?:\d+(?:\.\d+)?\s*(?:seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d)(?![a-z])[\s,and]*)+)",
                                   RegexOptions.IgnoreCase);

    /// When the agent can work again, if this error is a usage limit (null: some other error). No time in the message:
    /// 30 minutes from now.
    public static DateTime? ResumeAt(string? error, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(error) || !Limit.IsMatch(error)) return null;
        if (Epoch.Match(error) is { Success: true } e && long.TryParse(e.Groups["s"].Value, out var secs))
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime;
            return t > now ? t : now.AddMinutes(1);
        }
        var m = In.Match(error);
        if (m.Success)
        {
            var span = TimeSpan.Zero;
            foreach (Match p in Part.Matches(m.Groups["d"].Value))
            {
                if (!double.TryParse(p.Groups["n"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) continue;
                var u = p.Groups["u"].Value.ToLowerInvariant();
                span += u.StartsWith("s") ? TimeSpan.FromSeconds(n) : u.StartsWith("m") ? TimeSpan.FromMinutes(n)
                      : u.StartsWith("h") ? TimeSpan.FromHours(n) : TimeSpan.FromDays(n);
            }
            if (span > TimeSpan.Zero) return now + span;
        }
        var a = At.Match(error);
        if (a.Success && ParseWhen(a.Groups["t"].Value, now) is { } when) return when > now ? when : now.AddMinutes(1);
        // a time of day only ("resets 7pm"; any time zone in brackets is taken as this PC's)
        if (ResetsAt.Match(error) is { Success: true } r && ParseWhen(Regex.Replace(r.Groups["t"].Value.Replace(".", "").Trim(), @"(\d)\s*([ap]m)$", "$1 $2", RegexOptions.IgnoreCase), now) is { } reset)
            return reset > now ? reset : now.AddMinutes(1);
        return now.AddMinutes(30);
    }

    /// "Dec 21st, 2026 7:38 PM", "December 21, 2026 19:38", "7:38 PM" (today, or tomorrow if past)…
    internal static DateTime? ParseWhen(string text, DateTime now)
    {
        var t = Regex.Replace(text.Trim(), @"(\d)(st|nd|rd|th)\b", "$1", RegexOptions.IgnoreCase).Replace(" at ", " ").Trim();
        if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var d))
        {
            // only a time of day: the next occurrence of it
            if (!Regex.IsMatch(t, @"\d{4}|\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)", RegexOptions.IgnoreCase))
            {
                d = now.Date + d.TimeOfDay;
                if (d <= now) d = d.AddDays(1);
            }
            return d;
        }
        return null;
    }
}
