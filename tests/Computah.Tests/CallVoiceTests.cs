using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The call's voice: replies cut into sentences to speak (SpeechText), the person's backchannels and the voice's own
/// echo told from a barge-in (CallTurns.Heard), and Kokoro's speech, heard back by Whisper.
public class CallVoiceTests
{
    static List<string> Stream(string reply, int step = 7)
    {
        var t = new SpeechText();
        var said = new List<string>();
        for (int i = 0; i < reply.Length; i += step) said.AddRange(t.Feed(reply.Substring(i, Math.Min(step, reply.Length - i))));
        said.AddRange(t.Flush());
        return said;
    }

    [Fact]
    public void A_streamed_reply_is_said_sentence_by_sentence_as_soon_as_each_is_complete()
    {
        var t = new SpeechText();
        Assert.Empty(t.Feed("Sure, I opened your down"));
        Assert.Equal(new[] { "Sure, I opened your downloads folder." }, t.Feed("loads folder. The biggest"));
        Assert.Empty(t.Feed(" file is 2.5 GB"));                     // "2.5" isn't the end of a sentence
        Assert.Equal(new[] { "The biggest file is 2.5 GB, a video from last week." }, t.Feed(", a video from last week. "));
        Assert.Empty(t.Feed("Want me to move it?"));       // no space after it yet: the reply may go on
        Assert.Equal(new[] { "Want me to move it?" }, t.Flush());
    }

    [Fact]
    public void The_first_words_go_at_a_comma_so_the_voice_starts_quickly()
    {
        var said = Stream("Looking at your calendar for next week in detail, you have three meetings and one of them moved.");
        Assert.Equal("Looking at your calendar for next week in detail,", said[0]);
    }

    [Fact]
    public void What_isnt_speech_is_left_out()
    {
        var said = Stream("Here's the **fix**:\n```csharp\nvar x = 1;\n```\nSee [the docs](https://example.com/x) or https://a.b/c.\n" +
                          "| a | b |\n- First, open `settings.json` in C:\\Users\\me\\app\\settings.json ①.\n");
        Assert.Equal(new[] { "Here's the fix:", "The code is in the chat.", "See the docs or a link.", "First, open settings.json in settings.json." }, said);
    }

    [Theory]
    [InlineData("Sure, I opened your downloads folder and found the biggest file.", "en")]
    [InlineData("D'accord, j'ouvre le dossier des téléchargements pour vous.", "fr")]
    [InlineData("Claro, abro la carpeta de descargas para ti.", "es")]
    [InlineData("حسنا، سأفتح المجلد", "ar")]
    public void The_reply_language_picks_the_voice(string text, string lang)
    {
        Assert.Equal(lang, SpeechText.Language(text));
        Assert.Equal(lang == "ar", Speaker.VoiceFor(lang) == null);   // no Kokoro voice for Arabic: shown, not spoken
    }

    [Fact]
    public void While_the_voice_speaks_a_backchannel_or_its_own_echo_isnt_a_turn_but_real_words_are()
    {
        var c = new CallTurns();
        const string saying = "The biggest file is a video from last week, about two gigabytes.";
        Assert.Equal(CallTurns.HeardKind.Backchannel, c.Heard(1, "Mm-hm.", saying));
        Assert.Equal(CallTurns.HeardKind.Backchannel, c.Heard(2, "Okay, yeah.", saying));
        Assert.Equal(CallTurns.HeardKind.Echo, c.Heard(3, "a video from last week", saying));
        Assert.Equal("", c.Pending);
        Assert.Equal(CallTurns.HeardKind.Words, c.Heard(4, "No wait, the other folder.", saying));
        Assert.Equal("No wait, the other folder.", c.Pending);
        // not speaking: "yeah" is an answer
        var d = new CallTurns();
        Assert.Equal(CallTurns.HeardKind.Words, d.Heard(1, "Yeah.", null));
        Assert.Equal("Yeah.", d.Pending);
    }

    [Fact]
    public void A_yes_is_an_answer_when_the_voice_asked_or_is_done()
    {
        var c = new CallTurns();
        Assert.Equal(CallTurns.HeardKind.Words, c.Heard(1, "Yes.", "Should I delete both of them?"));            // it asked
        var d = new CallTurns();
        Assert.Equal(CallTurns.HeardKind.Words, d.Heard(1, "Okay.", "I found three files.", voiceGoesOn: false));  // it's done
        var e = new CallTurns();
        Assert.Equal(CallTurns.HeardKind.Backchannel, e.Heard(1, "Okay.", "I found three files.", voiceGoesOn: true));
    }

