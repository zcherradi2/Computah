using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assist;

/// How a call feels, in numbers: for each turn, how long after the person's last word it went to the agent (the
/// pause Computah waited), and how long until the first written word and the first sound of the answer; over the
/// call, how often they cut in, how often that was a false alarm (a backchannel or the voice's own echo), and how
/// often the agent waited for more. One line per turn and a summary at hang-up go to the log, to tune by. Pure.
public sealed class CallMetrics
{
    sealed class Turn
    {
        public double SpeechEnd, Sent;
        public double? FirstText, FirstSound;
    }

    readonly List<Turn> turns = new();
    Turn? current;
    public int BargeIns, FalseAlarms, WaitsForMore, NothingMore, Steered;

    /// A turn went to the agent at now; the person's last word ended at speechEnd.
    public void Sent(double speechEnd, double now)
    {
        current = new Turn { SpeechEnd = speechEnd, Sent = now };
        turns.Add(current);
    }

    public void FirstText(double now) { if (current is { FirstText: null } c) c.FirstText = now; }
    public void FirstSound(double now) { if (current is { FirstSound: null } c) c.FirstSound = now; }

    /// The turn's line for the log (null when no turn was sent).
    public string? TurnLine()
    {
        if (current is not { } c) return null;
        current = null;
        static string S(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        return $"sent {S(c.Sent - c.SpeechEnd)} after the last word" +
               (c.FirstText is { } t ? $", first word {S(t - c.SpeechEnd)}" : ", no words") +
               (c.FirstSound is { } s ? $", first sound {S(s - c.SpeechEnd)}" : "");
    }

    static double? Median(IEnumerable<double> xs)
    {
        var a = xs.OrderBy(x => x).ToArray();
        return a.Length == 0 ? null : a.Length % 2 == 1 ? a[a.Length / 2] : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2;
    }

    public double? MedianSent => Median(turns.Select(t => t.Sent - t.SpeechEnd));
    public double? MedianFirstSound => Median(turns.Where(t => t.FirstSound != null).Select(t => t.FirstSound!.Value - t.SpeechEnd));
    public int Turns => turns.Count;

    public string Summary()
    {
        static string S(double? v) => v is { } x ? x.ToString("0.0", CultureInfo.InvariantCulture) + " s" : "-";
        var firstText = Median(turns.Where(t => t.FirstText != null).Select(t => t.FirstText!.Value - t.SpeechEnd));
        return $"{turns.Count} turns; median: sent {S(MedianSent)} after the last word, first word {S(firstText)}, first sound {S(MedianFirstSound)}; " +
               $"cut in {BargeIns} (false alarms {FalseAlarms}), steered {Steered}, waited for more {WaitsForMore} (nothing more {NothingMore})";
    }
}
