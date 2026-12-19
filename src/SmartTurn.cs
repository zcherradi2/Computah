using System;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Assist;

/// Has the person finished their turn? Smart Turn v3.2 (pipecat-ai/smart-turn, BSD-2-Clause, ships in
/// tools\voice\smart-turn-v3.2-cpu.onnx, 8.7 MB int8): a Whisper-tiny encoder with a classifier, trained on 23
/// languages, that hears the end of a turn in the voice itself (the intonation falling or staying up, a word left
/// hanging), not in a list of words. Fed the turn's last 8 seconds (padded at the start) as Whisper log-mel
/// features, it gives the chance the turn is complete. Whisper's features are computed here as
/// transformers.WhisperFeatureExtractor does (normalized waveform, 400-sample Hann STFT with reflect padding, hop
/// 160, 80 Slaney mel bins to 8 kHz, log10, clamped to 8 below the peak, (x + 4) / 4).
public static class SmartTurn
{
    public const int Rate = 16000, Seconds = 8, Samples = Rate * Seconds, Mels = 80, Frames = 800, Fft = 400, Hop = 160, Bins = Fft / 2 + 1;

    public static string ModelPath
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "tools", "voice", "smart-turn-v3.2-cpu.onnx");
            if (File.Exists(beside)) return beside;
            var project = Path.Combine(Paths.Root, "tools", "voice", "smart-turn-v3.2-cpu.onnx");
            return File.Exists(project) ? project : beside;
        }
    }

    public static bool Available => File.Exists(ModelPath);

    static InferenceSession? session;
    static readonly object gate = new();

    static InferenceSession Session()
    {
        lock (gate)
            return session ??= new InferenceSession(File.ReadAllBytes(ModelPath), new SessionOptions
            {
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, InterOpNumThreads = 1, IntraOpNumThreads = 2,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            });
    }

    /// The chance (0..1) that the turn whose audio this is (16 kHz mono, its end now) is over. Any thread.
    public static float Complete(ReadOnlySpan<float> turn)
    {
        var features = Features(turn);
        var input = new DenseTensor<float>(features, new[] { 1, Mels, Frames });
        lock (gate)
        {
            using var r = Session().Run(new[] { NamedOnnxValue.CreateFromTensor("input_features", input) });
            return r.First().AsTensor<float>().GetValue(0);
        }
    }

    // ---------- Whisper's log-mel features ----------

    static readonly float[] window = Enumerable.Range(0, Fft).Select(n => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * n / Fft))).ToArray();   // periodic Hann
    static readonly float[] cos = new float[Bins * Fft], sin = new float[Bins * Fft];
    static readonly float[,] mel = MelFilters();

    static SmartTurn()
    {
        for (int k = 0; k < Bins; k++)
            for (int n = 0; n < Fft; n++)
            {
                double a = 2 * Math.PI * k * n / Fft;
                cos[k * Fft + n] = (float)Math.Cos(a);
                sin[k * Fft + n] = (float)Math.Sin(a);
            }
    }

    /// [80 x 800] row-major, as the model takes them.
    internal static float[] Features(ReadOnlySpan<float> turn)
    {
        // the last 8 s, zeros before when shorter (the speech sits at the end, like in training)
        var x = new float[Samples];
        var src = turn.Length > Samples ? turn[^Samples..] : turn;
        src.CopyTo(x.AsSpan(Samples - src.Length));
        // do_normalize: zero mean, unit variance over the whole 8 s
        double mean = 0; foreach (var v in x) mean += v; mean /= x.Length;
        double var = 0; foreach (var v in x) var += (v - mean) * (v - mean); var /= x.Length;
        float scale = (float)(1 / Math.Sqrt(var + 1e-7));
        for (int i = 0; i < x.Length; i++) x[i] = (float)((x[i] - mean) * scale);

        // centred frames: reflect-padded by half a window on both sides; 801 frames, the last dropped
        const int Pad = Fft / 2;
        float At(int i) => i < 0 ? x[-i] : i >= x.Length ? x[2 * x.Length - 2 - i] : x[i];
        var logMel = new float[Mels * Frames];
        // frames in parallel (each its own buffers): the 400-point transform is exact, not an FFT padded to 512
        System.Threading.Tasks.Parallel.For(0, Frames, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 3) },
            () => (frame: new float[Fft], power: new float[Bins]),
            (f, _, buf) =>
            {
                int start = f * Hop - Pad;
                for (int n = 0; n < Fft; n++) buf.frame[n] = At(start + n) * window[n];
                for (int k = 0; k < Bins; k++)
                {
                    float re = 0, im = 0;
                    int row = k * Fft;
                    for (int n = 0; n < Fft; n++) { re += buf.frame[n] * cos[row + n]; im -= buf.frame[n] * sin[row + n]; }
                    buf.power[k] = re * re + im * im;
                }
                for (int m = 0; m < Mels; m++)
                {
                    double e = 0;
                    for (int k = 0; k < Bins; k++) e += mel[k, m] * buf.power[k];
                    logMel[m * Frames + f] = (float)Math.Log10(Math.Max(e, 1e-10));
                }
                return buf;
            }, _ => { });
        float peak = logMel.Max();
        for (int i = 0; i < logMel.Length; i++) logMel[i] = (Math.Max(logMel[i], peak - 8f) + 4f) / 4f;
        return logMel;
    }

    /// 80 triangular filters on the Slaney mel scale from 0 to 8 kHz over the 201 FFT bins, Slaney-normalized (each
    /// filter's area is 1), as transformers' mel_filter_bank(norm="slaney", mel_scale="slaney").
    static float[,] MelFilters()
    {
        static double HzToMel(double hz)
        {
            const double minLog = 1000.0;
            return hz >= minLog ? 3.0 * minLog / 200.0 + Math.Log(hz / minLog) * (27.0 / Math.Log(6.4)) : 3.0 * hz / 200.0;
        }
        static double MelToHz(double mel)
        {
            const double minLog = 1000.0, minLogMel = 15.0;
            return mel >= minLogMel ? minLog * Math.Exp(Math.Log(6.4) / 27.0 * (mel - minLogMel)) : 200.0 * mel / 3.0;
        }
        var fftFreqs = Enumerable.Range(0, Bins).Select(k => k * (Rate / 2.0) / (Bins - 1)).ToArray();
        double lo = HzToMel(0), hi = HzToMel(Rate / 2.0);
        var melFreqs = Enumerable.Range(0, Mels + 2).Select(i => MelToHz(lo + (hi - lo) * i / (Mels + 1))).ToArray();
        var f = new float[Bins, Mels];
        for (int m = 0; m < Mels; m++)
        {
            double left = melFreqs[m], centre = melFreqs[m + 1], right = melFreqs[m + 2];
            double norm = 2.0 / (right - left);
            for (int k = 0; k < Bins; k++)
            {
                double up = (fftFreqs[k] - left) / (centre - left), down = (right - fftFreqs[k]) / (right - centre);
                f[k, m] = (float)(Math.Max(0, Math.Min(up, down)) * norm);
            }
        }
        return f;
    }
}