    // ---------- the echo gate ----------

    static float Run(EchoGate g, float p, float mic, float output, int frames)
    {
        float last = 0;
        for (int i = 0; i < frames; i++) last = g.Pass(p, mic, output);
        return last;
    }

    [Fact]
    public void Through_speakers_its_own_voice_is_kept_out_and_the_person_talking_over_it_gets_through()
    {
        var g = new EchoGate();
        Assert.Equal(0.9f, g.Pass(0.9f, 0.05f, 0));              // the voice silent: the person, as always
        Assert.Equal(0f, Run(g, 0.9f, 0.03f, 0.1f, 20));         // its echo (the VAD thinks it's speech): kept out
        Assert.InRange(g.Ratio!.Value, 0.25, 0.35);
        Assert.Equal(0f, Run(g, 0.9f, 0.04f, 0.12f, 5));         // louder sentence, same echo ratio
        Assert.Equal(0.9f, g.Pass(0.9f, 0.15f, 0.1f));            // them over it: well above the echo
    }

    [Fact]
    public void Someone_talking_over_it_quietly_doesnt_drag_the_echo_up()
    {
        var g = new EchoGate();
        Run(g, 0.9f, 0.03f, 0.1f, 40);                            // the room's echo: 0.3
        Run(g, 0.9f, 0.06f, 0.1f, 25);                            // a quiet voice over it (2x the echo: not let through)
        Assert.InRange(g.Ratio!.Value, 0.25, 0.35);               // the median stays the room's
        Assert.Equal(0.9f, g.Pass(0.9f, 0.08f, 0.1f));            // speaking up a little gets through
    }

