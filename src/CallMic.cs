using System;
using System.Collections.Generic;
using System.Diagnostics;
using NAudio.Wave;

namespace Assist;

/// A call's microphone: the default input, 16 kHz mono, listened to all the time. Each 32 ms frame goes through the
/// VAD and the Segmenter; a stretch of speech comes out as its audio (with 320 ms from before it started, so the
/// first sound isn't cut) when the person pauses. Times are seconds on Clock, the same clock the call ticks on.
/// Events come on NAudio's thread. Frames and Dispose take the same lock, so the VAD is never freed mid-frame.
public sealed class CallMic : IDisposable
{
    const int PreRollFrames = 10;   // ~320 ms
    readonly WaveInEvent wave = new() { WaveFormat = new WaveFormat(Vad.Rate, 16, 1), BufferMilliseconds = 32, NumberOfBuffers = 4 };
    readonly Vad vad = new();
    readonly Segmenter seg;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly float[] frame = new float[Vad.Frame];
    readonly object gate = new();
    int filled;
    readonly Queue<float[]> preRoll = new();
    List<float>? speech;
    bool stopped;

    /// Seconds since the call started.
    public double Clock => clock.Elapsed.TotalSeconds;
    public event Action<double>? SpeechStarted;
    /// A stretch of speech ended: its time, its audio, and the last 8 s of the mic up to now (for Smart Turn).
    public event Action<double, float[], float[]>? SpeechEnded;
    readonly float[] recent = new float[SmartTurn.Samples];   // a ring of the last 8 s
    long recentAt;
    /// 0..1 per frame, for the "listening" display; and the VAD's chance of speech.
    public event Action<float, float>? Level;
    /// The mic stopped by itself (unplugged, a device error): the call can't hear any more.
    public event Action<string>? Failed;
    /// Holds the mic (the person muted the call): frames count as silence, a stretch in progress ends.
    public bool Muted { get; set; }
    /// How loud the call's own voice is in the room now (0: silent); the echo gate takes it out (EchoGate).
    public Func<float>? Output { get; set; }
    readonly EchoGate echo = new();

    /// Cut stretches shorter while the agent speaks, so an interruption is transcribed (and acted on) sooner.
    public int MaxSpeechMs { get => seg.MaxSpeechMs; set => seg.MaxSpeechMs = value; }

    public CallMic(Segmenter? segmenter = null)
    {
        seg = segmenter ?? new Segmenter();
        wave.DataAvailable += (_, e) =>
        {
            lock (gate)
            {
                if (stopped) return;
                for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                {
                    frame[filled++] = BitConverter.ToInt16(e.Buffer, i) / 32768f;
                    if (filled == Vad.Frame) { filled = 0; OnFrame(); }
                }
            }
        };
        wave.RecordingStopped += (_, e) =>
        {
            bool mine; lock (gate) mine = stopped;
            if (!mine) Failed?.Invoke(e.Exception?.Message ?? "the microphone stopped");
        };
    }

    public void Start() => wave.StartRecording();

    void OnFrame()
    {
        float peak = 0; double sum = 0;
        foreach (var v in frame) { peak = Math.Max(peak, Math.Abs(v)); sum += v * v; }
        float p;
        try { p = Muted ? 0 : vad.Prob(frame); }
        catch (Exception ex) { Paths.Log("call vad: " + ex.Message); p = 0; }
        p = echo.Pass(p, (float)Math.Sqrt(sum / frame.Length), Output?.Invoke() ?? 0);   // its own voice isn't them
        Level?.Invoke(Muted ? 0 : Math.Min(1, peak * 3), p);
        var copy = (float[])frame.Clone();
        foreach (var v in copy) recent[recentAt++ % recent.Length] = v;
        var ev = seg.Feed(p);
        if (speech != null) speech.AddRange(copy);
        else
        {
            preRoll.Enqueue(copy);
            while (preRoll.Count > PreRollFrames) preRoll.Dequeue();
        }
        if (ev == Segmenter.Event.SpeechStarted)
        {
            speech = new List<float>();
            foreach (var f in preRoll) speech.AddRange(f);
            preRoll.Clear();
            SpeechStarted?.Invoke(Clock);
        }
        else if (ev == Segmenter.Event.SpeechEnded && speech != null) EndStretch();
    }

    void EndStretch()
    {
        var audio = speech!.ToArray();
        speech = null;
        SpeechEnded?.Invoke(Clock, audio, Recent());
    }

    /// The last 8 s, oldest first (zeros before the call's first 8 s).
    float[] Recent()
    {
        var r = new float[recent.Length];
        int start = (int)(recentAt % recent.Length);
        Array.Copy(recent, start, r, 0, recent.Length - start);
        Array.Copy(recent, 0, r, recent.Length - start, start);
        return r;
    }

    /// The stretch being spoken now (for live words while it goes on), or null.
    public float[]? Speaking()
    {
        lock (gate) return speech?.ToArray();
    }

    /// Hanging up: the stretch being spoken now ends here (its words still count), then the mic closes.
    public void Dispose()
    {
        lock (gate)
        {
            if (stopped) return;
            stopped = true;
            if (speech != null && speech.Count > Vad.Rate / 4) EndStretch();
            speech = null;
        }
        try { wave.StopRecording(); } catch { }
        try { wave.Dispose(); } catch { }
        lock (gate) vad.Dispose();   // after any frame in progress
    }
}
