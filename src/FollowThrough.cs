using System.Linq;
using System.Text.RegularExpressions;

namespace Assist;

/// Follow-through: a reply that stops on an offer or a question ("Which page did you want?", "If you want…, tell me",
/// "Want me to…?") gets one note back in the same conversation, without the person: decide what they'd most likely want
/// and carry on, asking only what only they can give. Nothing left: the agent answers [done], which isn't shown. At most
/// Max notes per message from the person, so a real question costs one short, cached turn. No model judges the reply
/// (the chosen agent makes every call): it's the reply's own last lines.
static class FollowThrough
{
    public const int Max = 2;

    public const string Note =
        "[Computah] FOLLOW THROUGH: the user isn't answering that now. Your reply ended on an offer or a question. If it's part " +
        "of what they asked, or the obvious next step, decide it yourself (the choice they'd most likely want; say it in one " +
        "line) and do it now, all the way. Hit a wall (a sign-in, a paywall, a missing file)? Try another way around it first. " +
        "Ask only what only they can give: their sign-in or password, a payment, a choice between real alternatives with " +
        "different outcomes. If nothing is left that you can do, reply with exactly [done] and nothing else.";

    /// With each message of the person's (the bubble, the browser chat): the sizing rule where it can't be missed. Not
    /// the sizing question itself (how long, what steps, the best first move: in the prompt and the plan's notes): with
    /// it on every message, 8 explanations in 12 ended on "If you want me to…", 2 in 12 without (prompt evals,
    /// tests/prompt-variants/short-reminder.txt, 2026-12-09); sizing the same (15 minutes for a long tour).
    /// It starts with the time: an agent whose context was summarized loses track of it (a test run on 2026-12-18
    /// wrote "~35 min elapsed" ten minutes in, then stopped early "for time"). The minutes are an estimate, never a
    /// limit: that run stopped inside its own 60 minutes with work left, blaming time.
    public static string Reminder => ReminderAt(System.DateTime.Now);
    public static string ReminderAt(System.DateTime now) => $"\n\n[Computah] It's {now:HH:mm}. " + Sizing;

    public const string Sizing =
        "Quick (a question, one change): do it now. Long (a tour, a demo, research, several things, anything deep or " +
        "thorough): start your reply with <work-for minutes=\"N\" goal=\"…\"/> (your estimate: at least 10 minutes, usually 15 " +
        "to 30) and keep doing real work until the goal is reached. The minutes are an estimate, not a limit: never stop or " +
        "cut corners because of time; if it needs longer, write a new <work-for/>.";

    /// What the agent hears when Computah sized a request it didn't (the person plainly asked for something long).
    public static string GivenTime(int minutes) =>
        $"[Computah] It's {System.DateTime.Now:HH:mm}. The user asked for something long, so you have at least {minutes} minutes " +
        "for it (you're kept going until then; that's a floor, not a limit: if the goal needs longer, write a new " +
        "<work-for minutes=\"N\"/>). Plan the whole of it now and carry on with the next real part: do, don't describe; never a " +
        "\"quick\" version.";

