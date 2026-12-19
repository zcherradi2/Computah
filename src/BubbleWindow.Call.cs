using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Assist;

/// Call mode: talk to the agent like on a phone call. The mic stays open (CallMic: VAD and pauses), each stretch of
/// speech is transcribed when the person pauses, and CallTurns decides when a turn is over and where it goes: to the
/// agent when it's free, into its turn at its next step while it works (Steer; else at the turn's end), or as an
/// interrupt ("excuse me Computah"). The agent can answer &lt;wait-for-more/&gt; when the person sounds unfinished:
/// the call listens on and sends the rest, or tells it to go on. The phone button next to the mic starts and ends it.
public partial class BubbleWindow
{
    /// One call: its mic, its turns and its transcription queue (a call that ended can't reach the next one's).
    sealed class Call
    {
        public required CallMic Mic;
        public readonly CallTurns Turns = new();
        /// Stretches to transcribe, each with whether the voice was speaking when it began, and what it was saying.
        public readonly Queue<(float[] audio, string? saying)> Audio = new();
        /// The stretch being spoken now began over the voice: what the voice was saying then (null: it was silent).
        public string? SayingAtStart;
        /// The person talked over the voice in this turn (their words, if they're words, cut the reply short).
        public bool BargedIn;
        /// The reply's language, once there's enough of it to tell (one voice per reply).
        public string? ReplyLang;
        public bool ToldNoVoice;
        /// The language Whisper last heard them speak (the voice answers in it).
        public string? SpokenLang;
        /// The live-words pass running now: a finished stretch's transcript comes first, so it's cancelled then.
        public System.Threading.CancellationTokenSource? LiveCts;
        public readonly CallMetrics Metrics = new();
        public double SentAt = -1;
        public int WorkChimes;
        public bool Transcribing;
        public float Level;
        /// Live words of the stretch being spoken (shown only; the stretch's own transcript decides).
        public string Partial = "";
        public bool PartialRunning;
        public double LastPartial;
        /// The agent's voice (null: replies aren't spoken, or its model is still downloading).
        public Speaker? Voice;
        public SpeechText Reply = new();
        public string ReplyText = "";
        /// This turn's reply isn't spoken any more (the person talked over it).
        public bool ReplyCut;
        /// The voice is lowered: the person started talking over it, their words decide.
        public bool Ducked;
    }

    Call? call;
    DispatcherTimer? callTimer;

    public bool OnCall => call != null;

    void Call_Click(object sender, RoutedEventArgs e)
    {
        if (OnCall) EndCall(); else _ = StartCall();
    }

