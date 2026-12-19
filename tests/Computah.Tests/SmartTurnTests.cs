using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Smart Turn v3.2: Computah's Whisper features match transformers' WhisperFeatureExtractor (a fixture made with it
/// from the recording's first sentence), and the model hears a finished sentence as a finished turn and one left on
/// "and" as not.
public class SmartTurnTests
{
    static string Fixture(string name)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "tests", "Computah.Tests", "fixtures"))) d = d.Parent;
        return Path.Combine(d!.FullName, "tests", "Computah.Tests", "fixtures", name);
    }

    internal static float[] Wav(string name)
    {
        var b = File.ReadAllBytes(Fixture(name));
        int at = 12;
        while (System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        var s = new float[BitConverter.ToInt32(b, at + 4) / 2];
        for (int i = 0; i < s.Length; i++) s[i] = BitConverter.ToInt16(b, at + 8 + i * 2) / 32768f;
        return s;
    }

    /// A float32 .npy (numpy's own format: magic, header, data).
    static float[] Npy(string name)
    {
        var b = File.ReadAllBytes(Fixture(name));
        int headerLen = BitConverter.ToUInt16(b, 8);
        int data = 10 + headerLen;
        var f = new float[(b.Length - data) / 4];
        Buffer.BlockCopy(b, data, f, 0, f.Length * 4);
        return f;
    }

    [Fact]
    public void Its_features_are_whispers()
    {
        var audio = Wav("call-two-parts.wav")[..(int)(2.6 * 16000)];
        var mine = SmartTurn.Features(audio);
        var theirs = Npy("call-sentence-whisper-features.npy");
        Assert.Equal(theirs.Length, mine.Length);
        double worst = 0;
        for (int i = 0; i < mine.Length; i++) worst = Math.Max(worst, Math.Abs(mine[i] - theirs[i]));
        Assert.True(worst < 2e-3, $"largest difference {worst}");
    }

    [Fact]
    public void A_finished_sentence_is_a_finished_turn_and_one_left_on_and_is_not()
    {
        Assert.True(SmartTurn.Available, SmartTurn.ModelPath);
        var a = Wav("call-two-parts.wav");
        float done = SmartTurn.Complete(a.AsSpan(0, (int)(2.6 * 16000)));        // "Open my downloads folder."
        float open = SmartTurn.Complete(a.AsSpan(0, (int)(7.6 * 16000)));        // "… biggest file in it, and"
        Assert.True(done > 0.8, $"finished sentence: {done}");
        Assert.True(open < 0.2, $"left on 'and': {open}");
    }

    [Fact]
    public void It_takes_little_time()
    {
        var a = Wav("call-two-parts.wav");
        SmartTurn.Complete(a);   // loads the model
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) SmartTurn.Complete(a);
        Assert.True(sw.ElapsedMilliseconds / 5 < 400, $"{sw.ElapsedMilliseconds / 5} ms a decision");
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "cz_smartturn_ms.txt"), (sw.ElapsedMilliseconds / 5).ToString());
    }
}
