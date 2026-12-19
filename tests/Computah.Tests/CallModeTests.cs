using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The speech models the user's Computah downloaded (they aren't shipped), copied once into the test run's data
/// folder: tests that use them run where they are. One copy at a time (tests run in parallel).
static class TestModels
{
    static readonly object gate = new();
    static string Real(string file) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "models", file);

    static bool Copy(string file, Func<bool> ready, string to)
    {
        lock (gate)
        {
            if (ready()) return true;
            if (!File.Exists(Real(file))) return false;
            Directory.CreateDirectory(Voice.ModelsDir);
            File.Copy(Real(file), to + ".copy", overwrite: true);
            File.Move(to + ".copy", to, overwrite: true);
            return ready();
        }
    }

    public static bool Whisper() => Copy(Voice.Models[0].File, () => Voice.IsReady(Voice.Models[0]), Voice.PathOf(Voice.Models[0]));
    public static bool Kokoro() => Copy(Speaker.ModelFile, () => Speaker.ModelReady, Speaker.ModelPath);
}

/// Call mode: pauses from the VAD (Segmenter), turns from pauses and words (CallTurns), the agent's wait-for-more,
/// and the real pipeline (Silero VAD, then Whisper) on a recording.
public class CallModeTests
{
    // ---------- pauses ----------

    static List<(int frame, Segmenter.Event ev)> Run(Segmenter s, IEnumerable<float> probs)
    {
        var events = new List<(int, Segmenter.Event)>();
        int i = 0;
        foreach (var p in probs) { var e = s.Feed(p); if (e != Segmenter.Event.None) events.Add((i, e)); i++; }
        return events;
    }

    static IEnumerable<float> Frames(float p, int n) => Enumerable.Repeat(p, n);

    [Fact]
    public void Speech_starts_after_a_few_frames_and_a_dip_between_words_isnt_a_pause()
    {
        var s = new Segmenter();
        var probs = Frames(0.1f, 5).Concat(Frames(0.9f, 1)).Concat(Frames(0.1f, 3))   // a click: one frame
                    .Concat(Frames(0.9f, 20)).Concat(Frames(0.2f, 4)).Concat(Frames(0.9f, 20))   // a 128 ms dip between words
                    .Concat(Frames(0.1f, 15));
        var ev = Run(s, probs);
        Assert.Equal(2, ev.Count);
        Assert.Equal(Segmenter.Event.SpeechStarted, ev[0].ev);
        Assert.Equal(11, ev[0].frame);                    // 3 frames in
        Assert.Equal(Segmenter.Event.SpeechEnded, ev[1].ev);
        Assert.Equal(9 + 20 + 4 + 20 + 9, ev[1].frame);   // 10 quiet frames = 320 ms
    }

    [Fact]
    public void A_long_stretch_is_cut_so_transcription_stays_quick()
    {
        var s = new Segmenter { MaxSpeechMs = 3200 };
        var ev = Run(s, Frames(0.9f, 300));
        Assert.Contains(ev, e => e.ev == Segmenter.Event.SpeechEnded);
        Assert.True(ev.Count(e => e.ev == Segmenter.Event.SpeechStarted) >= 2);   // and goes on
    }

    // ---------- turns ----------

    [Theory]
    [InlineData("Open my downloads folder.", 0.55)]
    [InlineData("What time is it?", 0.55)]
    [InlineData("I want you to", 1.9)]
    [InlineData("Open the file and", 1.9)]
    [InlineData("So the thing is, um", 1.9)]
    [InlineData("Ouvre le dossier et", 1.9)]
    [InlineData("I was thinking...", 1.9)]
    [InlineData("check the logs", 0.9)]
    [InlineData("Excuse me Computah, stop that.", 0.55)]
    [InlineData("Open the file and.", 1.9)]
    [InlineData("can you", 1.9)]
    public void The_pause_that_ends_a_turn_depends_on_the_words(string words, double wait) =>
        Assert.Equal(wait, new CallTurns().WaitFor(words));

