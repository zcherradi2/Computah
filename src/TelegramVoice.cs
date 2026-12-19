using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using Concentus.Oggfile;

namespace Assist;

/// Telegram voice notes (OGG/Opus, 48 kHz) → 16 kHz mono samples → the same local Whisper model as the bubble's
/// voice input. Decoding is pure .NET (Concentus), nothing leaves the computer.
static class TelegramVoice
{
    /// OGG/Opus bytes → 16 kHz mono floats in [-1, 1].
    internal static float[] Decode(byte[] ogg)
    {
        var decoder = OpusCodecFactory.CreateDecoder(48000, 1);
        var reader = new OpusOggReadStream(decoder, new MemoryStream(ogg));
        var pcm48 = new List<short>();
        while (reader.HasNextPacket)
        {
            var packet = reader.DecodeNextPacket();
            if (packet != null) pcm48.AddRange(packet);
        }
        // 48 kHz → 16 kHz: average each group of 3 (a simple low-pass, enough for speech)
        var outp = new float[pcm48.Count / 3];
        for (int i = 0; i < outp.Length; i++)
            outp[i] = (pcm48[3 * i] + pcm48[3 * i + 1] + pcm48[3 * i + 2]) / (3f * 32768f);
        return outp;
    }

    /// "Excuse me Computah, …" in speech means "interrupt": true, with the rest of what was said. Whisper writes the
    /// name many ways (Computah, Computa, Computer, Compute, Komputa…) and may drop or add punctuation, or mishear
    /// "excuse" ("execuse", "scuse").
    static readonly System.Text.RegularExpressions.Regex InterruptPhrase = new(
        @"\b(?:e?x?e?cuse|scuse|excus)\s*me\W{0,3}\s*(?:c|k)omput\w*\W*",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static bool IsInterrupt(string transcript, out string rest)
    {
        var m = InterruptPhrase.Match(transcript);
        if (!m.Success) { rest = transcript.Trim(); return false; }
        rest = (transcript[..m.Index] + " " + transcript[(m.Index + m.Length)..]).Trim().Trim(',', '.', ' ');
        return true;
    }

    /// The transcript of a voice note ("" if nothing was said). Downloads the Whisper model the first time.
    public static async Task<string> TranscribeAsync(byte[] ogg, CancellationToken ct, Action<string>? heardLanguage = null)
    {
        var s = Settings.Load();
        var model = Voice.ModelFor(s);
        await Voice.EnsureModelAsync(model, null, ct);
        var samples = await Task.Run(() => Decode(ogg), ct);
        return await Voice.TranscribeAsync(model, samples, "Excuse me Computah.", s.VoiceLanguage, ct, heardLanguage); // helps it spell the name
    }
}