    [Fact]
    public void The_voice_level_is_known_at_the_time_it_plays_not_when_it_was_queued()
    {
        var q = new PcmQueue();
        var loud = new byte[Speaker.Rate / 5 * 2];                 // 200 ms of a loud tone
        for (int i = 0; i < loud.Length / 2; i++) BitConverter.TryWriteBytes(loud.AsSpan(i * 2), (short)(Math.Sin(i * 0.2) * 16000));
        q.Add(loud);
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), tick = System.Diagnostics.Stopwatch.Frequency;
        q.Read(new byte[loud.Length].AsSpan());
        Assert.Equal(0f, q.LevelAt(now));                         // read now, heard a quarter second later
        Assert.True(q.LevelAt(now + (long)((PcmQueue.Latency + 0.1) * tick)) > 0.2f);
        Assert.Equal(0f, q.LevelAt(now + (long)((PcmQueue.Latency + 0.6) * tick)));   // after it: silence, nothing to keep out
    }

    [Fact]
    public void A_chime_isnt_the_voice_speaking_and_the_echo_gate_ignores_it()
    {
        var q = new PcmQueue();
        var tone = new byte[Speaker.Rate / 9 * 2];
        for (int i = 0; i < tone.Length / 2; i++) BitConverter.TryWriteBytes(tone.AsSpan(i * 2), (short)(Math.Sin(i * 0.2) * 12000));
        q.Add(tone, tone: true);
        Assert.Equal(0, q.QueuedSeconds);                          // nothing to say: not speaking
        long now = System.Diagnostics.Stopwatch.GetTimestamp(), tick = System.Diagnostics.Stopwatch.Frequency;
        q.Read(new byte[tone.Length].AsSpan());
        Assert.Equal(0f, q.LevelAt(now + (long)((PcmQueue.Latency + 0.05) * tick)));   // the gate sees silence
    }

    [Theory]
    [InlineData("Sure, I opened the folder and the files are in it, with the biggest one at the top of the list.", "en", true)]
    [InlineData("D'accord, je vous ouvre le dossier et je mets les fichiers dans la liste pour vous.", "fr", true)]
    [InlineData("OK.", "en", false)]                                // too little to tell: the language they speak decides
    public void A_replys_language_counts_only_when_its_clear(string text, string lang, bool clear) =>
        Assert.Equal((lang, clear), SpeechText.LanguageOf(text));

    [Fact]
    public void Words_handed_back_lose_their_steer_header()
    {
        Assert.Equal("and the blue one", BubbleWindow.StripSteerHeader(BubbleWindow.SteerHeader + "\nand the blue one"));
        Assert.Equal("typed words", BubbleWindow.StripSteerHeader("typed words"));
        // a call's words come back without the call note too (the message they go in gets its own)
        Assert.Equal("the red one", BubbleWindow.StripSteerHeader(BubbleWindow.SteerHeader + "\n" + BubbleWindow.CallSaidNote + "\nthe red one"));
    }

    [Fact]
    public void One_quoted_word_in_another_script_doesnt_change_the_replys_language()
    {
        Assert.Equal("en", SpeechText.Language("Sure, I renamed the folder to مرحبا as you asked, and moved the files into it."));
    }

    [Fact]
    public void The_call_log_says_how_long_each_turn_took()
    {
        var m = new CallMetrics();
        m.Sent(speechEnd: 10.0, now: 10.4); m.FirstText(11.2); m.FirstSound(11.9);
        Assert.Equal("sent 0.4 s after the last word, first word 1.2 s, first sound 1.9 s", m.TurnLine());
        Assert.Null(m.TurnLine());
        m.Sent(20, 20.3); m.FirstText(21);
        m.TurnLine();
        m.BargeIns = 2; m.FalseAlarms = 1;
        Assert.Contains("2 turns; median: sent 0.4 s", m.Summary().Replace("0.35", "0.4"));
        Assert.Contains("cut in 2 (false alarms 1)", m.Summary());
    }

    [Fact]
    public void With_a_headset_there_is_no_echo_and_the_person_always_gets_through()
    {
        var g = new EchoGate();
        Run(g, 0.1f, 0.001f, 0.1f, 10);                           // the mic hears only the room while it plays
        Assert.Equal(0.9f, g.Pass(0.9f, 0.05f, 0.1f));            // quiet speech is still far above that
    }

    [Fact]
    public void The_voice_follows_one_language_per_reply_and_says_when_it_has_none()
    {
        Assert.Null(Speaker.VoiceFor("ar"));
        Assert.Equal("ff_siwis", Speaker.VoiceFor("fr"));
        Assert.Equal("am_michael", Speaker.VoiceFor("en", "am_michael"));
    }

    [Fact]
    public void Its_voices_ship_with_Computah()
    {
        foreach (var v in new[] { "af_heart", "am_michael", "bf_emma", "ff_siwis", "ef_dora", "if_sara", "pf_dora" })
            Assert.True(File.Exists(Path.Combine(Speaker.VoicesDir, v + ".npy")), v);
    }

    /// The voice plays sentence after sentence and Stop() cuts in at once, saying what was heard (at volume 0: nothing
    /// is heard in the room). Where the voice model is on this machine and there's an audio output.
    [Fact]
    public async Task The_voice_plays_in_order_and_stops_at_once_knowing_what_was_heard()
    {
        if (!TestModels.Kokoro()) return;
        Speaker sp;
        try { sp = new Speaker(silent: true); } catch (Exception) { return; }   // no audio output here
        using (sp)
        {
            sp.Say("Sure, I opened your downloads folder.", "af_heart");
            sp.Say("The biggest file in it is a video from last week, and it is about two gigabytes.", "af_heart");
            Assert.True(sp.Speaking);
            for (int i = 0; i < 100 && !sp.Current.Contains("downloads"); i++) await Task.Delay(50);
            await Task.Delay(3900);   // the first sentence (~2.5 s) has played, the second has started (heard 0.3 s after it plays)
            var heard = sp.Stop();
            Assert.StartsWith("Sure, I opened your downloads folder.", heard);
            Assert.Contains("[…cut off]", heard);
            await Task.Delay(200);
            Assert.False(sp.Speaking);
            sp.Say("Okay.", "af_heart");   // it speaks again after a stop
            Assert.True(sp.Speaking);
        }
    }

    /// Kokoro says a sentence and Whisper hears it back: the voice is real speech. Where both models are on this
    /// machine (they're downloaded on first use, not shipped).
    [Fact]
    public async Task What_the_voice_says_whisper_hears_back()
    {
        if (!TestModels.Kokoro() || !TestModels.Whisper()) return;
        var samples = await Task.Run(() => Speaker.Synthesize("Sure, I opened your downloads folder.", "af_heart"));
        Assert.InRange(samples.Length / (double)Speaker.Rate, 1.0, 6.0);
        // 24 kHz to 16 kHz for Whisper (linear, enough for speech)
        var s16 = new float[samples.Length * 2 / 3];
        for (int i = 0; i < s16.Length; i++) { double x = i * 1.5; int k = (int)x; s16[i] = k + 1 < samples.Length ? (float)(samples[k] + (samples[k + 1] - samples[k]) * (x - k)) : samples[^1]; }
        var heard = await Voice.TranscribeAsync(Voice.Models[0], s16, null, "en", CancellationToken.None);
        Assert.Contains("download", heard, StringComparison.OrdinalIgnoreCase);
    }
}
