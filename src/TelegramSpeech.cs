using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;

namespace Assist;

/// Spoken replies on Telegram: the reply said by the call's voice (Speaker: Kokoro, on this computer) and encoded as
/// a Telegram voice note (OGG/Opus, pure .NET through Concentus: no ffmpeg). A voice note in, a voice note out: like
/// the call in Computah, walkie-talkie style (Telegram bots can't take calls).
public static class TelegramSpeech
{
    /// The reply as a voice note (null when there's nothing to say, or no voice for its language); its length in
    /// seconds. Any thread (Kokoro runs here, ~0.25x real time).
    public static (byte[] Ogg, int Seconds)? Speak(string reply, string? spokenLanguage, string englishVoice)
    {
        var said = new SpeechText();
        var sentences = said.Feed(reply);
        sentences.AddRange(said.Flush());
        if (sentences.Count == 0) return null;
        var (written, clear) = SpeechText.LanguageOf(reply);
        var lang = clear ? written : spokenLanguage ?? written;
        if (Speaker.VoiceFor(lang, englishVoice) is not { } voice) return null;
        var pcm = new List<float>();
        var pause = new float[Speaker.Rate / 5];   // 200 ms between sentences
        foreach (var s in sentences)
        {
            pcm.AddRange(Speaker.Synthesize(s, voice));
            pcm.AddRange(pause);
        }
        if (pcm.Count == 0) return null;
        return (Encode(pcm.ToArray(), Speaker.Rate), (int)Math.Ceiling(pcm.Count / (double)Speaker.Rate));
    }

    /// Mono samples (-1..1) at this rate, as an OGG/Opus voice note (Opus at 48 kHz, voice tuned, ~32 kbit/s).
    public static byte[] Encode(float[] samples, int rate)
    {
        var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 32000;
        using var ms = new MemoryStream();
        var ogg = new OpusOggWriteStream(encoder, ms, null, rate);
        var pcm = new short[samples.Length];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(samples[i] * 32767f, -32768, 32767);
        ogg.WriteSamples(pcm, 0, pcm.Length);
        ogg.Finish();
        return ms.ToArray();
    }
}
