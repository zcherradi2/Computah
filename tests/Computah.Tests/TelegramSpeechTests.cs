using Assist;
using Xunit;

namespace Computah.Tests;

/// Spoken replies on Telegram: a reply becomes an OGG/Opus voice note, and that note is real speech (decoded as
/// Telegram's own voice notes are, Whisper hears the words).
public class TelegramSpeechTests
{
    [Fact]
    public void Samples_become_an_ogg_opus_voice_note()
    {
        var tone = new float[24000];
        for (int i = 0; i < tone.Length; i++) tone[i] = (float)Math.Sin(i * 2 * Math.PI * 440 / 24000) * 0.3f;
        var ogg = TelegramSpeech.Encode(tone, 24000);
        Assert.Equal("OggS", System.Text.Encoding.ASCII.GetString(ogg, 0, 4));
        Assert.Contains("OpusHead", System.Text.Encoding.ASCII.GetString(ogg, 0, Math.Min(ogg.Length, 200)));
        var back = TelegramVoice.Decode(ogg);                       // the decoder Computah uses for voice notes it gets
        Assert.InRange(back.Length / 16000.0, 0.9, 1.2);            // one second, at 16 kHz
        Assert.InRange(ogg.Length, 1000, 12000);                    // ~32 kbit/s
    }

    [Fact]
    public void A_reply_said_as_a_voice_note_is_heard_back()
    {
        if (!TestModels.Kokoro() || !TestModels.Whisper()) return;
        var note = TelegramSpeech.Speak("Sure, I opened your downloads folder. The biggest file is a video.", null, "af_heart");
        Assert.NotNull(note);
        Assert.InRange(note!.Value.Seconds, 2, 10);
        var heard = Voice.TranscribeAsync(Voice.Models[0], TelegramVoice.Decode(note.Value.Ogg), null, "en", CancellationToken.None).Result;
        Assert.Contains("download", heard, StringComparison.OrdinalIgnoreCase);
        Assert.Null(TelegramSpeech.Speak("```\ncode only\n```", null, "af_heart") is { } x && x.Seconds > 3 ? x : null);
    }
}