    async Task StartCall()
    {
        if (OnCall || closed) return;
        if (!Recorder.HasMicrophone) { AddNote("No microphone found."); return; }
        if (!Vad.Available) { AddNote("Call mode is missing its speech detector (tools\\voice\\silero_vad.onnx): reinstall Computah."); return; }
        if (recorder != null) { recorder.Dispose(); recorder = null; }   // the mic button's recording gives way
        var s = Settings.Load();
        var model = Voice.ModelFor(s);
        Call c;
        try
        {
            if (!Voice.IsReady(model))
            {
                SetVoiceState($"Downloading the speech model ({model.Bytes / 1_000_000} MB, only once)…");
                await Voice.EnsureModelAsync(model, new Progress<double>(p => SetVoiceState($"Downloading the speech model (only once)… {p:P0}")),
                                             System.Threading.CancellationToken.None);
            }
            if (OnCall || closed) return;
            c = new Call { Mic = new CallMic() };
            c.Mic.SpeechStarted += t => Dispatcher.BeginInvoke(() =>
            {
                if (call != c) return;
                c.Turns.SpeechStarted(t);
                // talking over the voice: lower it at once, and cut the stretch short so their words come in quickly
                c.SayingAtStart = c.Voice?.Speaking == true ? c.Voice.Current : null;
                if (c.SayingAtStart != null) { c.Voice!.Duck(true); c.Ducked = true; c.Mic.MaxSpeechMs = 1600; }
                ShowCallState();
            });
            c.Mic.SpeechEnded += (t, audio, recent) => Dispatcher.BeginInvoke(() =>
            {
                bool score = SmartTurn.Available;
                // the turn so far: from its first stretch (with a little before it) to now, at most the last 8 s
                double since = t - (c.Turns.TurnStart ?? t - audio.Length / 16000.0) + 0.3;
                c.Turns.SpeechEnded(t, scored: score);
                c.LiveCts?.Cancel();   // the finished stretch's own transcript first (the live words stay shown meanwhile)
                c.Audio.Enqueue((audio, c.SayingAtStart));
                c.SayingAtStart = null;
                _ = TranscribeCall(c);
                if (score) _ = ScoreTurn(c, t, recent, since);
                if (call == c) ShowCallState();
            });
            c.Mic.Level += (level, _) => c.Level = level;
            c.Mic.Output = () => c.Voice?.OutputLevel ?? 0;
            c.Mic.Failed += why => Dispatcher.BeginInvoke(() =>
            {
                if (call != c) return;
                Paths.Log("call: the mic stopped: " + why);
                EndCall(quiet: true);
                AddNote("The call ended: the microphone stopped (" + why + ").");
            });
            c.Mic.Start();
        }
        catch (Exception ex)
        {
            Paths.Log("call: " + ex);
            SetVoiceState(null);
            AddNote("Couldn't start the call: " + ex.Message);
            return;
        }
        call = c;
        if (s.CallSpeaks) { if (Speaker.ModelReady) _ = StartVoice(c, s); else OfferVoice(c, s); }
        callTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        callTimer.Tick += (_, _) => CallTick();
        callTimer.Start();
        LocalInput();
        CallGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0xE0, 0x8C));
        CallBtn.ToolTip = "On a call: just talk. Click to hang up.";
        AddReport(CallStartNote);
        AddNote("On a call: just talk, pause when you're done. Click the phone to hang up. You can hide this chat: the call goes on.");
        Paths.Log("call: started");
        ShowCallState();
    }

    /// With each message said on the call: the rule that matters at that moment, next to the words (a rule only in
    /// the instructions lost to questions that invite a list: 0/6 spoken-style replies in the prompt evals).
    internal const string CallSaidNote =
        "[Computah: said on the call, transcribed live (expect small recognition errors). Your reply is spoken aloud: a few " +
        "short sentences, the most useful thing first, no lists, headings or links (say the two or three things that matter " +
        "most and offer the rest). If their words are plainly unfinished, reply only <wait-for-more/>.]";

    internal const string CallStartNote =
        "[Computah] The user started a CALL: from now on they talk to you and their speech comes transcribed as they pause " +
        "(see ON A CALL in your instructions).";

    /// Hangs up. The stretch being said now still counts: once its words are in, what wasn't sent goes into the input.
    public void EndCall(bool quiet = false)
    {
        if (call is not { } c) return;
        call = null;
        callTimer?.Stop();
        callTimer = null;
        c.LiveCts?.Cancel();
        if (c.Metrics.Turns > 0) Paths.Log("call summary: " + c.Metrics.Summary());
        try { c.Mic.Dispose(); } catch (Exception ex) { Paths.Log("call mic: " + ex.Message); }   // ends the stretch in progress
        try { c.Voice?.Dispose(); } catch { }
        c.Voice = null;
        if (!quiet) { AddReport("[Computah] The user ended the call: they type again."); Paths.Log("call: ended"); }
        if (InBackground) BackgroundChanged?.Invoke();
        if (closed) return;
        CallGlyph.ClearValue(TextBlock.ForegroundProperty);
        CallBtn.ToolTip = "Call: talk with the agent, hands free";
        Composer.BorderBrush = ComposerBorder;
        SetVoiceState(null);
        if (!quiet) AddNote("Call ended.");
        _ = KeepLastWords(c);
    }

    /// After hanging up: the last words (their transcription may still be running) go into the input, not lost.
    async Task KeepLastWords(Call c)
    {
        await Task.Delay(100);   // the stretch the mic ended as it closed is posted to this thread: let it in first
        for (int i = 0; i < 150 && (c.Audio.Count > 0 || c.Transcribing || c.Turns.Settling); i++) await Task.Delay(100);
        var left = c.Turns.Drain();
        if (left.Length == 0 || closed) return;
        Input.Text = (Input.Text.Trim() + " " + left).Trim();
        Input.CaretIndex = Input.Text.Length;
        AddNote("What you said last is in the box: Enter sends it.");
    }

    /// One call's stretches, transcribed one after another (Whisper runs one at a time), with what came before as
    /// the prompt so names and the thread of the sentence carry over.
    async Task TranscribeCall(Call c)
    {
        if (c.Transcribing) return;
        c.Transcribing = true;
        try
        {
            while (c.Audio.Count > 0)
            {
                var (audio, saying) = c.Audio.Dequeue();
                var s = Settings.Load();
                var before = c.Turns.Pending;
                var screen = Voice.PromptFrom(pendingCtx, pendingCtx?.Elements ?? lastScreen?.Elements);
                var prompt = before.Length > 0 ? (screen != null ? screen + ". " : "") + before : screen;
                string text;
                string? heardLang = null;
                try { text = await Voice.TranscribeAsync(Voice.ModelFor(s), audio, prompt, s.VoiceLanguage, System.Threading.CancellationToken.None,
                                                         lang => { if (lang is { Length: >= 2 } && lang != "auto") heardLang = lang; }); }
                catch (Exception ex) { Paths.Log("call transcribe: " + ex.Message); text = ""; }
                // over the voice or not is decided by when the stretch began, not by now
                var kind = c.Turns.Heard(c.Mic.Clock, text, saying, voiceGoesOn: c.Voice?.Speaking == true);
                // the language they speak, from stretches with real words (a "mm" or a noise can be any language)
                if (heardLang != null && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3) c.SpokenLang = heardLang;
                if (c.Audio.Count == 0) c.Partial = "";   // the final words are in: the live ones go
                if (call == c) OnHeard(c, kind, text);
                if (call == c) ShowCallState();
            }
        }
        finally { c.Transcribing = false; }
    }

    /// Smart Turn on the turn so far (~80 ms, beside Whisper): is it over?
    async Task ScoreTurn(Call c, double t, float[] recent, double seconds)
    {
        int n = (int)Math.Clamp(seconds * SmartTurn.Rate, SmartTurn.Rate / 2, recent.Length);
        float p;
        try { p = await Task.Run(() => SmartTurn.Complete(recent.AsSpan(recent.Length - n))); }
        catch (Exception ex) { Paths.Log("smart turn: " + ex.Message); p = 0.5f; }
        c.Turns.Scored(t, p);
        Paths.Log($"call: turn {(p >= 0.5 ? "complete" : "unfinished")} ({p:0.00})");
    }

    /// While a long stretch goes on: its words so far, shown live (when Whisper isn't busy with a finished one).
    async Task LiveWords(Call c)
    {
        if (c.PartialRunning || c.Transcribing || c.Audio.Count > 0) return;
        var audio = c.Mic.Speaking();
        if (audio == null || audio.Length < SmartTurn.Rate * 1.2) return;
        c.PartialRunning = true;
        c.LastPartial = c.Mic.Clock;
        var cts = c.LiveCts = new System.Threading.CancellationTokenSource();
        try
        {
            var s = Settings.Load();
            if (audio.Length > SmartTurn.Rate * 6) audio = audio[^(SmartTurn.Rate * 6)..];   // the latest words: a short pass
            var text = await Voice.TranscribeAsync(Voice.ModelFor(s), audio, c.Turns.Pending, s.VoiceLanguage, cts.Token);
            if (call == c && !cts.IsCancellationRequested && c.Turns.Speaking) { c.Partial = text; ShowCallState(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Paths.Log("call live words: " + ex.Message); }
        finally { c.PartialRunning = false; if (c.LiveCts == cts) c.LiveCts = null; }
    }

    void CallTick()
    {
        if (call is not { } c) return;
        if (c.Turns.Speaking && c.Mic.Clock - c.LastPartial > 1.2) _ = LiveWords(c);
        // working a while without a word to say: a soft sound now and then (6 s, then 15, 30, every minute), so the
        // silence isn't a dropped call, and a long task doesn't beep all along
        double every = c.WorkChimes switch { 0 => 6, 1 => 15, 2 => 30, _ => 60 };
        if (c.Voice is { } v && (streaming || acting) && !v.Speaking && c.SentAt >= 0 && c.Mic.Clock - c.SentAt > every && !c.Turns.Speaking)
        {
            c.SentAt = c.Mic.Clock;
            c.WorkChimes++;
            v.Chime();
        }
        // the composer's edge follows the voice
        var a = (byte)Math.Clamp(0x40 + c.Level * 0xBF, 0x40, 0xFF);
        Composer.BorderBrush = new SolidColorBrush(Color.FromArgb(a, 0x5A, 0xE0, 0x8C));
        var act = c.Turns.Tick(c.Mic.Clock, streaming || acting || turnDonePending || HasQueued);
        if (act == null) return;
        Paths.Log("call: " + act.GetType().Name.Replace("Call", "").ToLowerInvariant());
        // a turn taken: a soft sound says it was heard (before the answer comes); the times are kept for the log
        if (act is CallSend or CallContinue)
        {
            c.Metrics.Sent(c.Turns.LastEnd, c.Mic.Clock);
            c.SentAt = c.Mic.Clock;
            c.WorkChimes = 0;
            c.Voice?.Chime();
        }
        if (act is CallContinue { Text: null }) c.Metrics.NothingMore++;
        switch (act)
        {
            case CallSend send:
                spoken = true;
                Send(send.Text);
                break;
            case CallStepIn step:
                if (OnShift) { StepIn(step.Text); break; }
                if (Steer(SteerHeader + "\n" + CallSaidNote + "\n" + step.Text, step.Text, "said on the call, taken in at the agent's next step"))
                {
                    // it answers them in this turn: what it says from now on is spoken again
                    c.ReplyCut = false;
                    c.Reply = new SpeechText();
                    c.Metrics.Steered++;
                    c.Voice?.Chime();
                    break;
                }
                if (c.BargedIn && streaming && !acting && session?.Cancel() == true)
                {
                    // they talked over a reply it's only writing (no step to take the words in): like a person on a
                    // call, it stops where it is (the agent stays ready) and their words go as soon as it has
                    cancelPending = true;
                    AddReport("[Computah] The user talked over your reply, so it was stopped where it was: what you had written is in the chat.");
                    stepIns.Add(step.Text);
                    AddUserBubble(step.Text, "said on the call: the agent stopped its reply to listen");
                    Changed?.Invoke();
                    break;
                }
                stepIns.Add(step.Text);
                Expand();
                AddUserBubble(step.Text, "said on the call, delivered when the agent's turn ends");
                Changed?.Invoke();
                break;
            case CallInterrupt stop:
                Interrupt(stop.Text, fromTelegram: false);
                break;
            case CallContinue { Text: { } more }:
                AddReport("[Computah] You asked to wait for more: this is how the user went on (answer the whole of what they said).");
                spoken = true;
                Send(more);
                break;
            case CallContinue:
                Dispatch(new List<object> { new { type = "text", text = NothingMore } }, "(the user said nothing more)", "Computah, automatically");
                break;
        }
        ShowCallState();
    }

    /// What they said, while (or just after) the voice spoke: their words cut it off; a backchannel, its own echo or
    /// a noise bring it back up.
    void OnHeard(Call c, CallTurns.HeardKind kind, string text)
    {
        if (kind != CallTurns.HeardKind.Nothing) Paths.Log($"call heard: {kind.ToString().ToLowerInvariant()}");
        bool wasDucked = c.Ducked;
        if (wasDucked && kind != CallTurns.HeardKind.Words) c.Metrics.FalseAlarms++;
        if (!c.Turns.Speaking) { c.Ducked = false; c.Mic.MaxSpeechMs = 14_000; }   // another stretch over the voice decides for itself
        if (c.Voice == null) return;
        if (kind == CallTurns.HeardKind.Words && (wasDucked || c.Voice.Speaking))
        {
            var heard = c.Voice.Stop();
            c.ReplyCut = true;
            c.BargedIn = true;
            c.Metrics.BargeIns++;
            c.Voice.Duck(false);
            if (heard.Length > 0) AddReport($"[Computah] The user talked over your spoken reply: they heard it up to here: \"{heard}\". " +
                                            "The rest is in the chat; don't repeat it unless they ask.");
            Paths.Log("call: barge-in");
        }
        else if (!c.Turns.Speaking) c.Voice.Duck(false);
    }

    /// The voice isn't here yet: it's a 164 MB download, so the person says whether to get it (once: then it's kept).
    void OfferVoice(Call c, Settings s)
    {
        var card = Card("Speak the replies?", "On a call the agent can answer out loud with a natural voice that runs on this computer. " +
                                              "It's downloaded once (164 MB); until then replies show as text.");
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        buttons.Children.Add(CardButton("Download the voice", true, () => { Resolve(card, "Downloading the voice."); _ = StartVoice(c, s); }));
        buttons.Children.Add(CardButton("Text only", false, () =>
        {
            Resolve(card, "Replies show as text on calls. (To change it later, ask Computah to turn the call's voice on.)");
            var now = Settings.Load(); now.CallSpeaks = false; now.Save();
        }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
    }

    /// The voice, once its model is here (downloaded the first time, while the call already works in text).
    async Task StartVoice(Call c, Settings s)
    {
        try
        {
            if (!Speaker.ModelReady)
            {
                AddNote("The call's voice is downloading (164 MB, only once): replies show as text until it's ready.");
                await Speaker.EnsureModelAsync(new Progress<double>(p => { if (call == c && !c.Turns.Speaking) SetVoiceState($"On a call · the voice is downloading… {p:P0}"); }),
                                               System.Threading.CancellationToken.None);
            }
            if (call != c) return;
            var voice = new Speaker();   // holds the model from here (released after the call)
            voice.SoundStarts += () => Dispatcher.BeginInvoke(() => { if (call == c) c.Metrics.FirstSound(c.Mic.Clock + PcmQueue.Latency); });
            // the first sentence loads the model and its phonemizer (~2 s): done now, not when the agent first speaks
            await Task.Run(() => Speaker.Synthesize("Okay.", s.CallVoice));
            if (call != c) { voice.Dispose(); return; }
            c.Voice = voice;
            ShowCallState();
        }
        catch (Exception ex)
        {
            Paths.Log("call voice: " + ex);
            if (call == c) AddNote("The call's voice couldn't start (" + ex.Message + "): replies show as text.");
        }
    }

    /// The reply as it streams: each complete sentence is spoken (in the reply's language, when there's a voice for it).
    void SpeakReply(string shown)
    {
        if (call is { } m && shown.Trim().Length > 0) m.Metrics.FirstText(m.Mic.Clock);
        if (call is not { Voice: { } voice } c || c.ReplyCut) return;
        c.ReplyText += shown;
        var sentences = c.Reply.Feed(shown);
        if (sentences.Count == 0) return;
        // one voice for the whole reply, in the language they speak (what Whisper heard), else the reply's own
        c.ReplyLang ??= ReplyLanguage(c);
        if (Speaker.VoiceFor(c.ReplyLang, Settings.Load().CallVoice) is not { } v)
        {
            if (!c.ToldNoVoice) { c.ToldNoVoice = true; AddNote($"There's no voice for {LanguageName(c.ReplyLang)} yet: replies in it show as text only."); }
            return;
        }
        foreach (var sentence in sentences) voice.Say(sentence, v);
    }

    /// The reply ended: its last words.
    void SpeakReplyEnd()
    {
        if (call is not { } c) return;
        if (c.Voice is { } voice && !c.ReplyCut)
        {
            var last = c.Reply.Flush();
            c.ReplyLang ??= ReplyLanguage(c);
            if (last.Count > 0 && Speaker.VoiceFor(c.ReplyLang, Settings.Load().CallVoice) is { } v)
                foreach (var sentence in last) voice.Say(sentence, v);
        }
        c.Reply = new SpeechText();
        c.ReplyText = "";
        c.ReplyLang = null;
        c.BargedIn = false;
        // the agent asked to wait for more: from the end of its turn, the call listens on
        if (turnWaits) { c.Turns.AgentWaitsForMore(c.Mic.Clock); c.Metrics.WaitsForMore++; ShowCallState(); }
        if (!turnWaits && c.Metrics.TurnLine() is { } line) Paths.Log("call turn: " + line);
    }

    /// The language a reply is said in: the one the person speaks (the agent answers in it), else the reply's.
    /// The language a reply is said in: the reply's own when it's clear from its words (they may have asked for
    /// another one), else the one the person speaks (the agent answers in it), else the reply's best guess.
    static string ReplyLanguage(Call c)
    {
        var text = c.ReplyText.Length > 300 ? c.ReplyText[..300] : c.ReplyText;
        var (written, clear) = SpeechText.LanguageOf(text);
        if (clear) return written;
        return c.SpokenLang ?? written;
    }

    static string LanguageName(string code)
    {
        try { return System.Globalization.CultureInfo.GetCultureInfo(code).EnglishName; } catch { return code; }
    }

    /// A new turn starts: its reply is spoken from the start (what the voice was still saying of the last one stops).
    void CallTurnStarted()
    {
        if (call is not { } c) return;
        c.Voice?.Stop();
        c.Reply = new SpeechText();
        c.ReplyText = "";
        c.ReplyLang = null;
        c.ReplyCut = false;
        c.BargedIn = false;
        c.Turns.AgentTookTurn();
    }

    internal const string NothingMore =
        "[Computah] You asked to wait for more, but the user said nothing more (a few seconds without speech): answer what " +
        "they said.";

    /// The agent's &lt;wait-for-more/&gt;, while its turn streams: the call starts listening on when the turn ends
    /// (SpeakReplyEnd). Off a call (a typed message) there's nothing to listen to: the person is told it waits for
    /// the rest of their thought.
    void CallWaitsForMore()
    {
        if (call == null) AddNote("The agent is waiting for the rest of your thought: go on.");
    }

    void ShowCallState()
    {
        if (call is not { } c) return;
        var turns = c.Turns;
        var heard = (turns.Pending + " " + (turns.Speaking || turns.Settling ? c.Partial : "")).Trim();
        string state = turns.Speaking ? "Listening…"
                     : c.Voice?.Speaking == true ? "Speaking… (talk to cut in)"
                     : turns.Transcribing > 0 ? "…"
                     : turns.WaitingForMore ? "Go on, I'm listening…"
                     : streaming || acting ? "On a call: talk any time, it hears you between steps"
                     : "On a call: just talk";
        SetVoiceState(heard.Length > 0 ? state + "  " + (heard.Length > 90 ? "…" + heard[^90..] : heard) : state);
    }
}
