using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.Wave;

namespace Assist;

/// The voice of a call: Kokoro-82M (Apache-2.0, a natural local voice) through KokoroSharp (MIT; its phonemizer is
/// pure C#, no espeak), on the CPU with ONNX Runtime, ~0.25x real time. The model (kokoro-fp16.onnx, 164 MB) is
/// downloaded once into the models folder, like Whisper's; the voices ship in tools\voice\kokoro. Sentences are made
/// one after another on a worker while the earlier ones play (NAudio), so the voice starts after the first sentence
/// and never waits between them. Stop() is immediate; Duck() lowers the voice while the person may be talking.
public sealed class Speaker : IDisposable
{
    public const int Rate = 24000;
    public const string ModelFile = "kokoro-fp16.onnx";
    const long ModelBytes = 163_636_560;
    const string ModelSha256 = "027a25b14aef7d3ae57fd09301ebefbec868e79d55213d07e4f3af442f5ba352";
    const string ModelUrl = "https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro-fp16.onnx";

    public static string ModelPath => Path.Combine(Voice.ModelsDir, ModelFile);
    public static bool ModelReady => File.Exists(ModelPath) && new FileInfo(ModelPath).Length == ModelBytes;

    public static string VoicesDir
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "tools", "voice", "kokoro");
            if (Directory.Exists(beside)) return beside;
            var project = Path.Combine(Paths.Root, "tools", "voice", "kokoro");
            return Directory.Exists(project) ? project : beside;
        }
    }

    /// The voice for a language (Kokoro's: American English, French, Spanish, Italian, Brazilian Portuguese); null
    /// when it has none (Arabic): that reply isn't spoken.
    public static string? VoiceFor(string lang, string english = "af_heart") => lang switch
    {
        "en" => english, "fr" => "ff_siwis", "es" => "ef_dora", "it" => "if_sara", "pt" => "pf_dora", _ => null,
    };

    static readonly SemaphoreSlim downloadGate = new(1, 1);

    /// Downloads the model once (to a .part file, renamed when complete). progress: 0..1.
    public static async Task EnsureModelAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (ModelReady) return;
        await downloadGate.WaitAsync(ct);
        try
        {
            if (ModelReady) return;
            Directory.CreateDirectory(Voice.ModelsDir);
            var part = ModelPath + ".part";
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            // an interrupted download goes on where it stopped
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have >= ModelBytes) { File.Delete(part); have = 0; }
            var req = new HttpRequestMessage(HttpMethod.Get, ModelUrl);
            if (have > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            if (have > 0 && resp.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0;   // the server sent it whole
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = have > 0 ? new FileStream(part, FileMode.Append) : File.Create(part))
            {
                var buf = new byte[1 << 16];
                long done = have;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    progress?.Report(Math.Min(1, (double)done / ModelBytes));
                }
            }
            if (new FileInfo(part).Length != ModelBytes) throw new IOException("the download was incomplete (it goes on next time)");
            // a third party's release: what's run is checked to be what was measured
            using (var f = File.OpenRead(part))
                if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
                { f.Close(); File.Delete(part); throw new IOException("the voice model downloaded isn't the expected file (it was deleted)"); }
            File.Move(part, ModelPath, overwrite: true);
        }
        finally { downloadGate.Release(); }
    }

    // one model for the app (loading takes ~1.5 s and ~300 MB): kept once loaded
    static KokoroModel? model;
    static readonly object modelGate = new();
    static readonly Dictionary<string, KokoroVoice> voices = new();

    static int inUse, releaseGen;

    /// A call's voice started (the model stays loaded) or ended (released 3 minutes after the last one: ~300 MB).
    static void Hold(bool on)
    {
        int gen;
        lock (modelGate) { inUse += on ? 1 : -1; gen = ++releaseGen; }
        if (on) return;
        _ = Task.Delay(TimeSpan.FromMinutes(3)).ContinueWith(_ =>
        {
            lock (modelGate)
            {
                if (inUse > 0 || gen != releaseGen || model == null) return;
                model.Dispose();
                model = null;
                Paths.Log("speaker: voice model released");
            }
        });
    }

    static KokoroModel Model()
    {
        lock (modelGate)
            return model ??= new KokoroModel(ModelPath, new Microsoft.ML.OnnxRuntime.SessionOptions
            {
                // a third of the cores: Whisper, Smart Turn and the VAD run beside it on a call
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 3, 2, 6), InterOpNumThreads = 1,
            });
    }

    static KokoroVoice VoiceNamed(string name)
    {
        lock (voices)
        {
            if (!voices.TryGetValue(name, out var v)) voices[name] = v = KokoroVoice.FromPath(Path.Combine(VoicesDir, name + ".npy"));
            return v;
        }
    }

    /// The samples for one sentence (any thread).
    public static float[] Synthesize(string text, string voice, float speed = 1f)
    {
        var v = VoiceNamed(voice);
        var tokens = Tokenizer.Tokenize(text, KokoroLangCodeHelper.GetLangCode(v), preprocess: true);
        if (tokens.Length == 0) return Array.Empty<float>();
        if (tokens.Length > KokoroModel.maxTokens) tokens = tokens[..KokoroModel.maxTokens];
        lock (modelGate) return Model().Infer(tokens, v.Features, speed);
    }

    // ---------- one call's voice ----------

    readonly WaveOutEvent output = new();
    readonly PcmQueue buffer = new();
    readonly Queue<(string text, string voice)> todo = new();
    readonly object gate = new();
    readonly List<(string text, double end)> said = new();   // sentences in the buffer, and where each ends (seconds of audio)
    double queuedSeconds, playedBase;
    int gen;
    bool working, disposed;
    float volume = 1f;

    /// Audio starts coming out (after silence): the moment the person hears the voice, give or take the device's 0.25 s.
    public event Action? SoundStarts;

    /// A short soft sound: "heard you" when a turn is taken. Made here (two quick notes), not a file.
    public void Chime()
    {
        const int n = Rate / 9;
        var pcm = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate, env = Math.Sin(Math.PI * i / n);
            double f = i < n / 2 ? 740 : 988;
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * f * t) * env * env * 0.09 * 32767));
        }
        lock (gate) if (!disposed && todo.Count == 0 && !working && buffer.QueuedSeconds < 0.03) buffer.Add(pcm, tone: true);   // into silence only
    }

    /// Speaking or about to (sentences waiting, or audio still playing).
    public bool Speaking { get { lock (gate) return todo.Count > 0 || working || buffer.QueuedSeconds > 0.03; } }

    /// silent: plays at volume 0 (tests).
    public Speaker(bool silent = false)
    {
        Hold(true);
        if (silent) volume = 0;
        output.Init(buffer);
        output.Volume = volume;
        output.Play();   // silence until there's something to say
    }

    /// One sentence to say, after those before it.
    public void Say(string text, string voice)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (gate)
        {
            if (disposed) return;
            todo.Enqueue((text, voice));
            if (working) return;
            working = true;
        }
        _ = Task.Run(Work);
    }

    /// Makes the waiting sentences one by one; a sentence made for what Stop() dropped is thrown away (its generation
    /// is old), and the worker goes on with what came after.
    void Work()
    {
        while (true)
        {
            (string text, string voice) next;
            int g;
            // lowered while the person may be talking over it: don't take the CPU their words need; their words
            // decide whether it goes on (Duck(false)) or stops (Stop: the queue goes)
            while (ducked && !disposed) Thread.Sleep(40);
            lock (gate)
            {
                if (disposed || todo.Count == 0) { working = false; return; }
                next = todo.Dequeue();
                g = gen;
            }
            float[] samples;
            try { samples = Synthesize(next.text, next.voice); }
            catch (Exception ex) { Paths.Log("speaker: " + ex.Message); continue; }
            var bytes = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), (short)Math.Clamp(samples[i] * 32767f, -32768, 32767));
            lock (gate)
            {
                if (disposed) { working = false; return; }
                if (g != gen) continue;
                if (buffer.QueuedSeconds < 0.03) SoundStarts?.Invoke();
                buffer.Add(bytes);
                queuedSeconds += samples.Length / (double)Rate;
                said.Add((next.text, queuedSeconds));
            }
        }
    }

    /// Stops at once: what's playing and what's waiting. Returns what was actually heard of it (whole sentences,
    /// and the one cut off, marked).
    public string Stop()
    {
        lock (gate)
        {
            var heard = Heard();
            ducked = false;
            gen++;
            todo.Clear();
            buffer.Clear();
            playedBase = queuedSeconds;
            said.Clear();
            try { output.Stop(); output.Play(); } catch { }   // what the device had queued goes too
            return heard;
        }
    }

    /// What has been said so far of what's queued (sentences fully played, then the one playing with "…").
    string Heard()
    {
        // read ahead of the ear by the device's buffers (~0.3 s)
        double played = queuedSeconds - buffer.QueuedSeconds - 0.3;
        var words = new List<string>();
        double start = playedBase;
        foreach (var (text, end) in said)
        {
            if (end <= played) words.Add(text);
            else { if (played > start + 0.2) words.Add(text + " […cut off]"); break; }
            start = end;
        }
        return string.Join(" ", words);
    }

    /// What it's saying now: the sentence playing, after the one before it if that ended under 1.5 s ago (the echo
    /// check); its last sentence is the one playing (the question check).
    public string Current
    {
        get
        {
            lock (gate)
            {
                double played = queuedSeconds - buffer.QueuedSeconds - 0.25;
                var now = new List<string>();
                double start = playedBase;
                foreach (var (text, end) in said)
                {
                    if (end > played - 1.5 && start <= played + 0.1) now.Add(text);
                    start = end;
                }
                return string.Join(" ", now);
            }
        }
    }

    /// Lower the voice (the person may be talking over it) or bring it back.
    public void Duck(bool on)
    {
        ducked = on;
        output.Volume = on ? Math.Min(volume, 0.25f) : volume;
    }
    bool ducked;

    /// How loud the voice is in the room now: the level of what's playing at this moment (the audio read into the
    /// device a quarter second ago), so the echo gate compares the mic with what it hears now.
    public float OutputLevel => buffer.LevelAt(System.Diagnostics.Stopwatch.GetTimestamp()) * (ducked ? Math.Min(volume, 0.25f) : volume);

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; gen++; todo.Clear(); }
        try { output.Stop(); } catch { }
        try { output.Dispose(); } catch { }
        Hold(false);
    }
}

