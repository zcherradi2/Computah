using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Assist;

/// Speech and pauses from the voice-activity chances of 32 ms frames (Vad), with hysteresis: speech starts after a
/// few frames over the start threshold, and ends after a pause of PauseMs under the end threshold (so the dip between
/// two words isn't a pause). Pure: the caller keeps the audio (CallMic) and the clock.
public sealed class Segmenter
{
    public enum Event { None, SpeechStarted, SpeechEnded }

    public float StartThreshold { get; init; } = 0.5f;
    public float EndThreshold { get; init; } = 0.35f;
    /// Frames in a row over StartThreshold before it counts as speech (3 ≈ 96 ms: a click or a cough's start isn't).
    public int StartFrames { get; init; } = 3;
    /// How long a pause ends a stretch of speech. Short: each stretch is transcribed while the person may go on, and
    /// CallTurns decides from the words whether the turn is over.
    public int PauseMs { get; init; } = 320;
    /// A stretch is cut here even without a pause (transcription stays quick; the words are joined again).
    public int MaxSpeechMs { get; set; } = 14_000;
    public const int FrameMs = 32;

    public bool Speaking { get; private set; }
    int over, under, speechFrames;

    public Event Feed(float p)
    {
        if (!Speaking)
        {
            over = p >= StartThreshold ? over + 1 : 0;
            if (over < StartFrames) return Event.None;
            Speaking = true; under = 0; speechFrames = over; over = 0;
            return Event.SpeechStarted;
        }
        speechFrames++;
        under = p < EndThreshold ? under + 1 : 0;
        if (under * FrameMs >= PauseMs || speechFrames * FrameMs >= MaxSpeechMs)
        {
            Speaking = false; under = 0; speechFrames = 0;
            return Event.SpeechEnded;
        }
        return Event.None;
    }
}

/// What a call decides to do with the person's words (the bubble carries it out).
public abstract record CallAct;
/// A turn for the agent: it's free.
public sealed record CallSend(string Text) : CallAct;
/// The agent is busy: the words go in at its next step (it adjusts to them).
public sealed record CallStepIn(string Text) : CallAct;
/// "Excuse me Computah, …": stop what it's doing and take this.
public sealed record CallInterrupt(string Text) : CallAct;
/// The agent asked to wait for more: what the person added (Text), or null when they said nothing more.
public sealed record CallContinue(string? Text) : CallAct;

/// Turn-taking on a call. The words come in stretch by stretch (each pause, its transcript), and at each pause the
/// audio of the turn so far is scored by Smart Turn (the chance it's complete, from the voice itself). A turn goes to
/// the agent once the person has stopped long enough for it: soon after a turn the model hears as complete, much
/// later after one it hears as unfinished. Without a score (the model missing) the words decide, roughly: a little
/// after a finished sentence, longer after words that leave it open ("and", a comma, "um"). The agent can still judge
/// it unfinished and answer
/// &lt;wait-for-more/&gt;: then the call listens WaitMs more; new words go to it as the rest of the turn, and if none
/// come (silence, or sounds that aren't speech) it's told to go on with what it has. Pure: time is given in seconds.
public sealed class CallTurns
{
    public double DoneWait { get; init; } = 0.55;      // after a finished sentence (. ? !)
    public double PlainWait { get; init; } = 0.9;      // no punctuation to go by
    public double OpenWait { get; init; } = 1.9;       // words that leave it open
    public double WaitForMore { get; init; } = 3.0;    // after the agent's <wait-for-more/>
    public double ScoredDone { get; init; } = 0.25;    // Smart Turn hears it complete
    public double ScoredOpen { get; init; } = 2.4;     // it hears it unfinished: a long pause still ends it
    public float CompleteAt { get; init; } = 0.5f;

    readonly List<string> pending = new();
    bool speaking;
    int transcribing, scoring;
    float? score;            // Smart Turn's chance the turn is complete, at its last pause
    double? turnStart;       // when the turn being heard began
    double lastEnd;
    double? waitUntil;       // the agent's wait-for-more, until then

