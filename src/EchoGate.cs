using System;
using System.Collections.Generic;
using System.Linq;

namespace Assist;

/// Tells the person's voice from the call's own voice coming back through the speakers, from loudness alone: while
/// the voice plays, how loud the mic is compared with what's being played (the echo ratio) is steady for a room and
/// a volume; the person talking over it makes the mic clearly louder than that. The gate learns the ratio from the
/// first frames of playback (and keeps following it slowly while nobody talks over), and lets the VAD's speech
/// through only above it. With a headset there's no echo: the ratio is tiny and the person always gets through.
/// Not echo cancellation: the person must speak up a little over loud speakers. Pure: levels are given per frame.
public sealed class EchoGate
{
    /// The person counts as talking over the voice when the mic is this many times its echo (~8 dB).
    public double Over { get; init; } = 2.5;
    /// Frames of playback used to learn the room's echo before the gate opens to anyone (~250 ms).
    public int Learn { get; init; } = 8;
    /// Output quieter than this is silence: nothing to echo.
    public float Quiet { get; init; } = 0.004f;

    readonly Queue<double> recent = new();   // echo ratios of the last frames where only the voice was heard
    const int Window = 64;                    // ~2 s

    /// The room's echo ratio now (null while learning).
    public double? Ratio => recent.Count >= Learn ? Median() : null;

    double Median()
    {
        var a = recent.ToArray();
        Array.Sort(a);
        return a[a.Length / 2];
    }

    /// The VAD's chance of speech for this frame, with the call's own voice taken out. output: how loud the voice is
    /// in the room at this frame (aligned to when it plays, not when it was queued).
    public float Pass(float p, float mic, float output)
    {
        if (output < Quiet) return p;                       // the voice is silent now: whatever the mic hears is the room or them
        double r = mic / Math.Max(output, 1e-6);
        if (recent.Count < Learn) { recent.Enqueue(r); return 0; }   // learning the echo from the voice's first frames
        // louder than the echo: them, talking over it (not learned: the ratio is the room's, not theirs)
        if (r >= Median() * Over) return p;
        recent.Enqueue(r);                                   // the echo, followed as the room or the volume changes; a
        while (recent.Count > Window) recent.Dequeue();      // median, so someone talking over it quietly doesn't drag it
        return 0;
    }
}
