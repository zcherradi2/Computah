using System;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Assist;

/// Voice activity: how likely a 32 ms frame of 16 kHz audio is speech (0..1). Silero VAD v5 (MIT, ships in
/// tools\voice\silero_vad.onnx, ~2 MB), run with ONNX Runtime on the CPU, about 0.1 ms a frame. It tells speech from
/// keyboard clicks, fans and music far better than loudness does, so a call knows when the person really paused.
/// One instance per stream: it keeps the model's recurrent state and the last 64 samples between frames.
public sealed class Vad : IDisposable
{
    public const int Rate = 16000, Frame = 512, Context = 64;
    static SessionOptions Options() { var o = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 }; return o; }

    readonly InferenceSession session;
    float[] state = new float[2 * 1 * 128];
    readonly float[] context = new float[Context];
    readonly DenseTensor<long> sr = new(new[] { (long)Rate }, Array.Empty<int>());

    public static string ModelPath
    {
        get
        {
            var beside = Path.Combine(AppContext.BaseDirectory, "tools", "voice", "silero_vad.onnx");
            if (File.Exists(beside)) return beside;
            var project = Path.Combine(Paths.Root, "tools", "voice", "silero_vad.onnx");
            return File.Exists(project) ? project : beside;
        }
    }

    public static bool Available => File.Exists(ModelPath);

    public Vad() => session = new InferenceSession(File.ReadAllBytes(ModelPath), Options());

    /// The chance that this frame (exactly 512 samples, -1..1) is speech.
    public float Prob(ReadOnlySpan<float> frame)
    {
        if (frame.Length != Frame) throw new ArgumentException($"a frame is {Frame} samples");
        var input = new float[Context + Frame];
        context.CopyTo(input, 0);
        frame.CopyTo(input.AsSpan(Context));
        frame[^Context..].CopyTo(context);
        var inputs = new[]
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(input, new[] { 1, Context + Frame })),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(state, new[] { 2, 1, 128 })),
            NamedOnnxValue.CreateFromTensor("sr", sr),
        };
        using var results = session.Run(inputs);
        float p = results.First(r => r.Name == "output").AsTensor<float>()[0, 0];
        state = results.First(r => r.Name == "stateN").AsTensor<float>().ToArray();
        return p;
    }

    /// A fresh stream (after a pause in capture).
    public void Reset()
    {
        Array.Clear(state);
        Array.Clear(context);
    }

    public void Dispose() => session.Dispose();
}