    /// The words heard and not yet sent (shown live while the person talks).
    public string Pending => Join(pending);
    public bool Speaking => speaking;
    public bool WaitingForMore => waitUntil != null;
    /// Stretches still being transcribed.
    public int Transcribing => transcribing;

    /// When the person's last stretch ended.
    public double LastEnd => lastEnd;

    /// When the turn being heard began (its first stretch), or null between turns.
    public double? TurnStart => turnStart;
    public float? Score => score;

    public void SpeechStarted(double t)
    {
        speaking = true;
        score = null;                 // a new stretch: the last score was for less than the turn
        turnStart ??= t;
    }

    /// A stretch of speech ended: its transcript will come with Heard.
    public void SpeechEnded(double t, bool scored = false)
    {
        speaking = false;
        lastEnd = t;
        transcribing++;
        if (scored) scoring++;
    }

    /// Smart Turn's score for the turn at the pause at t (comes after SpeechEnded(scored: true)).
    public void Scored(double t, float complete)
    {
        scoring = Math.Max(0, scoring - 1);
        if (!speaking && t >= lastEnd - 1e-6) score = complete;   // only the latest pause's score counts
    }

    public enum HeardKind { Nothing, Words, Backchannel, Echo }

    /// A stretch that wasn't words doesn't start a turn, unless another stretch is already under way (then that
    /// one's start counts: Smart Turn must hear the turn whole).
    void ForgetStartIfIdle()
    {
        if (pending.Count == 0 && !speaking && transcribing == 0) turnStart = null;
    }

    /// The transcript of the stretch that ended last ("" when it wasn't words: a cough, a click, noise). saying: what
    /// the agent's voice is saying right now, if it's speaking. Then a short "mm-hm", "yeah", "okay" is the person
    /// listening, not taking the floor (Backchannel), and words that match what the voice says are the voice itself
    /// heard through the speakers (Echo): neither becomes a turn. Anything else is their Words (a barge-in).
    /// Stretches still being transcribed or scored.
    public bool Settling => transcribing > 0 || scoring > 0;

    public HeardKind Heard(double t, string text, string? saying = null, bool voiceGoesOn = true)
    {
        transcribing = Math.Max(0, transcribing - 1);
        text = text.Trim();
        if (text.Length == 0) { ForgetStartIfIdle(); return HeardKind.Nothing; }
        if (saying != null)
        {
            if (IsEcho(text, saying)) { ForgetStartIfIdle(); return HeardKind.Echo; }
            // a "yeah" while it goes on is listening; once it's done, or when it just asked something, it's an answer
            if (IsBackchannel(text) && voiceGoesOn && !saying.TrimEnd().EndsWith('?')) { ForgetStartIfIdle(); return HeardKind.Backchannel; }
        }
        pending.Add(text);
        return HeardKind.Words;
    }

    static string[] Words(string s) =>
        Regex.Matches(s.ToLowerInvariant(), @"[\p{L}\p{N}']+").Select(m => m.Value.Trim('\'')).Where(w => w.Length > 0).ToArray();

