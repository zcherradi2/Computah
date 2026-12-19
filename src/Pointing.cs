using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace Assist;

/// Point while you talk: while the hotkey is held to speak, the places where the pointer rests ("move THIS under
/// THAT") are noted with when they happened, and the message names them: the element there (from the capture's
/// numbered list) or the spot on Image 1. Pointer position only (no clicks, no hooks): clicking while Alt is held
/// would reach the app as Alt+click.
public static class Pointing
{
    public readonly record struct Sample(int Ms, int X, int Y);
    public readonly record struct Dwell(int Ms, int X, int Y);

    public const int MinMs = 300, Radius = 10, SamePress = 20, Merge = 30, Max = 6, StillEvery = 100;

    /// Whether to keep this tick's position: every move, and a still pointer every `StillEvery` ms (a rest needs its
    /// length measured while it lasts, not only when the pointer leaves).
    public static bool ShouldSample(IReadOnlyList<Sample> trace, int ms, int x, int y) =>
        trace.Count == 0 || trace[^1].X != x || trace[^1].Y != y || ms - trace[^1].Ms >= StillEvery;

    /// Where the pointer stayed still (within `Radius` px for at least `MinMs`). The rest at the press itself is left
    /// out (the screenshot's red circle already shows it); rests close to the previous one are the same place.
    public static List<Dwell> Dwells(IReadOnlyList<Sample> samples, Point? press)
    {
        var found = new List<Dwell>();
        int start = 0;
        void Close(int end)
        {
            if (end <= start) return;
            var run = samples.Skip(start).Take(end - start + 1).ToList();
            if (run[^1].Ms - run[0].Ms < MinMs) return;
            found.Add(new Dwell(run[0].Ms, (int)run.Average(s => s.X), (int)run.Average(s => s.Y)));
        }
        for (int i = 1; i < samples.Count; i++)
        {
            var a = samples[start];
            if (Math.Abs(samples[i].X - a.X) > Radius || Math.Abs(samples[i].Y - a.Y) > Radius) { Close(i - 1); start = i; }
        }
        if (samples.Count > 0) Close(samples.Count - 1);

        var kept = new List<Dwell>();
        foreach (var d in found)
        {
            if (kept.Count == 0 && press is { } p && Near(d, p.X, p.Y, SamePress)) continue;
            if (kept.Count > 0 && Near(d, kept[^1].X, kept[^1].Y, Merge)) continue;
            kept.Add(d);
        }
        return kept.Take(Max).ToList();
    }

    static bool Near(Dwell d, int x, int y, int r) => Math.Abs(d.X - x) <= r && Math.Abs(d.Y - y) <= r;

    /// The smallest numbered element containing the point (screen pixels), or null.
    public static UiElement? ElementAt(UiMap? map, int x, int y) =>
        map?.Items.Where(e => e.Rect.Contains(x, y)).OrderBy(e => (long)e.Rect.Width * e.Rect.Height).FirstOrDefault();

    /// One line for the agent, or null when the pointer never rested anywhere new.
    public static string? Describe(List<Dwell> dwells, CapturedContext? ctx, int heldMs)
    {
        if (dwells.Count == 0) return null;
        var parts = new List<string>();
        for (int i = 0; i < dwells.Count; i++)
        {
            var d = dwells[i];
            string where;
            if (ElementAt(ctx?.Elements, d.X, d.Y) is { } el)
                where = $"element {el.Id} \"{Clip(el.Name)}\" ({el.Type})";
            else if (ctx != null && ctx.Monitor.Contains(d.X, d.Y) && ctx.FullW > 0 && ctx.Monitor.Width > 0)
            {
                double sc = (double)ctx.FullW / ctx.Monitor.Width;
                where = $"({(int)((d.X - ctx.Monitor.X) * sc)}, {(int)((d.Y - ctx.Monitor.Y) * sc)}) on Image 1 (no numbered element there)";
            }
            else where = "a place on another monitor (not in the screenshot)";
            parts.Add($"{i + 1}. at {d.Ms / 1000.0:0.0} s, {where}");
        }
        return $"[Computah] While speaking ({heldMs / 1000.0:0.0} s), the user's pointer rested on: " + string.Join("; ", parts) +
               ". When they say \"this\", \"that\" or \"here\", they most likely mean these, in this order.";
    }

    static string Clip(string s) { s = s.Replace('\n', ' ').Trim(); return s.Length > 50 ? s[..48] + "…" : s; }
}