/// The voice's audio waiting to play: 24 kHz 16-bit mono, silence when there's none (the device stays open for the
/// whole call, so a new sentence starts without a click or a delay). Thread-safe.
internal sealed class PcmQueue : IWaveProvider
{
    readonly Queue<byte[]> chunks = new();
    readonly object gate = new();
    int offset;      // read position in the first chunk
    long queued;     // bytes waiting
    // the level of each 20 ms of what was read, at the time it plays (read time + the device's latency)
    readonly (long at, float level)[] levels = new (long, float)[256];
    int levelAt;
    /// What the device holds between a read and the sound (WaveOutEvent: 2 buffers of 150 ms; about one ahead).
    /// WaveOutEvent's default: 2 buffers of 150 ms, so what's read now plays after the one playing (~150 ms on average).
    public static double Latency = 0.15;

    /// The level (RMS, 0..1) of what's playing at this moment (Stopwatch ticks), the loudest within ±40 ms; 0 when
    /// nothing is.
    public float LevelAt(long now)
    {
        long span = System.Diagnostics.Stopwatch.Frequency / 12;   // ±80 ms: the device's timing varies by a buffer's part
        float best = 0;
        lock (gate)
            foreach (var (at, level) in levels)
                if (Math.Abs(at - now) <= span && level > best) best = level;
        return best;
    }