    // the person plainly asks for something long: its length when they named one, else DefaultPlan
    static readonly Regex Long = new(
        // "long" only for the work itself ("a long tour", "a lengthy review"), not "how long is…"
        @"\b((long|longer|lengthy)\s+(\w+\s+)?(tour|demo|session|walk[- ]?through|look|review|research|exploration|run|task|job|work|while|time)|" +
        @"in[- ]depth|deep[- ]?dive|thorough(ly)?|extensive|comprehensive|tour|demo|impress me|" +
        @"show me what (you|it|computah) can|everything you can|research|" +
        @"longue|approfondie?|visite guidée|montre[- ]moi ce que (tu|computah) (sais|peux|peut))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex ForMinutes = new(@"\b(?:for|pendant|during)\s+(?:an?\s+|une?\s+)?(?<n>\d+)?\s*(?<u>hours?|hrs?|h|heures?|minutes?|mins?|m)\b",
                                           RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public const int DefaultPlan = 15;

    /// The minutes a message of the person's plainly asks for ("a long tour", "for 20 minutes"), or null.
    public static int? AsksForLong(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (ForMinutes.Match(text) is { Success: true } f)
        {
            var n = f.Groups["n"].Success ? int.Parse(f.Groups["n"].Value) : 1;
            var minutes = f.Groups["u"].Value.StartsWith("h", System.StringComparison.OrdinalIgnoreCase) ? n * 60 : n;
            if (minutes >= 2) return System.Math.Min(minutes, BubbleWindow.MaxPlanMinutes);
        }
        return Long.IsMatch(text) ? DefaultPlan : null;
    }

    // an offer or a question to the person, in the reply's last lines (English and French, as the person writes)
    static readonly Regex Offer = new(
        @"\?|\b(if you('d| would)? (like|want|prefer)|if that's what you|want me to|shall i|should i|would you like|do you want|" +
        @"let me know|tell me (if|which|what|whether|where|how|and)|just tell me|say the word|i can (also )?[a-z ,']{0,40}\b(if|for you)\b|" +
        @"si tu (veux|préfères)|si vous (voulez|préférez)|veux-tu|voulez-vous|dis-moi|dites-moi|tu veux que|vous voulez que)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// The reply ended on an offer or a question (its last paragraph, or last ~300 characters).
    public static bool StoppedEarly(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply) || IsDone(reply)) return false;
        var text = Regex.Replace(reply, @"```[\s\S]*?```|`[^`\n]*`", " ").Trim();   // a question inside code isn't one to the person
        var paras = Regex.Split(text, @"\n\s*\n").Where(p => p.Trim().Length > 0).ToList();
        var tail = paras.Count > 0 ? paras[^1] : text;
        if (tail.Length < 120 && paras.Count > 1) tail = paras[^2] + "\n" + tail;        // a short closing line: the one before it too
        if (tail.Length > 300) tail = tail[^300..];
        return Offer.IsMatch(tail);
    }

    static readonly Regex WorkForRx = new(@"<work-for\b(?<a>[^>]*?)/?>(\s*</work-for>)?", RegexOptions.IgnoreCase);

    /// The agent's own plan in a reply (<work-for minutes="N" goal="…"/>): its minutes (0 drops a plan) and goal.
    public static (int Minutes, string Goal)? Plan(string text)
    {
        var m = WorkForRx.Matches(text).LastOrDefault();
        if (m == null) return null;
        var mins = Regex.Match(m.Groups["a"].Value, @"minutes\s*=\s*""(\d+)""");
        var goal = Regex.Match(m.Groups["a"].Value, @"goal\s*=\s*""([^""]*)""");
        return (mins.Success ? int.Parse(mins.Groups[1].Value) : 0, goal.Success ? System.Net.WebUtility.HtmlDecode(goal.Groups[1].Value) : "");
    }

    public static string WithoutPlan(string text) => WorkForRx.Replace(text, "").Trim();