    [Fact]
    public void A_finished_sentence_goes_soon_after_the_pause()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1.0);
        Assert.Null(c.Tick(1.2, busy: false));            // its words aren't in yet
        c.Heard(1.3, "Open my downloads folder.");
        Assert.Null(c.Tick(1.4, busy: false));
        Assert.Equal(new CallSend("Open my downloads folder."), c.Tick(1.6, busy: false));
        Assert.Null(c.Tick(5, busy: false));              // once
    }

    [Fact]
    public void Unfinished_words_wait_longer_and_going_on_joins_them()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1.0); c.Heard(1.3, "Open the file and");
        Assert.Null(c.Tick(2.0, busy: false));            // 1 s after "and": not yet
        c.SpeechStarted(2.2); c.SpeechEnded(3.5); c.Heard(3.8, "show me the biggest one.");
        Assert.Null(c.Tick(3.9, busy: false));
        Assert.Equal(new CallSend("Open the file and show me the biggest one."), c.Tick(4.1, busy: false));
    }

    [Fact]
    public void Speaking_again_holds_the_turn_even_after_a_finished_sentence()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1.0); c.Heard(1.2, "Open my downloads.");
        c.SpeechStarted(1.4);                              // before the 0.55 s were up
        Assert.Null(c.Tick(2.0, busy: false));
        Assert.Null(c.Tick(9.0, busy: false));             // still talking
        c.SpeechEnded(9.5); c.Heard(9.7, "Actually, my documents.");
        Assert.Equal(new CallSend("Open my downloads. Actually, my documents."), c.Tick(10.1, busy: false));
    }

    [Fact]
    public void While_the_agent_works_words_go_in_at_its_next_step_and_excuse_me_interrupts()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1.0); c.Heard(1.1, "Use the blue one instead.");
        Assert.Equal(new CallStepIn("Use the blue one instead."), c.Tick(1.7, busy: true));
        c.SpeechStarted(2); c.SpeechEnded(3.0); c.Heard(3.1, "Excuse me Computah, stop that.");
        Assert.Equal(new CallInterrupt("stop that"), c.Tick(3.7, busy: true));
    }

    [Fact]
    public void Noise_that_isnt_words_sends_nothing()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(0.4); c.Heard(0.6, "");   // a cough: the VAD fired, Whisper heard no words
        Assert.Null(c.Tick(5, busy: false));
    }

    [Fact]
    public void Wait_for_more_sends_how_they_went_on()
    {
        var c = new CallTurns();
        c.AgentWaitsForMore(10);
        Assert.True(c.WaitingForMore);
        c.SpeechStarted(11); c.SpeechEnded(12.5); c.Heard(12.8, "in the second folder.");
        Assert.Equal(new CallContinue("in the second folder."), c.Tick(13.1, busy: false));
        Assert.False(c.WaitingForMore);
    }

    [Fact]
    public void Wait_for_more_with_silence_or_only_noise_tells_the_agent_to_go_on()
    {
        var c = new CallTurns();
        c.AgentWaitsForMore(10);
        Assert.Null(c.Tick(12.9, busy: false));
        Assert.Equal(new CallContinue(null), c.Tick(13.0, busy: false));

        var n = new CallTurns();
        n.AgentWaitsForMore(10);
        n.SpeechStarted(11); n.SpeechEnded(11.3); n.Heard(11.5, "");   // a sound, not speech
        Assert.Equal(new CallContinue(null), n.Tick(13.0, busy: false));
    }

    [Fact]
    public void Wait_for_more_doesnt_cut_someone_who_is_still_talking_at_the_deadline()
    {
        var c = new CallTurns();
        c.AgentWaitsForMore(10);
        c.SpeechStarted(12.5);
        Assert.Null(c.Tick(13.5, busy: false));            // past the deadline, but they're talking
        c.SpeechEnded(15); c.Heard(15.2, "and rename it to final.");
        Assert.Null(c.Tick(15.5, busy: false));            // "final." waits its own pause
        Assert.Equal(new CallContinue("and rename it to final."), c.Tick(15.6, busy: false));
    }

    [Fact]
    public void A_wait_for_more_armed_at_the_turns_end_survives_ticks_while_busy_and_ends_with_a_new_turn()
    {
        // the real order (round 2's bug): the tag streams in while the turn is busy; the call starts the wait when
        // the turn ends; busy ticks before then don't cancel it; only a turn that starts after it does
        var c = new CallTurns();
        Assert.Null(c.Tick(10.0, busy: true));            // the turn with <wait-for-more/> still streaming
        c.AgentWaitsForMore(10.2);                         // its end
        Assert.True(c.WaitingForMore);
        Assert.Null(c.Tick(10.3, busy: true));            // turnDonePending for a moment: still waiting
        Assert.True(c.WaitingForMore);
        Assert.Null(c.Tick(13.1, busy: true));            // a busy agent: "nothing more" waits until it's free
        Assert.Equal(new CallContinue(null), c.Tick(13.3, busy: false));

        var t = new CallTurns();
        t.AgentWaitsForMore(1);
        t.AgentTookTurn();                                 // a step-in delivered, a typed message: a new turn
        Assert.False(t.WaitingForMore);
        Assert.Null(t.Tick(9, busy: false));               // never a stray "nothing more"
        t.SpeechStarted(10); t.SpeechEnded(11); t.Heard(11.2, "and the blue one.");
        Assert.Equal(new CallStepIn("and the blue one."), t.Tick(11.8, busy: true));
    }

    // ---------- Smart Turn's score decides ----------

    [Fact]
    public void A_score_decides_the_pause_not_the_words()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1.0, scored: true); c.Heard(1.2, "Open the file and");   // words that look open
        Assert.Null(c.Tick(1.3, busy: false));            // its score isn't in yet
        c.Scored(1.1, 0.93f);                               // the voice says it's done
        Assert.Equal(new CallSend("Open the file and"), c.Tick(1.3, busy: false));

        var d = new CallTurns();
        d.SpeechStarted(0); d.SpeechEnded(1.0, scored: true); d.Heard(1.2, "Open my downloads folder.");   // words that look done
        d.Scored(1.1, 0.08f);                               // the voice stayed up: not done
        Assert.Null(d.Tick(2.0, busy: false));
        Assert.Null(d.Tick(3.3, busy: false));
        Assert.Equal(new CallSend("Open my downloads folder."), d.Tick(3.5, busy: false));   // a long silence still ends it
    }

    [Fact]
    public void A_noise_stretch_in_the_middle_doesnt_restart_the_turn()
    {
        var c = new CallTurns();
        c.SpeechStarted(1); c.SpeechEnded(2, scored: true);       // words, still being transcribed
        c.SpeechStarted(2.3); c.SpeechEnded(2.6, scored: true);   // a cough
        c.SpeechStarted(3);                                        // and they go on
        c.Heard(3.1, "");                                          // the cough's (or anything's) empty transcript
        Assert.Equal(1, c.TurnStart);                              // the turn still began at 1: Smart Turn hears it whole
        c.Scored(2.0, 0.9f);                                       // an old pause's score, late
        Assert.Null(c.Score);
    }

    [Fact]
    public void Speaking_again_drops_the_old_score_and_the_turn_starts_at_its_first_stretch()
    {
        var c = new CallTurns();
        c.SpeechStarted(2); c.SpeechEnded(3, scored: true); c.Scored(3, 0.9f); c.Heard(3.2, "Book a flight.");
        Assert.Equal(2, c.TurnStart);
        c.SpeechStarted(3.4);                               // they go on: the score was for less than the turn
        Assert.Null(c.Score);
        Assert.Equal(2, c.TurnStart);
        c.SpeechEnded(5, scored: true); c.Heard(5.2, "To Paris on Tuesday.");
        Assert.Null(c.Tick(6, busy: false));               // waiting for this pause's score
        c.Scored(5.1, 0.95f);
        Assert.Equal(new CallSend("Book a flight. To Paris on Tuesday."), c.Tick(6, busy: false));
        Assert.Null(c.TurnStart);                           // the next turn starts afresh
    }

    [Fact]
    public void The_built_in_agent_takes_words_only_while_its_tools_run()
    {
        using var b = new BuiltinSession(new Settings(), Agents.All().First(a => a.BuiltIn), null, new List<string>());
        Assert.False(b.Steer("too early"));                // no tool running: it waits for the turn's end
        var f = typeof(BuiltinSession).GetField("runningTools", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        f.SetValue(b, true);
        Assert.True(b.Steer("the blue one"));
        Assert.False(b.Cancel());                          // nothing streaming: nothing to cancel
        Assert.Equal(new[] { "the blue one" }, b.TakePending());   // replaced before its tools ended: the words come back
        Assert.Empty(b.TakePending());
    }

    [Fact]
    public void Hanging_up_keeps_what_wasnt_sent()
    {
        var c = new CallTurns();
        c.SpeechStarted(0); c.SpeechEnded(1); c.Heard(1.1, "and also");
        Assert.Equal("and also", c.Drain());
        Assert.Equal("", c.Pending);
    }

    [Fact]
    public void The_agent_learns_what_a_call_is_and_wait_for_more_is_a_tag()
    {
        var p = Prompts.Build(new Settings(), "");
        Assert.Contains("ON A CALL:", p);
        Assert.Contains("<wait-for-more/>", p);
        var f = new HintFilter();
        var found = new List<HintTag>();
        Assert.Equal("", f.Feed("<wait-for-more/>", found).Trim());
        Assert.Equal("wait-for-more", Assert.Single(found).Name);
    }

    // ---------- the real pipeline, on a recording ----------

    static string Fixture(string name)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "tests", "Computah.Tests", "fixtures"))) d = d.Parent;
        return Path.Combine(d!.FullName, "tests", "Computah.Tests", "fixtures", name);
    }

    static float[] ReadWav16k(string path)
    {
        var b = File.ReadAllBytes(path);
        int at = 12;
        while (at + 8 < b.Length && System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        int len = BitConverter.ToInt32(b, at + 4);
        var s = new float[len / 2];
        for (int i = 0; i < s.Length; i++) s[i] = BitConverter.ToInt16(b, at + 8 + i * 2) / 32768f;
        return s;
    }

    /// The recording: a pause, "Open my downloads folder.", 1.5 s, "And then show me the biggest file in it, and" (the
    /// voice pauses ~0.4 s at the comma), a pause. The VAD finds three stretches (a pause is not a turn); transcribed
    /// (where the speech model is on this machine) and played through CallTurns on the recording's own clock, the first
    /// sentence is a turn of its own, and the rest isn't sent: it ends on "and".
    [Fact]
    public async Task On_a_recording_pauses_are_found_and_turns_follow_the_words()
    {
        Assert.True(Vad.Available, Vad.ModelPath);
        var audio = ReadWav16k(Fixture("call-two-parts.wav"));
        using var vad = new Vad();
        var seg = new Segmenter();
        var stretches = new List<(double start, double end, float[] samples)>();
        List<float>? cur = null; double start = 0;
        for (int f = 0; f + Vad.Frame <= audio.Length; f += Vad.Frame)
        {
            var frame = audio.AsSpan(f, Vad.Frame);
            var ev = seg.Feed(vad.Prob(frame));
            cur?.AddRange(frame.ToArray());
            if (ev == Segmenter.Event.SpeechStarted) { cur = new List<float>(frame.ToArray()); start = f / 16000.0; }
            if (ev == Segmenter.Event.SpeechEnded && cur != null) { stretches.Add((start, f / 16000.0, cur.ToArray())); cur = null; }
        }
        Assert.Equal(3, stretches.Count);
        Assert.InRange(stretches[0].start, 0.4, 0.9);              // after the 600 ms of silence
        Assert.InRange(stretches[1].start - stretches[0].end, 0.9, 2.5);   // the 1.5 s break and the voice trailing off
        Assert.InRange(stretches[2].start - stretches[1].end, 0.0, 0.6);   // the comma

        // transcribed with the speech model, if it's on this machine (it isn't shipped: downloaded on first use)
        if (!TestModels.Whisper()) return;
        var model = Voice.Models[0];
        var texts = new List<string>();
        foreach (var st in stretches) texts.Add(await Voice.TranscribeAsync(model, st.samples, texts.Count > 0 ? string.Join(" ", texts) : null, "en", CancellationToken.None));
        Assert.Contains("download", texts[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("biggest", texts[1], StringComparison.OrdinalIgnoreCase);
        // the call, on the recording's clock: each stretch's words arrive 0.3 s after it ends (about Whisper's time)
        var c = new CallTurns();
        var sent = new List<(double t, CallAct act)>();
        double end = stretches[^1].end + 3;
        int next = 0;
        for (double t = 0; t < end; t += 0.1)
        {
            for (int i = 0; i < stretches.Count; i++)
            {
                if (Math.Abs(stretches[i].start - t) < 0.05) c.SpeechStarted(t);
                if (Math.Abs(stretches[i].end - t) < 0.05)
                {
                    // the pause is scored by Smart Turn on the turn so far (from its first stretch), as the call does
                    double from = (c.TurnStart ?? stretches[i].start) - 0.3;
                    c.SpeechEnded(t, scored: true);
                    c.Scored(t, SmartTurn.Complete(audio.AsSpan((int)(Math.Max(0, from) * 16000), (int)((t - Math.Max(0, from)) * 16000))));
                }
            }
            if (next < stretches.Count && t >= stretches[next].end + 0.3) { c.Heard(t, texts[next]); next++; }
            if (c.Tick(t, busy: false) is { } act) sent.Add((t, act));
        }
        Assert.Equal(2, sent.Count);
        Assert.Contains("download", ((CallSend)sent[0].act).Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(sent[0].t < stretches[1].start, "the first sentence goes before the next one starts");
        Assert.True(sent[0].t - stretches[0].end < 0.9, $"the first sentence went {sent[0].t - stretches[0].end:0.0} s after its pause");
        // "…in it, and": Smart Turn heard it unfinished, at the comma and after "and": it waited the long pause and
        // sent it whole
        Assert.Contains("biggest", ((CallSend)sent[1].act).Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(sent[1].t >= stretches[^1].end + c.ScoredOpen, $"sent {sent[1].t - stretches[^1].end:0.0} s after the last word");
    }
}