    public WaveFormat WaveFormat { get; } = new(Speaker.Rate, 16, 1);
    public double QueuedSeconds { get { lock (gate) return queued / (Speaker.Rate * 2.0); } }

    readonly HashSet<byte[]> tones = new(ReferenceEqualityComparer.Instance);   // chimes: not the voice speaking

    /// tone: a chime, not speech (it doesn't count as speaking, and the echo gate doesn't learn from it).
    public void Add(byte[] pcm, bool tone = false)
    {
        if (pcm.Length == 0) return;
        lock (gate) { chunks.Enqueue(pcm); if (tone) tones.Add(pcm); else queued += pcm.Length; }
    }

    public void Clear()
    {
        lock (gate) { chunks.Clear(); tones.Clear(); offset = 0; queued = 0; }
    }

    public int Read(Span<byte> buffer)
    {
        int done = 0, toneUntil = 0;
        lock (gate)
        {
            while (done < buffer.Length && chunks.Count > 0)
            {
                var c = chunks.Peek();
                int n = Math.Min(buffer.Length - done, c.Length - offset);
                c.AsSpan(offset, n).CopyTo(buffer[done..]);
                bool tone = tones.Contains(c);
                if (tone) toneUntil = done + n; else queued -= n;
                done += n; offset += n;
                if (offset >= c.Length) { chunks.Dequeue(); tones.Remove(c); offset = 0; }
            }
            // the level of each 20 ms block, stamped with when it will be heard
            long now = System.Diagnostics.Stopwatch.GetTimestamp(), tick = System.Diagnostics.Stopwatch.Frequency;
            const int Block = Speaker.Rate / 50 * 2;   // bytes in 20 ms
            for (int b = 0; b < buffer.Length; b += Block)
            {
                int end = Math.Min(buffer.Length, b + Block);
                double sum = 0; int count = 0;
                // a chime's blocks count as silence: the echo gate neither learns from it nor holds the person back
                for (int i = Math.Max(b, toneUntil > b ? Math.Min(end, toneUntil) : b); i + 1 < Math.Min(end, done); i += 2) { double v = BitConverter.ToInt16(buffer[i..(i + 2)]) / 32768.0; sum += v * v; count++; }
                long at = now + (long)((Latency + b / (Speaker.Rate * 2.0)) * tick);
                levels[levelAt++ % levels.Length] = (at, count > 0 ? (float)Math.Sqrt(sum / count) : 0f);
            }
        }
        buffer[done..].Clear();   // silence
        return buffer.Length;
    }
}