    // listener sounds and one-word acknowledgements (en, fr, es, darija): said while the other one talks, they mean
    // "go on"
    static readonly HashSet<string> Continuers = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "mmm", "mhm", "mm-hm", "hm", "hmm", "uh-huh", "uh", "huh", "ah", "oh", "yeah", "yes", "yep", "yup", "ok", "okay",
        "right", "sure", "cool", "nice", "great", "i", "see", "got", "it", "alright", "exactly", "true", "wow",
        "oui", "ouais", "d'accord", "daccord", "ok", "ah", "bon", "voilà", "si", "vale", "claro", "wakha", "iyeh", "ah", "safi",
    };

    internal static bool IsBackchannel(string text)
    {
        var w = Words(text);
        return w.Length is > 0 and <= 3 && w.All(Continuers.Contains);
    }

    /// Most of what was heard is in what the voice is saying: it's the voice, picked up by the mic.
    internal static bool IsEcho(string heard, string saying)
    {
        var h = Words(heard);
        if (h.Length == 0) return false;
        var s = new HashSet<string>(Words(saying));
        if (s.Count == 0) return false;
        return h.Count(s.Contains) >= Math.Max(1, (int)Math.Ceiling(h.Length * 0.6));
    }

    /// A turn went to the agent some other way (typed, Telegram): a wait for more no longer applies.
    public void AgentTookTurn() => waitUntil = null;

    /// The agent answered &lt;wait-for-more/&gt; (it thinks the person isn't done).
    public void AgentWaitsForMore(double t)
    {
        waitUntil = t + WaitForMore;
    }

    /// How long the pause after the turn so far must last for it to be over: from Smart Turn's score when there is
    /// one, else from the words.
    public double Wait(string words) => score is { } p ? (p >= CompleteAt ? ScoredDone : ScoredOpen) : WaitFor(words);

    /// Without a score: how long a pause after these words means the turn is over (a stopgap from the words alone).
    public double WaitFor(string words)
    {
        var w = words.TrimEnd();
        if (w.Length == 0) return PlainWait;
        if (Trailing.IsMatch(w)) return OpenWait;                       // "...", a comma: the voice stayed up
        bool stop = ".?!。？！".Contains(w[^1]);
        // a full stop is the end, unless it falls on a word no sentence ends on ("and.", "the.", "um.")
        if (stop) return NeverLast.IsMatch(w) ? OpenWait : DoneWait;
        return NeverLast.IsMatch(w) || RarelyLast.IsMatch(w) ? OpenWait : PlainWait;
    }

    static readonly Regex Trailing = new(@"(\.\.\.|…|,|-|:)\s*$");
    // words a sentence never ends on (en, fr, es, darija in Latin letters)
    static readonly Regex NeverLast = new(
        @"\b(and|but|or|because|the|a|an|to|of|for|with|um+|uh+|er+|erm|hmm+|et|mais|ou|parce que|le|la|les|un|une|de|du|des|pour|avec|euh+|" +
        @"y|pero|porque|el|los|las|para|con|wa|w|bach|ila)\W*$", RegexOptions.IgnoreCase);
    // and words it seldom ends on when the voice gave no full stop ("so", "then", "if", "I want", "can you")
    static readonly Regex RarelyLast = new(
        @"\b(so|then|if|when|that|which|like|i mean|you know|i want|i need|can you|could you|let me|donc|alors|puis|entonces)\W*$", RegexOptions.IgnoreCase);

    internal static bool Open(string words) => WaitForOpen(words);
    static bool WaitForOpen(string w) => new CallTurns().WaitFor(w) == new CallTurns().OpenWait;

    /// Called often (every 100 ms): what to do now. busy: the agent is replying or acting.
    public CallAct? Tick(double t, bool busy)
    {
        if (speaking || transcribing > 0 || scoring > 0) return null;   // they're talking, or their last words (or score) aren't in yet
        var words = Join(pending);
        if (waitUntil is { } until)
        {
            if (busy) return null;   // a turn that came meanwhile (its start would have cleared the wait): after it
            // waiting for more: their next words are the rest of the turn; none by the deadline, it goes on without
            if (words.Length > 0 && t >= lastEnd + Wait(words)) { Clear(); waitUntil = null; return new CallContinue(words); }
            if (words.Length == 0 && t >= until) { waitUntil = null; return new CallContinue(null); }
            return null;
        }
        if (words.Length == 0 || t < lastEnd + Wait(words)) return null;
        Clear();
        if (TelegramVoice.IsInterrupt(words, out var rest) && busy) return new CallInterrupt(rest.Length > 0 ? rest : "Stop and wait: I want to tell you something.");
        return busy ? new CallStepIn(words) : new CallSend(words);
    }

    /// The call ended: what was heard and not sent yet (so it isn't lost).
    public string Drain()
    {
        var w = Join(pending);
        Clear();
        waitUntil = null;
        return w;
    }

    void Clear()
    {
        pending.Clear();
        score = null;
        turnStart = null;
    }

    static string Join(IEnumerable<string> parts) => string.Join(" ", parts.Where(p => p.Length > 0)).Trim();
}