    /// A chat whose replies come one at a time (the browser's), carried on as the bubble does: a reply with the agent's
    /// own plan keeps going until its time is up (each stop told what's left, then a short summary); a reply stopping on
    /// an offer or a question gets the follow-through note, up to Max times. Shown meanwhile: the latest reply and how
    /// it's going. `wanted` false (the person closed the chat) stops it after the step running. The last reply to show.
    public static async System.Threading.Tasks.Task<string> Carry(string answer, System.Func<string, System.Threading.Tasks.Task<string?>> ask,
                                                                 System.Action<string> show, string where, System.Func<bool>? wanted = null,
                                                                 string? request = null, int extensions = 0)
    {
        wanted ??= () => true;
        var plan = Plan(answer);
        answer = Shown(answer);
        // the person plainly asked for something long and the agent didn't size it: Computah gives it the time
        bool given = false;
        if (plan == null && AsksForLong(request) is { } asked) { plan = (asked, request!.Trim()); given = true; }
        if (plan is { Minutes: > 0 } p)
        {
            // the user plainly asked for something long: never less than Computah would have given it
            var mins = System.Math.Min(System.Math.Max(p.Minutes, given ? 0 : AsksForLong(request) ?? 0), AssistMaxPlan);
            var started = System.DateTime.Now;
            var end = started.AddMinutes(mins);
            var goal = p.Goal.Length > 0 ? p.Goal : "the user's request";
            Paths.Log($"work-for: {mins} min ({where}{(given ? ", given by Computah" : "")}: {goal})");
            int idle = 0;
            while (System.DateTime.Now < end && wanted())
            {
                var leftMin = System.Math.Max(1, (int)System.Math.Ceiling((end - System.DateTime.Now).TotalMinutes));
                show(answer + $"\n\n(working on it · {leftMin} min left)");
                var left = leftMin == 1 ? "about a minute" : $"{leftMin} more minutes";
                var note = given ? GivenTime(mins) : BubbleWindow.PlanNote(left, end.ToString("HH:mm"), goal, idle, started);
                given = false;
                if (await ask(note) is not { } next) break;
                if (Plan(next) is { Minutes: 0 }) { answer = Shown(next); plan = null; break; }
                if (Plan(next) is { Minutes: > 0 } again) end = System.DateTime.Now.AddMinutes(System.Math.Min(again.Minutes, AssistMaxPlan));
                next = Shown(next);
                idle = next.Length == 0 ? idle + 1 : 0;
                if (next.Length > 0) answer = next;
                if (idle >= 3) { plan = null; break; }   // three stops in a row with nothing: it has nothing left (no summary to repeat)
            }
            if (plan != null && wanted() && await ask(wanted() && System.DateTime.Now >= end
                    ? BubbleWindow.TimeUpAt(System.DateTime.Now)
                    : "[Computah] Wrap up now with a short summary: what you did, what to look at, what's left.") is { } summary)
            {
                // the estimate ran out with the goal not reached: it carries on with its new plan (the person can stop it)
                if (Plan(summary) is { Minutes: > 0 } && wanted() && extensions < MaxExtensions)
                    return await Carry(summary, ask, show, where, wanted, null, extensions + 1);
                if (Shown(summary).Length > 0) answer = Shown(summary);
            }
            return answer;
        }
        for (var n = 0; n < Max && StoppedEarly(answer) && wanted(); n++)
        {
            show(answer + "\n\n(carrying on…)");
            Paths.Log($"follow-through {n + 1}/{Max} ({where})");
            if (await ask(Note) is not { } next || IsDone(next)) break;
            if (Plan(next) is { Minutes: > 0 }) return await Carry(next, ask, show, where, wanted);   // it sized it now
            var finished = EndsDone(next, out _);
            answer = Shown(next);
            if (finished) break;
        }
        return answer;
    }

    /// A reply as the person sees it: without the plan tag, nor a closing [done] (empty when that's all it was).
    public static string Shown(string reply)
    {
        var t = WithoutPlan(reply);
        if (IsDone(t)) return "";
        return EndsDone(t, out var words) ? words : t;
    }

    const int AssistMaxPlan = BubbleWindow.MaxPlanMinutes;
    /// New plans after an estimate ran out, in the browser chat (the bubble has its Stop and /shift off).
    internal const int MaxExtensions = 4;

    /// The agent's answer to the note when nothing was left to do.
    public static bool IsDone(string? reply) => reply != null && Regex.IsMatch(reply.Trim(), @"^\[?done\]?\.?$", RegexOptions.IgnoreCase);

    /// A reply ending with [done] after its words: finished; the words shown without the tag.
    public static bool EndsDone(string? reply, out string words)
    {
        words = reply ?? "";
        var m = Regex.Match(words, @"\s*\[done\]\.?\s*$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        words = words[..m.Index].Trim();
        return true;
    }
}
