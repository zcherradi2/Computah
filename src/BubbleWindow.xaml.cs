using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using WF = System.Windows.Forms;

namespace Assist;

/// One message in a conversation, kept so a closed bubble can be reopened with its history.
public sealed record Turn(bool User, string Text, string? Attach);

public partial class BubbleWindow : Window
{
    static readonly Brush Fg = Frozen(Color.FromRgb(0xEC, 0xEC, 0xEE));
    static readonly Brush Muted = Frozen(Color.FromRgb(0x8C, 0x8C, 0x96));
    static readonly Brush ErrorFg = Frozen(Color.FromRgb(0xFF, 0x8A, 0x80));
    static readonly Brush ChipBg = Frozen(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    static readonly Brush UserBg = Frozen(Color.FromArgb(0x38, 0xD9, 0x77, 0x57));
    static readonly Brush AccentBrush = Frozen(Color.FromRgb(0xD9, 0x77, 0x57));
    static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// Ref: what it points at (an imagination's id for Kind "imagination").
    sealed record Attachment(string Kind, string Label, FrameworkElement Chip, string? Image = null, string? Path = null, string? Ref = null);

    Settings settings;
    AgentInfo agent;               // can change: a session handed over to another agent (BubbleWindow.Handover.cs)
    string? resumeId;
    readonly List<Attachment> attachments = new();

    // Context captured by the latest hotkey press, not sent yet.
    CapturedContext? pendingCtx;
    int pendingHotkey;
    bool contextReady, sendRequested;

    int anchorX, anchorY;
    bool anchorBelow;

    IAgentSession? session;
    bool streaming, userMoved, turnDonePending, closed;
    (bool err, string? msg) doneInfo;
    TextBox? current;
    readonly StringBuilder pending = new();
    readonly object gate = new();

    // On-screen hints: tags are stripped from the stream and drawn over the screenshot's monitor.
    readonly HintFilter hintFilter = new() { NumberHints = true };
    ScreenMap? lastScreen;     // the latest screenshot sent in this conversation
    CapturedContext? lastShot; // and its capture (its frame: changes-only screenshots compare with it)
    ShellJob? shellJob;        // what the built-in agent's commands started: lives as long as the conversation

    /// The screen changed under the agent's feet (a control block worked on it): its last screenshot and element
    /// numbers no longer hold. Aimed steps are then held back until a fresh, whole screenshot.
    void ForgetScreen()
    {
        lastShot?.DropFrame();
        lastShot = null;
        lastScreen = null;
    }

    void KeepShot(CapturedContext c)
    {
        if (ReferenceEquals(lastShot, c)) return;
        lastShot?.DropFrame();
        lastShot = c;
    }
    HintOverlay? overlay;
    int hintTurn, overlayTurn;

    // Mouse/keyboard control: actions collected during a reply run once it is complete.
    readonly List<HintTag> turnActions = new();
    bool turnWantsControl, acting;
    IntPtr lastTargetHwnd;     // the app the user was in at the latest capture
    DateTime lastTargetAt;     // when it was seen there (a capture without a screenshot sees it too)
    IntPtr lastTarget { get => lastTargetHwnd; set { lastTargetHwnd = value; lastTargetAt = DateTime.Now; } }
    int autoTurns;             // look → act → look loop guard
    string? pendingReport;     // told to the agent with the next message (stopped/declined actions)
    readonly List<HintTag> turnAccess = new(); // <request-access/> tags in the current reply

    public List<Turn> History { get; } = new();
    public string? SessionId => session?.SessionId ?? resumeId;
    public bool HasConversation => History.Count > 0;
    public bool IsClosed => closed;

    public string AgentId => agent.Id;
    public bool IsStreaming => streaming;

    /// History, streaming state or session id changed.
    public event Action? Changed;
    /// The user clicked into this bubble.
    public event Action? UserFocused;
    /// The agent ran a tool: (tool name, command/path/query). UI thread.
    public event Action<string, string>? ToolUsed;
    /// How this conversation is named in the command log.
    public Func<string>? LogName;
    /// The agent finished answering (UI thread).
    public event Action? TurnFinished;

    // Files/folders shared with this session (the SessionRecord's list), and what the running agent was started with.
    readonly List<string> sharedPaths;

    /// Everything the agent may access: set by the app to include the session's workspaces.
    public Func<IEnumerable<string>>? AccessPaths;
    IEnumerable<string> Access() => AccessPaths?.Invoke() ?? sharedPaths;

    /// The session's workspaces and playgrounds, described for the agent (null when there are none).
    public Func<string?>? SessionContext;
    string? sentContext; // told to the agent already: only resent when it changes

    /// The agent proposed a workspace and the user accepted (path, edits allowed).
    public event Action<string, bool>? WorkspaceAdded;
    string startedPaths = "";

    public BubbleWindow(Settings settings, AgentInfo agent, string? resumeId = null, IReadOnlyList<Turn>? history = null,
                        List<string>? sharedPaths = null)
    {
        this.settings = settings;
        this.agent = agent;
        this.resumeId = resumeId;
        this.sharedPaths = sharedPaths ?? new List<string>();
        InitializeComponent();
        MicBtn.Visibility = settings.Voice ? Visibility.Visible : Visibility.Collapsed;
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; }
        };
        PreviewDrop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { e.Handled = true; ShareFiles(files); }
        };
        AgentLabel.Text = agent.Name;
        ShowActivated = false; // keep focus on the user's app until the selection has been grabbed

        if (history is { Count: > 0 })
        {
            Expand();
            foreach (var t in history)
            {
                if (t.User) AddUserBubble(t.Text, t.Attach);
                else AddAssistantText(t.Text);
            }
            Messages.Children.Add(new TextBlock
            {
                Text = "Resumed", FontSize = 11, Foreground = Muted,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 6),
            });
        }

        SourceInitialized += (_, _) => PlaceNearCursor();
        SizeChanged += (_, _) => { if (!userMoved) PlaceNearCursor(); };
        InitResize();
        Loaded += OnLoaded;
        Closed += OnClosed;
        Closed += (_, _) =>
        {
            if (controlKey != null) McpServer.UnregisterControl(controlKey, branchRun);
            if (procKey != null) McpServer.UnregisterControl(procKey, controlRun);
        };
        // workspace chips show the app canvases running on them
        Action canvasesChanged = () => Dispatcher.BeginInvoke(() => { if (!closed) RefreshSetup(); });
        CanvasWindow.AppCanvasesChanged += canvasesChanged;
        Closed += (_, _) => CanvasWindow.AppCanvasesChanged -= canvasesChanged;
        Activated += (_, _) => UserFocused?.Invoke();
        // Esc / X: a busy session keeps working in the background (ghost icon); only an idle one closes
        PreviewKeyDown +=(_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Dismiss(); } };
        InitBackground();
        InitHandover();
        InitModelChip();
        InitMockups();
        // text is drained per frame only while some is waiting (see Drain), not for the bubble's whole life

        // Start claude right away so it is warm by the time the user hits Enter.
        try { StartSession(); }
        catch (Exception ex) { Expand(); AddError($"Couldn't start {agent.Name}: " + ex.Message); }
    }

    // ---------- lifecycle ----------

    void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlaceNearCursor();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        Slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(anchorBelow ? -6 : 6, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    void OnClosed(object? sender, EventArgs e)
    {
        // Files dropped but never sent are not shared after all.
        foreach (var a in attachments.Where(a => a.Path != null)) sharedPaths.Remove(a.Path!);
        pendingCtx?.DiscardScreenshot(); // captured but never sent
        CancelBlock();
        ClearApprovalMarks();
        lastShot?.DropFrame();
        shellJob?.Dispose();   // the conversation is over: its windowless background processes end
        // its imaginations stay up (MockupBoard): the next Esc hides them
        if (Record?.Id is { } rid) Tripwires.Detach(rid);   // its wires keep watching; the app tells the person
        EndCall(quiet: true);
        closed = true;
        StopShiftTimers();
        StopDrain();
        recorder?.Dispose();
        EndLoop();
        session?.Dispose();
    }

    // ---------- voice ----------

    Recorder? recorder;       // the mic button's own recording
    Recorder? listeningTo;    // the recording the level display follows (the mic button's or the hotkey's)
    bool transcribing;
    bool spoken;              // the next Send carries a transcript
    bool turnWaits;           // this turn's reply asked to wait for more (call mode): it isn't an answer
    List<Pointing.Dwell>? pointDwells;   // where the pointer rested while they spoke (named in Send, with the session's element numbers)
    int pointHeldMs;
    static readonly Brush ComposerBorder = new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));

    void Mic_Click(object sender, RoutedEventArgs e)
    {
        if (OnCall) { AddNote("You're on a call: just talk (the phone button hangs up)."); return; }
        if (recorder != null)
        {
            var samples = recorder.Stop();
            recorder.Dispose();
            recorder = null;
            SendVoice(samples);
            return;
        }
        if (transcribing) return;
        if (!Recorder.HasMicrophone) { AddNote("No microphone found."); return; }
        try
        {
            recorder = new Recorder();
            ShowListening(recorder, "Listening… click the mic again to send");
            recorder.Start();
        }
        catch (Exception ex)
        {
            Paths.Log("mic: " + ex);
            recorder?.Dispose();
            recorder = null;
            SetVoiceState(null);
            AddNote("Couldn't open the microphone: " + ex.Message);
        }
    }

    /// Shows that a recording is running (the mic button's, or the hotkey's while it is held), with the input level.
    public void ShowListening(Recorder r, string text = "Listening… release to send")
    {
        listeningTo = r;
        MicGlyph.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x5A));
        SetVoiceState(text);
        r.Level += level => Dispatcher.BeginInvoke(() =>
        {
            if (listeningTo != r) return;
            var a = (byte)Math.Clamp(0x40 + level * 0xBF, 0x40, 0xFF);
            Composer.BorderBrush = new SolidColorBrush(Color.FromArgb(a, 0xD9, 0x77, 0x57));
        });
    }

    /// Transcribes on this machine (downloading the speech model the first time), then sends like typed text.
    public async void SendVoice(float[] samples, IReadOnlyList<Pointing.Sample>? trace = null, int heldMs = 0)
    {
        if (closed) return;
        List<Pointing.Dwell>? dwells = null;
        if (trace != null && pendingCtx is { } shot)
        {
            await shot.WaitForElements(500);
            dwells = Pointing.Dwells(trace, new System.Drawing.Point(shot.CursorX, shot.CursorY));
            if (dwells.Count == 0) dwells = null;
        }
        int pointCount = dwells?.Count ?? 0;
        listeningTo = null;
        MicGlyph.ClearValue(TextBlock.ForegroundProperty);
        Composer.BorderBrush = ComposerBorder;
        var s = Settings.Load();
        var model = Voice.ModelFor(s);
        transcribing = true;
        try
        {
            if (!Voice.IsReady(model))
            {
                SetVoiceState($"Downloading the speech model ({model.Bytes / 1_000_000} MB, only once)…");
                await Voice.EnsureModelAsync(model, new Progress<double>(p => SetVoiceState($"Downloading the speech model (only once)… {p:P0}")),
                                             System.Threading.CancellationToken.None);
            }
            SetVoiceState("Transcribing…");
            var prompt = Voice.PromptFrom(pendingCtx, pendingCtx?.Elements ?? lastScreen?.Elements);
            var text = await Voice.TranscribeAsync(model, samples, prompt, s.VoiceLanguage, System.Threading.CancellationToken.None);
            SetVoiceState(null);
            if (closed) return;
            if (text.Length == 0)
            {
                const string missed = "Didn't catch that. Try again, or type.";
                SetVoiceState(missed);
                await Task.Delay(3500);
                if (voiceState == missed) SetVoiceState(null);
                return;
            }

            bool excuse = TelegramVoice.IsInterrupt(text, out var said);
            var route = RouteVoice(pendingCtx != null, streaming || turnDonePending, acting, IsWorking, OnShift, excuse);
            if (excuse && route == VoiceRoute.Steer) text = said.Length > 0 ? said : "Stop and wait: I want to tell you something.";
            string PointNote() => pointCount == 1 ? "pointed at 1 place" : $"pointed at {pointCount} places";
            // "excuse me Computah, …" while it works and nothing new was captured: interrupt with the rest
            if (route == VoiceRoute.Interrupt)
            {
                LocalInput();
                Interrupt(said.Length > 0 ? said : "Stop and wait: I want to tell you something.", fromTelegram: false);
                return;
            }
            var typed = Input.Text.Trim();
            var full = typed.Length > 0 ? typed + " " + text : text;
            if (route == VoiceRoute.Steer)
            {
                // they held the hotkey to talk while the reply was being written: that's a correction, so it goes now
                CancelNudge();
                DenyPendingApprovals();
                CutReply();
                steered = true;
                AddNote(dwells != null ? $"Steered: the reply was stopped; you {PointNote()}." : "Steered: the reply was stopped.");
            }
            else if (route != VoiceRoute.Park && dwells != null) AddNote($"You {PointNote()} while speaking.");
            if (route != VoiceRoute.Park) { pointDwells = dwells; pointHeldMs = heldMs; }
            if (route is VoiceRoute.Steer or VoiceRoute.SendWithCapture) { spoken = true; Input.Text = full; SendAsIs(); }   // a capture is waiting: send with it
            else if (route == VoiceRoute.Send) { spoken = true; Input.Clear(); Send(full); } // a follow-up
            else { Input.Text = full; Input.CaretIndex = full.Length; }         // busy: leave it to send
        }
        catch (Exception ex)
        {
            Paths.Log("voice: " + ex);
            SetVoiceState(null);
            AddNote("Voice input failed: " + ex.Message);
        }
        finally { transcribing = false; }
    }

    string? voiceState;

    public enum VoiceRoute { Interrupt, Steer, SendWithCapture, Send, Park }

    /// Where a transcript goes. "Excuse me Computah" while it works interrupts; holding the hotkey to talk while a reply
    /// is written (a fresh capture) steers: the reply stops and the words, screen and pointing go at once. Not while
    /// actions run (the hotkey already stops them and the message goes right after) or on a shift.
    internal static VoiceRoute RouteVoice(bool hasCapture, bool replying, bool acting, bool working, bool onShift, bool excuseMe) =>
        // "excuse me" with a fresh capture steers too, so the screen it talks about goes along
        working && excuseMe && hasCapture && replying && !acting && !onShift ? VoiceRoute.Steer
        : working && excuseMe ? VoiceRoute.Interrupt
        : hasCapture && replying && !acting && !onShift ? VoiceRoute.Steer
        : hasCapture ? VoiceRoute.SendWithCapture
        : !replying && !acting ? VoiceRoute.Send
        : VoiceRoute.Park;

    bool steered;   // the next Send is a spoken correction that cut the reply

    void SetVoiceState(string? text)
    {
        voiceState = text;
        UpdatePlaceholder();
        if (Header.Visibility == Visibility.Visible) StatusText.Text = text ?? "";
    }

    void StartSession(string? resume = null, bool refreshInstructions = false)
    {
        var paths = Access().ToList();
        settings = Effective(settings);   // this session's own model/effort, if it has one
        // a (re)started agent may not have the earlier full element lists (new conversation, Claude Code compaction):
        // the next capture sends full lists again
        Record?.Screen.ForgetBases();
        session = agent.BuiltIn
            ? new BuiltinSession(settings, agent, resume ?? resumeId, paths) { Job = shellJob ??= new ShellJob() }
            : agent.Id == "codex" ? new CodexSession(settings, agent, resume ?? resumeId, refreshInstructions, paths)
            // Claude Code's new conversation: a branch forked from the session's trunk (made when its first message goes)
            : new AgentSession(settings, agent, resume ?? resumeId, refreshInstructions, paths,
                               forkFrom: (resume ?? resumeId) == null ? ForkFromTrunk(settings) : null, branchNote: ChatBranchNote,
                               ownSession: () => Record?.Id);
        session.LogName = () => LogName?.Invoke() ?? "session";
        RegisterControl();   // Claude Code's computah_control (Computah's MCP server) runs here
        if (session is BuiltinSession bs)
        {
            var mine = bs;
            bs.ListenOwner = () => Record?.Id;
            bs.Canvas = text => Dispatcher.InvokeAsync(() => session == mine ? CanvasFromTool(text)
                : Task.FromResult(("[Computah] Not done: this session was replaced.", true))).Task.Unwrap();
            bs.Control = text => Dispatcher.InvokeAsync(() => session == mine ? ControlFromTool(text)
                : Task.FromResult(new BuiltinSession.ControlResult("[Computah] Not run: this session was replaced.", new(), true))).Task.Unwrap();
        }
        session.Approve = (title, detail) => Dispatcher.Invoke(() => AskApproval(title, detail));
        startedPaths = string.Join("|", paths);
        var me = session; // a stopped (replaced) session's late events are ignored
        session.Text += t =>
        {
            if (session != me) return;
            lastAgentActivity = DateTime.Now;
            var tags = new List<HintTag>();
            var shown = hintFilter.Feed(t, tags);
            lock (gate) pending.Append(shown);
            if (shown.Length > 0 && call != null) Dispatcher.BeginInvoke(() => { if (session == me) SpeakReply(shown); });
            if (shown.Length > 0) Dispatcher.BeginInvoke(Drain);
            if (tags.Count > 0) Dispatcher.BeginInvoke(() =>
            {
                if (session != me) return;
                var hints = tags.Where(x => x.Name == "hint").ToList();
                if (hints.Count > 0) ShowHints(hints);
                var mocks = tags.Where(x => x.Name == "mockup").ToList();
                if (mocks.Count > 0) ShowMockups(mocks);
                var canvasTags = tags.Where(x => x.Name.StartsWith("canvas-")).ToList();
                if (canvasTags.Count > 0) ApplyCanvasTags(canvasTags);
                historyAsks.AddRange(tags.Where(x => x.Name == "imagination-history"));   // answered when the turn ends
                turnActions.AddRange(tags.Where(x => x.Name == "action"));
                if (tags.Any(x => x.Name == "request-control")) turnWantsControl = true;
                if (tags.LastOrDefault(x => x.Name == "work-for") is { } plan) WorkFor(plan);
                if (tags.Any(x => x.Name == "wait-for-more")) { turnWaits = true; CallWaitsForMore(); }
                turnAccess.AddRange(tags.Where(x => x.Name == "request-access"));
                foreach (var t in tags.Where(x => x.Name == "send-to-phone")) SendToPhone?.Invoke(t); // Telegram delivers it
            });
        };
        session.ContextTokens += n => Dispatcher.BeginInvoke(() => { if (session == me) OnContextTokens(n); });
        session.Status += s => Dispatcher.BeginInvoke(() =>
        {
            if (session != me) return; lastAgentActivity = DateTime.Now; if (streaming) StatusText.Text = s;
            if (canvasReply != null && Record is { } cr) CanvasBoard.For(cr).Caption("Agent: " + s);   // the canvas waiting on it sees what it's doing
        });
        session.ToolUsed += (name, detail) => Dispatcher.BeginInvoke(() => { if (session != me) return; turnTools++; lastAgentActivity = DateTime.Now; AddCommandLine(name, detail); ToolUsed?.Invoke(name, detail); RetrySteer(); TrySendWrapUp(); });
        if (session is ICommandGate cg)
        {
            cg.Away = command => Dispatcher.Invoke(() => AwayNote(command));
            cg.CommandModeOverride = commandModeOverride;
        }
        session.FileChanged += c => Dispatcher.BeginInvoke(() => { if (session == me) ShowChange(c); });
        session.TurnDone += (err, msg) =>
        {
            if (session != me) return;
            var rest = hintFilter.Flush();
            if (rest.Length > 0) lock (gate) pending.Append(rest);
            Dispatcher.BeginInvoke(() =>
            {
                if (session != me) return;           // replaced meanwhile (interrupt, Stop): not this turn's end
                if (err) Record?.Screen.ForgetBases(); // the list sent with this turn may never have reached the model
                doneInfo = (err, msg);
                sendFailures = 0;                    // the agent answered: it can be reached
                cancelPending = false;
                // steered words the agent never took in: first in line for the next message, never lost
                if (me.TakeUntaken() is { Count: > 0 } back) stepIns.InsertRange(0, back.Select(StripSteerHeader));
                if (rest.Length > 0) SpeakReply(rest);
                SpeakReplyEnd();
                turnDonePending = true;
                Drain();
                if (!turnWaits) TurnFinished?.Invoke();   // a turn that only waits for more isn't an answer (the learner, the dock)
                // a reply made only of tags (a bake, an icon) would look empty here: say what it did
                if (!err && turnDid.Count > 0)
                {
                    string said; lock (gate) said = (ReplyText + pending).Trim();
                    if (said.Length == 0) AddNote("Done: " + string.Join(", ", turnDid) + ".");
                }
                FinishCanvasReply(err, msg);
                if (!err && me is BuiltinSession { LastTurnCapped: true })
                    AddContinueCard($"Paused after {BuiltinSession.MaxSteps} steps", "It may not be finished.", "Keep going",
                        "[Computah] The user said keep going: carry on with the task where you left off.");
                if (!err) AnswerHistoryAsks();
                if (Hooks.Any(Hooks.TurnEnd))
                    _ = Hooks.RunAsync(Hooks.TurnEnd, new() { ["session"] = Record?.Title, ["agent"] = agent.Name, ["failed"] = err ? "1" : "0",
                                                              ["error"] = msg, ["reply"] = ReplyText }, ReplyText, HookDir());
            });
        };
    }

    // ---------- hotkey entry points ----------

    /// A new capture for this conversation. Replaces any attachments that weren't sent yet.
    public void AttachContext(CapturedContext ctx, int hotkey)
    {
        ShowStarters(ctx);
        if (pendingCtx != null && pendingCtx != ctx) pendingCtx.DiscardScreenshot(); // replaced before it was sent
        pendingCtx = ctx;
        pendingHotkey = hotkey;
        contextReady = false;
        sendRequested = false;
        spoken = steered = false;   // a spoken message parked for the capture this replaces doesn't carry over
        pointDwells = null;

        attachments.Clear();
        Attachments.Children.Clear();
        BuildAttachments(ctx);
        Attachments.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaceholder();

        anchorX = ctx.CursorX; anchorY = ctx.CursorY;
        var wa = WF.Screen.FromPoint(new System.Drawing.Point(anchorX, anchorY)).WorkingArea;
        anchorBelow = anchorY < wa.Top + wa.Height * 0.55;
        if (IsLoaded && !userMoved) PlaceNearCursor();
    }

    /// Open (or bring back) this conversation next to a screen point, focused and ready to type. No capture.
    public void ShowFocused(int x, int y)
    {
        if (!IsVisible || !userMoved)
        {
            anchorX = x; anchorY = y;
            var wa = WF.Screen.FromPoint(new System.Drawing.Point(x, y)).WorkingArea;
            anchorBelow = y < wa.Top + wa.Height * 0.55;
        }
        UpdatePlaceholder();
        if (!IsVisible) Show();
        else if (!userMoved) PlaceNearCursor();
        Native.ForceForeground(new WindowInteropHelper(this).Handle);
        Activate();
        Input.Focus();
        Scroller.ScrollToEnd();
    }

    /// Pressing the same hotkey again while its capture is still unsent means "send it".
    public bool CanSendAsIs(int hotkey) => !closed && pendingCtx != null && pendingHotkey == hotkey;

    /// First Look: starter chips for the app in front, while the person's first messages last.
    void ShowStarters(CapturedContext ctx)
    {
        Starters.Children.Clear();
        Starters.Visibility = Visibility.Collapsed;
        // the first few messages after install, and always on the tour's practice page
        if (HasConversation || Settings.Load().OnboardingTurns <= 0 && !FirstLook.IsPractice(ctx.WindowTitle)) return;
        foreach (var text in FirstLook.Starters(ctx.ProcessName, ctx.WindowTitle))
        {
            var chip = new Button
            {
                Content = new TextBlock { Text = text, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEE)), TextWrapping = TextWrapping.Wrap },
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0x5C, 0xE1, 0xFF)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 0x5C, 0xE1, 0xFF)),
                BorderThickness = new Thickness(1), Padding = new Thickness(9, 4, 9, 5), Margin = new Thickness(2, 2, 4, 2), Cursor = Cursors.Hand, Focusable = false,
            };
            var t = text;
            chip.Click += (_, _) => { Input.Text = t; SendAsIs(); };
            Starters.Children.Add(chip);
        }
        Starters.Visibility = Visibility.Visible;
    }

    public void SendAsIs()
    {
        if (!contextReady || streaming || acting) { sendRequested = true; return; } // the text stays in the input meanwhile
        sendRequested = false;
        var text = Input.Text;
        Input.Clear();
        Send(text);
    }

    /// Called once the selected text has been grabbed (or skipped) for this capture.
    public async void ContextReady(CapturedContext ctx)
    {
        if (closed || ctx != pendingCtx) return;
        // the element list makes clicks exact (and voice transcripts better): give a slow window a moment to answer
        await ctx.WaitForElements(800);
        if (closed || ctx != pendingCtx) return;
        contextReady = true;
        if (ctx.SelectedText != null)
            AddAttachment("selection", "Selection", null, Preview(ctx.SelectedText), "", "Selection",
                          at: attachments.Count > 0 && attachments[0].Kind == "screen" ? 1 : 0);
        UpdatePlaceholder();

        if (!acting) // never take the keyboard while actions are typing into another app
        {
            Native.ForceForeground(new WindowInteropHelper(this).Handle);
            Activate();
            Input.Focus();
        }

        if (sendRequested) SendAsIs();
    }

    // ---------- attachments ----------

    void BuildAttachments(CapturedContext ctx)
    {
        var sightLabel = ctx.Sight switch { "narrow" => "Screen (narrow)", "blurry" => "Screen (blurry)", "none" => "Screen (elements only)", _ => "Screen" };
        AddAttachment("screen", sightLabel, ScreenChip(ctx), $"{sightLabel}: what the agent sees (tray menu > Sight)\n{ctx.ScreenshotPath}", open: ctx.ScreenshotPath);
        if (ctx.HasClipboard)
        {
            string label = ctx.ClipboardText != null ? "Clipboard"
                         : ctx.ClipboardImageJpeg != null ? "Clipboard image" : $"{ctx.ClipboardFiles.Count} file(s)";
            string tip = ctx.ClipboardText != null ? Preview(ctx.ClipboardText) : string.Join("\n", ctx.ClipboardFiles);
            AddAttachment("clipboard", label, null, tip, "", label);
        }
    }

    static FrameworkElement ScreenChip(CapturedContext ctx) => new Border
    {
        Width = 34, Height = 22, CornerRadius = new CornerRadius(4),
        Background = new ImageBrush(Thumbnail(ctx.FullJpeg)) { Stretch = Stretch.UniformToFill },
        BorderBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
    };

    void AddAttachment(string kind, string label, FrameworkElement? visual, string? tip,
                       string? glyph = null, string? text = null, int? at = null, string? open = null, string? image = null,
                       string? path = null, string? refId = null)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        if (visual != null) sp.Children.Add(visual);
        else sp.Children.Add(new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 12, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) });
        sp.Children.Add(new TextBlock { Text = text ?? label, FontSize = 12, Foreground = Fg, Margin = new Thickness(6, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center });

        var x = new TextBlock
        {
            Text = "", FontFamily = Icons, FontSize = 9, Foreground = Muted, Margin = new Thickness(7, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand, ToolTip = "Remove (Backspace)",
        };
        sp.Children.Add(x);

        var chip = new Border
        {
            Child = sp, CornerRadius = new CornerRadius(8), Background = ChipBg,
            Padding = new Thickness(3, 3, 6, 3), Margin = new Thickness(0, 0, 4, 4), Height = 30,
        };
        if (!string.IsNullOrEmpty(tip)) chip.ToolTip = tip;
        if (open != null) chip.MouseLeftButtonUp += (_, e) => { if (!e.Handled) Open(open); };

        var a = new Attachment(kind, label, chip, image, path, refId);
        x.MouseLeftButtonUp += (_, e) => { e.Handled = true; RemoveAttachment(a); };
        int i = Math.Clamp(at ?? attachments.Count, 0, attachments.Count);
        attachments.Insert(i, a);
        Attachments.Children.Insert(i, chip);
        Attachments.Visibility = Visibility.Visible;
    }

    void RemoveAttachment(Attachment a)
    {
        attachments.Remove(a);
        Attachments.Children.Remove(a.Chip);
        if (attachments.Count == 0) Attachments.Visibility = Visibility.Collapsed;
        if (a.Path != null) { sharedPaths.Remove(a.Path); Changed?.Invoke(); } // un-share before it was ever sent
        UpdatePlaceholder();
        Input.Focus();
    }

    /// Files/folders dropped on the bubble or the Computah button: give this session access and show a tag for each.
    public void ShareFiles(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            string p;
            try { p = System.IO.Path.GetFullPath(raw); } catch { continue; }
            bool isDir = System.IO.Directory.Exists(p);
            if (!isDir && !System.IO.File.Exists(p)) continue;
            if (attachments.Any(x => x.Path != null && string.Equals(x.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            if (!sharedPaths.Contains(p, StringComparer.OrdinalIgnoreCase)) sharedPaths.Add(p);

            var name = System.IO.Path.GetFileName(p.TrimEnd('\\', '/'));
            if (name.Length == 0) name = p;
            AddAttachment("file", name, null, p + (isDir ? "\n(folder)" : ""), isDir ? "" : "",
                          name.Length > 24 ? name[..22] + "…" : name, path: p);
        }
        Attachments.Visibility = attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePlaceholder();
        Changed?.Invoke();
    }

    readonly HashSet<string> tipsShownHere = new();
    int changesTurn = -1, changesInTurn;   // tracked file changes of the current request (for the Undo this turn tip)

    /// A power worth naming right now (Tips.cs), counted the first time this bubble shows it.
    string? TipNow()
    {
        if (closed || Input.Text.Length > 0) return null;
        var s = Settings.Load();
        if (!s.Tips) return null;
        var state = new Tips.State(
            Replying: streaming, VoiceOn: s.Voice,
            ReplayableNumbers: current != null && numbered.TryGetValue(current, out var byNo) && byNo.Count > 0,
            ApprovalMarks: approvalMarks != null,
            TurnChangedFiles: changesTurn == turnNo && changesInTurn >= 2,
            Onboarding: s.OnboardingTurns > 0, OnShift: OnShift, Remote: RemoteDriven);
        if (Tips.Next(state, s.TipsSeen, tipsShownHere) is not { } tip) return null;
        if (IsVisible && tipsShownHere.Add(tip.Id))
        {
            s.TipsSeen[tip.Id] = (s.TipsSeen.TryGetValue(tip.Id, out var n) ? n : 0) + 1;
            s.Save();
        }
        return tip.Text;
    }

    void UpdatePlaceholder()
    {
        if (voiceState != null) Placeholder.Text = voiceState; // listening / downloading / transcribing
        else if (attachments.Count > 0) Placeholder.Text = "Ask, or just press Enter";
        else if (TipNow() is { } tip) Placeholder.Text = tip;
        else if (HasConversation) Placeholder.Text = "Ask a follow-up…";
        else Placeholder.Text = $"Ask {agent.Name}…";
        Placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- sending ----------

    /// The capture's UI element list as its own text block: stable numbers, and changes only when settings.screenDiff
    /// is on (see ScreenMemory). Renumbers ctx.Elements, so call it before building the ScreenMap.
    string? ElementList(CapturedContext ctx)
    {
        if (Record != null) return Record.Screen.Describe(ctx, Settings.Load().ScreenDiff);
        return ctx.Elements is { } ui ? UiElements.Describe(ui, ctx.Monitor, ctx.FullW, ctx.FullH) : null;
    }

    void Send(string text)
    {
        Starters.Visibility = Visibility.Collapsed;
        text = text.Trim();
        if (streaming || acting || closed) return;
        var ctx = pendingCtx;
        if (text.Length == 0 && attachments.Count == 0) return;
        // First Look: the person's own first messages at the bubble (not Telegram, not a shift's task) get a short
        // answer that points at their real screen
        var onboarding = Settings.Load();
        if (onboarding.OnboardingTurns > 0 && text.Length > 0 && !startingShift && !OnShift && !RemoteDriven)
        {
            AddReport("[Computah]" + FirstLook.PromptFor(onboarding.OnboardingTurns, Profile.Load().Name.Trim(), onboarding.OnboardingTurns == FirstLook.Turns));
            Paths.Log($"first-look: turn {FirstLook.Turns - onboarding.OnboardingTurns + 1} ({ctx?.ProcessName ?? "no capture"})");
            onboarding.OnboardingTurns--;
            onboarding.Save();
        }
        autoTurns = 0; blocksThisRound = blockStepsThisRound = 0;
        followThroughs = 0;   // the person spoke: follow-through starts over
        if (text.Length > 0 && !startingShift) { sizedThisMessage = false; lastAsked = text; }
        turnNo++;   // a new request: its file changes are one turn for "Undo this turn"
        historyRounds = 0;   // the person spoke: the agent may look up imagination history again
        EndLoop(); // a new message from the user starts a new loop
        loopSawTab = false;

        var blocks = new List<object>();
        string body = text.Length > 0 ? text
                    : ctx != null ? settings.Instruction
                    : attachments.Any(a => a.Path != null) ? "Take a look at what I shared and tell me briefly what it is and anything that stands out."
                    : attachments.Any(a => a.Kind == "imagination") ? "What do you think of this imagination? Suggest how to make it better."
                    : "Look at the pasted image(s) and help with what I most likely need. Be concise.";
        string? attachLine = attachments.Count > 0 ? string.Join(" · ", attachments.Select(a => a.Label)) : null;
        // "Chat about this" on an imagination: say which one (and where it is now)
        if (ImaginationNote(attachments.Where(a => a.Kind == "imagination" && a.Ref != null).Select(a => a.Ref!).ToList()) is { } about)
            body = about + "\n\n" + body;
        string? pointedText = null;
        var pastedImages = attachments.Where(a => a.Image != null).Select(a => a.Image!).ToList();

        if (ctx != null)
        {
            ctx.IncludeScreen = attachments.Any(a => a.Kind == "screen");
            if (!ctx.IncludeScreen) ctx.DiscardScreenshot();
            var elementList = ctx.IncludeScreen ? ElementList(ctx) : null; // renumbers the elements: before ScreenMap
            // where they pointed while speaking, with the element numbers the agent now has
            if (spoken && pointDwells != null) pointedText = Pointing.Describe(pointDwells, ctx, pointHeldMs);
            if (ctx.IncludeScreen) { lastScreen = new ScreenMap(ctx); KeepShot(ctx); screenCaller = "own"; }
            if (ActionRunner.TakesKeys(ctx.ForegroundHwnd)) lastTarget = ctx.ForegroundHwnd;
            ctx.IncludeSelection = attachments.Any(a => a.Kind == "selection");
            ctx.IncludeClipboard = attachments.Any(a => a.Kind == "clipboard");
            blocks.AddRange(ctx.ImageBlocks());
            if (elementList != null) blocks.Add(new { type = "text", text = elementList });
            body = ctx.ContextText() + "\n\n" + body;
            pendingCtx = null;
        }
        if (pastedImages.Count > 0)
        {
            blocks.AddRange(pastedImages.Select(Img.Block));
            body = $"[The user pasted {pastedImages.Count} image(s); they are the last image(s) attached to this message.]\n\n" + body;
        }
        var files = attachments.Where(a => a.Path != null).Select(a => a.Path!).ToList();
        if (files.Count > 0)
        {
            var list = string.Join("\n", files.Select(p => $"- {p}{(System.IO.Directory.Exists(p) ? "  (folder)" : "")}"));
            var how = agent.SupportsSharedPaths
                ? "You have read access to them: use your file tools (read, list, search) on these exact paths."
                : "Try to open them with your file tools using these exact paths.";
            body = $"[Computah] The user shared these with you. {how}\n{list}\n\n" + body;
        }
        attachments.Clear();
        Attachments.Children.Clear();
        Attachments.Visibility = Visibility.Collapsed;
        if (OnShift && text.Length > 0 && !startingShift) { body = StepInHeader() + "\n\n" + body; CancelNudge(); }
        if (pendingReport != null) { body = pendingReport + "\n\n" + body; pendingReport = null; }
        if (spoken && text.Length > 0)
            body = (OnCall ? CallSaidNote : "[Computah: the user said this aloud; it was transcribed on their machine, so expect small recognition errors.]") + "\n\n" + body;
        if (spoken && text.Length > 0 && pointedText != null) body = pointedText + "\n\n" + body;
        if (steered && text.Length > 0)
            body = "[Computah] The user INTERRUPTED you by speaking: your reply was cut off (tools that already ran did run). " +
                   "Their message comes first; follow it, then carry on only if it still makes sense.\n\n" + body;
        spoken = false;
        steered = false;
        pointDwells = null;
        if (UndoNews() is { } undo) body = undo + "\n\n" + body;
        if (SessionContext?.Invoke() is { } sc && (sc != sentContext || session == null || SessionId == null))
        {
            body = sc + "\n\n" + body;
            sentContext = sc;
        }
        if (PeekWindow.DescribeOpen(this) is { } cards) body = cards + "\n\n" + body;
        if (MockupReport() is { } mocks) body = mocks + "\n\n" + body;   // where the person put the mockups
        if (text.Length > 0 && !startingShift && !OnShift) body += FollowThrough.Reminder;   // size it first (a plan if it deserves time)
        // "imagine …" at the chat: a placeholder at the pointer, the chat steps aside (BubbleWindow.Imagine.cs)
        bool imagine = AsksToImagine(text) && !startingShift && !OnShift && !RemoteDriven && !OnCall && Board != null;
        if (imagine) body = ImagineNote + "\n\n" + body;
        blocks.Add(new { type = "text", text = body });
        Dispatch(blocks, text, attachLine, text.Trim().Length > 0 ? text.Trim() : null);
        if (imagine && streaming) StartImagining(text);
    }

    /// Shows the user's side of the turn and sends it to the agent.
    int sentCount; // messages sent to the agent: approval cards from before a newer message expire

    // A message that arrives while a reply streams or actions run (an old card's button, a voice transcript...) waits
    // for the turn to end: sending it now would restart or interleave with the running turn.
    readonly List<(List<object> Blocks, string Text, string? Attach, string? Request)> queue = new();
    bool HasQueued => queue.Count > 0;

    /// request: the person's own words when this message is a request of theirs (branchingContext judges and records
    /// it); null for everything Computah sends on its own (screens, notes, nudges, history answers).
    void Dispatch(List<object> blocks, string userText, string? attachLine, string? request = null)
    {
        // a tool's confirmation card waiting: the person wrote instead of clicking, which answers it
        if (request != null && toolCard is { Task.IsCompleted: false } waitingCard) { toolCardAnswered = true; waitingCard.TrySetResult(false); }
        // a conversation past the size limit starts over from a text copy before this message (BubbleWindow.Model.cs)
        if (!streaming && !acting && attachLine != RetryMark && AutoCompactDue()) Compact(auto: true);
        // its cache expired (a pause of an hour or more): merge from the text copy instead of writing it all again
        else if (attachLine != RetryMark && ColdMergeDue(contextTokens, DateTime.Now - lastCall, HasConversation, streaming || acting, agent.Id))
            Compact(auto: true, why: $"Back after {Ago(DateTime.Now - lastCall)} to a {contextTokens / 1000}k-token conversation whose cache had expired: " +
                                     "it merged first, so this message doesn't write the whole conversation again.");
        // only the person's chosen agent ever runs: a conversation started with another one goes to the chosen agent
        // first (with the conversation so far), whatever is sending it (the person, Telegram, a shift, decisions…)
        if (!streaming && !acting && UseChosenAgent() is { } refused)
        {
            DropReplies(new[] { blocks }, refused);
            AddNote(refused);
            if (userText.Trim().Length > 0 && Input.Text.Trim().Length == 0) Input.Text = userText;   // their words aren't lost
            if (RemoteDriven) AssistantReplied?.Invoke("⚠ " + refused);
            return;
        }
        // notes for the agent that no caller has delivered yet ride with this message (whichever path sends it)
        if (pendingReport != null) { blocks = new List<object>(blocks); blocks.Insert(0, new { type = "text", text = pendingReport }); pendingReport = null; }
        // a control block waiting on its approval card: a new message to the agent ends it (its steps never ran)
        if (block is { } waiting && !acting)
        {
            CancelBlock();
            blocks = new List<object>(blocks);
            blocks.Insert(0, new { type = "text", text = $"[Computah] Control block {waiting.Id} ({waiting.Task}) was stopped because a new message came in; its pending steps did not run." });
        }
        bool retryWaiting = queue.Count > 0 && queue[0].Attach == RetryMark && attachLine != RetryMark;
        if (streaming || acting || retryWaiting) { queue.Add((blocks, userText, attachLine, request)); return; } // in order, none dropped
        sentCount++;
        ClearApprovalMarks();   // a newer message: a waiting card has expired
        lastExchange = lastCall = DateTime.Now;
        UpdateShiftChip();
        // The control permission changed since this agent started: restart it (same conversation) so it knows.
        // The control permission or the shared files changed since this agent started: restart it
        // (same conversation) so it has the right instructions and file access.
        var nowSettings = Effective(Settings.Load());
        // ...or its model / thinking level changed (tray, settings.json, Telegram /meta): the next message uses the new one
        bool modelChanged = nowSettings.ModelFor(agent.Id) != settings.ModelFor(agent.Id) ||
                            nowSettings.ThinkingFor(agent.Id) != settings.ThinkingFor(agent.Id);
        if (session != null && !session.IsAlive) RestartSession(); // its process died (crash, sign-in…): same conversation, new process
        if (session != null && (nowSettings.EffectiveControl != settings.EffectiveControl || nowSettings.UltraTrust != settings.UltraTrust ||
                                modelChanged || string.Join("|", Access()) != startedPaths))
            RestartSession();
        if (session == null)
        {
            settings = nowSettings; // a session started now (or again after Stop) gets the current settings, model included
            try { StartSession(); }
            catch (Exception ex)
            {
                Expand();
                if (attachLine != RetryMark) AddUserBubble(userText, attachLine);   // shown and kept now: the retry won't show it again
                AddError($"Couldn't start {agent.Name}: " + ex.Message);
                DispatchFailed(blocks, userText, attachLine, request);
                return;
            }
        }

        Expand();
        bool firstMessage = !HasConversation;
        if (attachLine != RetryMark) AddUserBubble(userText, attachLine); // a retry was shown already
        NewReplyPieces();
        current = MakeText("", Fg);
        current.Margin = new Thickness(0, 4, 0, 8);
        Messages.Children.Add(current);
        UpdatePlaceholder();

        SetStreaming(true);
        StatusText.Text = "Thinking… (Ctrl+Enter interrupts)";
        hintFilter.Reset();
        turnActions.Clear();
        turnWantsControl = false;
        turnAccess.Clear();
        turnTools = 0;
        turnDid.Clear();
        turnWaits = false;
        CallTurnStarted();
        lastAgentActivity = DateTime.Now;
        hintTurn++;
        if (session is BuiltinSession bs) bs.LongCache = !OnShift;   // chatting: 1-hour prompt cache (BuiltinSession.LongCache)
        // a mini chat waiting for THIS message's answer (its marker rode along, through the queue if any): this turn's
        // reply goes to it. A turn that carries on by itself (actions, look-ups) keeps the earlier one waiting.
        var sentBlocks = blocks;
        if (TakeReply(blocks) is { } replyHere)
        {
            if (canvasReply != null) ResolveReply(LastWords());   // an older one still waiting: what was said so far
            canvasReply = replyHere;
            replyCarried = false;
        }
        // a carried answer goes on only into the loop's own follow-ups (a look, a history answer), not into a message
        // the person typed meanwhile (it comes from the queue)
        else if (canvasReply != null && (!replyCarried || fromQueue)) ResolveReply(LastWords());
        else replyCarried = false;
        blocks = WithoutReply(blocks);
        // the person's session_start / user_message hooks run first (BubbleWindow.HookRun.cs)
        if (attachLine != RetryMark && (Hooks.Any(Hooks.UserMessage) || (firstMessage && Hooks.Any(Hooks.SessionStart))))
        {
            _ = SendAfterHooks(blocks, userText, attachLine, firstMessage, session!, request);
            Scroller.ScrollToEnd();
            return;
        }
        // the person's own words: a request (branchingContext decides on it); Computah's messages carry none
        try { session!.NextRequest = request; session!.HoldBranch = HoldsBranch; session!.Send(blocks); }
        catch (Exception ex)
        {
            SetStreaming(false);
            AddError($"Lost connection to {agent.Name}: " + ex.Message);
            session?.Dispose(); session = null;
            DispatchFailed(KeepReplyForRetry(blocks), userText, attachLine, request);
        }
        Scroller.ScrollToEnd();
    }

    /// The agent couldn't be started or reached. On a shift the message is kept (first in line) and retried with the
    /// error back-off, so nothing it carried is lost and the shift doesn't stall; otherwise what else was waiting goes on.
    void DispatchFailed(List<object> blocks, string userText, string? attachLine, string? request = null)
    {
        // The whole message (notes, screenshot, context) waits first in line and is retried with a growing delay, once
        // per failure (the retry timer is the only thing that resends it). A shift retries for as long as it runs;
        // otherwise after 3 tries the typed text goes back in the box (and a phone that sent it is told).
        bool keepTrying = OnShift || shiftReportDue;
        sendFailures++;
        if (keepTrying || sendFailures <= 3)
        {
            queue.Insert(0, (blocks, userText, RetryMark, request)); // the typed text is kept: it goes back in the box if this gives up
            if (keepTrying) { shiftErrors++; lastShiftStepFailed = true; }
            var wait = keepTrying ? ShiftDelay(true, shiftErrors, 0) : TimeSpan.FromSeconds(10 * sendFailures);
            shiftWaiting = keepTrying ? $"couldn't reach the agent; retrying at {DateTime.Now + wait:HH:mm:ss}" : null;
            AddNote($"Couldn't reach {agent.Name}: trying again at {DateTime.Now + wait:HH:mm:ss}.");
            RetryQueueLater(wait);
            return;
        }
        sendFailures = 0;
        var typed = userText;
        if (typed.Length > 0 && Input.Text.Trim().Length == 0)
        {
            Input.Text = typed;
            Input.CaretIndex = typed.Length;
        }
        AddNote(typed.Length > 0 ? "Not sent after 3 tries: your message is back in the box. Press Enter to try again."
                                 : "Not sent after 3 tries.");
        DropReplies(new[] { blocks }, "Couldn't reach the agent after 3 tries.");
        var text = TextOf(blocks);
        foreach (var d in Decisions.Where(d => d.Status == "changed" && d.Delivered && text.Contains($"- {d.Id} (")))
            d.Delivered = false;
        // the notes it carried aren't lost either (access granted, workspace added, what was said meanwhile…)
        foreach (var part in blocks.Select(b => TextOf(new List<object> { b })).Where(t => t.Length > 0))
        {
            var note = (typed.Length > 0 ? part.Replace(typed, "") : part).Trim();
            if (note.StartsWith("[Computah]")) AddReport(note);
        }
        if (RemoteDriven) AssistantReplied?.Invoke($"⚠ Couldn't reach {agent.Name} after 3 tries: your message wasn't sent. Try again in a moment.");
        else TellPaused($"it couldn't reach {agent.Name} after 3 tries (the message is back in the input box)");
    }

    string? commandModeOverride; // "Run, and stop asking" for this conversation

    const string RetryMark = "\u0001retry"; // a queued resend of a message already shown
    int sendFailures;                         // failed sends in a row (reset when a turn starts)

    /// Sends what's waiting after a delay (a start or send just failed: give it a moment).
    void RetryQueueLater(TimeSpan delay)
    {
        CancelNudge();
        nudgeTimer = new System.Windows.Threading.DispatcherTimer { Interval = delay };
        nudgeTimer.Tick += (_, _) => { CancelNudge(); SendQueued(); };
        nudgeTimer.Start();
    }

    void Expand()
    {
        Header.Visibility = Visibility.Visible;
        Scroller.Visibility = Visibility.Visible;
        Composer.Margin = new Thickness(10, 6, 10, 10);
    }

    void SetStreaming(bool on)
    {
        streaming = on;
        Dispatcher.BeginInvoke(UpdatePlaceholder);   // a tip may fit now (or no longer)
        SendBtn.IsEnabled = !on || OnShift; // on a shift you can step in while it works
        if (on)
            Dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(550))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        else
            Dot.BeginAnimation(OpacityProperty, null);
        Changed?.Invoke();
    }

    // Smooth typing: drain the received text a little each frame, faster when there's a backlog.
    void OnFrame(object? sender, EventArgs e)
    {
        string? chunk = null;
        bool empty;
        lock (gate)
        {
            int len = pending.Length;
            if (len > 0)
            {
                int n = len <= 3 ? len : Math.Max(3, len / 7);
                if (n < len && char.IsHighSurrogate(pending[n - 1])) n++;
                chunk = pending.ToString(0, n);
                pending.Remove(0, n);
            }
            empty = pending.Length == 0;
        }

        if (chunk != null && current != null)
        {
            bool atBottom = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 4;
            // a piece after a command starts at its first word; words after a command mean it has finished
            if (earlierPieces.Count > 0 && current.Text.Length == 0) chunk = chunk.TrimStart();
            if (runningDots.Count > 0 && chunk.Trim().Length > 0) CommandsSettled();
            current.AppendText(chunk);
            if (atBottom) Scroller.ScrollToEnd();
        }
        else if (empty && turnDonePending)
        {
            turnDonePending = false;
            FinishTurn();
        }
        else if (empty && !turnDonePending) StopDrain(); // nothing waiting: stop redrawing every frame
    }

    bool draining;

    /// Starts the per-frame text drain (OnFrame) while text or the end of a turn is waiting.
    void Drain()
    {
        if (draining || closed) return;
        draining = true;
        CompositionTarget.Rendering += OnFrame;
        // WPF may stop rendering (locked workstation, minimized remote desktop): a timer drains too, so turns still end
        drainTimer ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(120), System.Windows.Threading.DispatcherPriority.Background,
                                                                    (_, _) => OnFrame(null, EventArgs.Empty), Dispatcher);
        drainTimer.Start();
    }

    System.Windows.Threading.DispatcherTimer? drainTimer;

    void StopDrain()
    {
        if (!draining) return;
        draining = false;
        CompositionTarget.Rendering -= OnFrame;
        drainTimer?.Stop();
    }

    void FinishTurn()
    {
        // the prompt cache's hour runs from the turn's last model call (each one renews it), not from when the message
        // was sent: a long turn keeps it warm that much longer (BubbleWindow.Cold: no fresh start while it's warm)
        lastExchange = lastCall = DateTime.Now;
        SetStreaming(false);
        CommandsSettled();
        DropEmptyLastPiece();
        BranchTurnDone();
        StatusText.Text = "";
        if (doneInfo.err)
        {
            if (current != null && current.Text.Length == 0) Messages.Children.Remove(current);
            AddError(doneInfo.msg ?? "Something went wrong.");
            ReportReply("⚠ " + (doneInfo.msg ?? "Something went wrong."));
        }
        else if (current != null && turnWaits && ReplyText.Length == 0)
        {
            // only <wait-for-more/>: the agent is listening, not answering (no bubble, nothing in History)
            Messages.Children.Remove(current);
            current = null;
        }
        else if (current != null && (followingThrough || OnShift) && FollowThrough.IsDone(ReplyText))
        {
            // the follow-through note's "nothing left": not shown, not kept
            Messages.Children.Remove(current);
            foreach (var piece in earlierPieces) Messages.Children.Remove(piece);
            earlierPieces.Clear();
            current = null;
        }
        else if (current != null)
        {
            // hint tags often sat on their own line: drop the blank lines they leave behind
            foreach (var piece in earlierPieces.Append(current))
                piece.Text = System.Text.RegularExpressions.Regex.Replace(piece.Text, @"[ \t]*\n[ \t]*\n(?:[ \t]*\n)+", "\n\n").Trim();
            if (FollowThrough.EndsDone(current.Text, out var words)) current.Text = words;   // the closing [done] isn't for the person
            History.Add(new Turn(false, HintFilter.WithoutNumerals(ReplyText), null));   // the numbers only mean something next to live hints
            ReportReply(ReplyText);
        }
        if (IsActive) Input.Focus();
        Changed?.Invoke();

        // Actions / control requests from this reply.
        var acts = turnActions.ToList();
        if (acts.Count == 0 && !doneInfo.err && current != null && ReplyText is { } shownText && HintFilter.UnclosedFenceHidesActions(shownText))
            AddReport("[Computah] Your last reply opened a code block (```) that never closed, so the action tags after it were shown as " +
                      "text and nothing ran. Write action tags outside code blocks.");
        var wires = acts.Where(a => (a.Get("type") ?? "").Equals("tripwire", StringComparison.OrdinalIgnoreCase)).ToList();
        if (wires.Count > 0) { acts = acts.Except(wires).ToList(); _ = ArmTripwires(wires); }
        bool wantsControl = turnWantsControl;
        var access = turnAccess.ToList();
        turnActions.Clear();
        turnWantsControl = false;
        turnAccess.Clear();
        if (!doneInfo.err)
        {
            if (access.Count > 0) AddAccessCard(access);
            var now = Settings.Load();
            var mode = now.EffectiveControl;
            if (acts.Count > 0)
            {
                // UltraTrust: no confirmation cards at all
                var risky = now.UltraTrust ? new List<string>() : ActionSafety.Reasons(acts, lastScreen, lastTarget, ref loopSawTab);
                if (loopStop?.Pressed == true) StopLoop();                     // Esc while the agent was thinking
                else if (mode == "on" && risky.Count == 0) _ = RunActions(acts);
                else if (Away) HoldForReturn(acts, risky, mode);            // nobody is there to click a card
                else if (mode is "on" or "ask") AddApprovalCard(acts, risky);
                else AddPermissionCard();
            }
            else if (wantsControl && mode == "off")
            {
                if (Away) HoldForReturn(acts, new List<string>(), mode);
                else AddPermissionCard();
            }
        }
        // the end of an action loop (a reply with no further actions): back to the keyboard
        if (!acting && (doneInfo.err || acts.Count == 0)) EndLoop();
        if (focusAfterTurn && !acting && (doneInfo.err || acts.Count == 0)) BackAfterActions();
        if (!acting && (doneInfo.err || acts.Count == 0)) EndImagining(made: false);   // over, and no imagination came of it

        if (sendRequested && contextReady && !acting) SendAsIs();
        SendQueued();
        lastTurnProductive = turnTools > 0 || acts.Count > 0;
        lastTurnError = doneInfo.err ? doneInfo.msg : null;
        var reply = doneInfo.err || current == null ? null : ReplyText;
        followingThrough = false;
        // the person plainly asked for something long and the agent didn't size it: Computah gives it the time
        if (!doneInfo.err && !OnShift && !sizedThisMessage && !turnWaits && FollowThrough.AsksForLong(lastAsked) is { } mins && Settings.Load().AutoFollowThrough)
            StartPlan(mins, lastAsked!, given: true);
        sizedThisMessage = true;
        // a turn that grew past the size merges now and carries on in a new branch (instead of a follow-through)
        bool carriedOn = !doneInfo.err || mergeMidTurn == 2 ? CarryOnAfterMerge() : false;
        ShiftNext(doneInfo.err);
        DeliverWaitingMessages();
        if (!carriedOn) MaybeFollowThrough(reply, acts.Count > 0);
    }

    // ---------- follow-through (FollowThrough): a reply stopping on an offer or a question carries on by itself ----------
    int followThroughs;          // notes sent since the person's last message
    bool sizedThisMessage = true; // the person's last message was sized (a plan, or checked for a long ask) after its first reply
    string? lastAsked;            // the person's last message
    bool followingThrough;       // the turn running is one (its [done] is hidden)

    void MaybeFollowThrough(string? reply, bool acted)
    {
        if (reply == null || acted || acting || streaming || closed || OnShift || shiftReportDue || HasQueued || stepIns.Count > 0 ||
            sendRequested || followThroughs >= FollowThrough.Max || !Settings.Load().AutoFollowThrough || !FollowThrough.StoppedEarly(reply))
            return;
        followThroughs++;
        Paths.Log($"follow-through {followThroughs}/{FollowThrough.Max}: the reply stopped on an offer or a question");
        Dispatcher.BeginInvoke(() =>
        {
            if (closed || streaming || acting || HasQueued || stepIns.Count > 0) return;   // the person spoke meanwhile
            followingThrough = true;
            SendShiftNote(FollowThrough.Note, "Computah: follow through");
        });
    }

    void SendQueued()
    {
        if (queue.Count == 0 || streaming || acting || closed) return;
        var q = queue[0];
        queue.RemoveAt(0);
        fromQueue = true;
        try { Dispatch(q.Blocks, q.Text, q.Attach, q.Request); }
        finally { fromQueue = false; }
    }

    // ---------- mouse & keyboard control ----------

    /// Restart the agent process in the same conversation so it picks up new instructions.
    void RestartSession()
    {
        var sid = SessionId;
        DenyPendingApprovals(); // questions from the old agent process: it is gone
        session?.Dispose();
        session = null;
        settings = Effective(Settings.Load());
        try { StartSession(sid, refreshInstructions: true); }
        catch (Exception ex) { AddError($"Couldn't restart {agent.Name}: " + ex.Message); }
    }

    void AddPermissionCard()
    {
        TellPaused("it asks to use the mouse and keyboard (control is off)");
        var card = Card(
            $"Let {agent.Name} control your mouse and keyboard?",
            "It can then click, type and press keys for you. Press Esc to stop it at any time; moving the mouse asks whether to stop.");
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        buttons.Children.Add(CardButton("Allow", true, () => Grant(card, "on")));
        buttons.Children.Add(CardButton("Ask me each time", false, () => Grant(card, "ask")));
        buttons.Children.Add(CardButton("Not now", false, () => { Resolve(card, "Control not allowed."); AddReport("[Computah] The user did not allow mouse and keyboard control. Help them do it themselves."); }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        ShowBubble(activate: true);
    }

    void Grant(Border card, string mode)
    {
        var s = Settings.Load();
        s.Control = mode;
        s.Save();
        Resolve(card, mode == "on" ? "Control allowed." : "Control allowed: you'll approve each step.");
        RestartSession();
        var note = "[Computah] The user allowed mouse and keyboard control" + (mode == "ask" ? " (they approve each batch)" : "") +
                   ". Do what they asked now by writing <action/> tags in your reply (coordinates from the latest screenshot), " +
                   "ending with <action type=\"look\"/> if you need to check the result.";
        Dispatch(new List<object> { new { type = "text", text = note } }, "", "Computah: control allowed");
    }

    // ---------- file access ----------

    /// The agent asked to read (or edit) files/folders it can't reach: ask the user, then restart it with access and continue.
    void AddAccessCard(List<HintTag> requests)
    {
        TellPaused("it asks for access to " + string.Join(", ", requests.Select(r => r.Get("path") ?? r.Get("folder") ?? r.Get("file") ?? "a folder").Take(3)));
        string Mode(HintTag r) => (r.Get("mode") ?? r.Get("access") ?? "").Trim().ToLowerInvariant();
        var spaces = requests.Where(r => Mode(r) is "workspace" or "project" or "repo").ToList();
        var edits = requests.Where(r => Mode(r) is "edit" or "write" or "change").ToList();
        var reads = requests.Except(edits).Except(spaces).ToList();
        if (spaces.Count > 0) WorkspaceCard(spaces);
        if (reads.Count > 0) AccessCard(reads, edit: false);
        if (edits.Count > 0) AccessCard(edits, edit: true);
    }

    /// The agent found what this session is about (a repo, a project folder): offer to make it the session's workspace.
    void WorkspaceCard(List<HintTag> requests)
    {
        var paths = new List<string>();
        foreach (var r in requests)
        {
            var raw = r.Get("path");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p;
            try { p = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')).Replace('/', '\\')).TrimEnd('\\'); }
            catch { continue; }
            if ((System.IO.Directory.Exists(p) || System.IO.File.Exists(p)) && !paths.Contains(p, StringComparer.OrdinalIgnoreCase)) paths.Add(p);
        }
        if (paths.Count == 0) return;
        var reason = requests.Select(r => r.Get("reason")).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var body = string.Join("\n", paths.Select(p => (System.IO.Directory.Exists(p) ? "📁 " : "📄 ") + p))
                 + (reason != null ? $"\n\nWhy: {reason}" : "")
                 + "\n\nThis session will focus its work there: it can read and edit files in it (every change pops up with Undo).";
        var card = Card($"Make {(paths.Count == 1 ? "this" : "these")} the session's workspace?", body);
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        void Accept(bool edit)
        {
            foreach (var p in paths) WorkspaceAdded?.Invoke(p, edit);
            Resolve(card, edit ? "Workspace added." : "Workspace added (read-only).");
            var note = $"[Computah] The user made these this session's workspace{(edit ? " (you can read and edit them)" : " (read-only)")}:\n" +
                       string.Join("\n", paths.Select(p => "- " + p)) + "\nContinue with what they asked.";
            Dispatch(new List<object> { new { type = "text", text = note } }, "", "Computah: workspace added");
        }
        buttons.Children.Add(CardButton("Add workspace", true, () => Accept(true)));
        buttons.Children.Add(CardButton("Read-only", false, () => Accept(false)));
        buttons.Children.Add(CardButton("Not now", false, () =>
        {
            Resolve(card, "Not added.");
            AddReport("[Computah] The user did not make " + string.Join(", ", paths) + " a workspace. Don't propose it again unless they bring it up.");
        }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        if (Settings.Load().UltraTrust) { Dispatcher.BeginInvoke(() => Accept(true)); return; }
        if (Away) { AddReport(WaitingNote("your proposal to make " + string.Join(", ", paths) + " the workspace")); return; }
        ShowBubble(activate: true);
    }

    void AccessCard(List<HintTag> requests, bool edit)
    {
        var paths = new List<string>();
        var missing = new List<string>();
        foreach (var r in requests)
        {
            var raw = r.Get("path");
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')).Replace('/', '\\');
            try { p = System.IO.Path.GetFullPath(p).TrimEnd('\\'); } catch { missing.Add(raw); continue; }
            if (p.Length == 2) p += "\\"; // a drive root
            if (!System.IO.Directory.Exists(p) && !System.IO.File.Exists(p)) { missing.Add(raw); continue; }
            if (edit ? SharedAccess.CanEdit(Access(), p) : SharedAccess.CanRead(Access(), p)) continue; // already has it
            if (!paths.Contains(p, StringComparer.OrdinalIgnoreCase)) paths.Add(p);
        }
        if (paths.Count == 0)
        {
            if (missing.Count > 0) AddReport($"[Computah] These paths don't exist, so no access was asked for: {string.Join(", ", missing)}" +
                                                   (edit ? ". To create new files, ask for edit access to the folder they go in." : ""));
            return;
        }

        var reason = requests.Select(r => r.Get("reason")).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var body = string.Join("\n", paths.Select(p => (System.IO.Directory.Exists(p) ? "📁 " : "📄 ") + p))
                 + (reason != null ? $"\n\nWhy: {reason}" : "")
                 + (edit ? "\n\nIt can then create and change files there, for this conversation only. Every change pops up on screen with an Undo button. It still can't run commands that change things."
                         : "\n\nIt can read and search them for this conversation only. It can't change or delete anything.");
        var card = Card(edit ? $"Let {agent.Name} edit files in {(paths.Count == 1 ? "this" : "these")}?"
                             : $"Let {agent.Name} read {(paths.Count == 1 ? "this" : "these")}?", body);
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        Action allow = () =>
        {
            foreach (var p in paths)
            {
                var entry = edit ? SharedAccess.EditPrefix + p : p;
                if (!sharedPaths.Contains(entry, StringComparer.OrdinalIgnoreCase)) sharedPaths.Add(entry);
            }
            Changed?.Invoke(); // saved with the session
            Resolve(card, edit ? "Edits allowed." : "Access allowed.");
            var note = $"[Computah] The user gave you {(edit ? "edit" : "read")} access to:\n" + string.Join("\n", paths.Select(p => "- " + p)) +
                       (edit ? "\nYou can now change files there with your file editing tools. Continue with what they asked."
                             : "\nUse your file tools (read, list, search) on these paths now and continue with what they asked.");
            Dispatch(new List<object> { new { type = "text", text = note } }, "", edit ? "Computah: edits allowed" : "Computah: read access allowed");
        };
        buttons.Children.Add(CardButton(edit ? "Allow edits" : "Allow", true, allow));
        buttons.Children.Add(CardButton("Not now", false, () =>
        {
            Resolve(card, edit ? "Edits not allowed." : "Access not allowed.");
            AddReport($"[Computah] The user did not give you {(edit ? "edit" : "")} access to: " + string.Join(", ", paths) +
                            (edit ? ". Don't change these files; show the user the change instead (for example as a file card) so they can apply it themselves."
                                  : ". Don't ask again for these unless they bring it up; help with what you can."));
        }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        if (Settings.Load().UltraTrust) { Dispatcher.BeginInvoke(allow); return; } // granted without asking (after this turn ends)
        if (Away) { AddReport(WaitingNote("your request for " + (edit ? "edit" : "read") + " access to " + string.Join(", ", paths))); return; }
        ShowBubble(activate: true);
    }

    /// The built-in agent wants to run something its permissions don't cover (a command that changes things): ask.
    readonly List<(TaskCompletionSource<bool> Tcs, Border Card)> pendingApprovals = new();

    void DenyPendingApprovals()
    {
        foreach (var (tcs, card) in pendingApprovals.ToList())
            if (tcs.TrySetResult(false)) Resolve(card, "Expired: the agent was restarted.");
        pendingApprovals.Clear();
    }

    Task<bool> AskApproval(string title, string detail)
    {
        if (canvasReply != null && Record is { } cRec) CanvasBoard.For(cRec).Caption("Waiting for your OK in the chat…");
        var tcs = new TaskCompletionSource<bool>();
        // the whole command, never cut: what you approve is exactly what runs
        if (detail.Contains('\n') || detail.Contains(';')) title += " (several commands)";
        var card = Card(title, detail);
        ((TextBlock)((StackPanel)card.Child).Children[1]).FontFamily = new FontFamily("Cascadia Mono, Consolas");
        Scrollable(card);
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        // decide first, then tidy the card: a display problem must never leave the agent waiting forever
        buttons.Children.Add(CardButton("Run", true, () => { if (tcs.TrySetResult(true)) Resolve(card, "Allowed."); }));
        // a plain "Run this command?" card (ask mode): offer auto mode for the rest of this session. Risky commands keep asking.
        if (title.StartsWith("Run this command?") && session is ICommandGate b)
            buttons.Children.Add(CardButton("Run, and stop asking", true, () =>
            {
                if (!tcs.TrySetResult(true)) return;
                b.CommandModeOverride = "auto";
                commandModeOverride = "auto"; // kept for the agent's next process (restart, Stop, interrupt)
                Resolve(card, "Allowed. This session now runs commands without asking, except risky ones.");
            }));
        buttons.Children.Add(CardButton("Don't run", false, () => { if (tcs.TrySetResult(false)) Resolve(card, "Not allowed."); }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        ShowBubble(activate: true);
        pendingApprovals.Add((tcs, card));
        Action? allowThis = null;
        if (RemoteDriven)
        {
            remoteAllow = allowThis = () => { if (tcs.TrySetResult(true)) Resolve(card, "Allowed from the phone."); };
            TellPaused($"it asks: {title} {(detail.Length > 160 ? detail[..160] + "…" : detail)}. Reply \"run\" to allow it");
        }
        _ = tcs.Task.ContinueWith(_ => Dispatcher.BeginInvoke(() =>
        {
            pendingApprovals.RemoveAll(p => p.Tcs == tcs);
            if (remoteAllow == allowThis) remoteAllow = null;   // only its own (a newer card's stays)
        }));
        Closed += (_, _) => tcs.TrySetResult(false);
        return tcs.Task;
    }

    /// risky: why these actions need a look even when control is on (sending, submitting, deleting...).
    /// A card's text in a scroll box, so long commands and long typed text are shown in full without a giant card.
    internal static void Scrollable(Border card)
    {
        var sp = (StackPanel)card.Child;
        if (sp.Children[1] is not TextBlock tb) return;
        sp.Children.RemoveAt(1);
        sp.Children.Insert(1, new ScrollViewer { Content = tb, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = tb.Margin });
        tb.Margin = new Thickness(0);
    }

    /// decided (the computah_control tool): the person's answer goes there instead of running or reporting here.
    Border AddApprovalCard(List<HintTag> acts, List<string>? risky = null, ControlBlock? owner = null, TaskCompletionSource<bool>? decided = null)
    {
        var lines = string.Join("\n", acts.Select((a, i) => $"{i + 1}. " + ActionRunner.Describe(a, full: true)));
        if (risky is { Count: > 0 }) lines = "Check before running: it " + string.Join("; ", risky) + ".\n\n" + lines;
        var card = Card(risky is { Count: > 0 } ? $"{agent.Name} wants to do something you may not be able to undo:" : $"{agent.Name} wants to:", lines);
        Scrollable(card);
        EndLoop(); // Esc pressed while the card waits is not about these actions
        int gen = sentCount, stops = stopCount;
        approvalGen = gen;
        approvalOwner = owner;
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        void Run()
        {
            remoteRun = null;
            ClearApprovalMarks();
            approvalGen = -1;
            if (owner != null && block != owner) { decided?.TrySetResult(false); Resolve(card, "Expired: the control block ended."); return; }
            if (owner == null && gen != sentCount) { decided?.TrySetResult(false); Resolve(card, "Expired: newer messages were sent since. Ask again if you still want this."); return; }
            if (stops != stopCount) { decided?.TrySetResult(false); Resolve(card, "Expired: you pressed Stop since."); return; }
            if (decided != null) { decided.TrySetResult(true); Resolve(card, "Approved."); return; }
            EndLoop();              // the click is new intent: a fresh Esc watch starts with these actions
            _ = RunActions(acts, owner);
            Resolve(card, "Approved.");
        }
        buttons.Children.Add(CardButton("Run", true, Run));
        remoteRun = RemoteDriven ? Run : null;   // from the phone: the reply "run" (see SendRemote)
        buttons.Children.Add(CardButton("Cancel", false, () =>
        {
            remoteRun = null;
            ClearApprovalMarks();
            approvalGen = -1;
            if (decided != null) decided.TrySetResult(false);
            else if (owner != null) { if (block == owner) FinishBlock("the user cancelled its next steps: " + string.Join("; ", acts.Select(x => ActionRunner.Describe(x)))); }
            else AddReport("[Computah] The user cancelled your last actions; nothing was done.");
            Resolve(card, "Cancelled.");
        }));
        // the phone first: showing the card makes the bubble visible, and then the person would count as "here"
        TellPaused((owner != null ? $"control block {owner.Id} wants to run " : "it wants to run ") +
                   string.Join("; ", acts.Take(3).Select(x => ActionRunner.Describe(x))) + (acts.Count > 3 ? "…" : "") +
                   (risky is { Count: > 0 } ? $" (needs a look: it {string.Join("; ", risky)})" : "") +
                   (RemoteDriven ? ". Reply \"run\" to run it" : ""));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        ShowBubble(activate: true);
        ShowApprovalMarks(acts);   // the targets on the real screen, numbered as on the card
        return card;
    }

    // One Esc watcher for the whole look → act loop: Esc pressed anywhere, even while the agent is thinking between
    // batches, stops the next batch and the next automatic look.
    EscWatch? loopStop;

    bool loopSawTab; // a Tab earlier in this conversation's actions: Space/Enter may now press a focused button (reset by the user's next message)

    void EndLoop() { loopStop?.Dispose(); loopStop = null; }

    /// How the end of an action loop with no further look is told: a failed check, or done. (No cap on looks: the
    /// loop goes on until the agent is done, or Esc/Stop; the owner removed the pause after 10, 2026-12-15.)
    internal static string EndNote(bool look, int autoTurns, string? checkFailed) =>
        checkFailed != null ? "Check failed: " + checkFailed : "Done.";

    /// What the agent hears after its actions ran, with the screen they left. Its last words are where it decides to
    /// go on or stop, after every step on the screen (and never in tool work), so they're measured (PromptEvals,
    /// the after-actions scenarios).
    internal static string AfterActionsNote(string doneText) =>
        $"[Computah] I ran your actions: {doneText}. This is the screen now. Continue with the next step, or tell the user you're done.";

    internal const string ChecksPassedNext = "Continue with the next steps, each followed by a check, or tell the user you're done. ";

    /// A card that ended work early offers to go on with one click (Keep going / Carry on). It expires once another
    /// message was sent; on a shift (nobody there) it's only a note.
    void AddContinueCard(string title, string body, string button, string message)
    {
        if (closed) return;
        if (Away) { AddNote(title + (title.EndsWith('.') ? "" : ".")); return; }
        if (RemoteDriven) AssistantReplied?.Invoke($"⏸ {title.TrimEnd('.')}. Reply \"keep going\" to continue.");
        var card = Card(title, body);
        var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
        int gen = sentCount;
        buttons.Children.Add(CardButton(button, true, () =>
        {
            if (gen != sentCount || streaming || acting) { Resolve(card, "Expired: other messages were sent since."); return; }
            Resolve(card, button + ".");
            autoTurns = 0;
            SendShiftNote(message, button);
        }));
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();
        LastContinueCard = card;
    }

    internal Border? LastContinueCard;

    /// An approval card waits for the person (not expired by a newer message): -1 when none.
    int approvalGen = -1;
    Action? remoteRun;   // the waiting action card's Run, for a "run" reply from Telegram
    Action? remoteAllow; // the waiting command card's Run (a command, a program, a click on Send), likewise
    int stopCount;   // Stops pressed: a card shown before one can't run after it
    ControlBlock? approvalOwner;   // the control block a waiting card belongs to (it ends with the block)
    internal bool ApprovalWaiting => approvalGen >= 0 && approvalGen == sentCount;

    void StopLoop()
    {
        EndLoop();
        ClearApprovalMarks();
        AddNote("Stopped: you pressed Esc.");
        AddReport(Away
            ? "[Computah] The responsible person pressed Esc to stop your on-screen actions. Don't redo them; carry on with other work."
            : "[Computah] The user pressed Esc to stop your actions. Don't continue them; ask what they want.");
        FocusInput();
    }

    /// owner: the control block these actions belong to (null: the agent's own). Its result goes back to that block only
    /// while it's still the running one.
    async Task RunActions(List<HintTag> acts, ControlBlock? owner = null)
    {
        // run by the computah_control tool: the result goes back as the tool's result, inside the agent's turn
        var tool = owner == null ? toolReply : null;
        var gone = tool != null ? toolGone : default;
        if (tool == null && owner == null) ScreenFor("own");   // the chat's own action tags
        if (owner == null && block == null && !acting && TryStartBlock(acts)) return;   // the agent handed this to a control block
        if (acting || closed) return;
        if (owner == null && block != null)
        {
            // the agent's own steps while a block works on the screen: they'd fight over it
            AddNote("Not run: a control block is working on the screen.");
            AddReport("[Computah] Your actions didn't run: a control block is working on the screen. Wait for its report.");
            return;
        }
        loopStop ??= new EscWatch();
        var watch = loopStop;   // Stop/EndLoop may dispose and null loopStop while this runs: check this one
        stopRequested = false;
        talkStop = false;
        acting = true;
        SendBtn.IsEnabled = false;
        StatusText.Text = "Working… press Esc to stop (moving the mouse asks first)";
        Dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(300)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });

        ActionRunner.Result res;
        bool second = Settings.Load().SecondMouse;
        // one session at a time on the real mouse and keyboard: two at once interleaved clicks and keys, each put the
        // other's pointer back as "the person moved it", and one could click the other's chat. The wait shows in this
        // chat (still visible); it hides once the input is its own.
        bool holdsGate = await ActionRunner.InputGate.WaitAsync(0);
        bool waited = !holdsGate;
        if (!holdsGate)
        {
            StatusText.Text = "Waiting for another session's actions to finish… Esc stops";
            while (!(holdsGate = await ActionRunner.InputGate.WaitAsync(200)))
                if (watch.Pressed || closed || stopRequested || gone.IsCancellationRequested) break;
        }
        bool wasVisible = IsVisible;
        bool sentInput = false;
        IntPtr frontAfter = IntPtr.Zero;   // the app in front when the steps ended (often the one they opened)
        // the gate is held until the screenshot after the steps is taken: another session's steps would be in it
        bool gateHeld = holdsGate;
        void LetGo() { if (gateHeld) { gateHeld = false; ActionRunner.InputGate.Release(); } }
        try
        {
            if (!holdsGate || watch.Pressed || closed || stopRequested)
                res = new ActionRunner.Result(false, closed ? "the chat was closed" : gone.IsCancellationRequested ? "the agent stopped waiting for them"
                    : waited && !holdsGate ? "you pressed Esc while it waited for another Computah session's actions to finish (nothing of yours ran)"
                    : "you pressed Esc", new List<string>());
            else
            {
                var personFront = Native.GetForegroundWindow();   // (this chat, when the person asked here)
                Hide();                     // never click our own bubble
                await Task.Delay(150);
                StatusText.Text = "Working… press Esc to stop (moving the mouse asks first)";
                res = await ActionRunner.RunAsync(acts, lastScreen, lastTarget, FlashPointer, FocusPlayground, loopStop, esc => StopPrompt.AskAsync(esc), second, continueMemo, lastTargetAt == default ? null : lastTargetAt, personFront);
                sentInput = res.Done.Count > 0 && acts.Any(ActionRunner.SendsInput);
                // the steps may have brought another app forward (its taskbar button, Alt+Tab): that's where the next
                // keys go, also when no screenshot follows (checks passed), not back to the window of the last one
                var nowFront = Native.GetForegroundWindow();
                if (sentInput && !second && res.Stopped == null && ActionRunner.TakesKeys(nowFront)) { lastTarget = nowFront; frontAfter = nowFront; }
                // second mouse: the person's window got the front back; the agent's next borrowed steps go back to the
                // one these ended in (not the older screenshot's)
                if (sentInput && second && res.Stopped == null && ActionRunner.LastWorkedIn is var wi && wi != IntPtr.Zero && ActionRunner.TakesKeys(wi)) lastTarget = wi;
            }
        }
        catch (Exception ex) { res = new ActionRunner.Result(false, "an error: " + ex.Message, new List<string>()); }
        finally { if (holdsGate && sentInput) ActionRunner.InputDone(); }
        try { CommandLog.Actions(LogName?.Invoke() ?? "session", Settings.Load().Control, acts.Select(ActionRunner.Describe),
            res.Stopped == null ? "completed" : $"stopped after {res.Done.Count} of {acts.Count}: {res.Stopped}"); } catch (Exception ex) { Paths.Log("actions log: " + ex.Message); }

        // Deterministic checks (beta): when the agent's checks all held, no screenshot; a failed check gets one.
        bool checksProved = owner == null && Settings.Load().DeterministicChecks && res.CheckFailed == null && res.ChecksPassed is { Count: > 0 } && !res.ForceLook;
        // checks held and it looks: the new element list goes along in words (no image), so the next steps aim from the
        // screen as it is now instead of a forced screenshot each time
        bool elementsOnly = checksProved && res.Look && lastScreen != null;
        // a control block always looks after its actions: the screen goes to its worker
        bool wantShot = res.CheckFailed != null || (res.Look && !checksProved) || elementsOnly || (owner != null && res.Stopped == null);
        // the computah_control tool, called a step at a time with a forced screenshot each: a word on planning further
        var paceTip = tool != null && res.Stopped == null ? PaceTip(acts) : "";
        CapturedContext? shot = null;
        bool textLoop = false;
        string? lookFailed = null;   // it wanted to look and couldn't: never "Done." then
        if (res.Stopped == null && wantShot && !closed && !watch.Pressed && !stopRequested)
        {
            try
            {
                // Which monitor to show: the one the agent asked for, else the one it looked at, else the one holding
                // the focused window (a dialog or plugin window often opens on another monitor than the pointer's).
                // second mouse: the window the agent works in, even when the user's is in front
                // the app the steps ended in went down before the look (a click that landed on its taskbar button
                // again, whatever did it): the screenshot wouldn't show it and the agent would open it again, in a
                // loop. Put it back first, and leave a trace of when it happened.
                if (frontAfter != IntPtr.Zero && frontAfter != res.Minimized && Native.IsWindow(frontAfter) && Native.IsIconic(frontAfter))
                {
                    Paths.Log($"after actions: \"{Native.WindowTitle(frontAfter)}\" was in front when the steps ended and was minimized before the screenshot: put back");
                    Native.BringToFront(frontAfter);
                }
                // (the window the agent's last steps ended in when that's newer than the last screenshot: its checks
                // passed without one, and the screenshot's window may be the person's)
                var workFor = second ? ActionRunner.WorkWindow(lastScreen?.Foreground ?? IntPtr.Zero, lastScreen?.Captured, lastTarget, lastTargetAt == default ? null : lastTargetAt) : IntPtr.Zero;
                var work = second && SecondMouse.Usable(workFor) ? workFor : IntPtr.Zero;
                var mon = res.LookMonitor is int n ? Monitors.Get(n)
                        : res.LookAt is { } la ? WF.Screen.FromPoint(la).Bounds
                        : Monitors.MonitorOf(work != IntPtr.Zero ? work : Native.GetForegroundWindow());
                // let the screen settle: as soon as two quick grabs look the same (150–450 ms), not a fixed 450
                if (Settings.Load().SightMode is "perfect" or "blurry" && mon is { } settleOn) await ContextCapture.SettleAsync(settleOn);
                else await Task.Delay(450);
                // changes only: compared with the previous screenshot (the agent's own force="true" too: it still sees all
                // that changed, and every 4th is whole, ScreenDiff.MaxChain). A whole one when Computah stopped the steps
                // (a dialog opened, the screen changed), a check failed, or the look names a spot or a monitor.
                // (A test run sent force="true" in 215 of 216 calls: every one a full screenshot and its crop, ~2.5k
                // tokens, kept in the conversation until it merged; changes-only never ran.)
                var prev = WholeShot(res) || elementsOnly ? null : lastShot;
                shot = await ContextCapture.CaptureAsync(Settings.Load(), res.LookAt, mon, work, prev);
                // the element list makes the next clicks exact; a slow app doesn't hold the agent up for long
                var scanWatch = System.Diagnostics.Stopwatch.StartNew();
                await shot.WaitForElements(1200);
                if (scanWatch.ElapsedMilliseconds > 800 || shot.Elements == null)
                    Paths.Log($"element scan after actions: {(shot.Elements is { } m ? $"{m.ScanMs} ms, {m.Items.Count} elements" : "not ready after 1.2 s")} ({shot.ProcessName})");
            }
            catch (Exception ex) { Paths.Log("look: " + ex.Message); lookFailed = Native.InputDesktopReachable() ? ex.Message : "the screen is locked or a Windows security prompt is in front"; }
        }

        LetGo();
        try
        {
            acting = false;
            Dot.BeginAnimation(OpacityProperty, null);
            SendBtn.IsEnabled = true;
            StatusText.Text = "";
            if (closed) return;
            if (owner != null && owner != block)
            {
                // the block was stopped while its actions ran: nothing to report to the agent (it was told the block stopped)
                if (wasVisible) ShowBubble(activate: false);
                EndLoop();
                return;
            }
            if (wasVisible) ShowBubble(activate: false);

            var doneText = res.Done.Count > 0 ? string.Join("; ", res.Done) : "nothing";
            if (res.Stopped == null && (watch.Pressed || stopRequested)) res = res with { Stopped = stopRequested ? "the user stopped or interrupted them" : "you pressed Esc" };
            if (talkStop && res.Stopped != null) res = res with { Stopped = "you pressed the hotkey to talk" };
            if (res.Stopped != null && owner != null)
            {
                EndLoop();
                FinishBlock($"its actions were stopped because {ToAgent(res.Stopped)}. Done before that: {doneText}.");
            }
            else if (res.Stopped != null && tool != null)
            {
                AddNote($"Stopped: {res.Stopped}.");
                if (!streaming) EndLoop();   // the turn is over (cut): the Esc watch with it
                tool.TrySetResult(new BuiltinSession.ControlResult($"[Computah] Your actions were stopped because {ToAgent(res.Stopped)}. " +
                    $"Completed before that: {doneText}. Don't redo them: tell the user where you stopped, or ask what they want.", new(), true, Ran: res.Done.Count > 0));
            }
            else if (res.Stopped != null)
            {
                EndLoop();
                AddReport($"[Computah] Your actions were stopped because {ToAgent(res.Stopped)}. Completed before that: {doneText}.");
                if (ContinueOffered(stopRequested, talkStop))
                    AddContinueCard($"Stopped: {res.Stopped}.", res.Done.Count > 0 ? "Done before that: " + doneText + "." : "Nothing ran.", "Carry on",
                        "[Computah] The user wants you to carry on from where you stopped. Take a fresh look first (<action type=\"look\"/>).");
                else AddNote($"Stopped: {res.Stopped}.");
            }
            else if (shot != null && elementsOnly && lastScreen is { } seenMap && shot.Monitor == seenMap.Monitor && !closed)
            {
                // every check held: the element list in words, no screenshot (the images the agent has stay what x/y aims at)
                autoTurns++;
                textLoop = true;
                shot.IncludeSelection = false;
                shot.IncludeClipboard = false;
                var list = ElementList(shot);
                lastScreen = seenMap.WithElementsOnly(shot);
                var listFor = second && shot.WorkWindow != IntPtr.Zero ? shot.WorkWindow : shot.ForegroundHwnd;
                if (ActionRunner.TakesKeys(listFor)) lastTarget = listFor;
                var now = await Checks.NowAsync();
                var note = $"[Computah] Ran your actions: {doneText}. Checks passed: {string.Join("; ", res.ChecksPassed!)}. " +
                           $"No screenshot (deterministic checks): the window's element list follows instead, to aim the next steps with " +
                           $"element=\"N\" or name=\"…\". Now: {now}. " + ChecksPassedNext +
                           "Only if you must see how something looks: <action type=\"look\" force=\"true\"/>.";
                AddNote("✓ Checks passed: " + string.Join("; ", res.ChecksPassed!));
                var text = note + (list != null ? "\n\n" + list : "") + TakeStepIns();
                if (tool != null) tool.TrySetResult(new BuiltinSession.ControlResult(text, new(), false));
                else Dispatch(new List<object> { new { type = "text", text } }, "", "Computah: checks passed (element list, no screenshot)");
            }
            else if (shot != null)
            {
                if (owner == null) autoTurns++;
                shot.IncludeSelection = false;
                shot.IncludeClipboard = false;
                var elementList = ElementList(shot); // renumbers the elements: before ScreenMap
                lastScreen = shot.NoChange && lastScreen is { } seen && seen.Monitor == shot.Monitor ? seen.WithElements(shot) : new ScreenMap(shot);
                KeepShot(shot);
                // second mouse: the window it was taken for is the agent's (the one in front may be the person's)
                var shotFor = second && shot.WorkWindow != IntPtr.Zero ? shot.WorkWindow : shot.ForegroundHwnd;
                if (ActionRunner.TakesKeys(shotFor)) lastTarget = shotFor;
                var note = res.CheckFailed != null
                    ? $"[Computah] A CHECK FAILED: {res.CheckFailed}. Ran before it: {doneText}" +
                      (res.ChecksPassed is { Count: > 0 } ok ? $" (checks that held: {string.Join("; ", ok)})" : "") +
                      ". I stopped there and didn't run the rest. This is the screen now: work out what went wrong, then continue (with checks)."
                    : res.HeldBack is { Count: > 0 } held
                    ? $"[Computah] I ran: {doneText}. I did NOT run the rest ({string.Join("; ", held)}) because {res.HeldBackWhy}. " +
                      "This is the screen now: look at it and re-issue those steps, aimed from THIS screenshot (for keys: click into the app they're for first)."
                    : AfterActionsNote(doneText);
                var blocks = new List<object>(shot.ImageBlocks());
                if (elementList != null) blocks.Add(new { type = "text", text = elementList });
                blocks.Add(new { type = "text", text = shot.ContextText() + "\n\n" + note + TakeStepIns() });
                if (owner != null) BlockSee(blocks, doneText);
                else if (tool != null)
                {
                    // the note is the tool's result; the screen follows it in the same message
                    blocks.RemoveAt(blocks.Count - 1);
                    blocks.Add(new { type = "text", text = shot.ContextText() + TakeStepIns() });
                    tool.TrySetResult(new BuiltinSession.ControlResult(note.Replace("This is the screen now", "The screen now follows this result") + paceTip, blocks, res.CheckFailed != null));
                }
                else Dispatch(blocks, "", res.CheckFailed != null ? "Computah: a check failed, screen attached"
                                   : res.HeldBack != null ? "Computah: fresh screen to aim with" : "Computah: screen after actions");
            }
            else if (checksProved && res.Look && !closed)
            {
                // every check held: tell the agent in words, no screenshot
                autoTurns++;
                textLoop = true;
                var now = await Checks.NowAsync();
                var note = $"[Computah] Ran your actions: {doneText}. Checks passed: {string.Join("; ", res.ChecksPassed!)}. " +
                           $"No screenshot (deterministic checks: you get one only when a check fails). Now: {now}. " +
                           ChecksPassedNext +
                           "Only if you truly need to see the screen: <action type=\"look\" force=\"true\"/>.";
                AddNote("✓ Checks passed: " + string.Join("; ", res.ChecksPassed!));
                if (tool != null) tool.TrySetResult(new BuiltinSession.ControlResult(note + TakeStepIns(), new(), false));
                else Dispatch(new List<object> { new { type = "text", text = note + TakeStepIns() } }, "", "Computah: checks passed (no screenshot)");
            }
            else if (owner != null) FinishBlock($"Computah couldn't take a screenshot after its actions ({doneText}).");
            else if (tool != null)
            {
                tool.TrySetResult(new BuiltinSession.ControlResult(lookFailed != null
                    ? $"[Computah] Ran your actions ({doneText}), but couldn't take a screenshot afterwards ({lookFailed}), so it's not known whether they worked."
                    : res.CheckFailed != null ? $"[Computah] A check failed: {res.CheckFailed}. Ran before it: {doneText}."
                    : $"[Computah] Ran your actions: {doneText}." + (res.ChecksPassed is { Count: > 0 } ok2 ? $" Checks passed: {string.Join("; ", ok2)}." : "") +
                      " No screenshot: end the batch with <action type=\"look\"/> to see the result.", new(), res.CheckFailed != null || lookFailed != null));
                focusAfterTurn = true;   // the chat comes back once the agent's turn ends
            }
            else if (lookFailed != null)
            {
                AddNote($"Couldn't see the screen after the actions ({lookFailed}): not known whether they worked.");
                AddReport($"[Computah] Ran your actions ({doneText}), but couldn't take a screenshot afterwards ({lookFailed}), so it's not " +
                          "known whether they worked. Don't assume they did: say so, or look again later.");
                EndLoop();
                BackAfterActions();
            }
            else
            {
                AddNote(EndNote(res.Look, autoTurns, res.CheckFailed));
                if (res.CheckFailed != null) AddReport($"[Computah] A check failed: {res.CheckFailed}. Ran before it: {doneText}.");
                else if (res.ChecksPassed is { Count: > 0 } && Settings.Load().DeterministicChecks)
                    AddReport($"[Computah] Ran your actions: {doneText}. Checks passed: {string.Join("; ", res.ChecksPassed)}.");
                else AddReport($"[Computah] Ran your actions: {doneText}.");
                EndLoop(); // no look follows: the loop is over
                BackAfterActions(); // finished: the chat is back, the app it worked in keeps the keyboard
            }
            if (shot != null || textLoop) focusAfterTurn = true; // the agent looks and replies: focus once that loop ends
            Changed?.Invoke();
            // the agent's turn goes on: nothing is sent or queued here. A turn that was cut meanwhile (an interrupt, Stop)
            // has no end of its own to come: what waited goes on now, as after any batch
            if (tool != null && streaming) SetStreaming(true);
            else if (tool != null || shot == null && !textLoop)
            {
                if (sendRequested && contextReady) SendAsIs(); // a double tap / voice message that came in while acting
                SendQueued();
                ShiftNext(false);
                DeliverWaitingMessages();
            }
        }
        finally
        {
            // a screenshot that didn't become the conversation's latest (closed, stopped, Esc…): free its frame now
            LetGo();
            if (shot != null && !ReferenceEquals(shot, lastShot)) shot.DropFrame();
        }
    }

    /// A whole screenshot rather than the changes since the last one: Computah stopped the steps (a dialog opened, the
    /// screen changed), a check failed, or the look names a spot or a monitor. The agent's own force="true" isn't one.
    internal static bool WholeShot(ActionRunner.Result res) =>
        res.ForceLook && !res.AskedForLook || res.CheckFailed != null || res.LookAt != null || res.LookMonitor != null;

    // computah_control calls in a row that each ran one step and forced a screenshot (PaceTip)
    int smallCalls;

    /// Every few computah_control calls of one step and a forced screenshot (click, wait, look: one action per round
    /// trip, a screenshot each), a word to plan further. Said once per run of them, then counted again.
    internal string PaceTip(List<HintTag> acts)
    {
        int steps = acts.Count(a => (a.Get("type") ?? "").ToLowerInvariant() is not ("wait" or "look" or "check"));
        bool forced = acts.Any(a => (a.Get("type") ?? "").Equals("look", StringComparison.OrdinalIgnoreCase) && a.Get("force") is "true" or "1" or "yes");
        if (steps <= 1 && forced) smallCalls++;
        else if (steps >= 3 || !forced) smallCalls = 0;
        if (smallCalls < PaceTipAfter) return "";
        smallCalls = 0;
        return $"\n\n[Computah] Your last {PaceTipAfter} calls each ran one step and took a screenshot. Plan further ahead: put every step " +
               "you can predict in one call, also past a click that opens a page or dialog (aim at what it will show with name=\"…\", " +
               "and prove each step with a check), and look only when you must read something you can't predict.";
    }
    internal const int PaceTipAfter = 4;

    /// &lt;action type="tripwire" element="N" order="…"/&gt; (or x/y/w/h on Image 1): watch that area (Tripwires.cs).
    async Task ArmTripwires(List<HintTag> wires)
    {
        foreach (var t in wires)
        {
            var order = (t.Get("order") ?? t.Get("label") ?? "").Trim();
            if (order.Length == 0) order = "The watched area changed.";
            if (lastScreen == null) { WireFailed(order, "there's no current screenshot to point with"); continue; }
            System.Drawing.Rectangle area;
            IntPtr window;
            if (int.TryParse((t.Get("element") ?? "").Trim().TrimStart('#'), out var id) && lastScreen.Elements?.Get(id) is { } el)
            {
                area = System.Drawing.Rectangle.Inflate(el.Rect, 4, 4);
                window = el.Window != 0 ? new IntPtr(el.Window) : lastScreen.Foreground;
            }
            else if (!double.IsNaN(t.Num("x")) && !double.IsNaN(t.Num("y")) && !double.IsNaN(t.Num("w")) && !double.IsNaN(t.Num("h")))
            {
                var p = lastScreen.ToScreen(t.Num("x"), t.Num("y"), t.Image);
                double w = lastScreen.ScaleLength(t.Num("w"), t.Image), h = lastScreen.ScaleLength(t.Num("h"), t.Image);
                area = new System.Drawing.Rectangle((int)p.X, (int)p.Y, (int)w, (int)h);
                window = lastScreen.Foreground;
            }
            else { WireFailed(order, "say what to watch with element=\"N\" or x/y/w/h"); continue; }
            var then = (t.Get("then") ?? "").Trim();
            var (wire, error) = await Tripwires.ArmAsync(window, area, order, Record?.Title ?? "this session",
                (w, text) => Dispatcher.BeginInvoke(() => { if (!closed) AddNote(text); }), Record?.Id ?? "", then);
            if (wire == null) { WireFailed(order, error ?? "it couldn't be armed"); continue; }
            ShowWatchedArea(wire.Id);
            var card = Card($"👁 Tripwire #{wire.Id} is watching", $"{wire.Order}{(wire.Then.Length > 0 ? "\nThen: " + wire.Then : "")}\nIn \"{wire.Title}\", for up to {Tripwires.Lifetime.TotalHours:0} h. No AI runs while it watches.");
            var title = (TextBlock)((StackPanel)card.Child).Children[0];
            int wid = wire.Id;
            title.Cursor = Cursors.Hand;
            title.ToolTip = "Show what it watches";
            title.MouseLeftButtonUp += (_, _) => ShowWatchedArea(wid);
            var buttons = (StackPanel)((StackPanel)card.Child).Children[2];
            buttons.Children.Add(CardButton("Disarm", false, () =>
                Resolve(card, Tripwires.Disarm(wire.Id) != null ? "Disarmed." : "Already over (it fired, expired or stopped).")));
            Messages.Children.Add(card);
            Scroller.ScrollToEnd();
            AddReport($"[Computah] Tripwire #{wire.Id} armed on \"{wire.Title}\": {wire.Order}. Computah tells the user when that area changes" +
                (wire.Then.Length > 0 ? $", and you'll be woken then with your plan: {wire.Then}" : " (you aren't woken: add then=\"…\" to carry on by yourself)") + ".");
        }
    }

    void WireFailed(string order, string why)
    {
        AddNote($"Tripwire not armed ({order}): {why}.");
        AddReport($"[Computah] Your tripwire wasn't armed: {why}.");
    }

    /// The hotkey was pressed while actions run: the user wants to talk, so the actions stop (like Esc).
    public void InterruptActions() { if (acting) { talkStop = true; loopStop?.Stop(); } }

    bool talkStop;   // the hotkey stopped the actions: the person is talking, not pressing Esc

    /// Whether stopped actions offer Carry on: not when the person stopped them on purpose (Stop, an interruption,
    /// the hotkey to talk), only when something else did (Esc counts as on purpose too, but it says so: the card helps).
    internal static bool ContinueOffered(bool stopRequested, bool talkStop) => !stopRequested && !talkStop;

    /// A stop reason written for the person ("you pressed Esc") as told to the agent, for whom "you" is itself.
    internal static string ToAgent(string reason) =>
        (reason.StartsWith("you ") ? "the user " + reason[4..] : reason).Replace("other than you ", "other than the user ");

    public bool IsActing => acting;

    /// &lt;action type="focus" playground="N"/&gt; (or title="..."): bring that playground's window and tab to the front.
    async Task<string?> FocusPlayground(HintTag a)
    {
        var list = Record?.Playgrounds;
        if (list == null || list.Count == 0) return "this session has no playgrounds";
        Playground? pg = null;
        if (int.TryParse(a.Get("playground")?.Trim(), out var n) && n >= 1 && n <= list.Count) pg = list[n - 1];
        var want = a.Get("title") ?? a.Get("playground");
        pg ??= want == null ? null : list.FirstOrDefault(p => p.Title.Contains(want, StringComparison.OrdinalIgnoreCase) ||
                                                             p.Label.Contains(want, StringComparison.OrdinalIgnoreCase));
        if (pg == null) return $"no playground \"{want}\" (there are {list.Count})";
        var err = await Playgrounds.FocusAsync(pg);
        if (pg.Window != 0) lastTarget = (IntPtr)pg.Window; // keyboard actions now go there
        return err;
    }

    bool focusAfterTurn; // set while an action loop runs: when it ends, bring the chat back (BackAfterActions)

    /// The end of an action loop: the chat shows again but doesn't take the keyboard. Taking it would pull focus off
    /// the window Computah just worked in (and a full-screen app minimizes when it loses focus); a click on the chat
    /// lands in the message box.
    void BackAfterActions()
    {
        focusAfterTurn = false;
        if (closed || InBackground) return;
        ShowBubble(activate: false);
        FocusManager.SetFocusedElement(this, Input);
    }

    /// Bring the bubble to the front with the cursor in the message box, ready to type.
    void FocusInput()
    {
        focusAfterTurn = false;
        if (closed || InBackground) return; // a background session doesn't grab the keyboard when it finishes
        ShowBubble(activate: true);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            Input.Focus();
            Keyboard.Focus(Input);
            Input.CaretIndex = Input.Text.Length;
        });
    }

    /// The cartoon hand briefly shows where a click is about to land.
    void FlashPointer(Point screen)
    {
        var mon = WF.Screen.FromPoint(new System.Drawing.Point((int)screen.X, (int)screen.Y)).Bounds;
        var o = new HintOverlay(mon);
        var tag = new HintTag { Name = "hint" };
        tag.Attr["type"] = "point";
        tag.Attr["x"] = (screen.X - mon.X).ToString(System.Globalization.CultureInfo.InvariantCulture);
        tag.Attr["y"] = (screen.Y - mon.Y).ToString(System.Globalization.CultureInfo.InvariantCulture);
        tag.Attr["seconds"] = "2";
        o.Show();
        o.Add(tag, ScreenMap.Identity(mon));
    }

    void ShowBubble(bool activate)
    {
        if (closed) return;
        // closed by the user while working: stay out of the way; the ghost icon says it needs them
        if (InBackground) { if (activate) FlagNeedsYou(); return; }
        if (!IsVisible) Show();
        // another session's steps are on the real keyboard: shown, but not given the keyboard (its keys would come here)
        if (activate && !acting && ActionRunner.InputGate.CurrentCount == 0) activate = false;
        if (activate)
        {
            Native.ForceForeground(new WindowInteropHelper(this).Handle);
            Activate();
        }
    }

    internal static Border Card(string title, string body)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, Foreground = Fg, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        sp.Children.Add(new TextBlock { Text = body, Foreground = Muted, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        sp.Children.Add(new StackPanel { Orientation = Orientation.Horizontal });
        return new Border
        {
            Child = sp, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 6, 0, 8),
            Background = Frozen(Color.FromArgb(0x1A, 0x5C, 0xE1, 0xFF)), BorderBrush = Frozen(Color.FromArgb(0x60, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1),
        };
    }

    static Button CardButton(string text, bool primary, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = text, FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 0, 0, 1) },
            Foreground = primary ? Frozen(Color.FromRgb(0x0B, 0x12, 0x20)) : Fg, Cursor = Cursors.Hand, Focusable = false, Margin = new Thickness(0, 0, 6, 0),
        };
        b.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            "<ControlTemplate TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
            $"<Border x:Name='Bd' CornerRadius='8' Padding='12,5' Background='{(primary ? "#5CE1FF" : "#22FFFFFF")}'><ContentPresenter VerticalAlignment='Center'/></Border>" +
            "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>" +
            $"<Setter TargetName='Bd' Property='Background' Value='{(primary ? "#8AEBFF" : "#33FFFFFF")}'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");
        b.Click += (_, _) => click();
        return b;
    }

    /// Replace a card's buttons with a short outcome line. The body may be a TextBlock or a ScrollViewer around one
    /// (Scrollable), so it's only treated as a FrameworkElement.
    internal static void Resolve(Border card, string outcome)
    {
        if (card.Child is not StackPanel sp || sp.Children.Count < 3) return;
        sp.Children.RemoveAt(2);
        if (sp.Children[1] is FrameworkElement body) body.Margin = new Thickness(0, 4, 0, 4);
        sp.Children.Add(new TextBlock { Text = outcome, Foreground = Frozen(Color.FromRgb(0x5C, 0xE1, 0xFF)), FontSize = 12 });
    }

    /// The session this bubble belongs to (set by the app): its workspaces and playgrounds show under the header.
    public SessionRecord? Record
    {
        get => record;
        // a bubble (re)opening its session: the agent may not have the earlier full element lists any more
        set { record = value; RegisterControl(); value?.Screen.ForgetBases(); if (value != null) { lastExchange = lastCall = value.Updated; contextTokens = value.ContextTokens; } if (ModelChip != null) { UpdateModelChip(); UpdateImagineChip(); UpdateTitle(); } }   // its own model, if any
    }
    SessionRecord? record;
    /// The user removed or changed a workspace/playground from the strip.
    public event Action? SetupChanged;

    /// The session's title at the top of the bubble (the agent's name for it, or its first words until then).
    void UpdateTitle()
    {
        if (TitleText == null) return;
        var t = Record is { } r && r.History.Count > 0 ? r.Title : "";
        TitleText.Text = t.Length > 0 ? t : "New conversation";
        TitleText.ToolTip = t.Length > 0 ? t : null;
        TitleText.Foreground = t.Length > 0 ? Fg : Muted;
    }

    public void RefreshSetup()
    {
        UpdateDecisionsChip();
        UpdateTitle();
        SetupStrip.Children.Clear();
        var s = Record;
        if (s == null) { SetupStrip.Visibility = Visibility.Collapsed; return; }
        foreach (var w in s.Workspaces)
        {
            var ws = w;
            var chip = SessionsPanel.Chip(ws.IsFolder ? "" : "", ws.Name + (ws.Edit ? "  ✎" : ""), SessionsPanel.Folder,
                $"Workspace: {ws.Path}\n{(ws.Edit ? "The agent can read and edit it." : "Read-only.")}\nClick to open · right-click for options");
            chip.Cursor = Cursors.Hand;
            chip.MouseLeftButtonUp += (_, _) => { try { System.Diagnostics.Process.Start("explorer.exe", $"\"{ws.Path}\""); } catch { } };
            var items = new List<(string, Action)>();
            // running in a canvas: a badge with its server's state (click: the canvas comes forward)
            var open = ws.IsFolder ? CanvasWindow.AppCanvasesOn(ws.Path) : new();
            if (open.Count > 0 && chip.Child is StackPanel csp)
            {
                var cw = open[0];
                var (dot, word) = cw.ServerState switch
                {
                    "on" => (Color.FromRgb(0x22, 0xC5, 0x5E), "canvas"),
                    "failed" => (Color.FromRgb(0xEF, 0x44, 0x44), "canvas: failed"),
                    "direct" => (Color.FromRgb(0x5C, 0xE1, 0xFF), "canvas"),
                    _ => (Color.FromRgb(0xF5, 0x9E, 0x0B), "canvas: starting"),
                };
                var badge = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(7, 0, 0, 0), Cursor = Cursors.Hand };
                badge.Children.Add(new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = Frozen(dot), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 4, 0) });
                badge.Children.Add(new TextBlock { Text = word, FontSize = 11, Foreground = Frozen(dot), VerticalAlignment = VerticalAlignment.Center });
                badge.MouseLeftButtonUp += (_, e) => { e.Handled = true; cw.Bring(); };
                csp.Children.Add(badge);
                chip.ToolTip = $"Workspace: {ws.Path}\nRunning in the canvas \"{cw.Ref.Title}\" ({cw.Ref.Root}): {word.Replace("canvas: ", "")}" +
                               "\nClick the badge to show it · click the folder to open it · right-click for options";
                foreach (var c in open) { var cc = c; items.Add((open.Count > 1 ? $"Show canvas \"{cc.Ref.Title}\"" : "Show canvas", () => cc.Bring())); }
            }
            // its web front ends (a monorepo has a few), or the folder itself: looked for when the menu opens (disk reads)
            List<(string, Action)> Menu(bool scan)
            {
                var all = new List<(string, Action)>(items);
                if (scan && open.Count == 0 && ws.IsFolder && System.IO.Directory.Exists(ws.Path))
                {
                    var uis = CanvasMirror.UiFolders(ws.Path);
                    if (uis.Count == 0) uis.Add(ws.Path);
                    foreach (var ui in uis)
                    {
                        var dir = ui;
                        var name = string.Equals(dir.TrimEnd('\\'), ws.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? ws.Name : ws.Name + " " + System.IO.Path.GetFileName(dir);
                        all.Add((uis.Count > 1 ? $"Open in canvas: {System.IO.Path.GetRelativePath(ws.Path, dir)}" : "Open in canvas", () =>
                        {
                            CanvasBoard.For(s).OpenProject(dir, name);
                            RefreshSetup();
                        }));
                    }
                }
                all.Add((ws.Edit ? "Make read-only" : "Allow edits", () => { ws.Edit = !ws.Edit; SetupChanged?.Invoke(); }));
                all.Add(("Remove workspace", () => { s.Workspaces.Remove(ws); SetupChanged?.Invoke(); }));
                return all;
            }
            chip.ContextMenu = SessionsPanel.Menu(Menu(false).ToArray());
            chip.ContextMenuOpening += (_, _) => chip.ContextMenu = SessionsPanel.Menu(Menu(true).ToArray());
            SetupStrip.Children.Add(chip);
        }
        foreach (var p in s.Playgrounds)
        {
            var pg = p;
            var chip = SessionsPanel.Chip(pg.IsBrowser ? "" : "", pg.Label, SessionsPanel.Accent,
                $"Playground: {pg.Process}{(pg.Url != null ? " · " + pg.Url : "")}\n{pg.Title}\nRight-click to remove");
            chip.ContextMenu = SessionsPanel.Menu(("Remove playground", () => { s.Playgrounds.Remove(pg); SetupChanged?.Invoke(); }));
            SetupStrip.Children.Add(chip);
        }
        SetupStrip.Visibility = SetupStrip.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// A small note in the conversation from Computah (not sent to the agent).
    public void Notice(string text)
    {
        Expand();
        AddNote(text);
    }

    void AddNote(string text)
    {
        Messages.Children.Add(new TextBlock
        {
            Text = text, FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 6),
        });
        Scroller.ScrollToEnd();
    }

    // ---------- hints ----------

    /// Draw the agent's hints on the monitor of the latest screenshot. A new reply replaces older hints.
    /// The working area of this bubble's monitor, in WPF units (where cards pop up).
    Rect WorkAreaDips()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var wa = hwnd != IntPtr.Zero ? System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea
                                     : System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Rect(wa.Left / dpi.DpiScaleX, wa.Top / dpi.DpiScaleY, wa.Width / dpi.DpiScaleX, wa.Height / dpi.DpiScaleY);
    }

    /// Lists a change with the commands (the floating button's tags): (the change, how to open its card) → shown there.
    public Func<FileChange, Action<FileChange>, bool>? ChangeListed;

    /// The agent changed a file: show the change on screen.
    void ShowChange(FileChange c)
    {
        if (closed) return;
        var turn = turnNo;
        void Card(FileChange x) => PeekWindow.ShowChange(x, WorkAreaDips(), this, (path, isUndone) => changeUndone[path] = isUndone, turn);
        // a tag with the commands by the floating button ("file +12 −3"): its click opens the card. Without the
        // floating button: the app canvas's image gets a quiet notice (its page shows the change already), other files
        // the card at once.
        if (ChangeListed?.Invoke(c, Card) == true) { }
        else if (InCanvasImage(c.Path))
            ChangeToast.Show(c, WorkAreaDips(), all => { foreach (var x in all) Card(x); });
        else Card(c);
        if (changesTurn != turnNo) { changesTurn = turnNo; changesInTurn = 0; }
        changesInTurn++;
        UpdatePlaceholder();
    }

    static bool InCanvasImage(string path)
    {
        try { return Path.GetFullPath(path).StartsWith(CanvasWindow.MirrorHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    // Undo/redo of the agent's changes: what the file is now vs. what the agent was last told.
    readonly Dictionary<string, bool> changeUndone = new(StringComparer.OrdinalIgnoreCase);
    int turnNo;   // counts requests (typed, Telegram, a shift step, a wake), not automatic continuations
    internal int TurnNo => turnNo;
    readonly Dictionary<string, bool> agentThinksUndone = new(StringComparer.OrdinalIgnoreCase);

    /// Undo/redo the agent doesn't know about yet (an undo then redo before the next message cancels out).
    string? UndoNews()
    {
        var lines = new List<string>();
        foreach (var (path, isUndone) in changeUndone)
        {
            if (agentThinksUndone.TryGetValue(path, out var known) && known == isUndone) continue;
            agentThinksUndone[path] = isUndone;
            lines.Add(isUndone
                ? $"[Computah] The user UNDID your {path}; the file is back to how it was before that edit."
                : $"[Computah] The user REDID your {path}; that edit is applied again.");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    /// replay: shown again from its chip in the chat (map: the screenshot it was aimed with, kept with the chip).
    void ShowHints(List<HintTag> hints, bool replay = false, ScreenMap? replayMap = null)
    {
        if (closed) return;
        if (!replay) { AddHintChip(hints, lastScreen); RememberNumbered(hints, lastScreen); }
        // files and folders pop up as their own cards: no screenshot needed
        var peeks = hints.Where(h => h.Type is "file" or "folder" or "open").ToList();
        if (peeks.Count > 0)
        {
            var dips = WorkAreaDips();
            foreach (var p in peeks.Take(3))
                if (!PeekWindow.Show(p, dips, this)) AddNote($"Couldn't find {p.Get("path") ?? "that file"}.");
            hints = hints.Except(peeks).ToList();
            if (hints.Count == 0) return;
        }
        // a whole window or a whole monitor: found by title / number, on whichever monitor it is, no screenshot needed
        var placed = hints.Where(h => h.Type is "window" or "monitor" or "screen").ToList();
        if (placed.Count > 0)
        {
            foreach (var h in placed.Take(3)) ShowPlacedHint(h);
            hints = hints.Except(placed).ToList();
            if (hints.Count == 0) return;
        }
        // Without a screenshot there's nothing to point at, but drawings can still go in the middle of this screen.
        var map = replay ? replayMap : lastScreen;
        if (map == null)
        {
            hints = hints.Where(h => h.Type is "draw" or "drawing" or "sketch" or "svg").ToList();
            if (hints.Count == 0) return;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            map = ScreenMap.Identity(hwnd != IntPtr.Zero ? WF.Screen.FromHandle(hwnd).Bounds : WF.Screen.FromPoint(WF.Cursor.Position).Bounds);
        }
        if (overlay != null && (replay || overlayTurn != hintTurn || !overlay.IsVisible || overlay.MonitorRect != map.Monitor))
        {
            overlay.Close();
            overlay = null;
        }
        if (overlay == null)
        {
            overlay = new HintOverlay(map.Monitor);

            var o = overlay;
            o.Closed += (_, _) => { if (overlay == o) overlay = null; };
            overlayTurn = hintTurn;
            o.Show();
        }
        foreach (var h in hints.Take(5)) overlay.Add(h, map);
        WatchHintHoles();
    }

    /// &lt;hint type="window" title="..." process="..."/&gt; frames that window; &lt;hint type="monitor" monitor="N"/&gt;
    /// makes that monitor's edges glow. Each gets its own overlay on the monitor it targets.
    void ShowPlacedHint(HintTag h)
    {
        System.Drawing.Rectangle mon, target;
        string type;
        if (h.Type == "window")
        {
            var title = h.Get("title") ?? h.Get("window") ?? h.Get("name");
            var win = Monitors.Find(title, h.Get("process") ?? h.Get("app"));
            if (win == null)
            {
                AddNote($"Couldn't find a window called \"{title ?? h.Get("process")}\".");
                pendingReport = (pendingReport != null ? pendingReport + "\n" : "") +
                                $"[Computah] Your window hint found no visible window matching \"{title ?? h.Get("process")}\".";
                return;
            }
            mon = Monitors.MonitorOf(win.Handle);
            target = System.Drawing.Rectangle.Intersect(win.Rect, mon);
            type = "window-frame";
        }
        else
        {
            var n = h.Num("monitor");   // (an n="2" the agent wrote is moved to monitor by HintFilter)
            if (double.IsNaN(n) || Monitors.Get((int)n) is not { } m)
            {
                AddNote($"There is no monitor {h.Get("monitor") ?? "(missing number)"}.");
                return;
            }
            mon = target = m;
            type = "monitor-frame";
        }
        if (target.Width <= 0 || target.Height <= 0) return;

        var tag = new HintTag { Name = "hint" };
        tag.Attr["type"] = type;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        tag.Attr["x"] = (target.X - mon.X).ToString(inv);
        tag.Attr["y"] = (target.Y - mon.Y).ToString(inv);
        tag.Attr["w"] = target.Width.ToString(inv);
        tag.Attr["h"] = target.Height.ToString(inv);
        if (h.Label != null) tag.Attr["label"] = h.Label;
        if (h.Get("n") is { } hintNo) tag.Attr["n"] = hintNo;   // the same number as in the reply
        tag.Attr["seconds"] = h.Get("seconds") ?? "8";
        var o = new HintOverlay(mon);
        o.Show();
        o.Add(tag, ScreenMap.Identity(mon));
    }

    /// Frames an area of the screen (physical pixels) for a few seconds, with a label: not a numbered hint.
    bool ShowScreenBox(System.Drawing.Rectangle screen, string label, int seconds)
    {
        // the monitor with most of it
        var mon = Monitors.All().OrderByDescending(m => { var i = System.Drawing.Rectangle.Intersect(m, screen); return (long)i.Width * i.Height; })
                                .FirstOrDefault();
        var target = System.Drawing.Rectangle.Intersect(screen, mon);
        if (target.Width <= 0 || target.Height <= 0) return false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var tag = new HintTag { Name = "hint" };
        tag.Attr["type"] = "box";
        tag.Attr["x"] = (target.X - mon.X).ToString(inv);
        tag.Attr["y"] = (target.Y - mon.Y).ToString(inv);
        tag.Attr["w"] = target.Width.ToString(inv);
        tag.Attr["h"] = target.Height.ToString(inv);
        tag.Attr["label"] = label;
        tag.Attr["seconds"] = seconds.ToString(inv);
        var o = new HintOverlay(mon);
        o.Show();
        o.Add(tag, ScreenMap.Identity(mon));
        return true;
    }

    /// A tripwire's watched area, framed for 4 s where it is now (its window may have moved).
    void ShowWatchedArea(int id)
    {
        if (Tripwires.ScreenAreaOf(id) is not { } area) AddNote($"Tripwire #{id} isn't watching any more.");
        else if (!ShowScreenBox(area, $"👁 #{id}", 4)) AddNote($"Tripwire #{id} is watching, but its window isn't on screen now (minimized?).");
    }

    // ---------- conversation UI ----------

    void AddUserBubble(string text, string? attachLine)
    {
        History.Add(new Turn(true, text, attachLine));
        var sp = new StackPanel();
        if (attachLine != null)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 11, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = attachLine, FontSize = 12, Foreground = Muted, Margin = new Thickness(5, 0, 0, 1) });
            sp.Children.Add(line);
        }
        if (text.Length > 0)
        {
            var tb = MakeText(text, Fg);
            if (attachLine != null) tb.Margin = new Thickness(0, 3, 0, 0);
            sp.Children.Add(tb);
        }
        Messages.Children.Add(new Border
        {
            Child = sp,
            Background = UserBg,
            CornerRadius = new CornerRadius(12, 12, 4, 12),
            Padding = new Thickness(10, 6, 10, 7),
            Margin = new Thickness(48, 8, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
        });
    }

    void AddAssistantText(string text)
    {
        History.Add(new Turn(false, text, null));
        var tb = MakeText(text, Fg);
        tb.Margin = new Thickness(0, 4, 0, 8);
        Messages.Children.Add(tb);
        if (!streaming) NewReplyPieces();   // (a branch's words shown while a reply streams: that reply keeps its pieces)
        current = tb;
    }

    void AddError(string text)
    {
        var tb = MakeText(text, ErrorFg);
        tb.FontSize = 13;
        tb.Margin = new Thickness(0, 4, 0, 8);
        Messages.Children.Add(tb);
        Scroller.ScrollToEnd();
    }

    static TextBox MakeText(string text, Brush fg) => new()
    {
        Text = text,
        IsReadOnly = true,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        Foreground = fg,
        TextWrapping = TextWrapping.Wrap,
        Padding = new Thickness(0),
        FontSize = 14,
        SelectionBrush = AccentBrush,
        FocusVisualStyle = null,
        Cursor = Cursors.IBeam,
    };

    // ---------- placement ----------

    void PlaceNearCursor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var wa = WF.Screen.FromPoint(new System.Drawing.Point(anchorX, anchorY)).WorkingArea;

        int x = anchorX - 8;
        if (x + w > wa.Right) x = anchorX - w + 8;
        x = Math.Clamp(x, wa.Left, Math.Max(wa.Left, wa.Right - w));

        int y = anchorBelow ? anchorY + 6 : anchorY - h - 6;
        y = Math.Clamp(y, wa.Top, Math.Max(wa.Top, wa.Bottom - h));

        if (x != r.Left || y != r.Top)
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    // ---------- events ----------

    void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        userMoved = true;
        try { DragMove(); } catch { }
    }

    void Close_Click(object sender, RoutedEventArgs e) => Dismiss();

    void Send_Click(object sender, RoutedEventArgs e) => SendFromInput();

    void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && IsWorking && Input.Text.Trim().Length > 0)
        {
            // Ctrl+Enter while it works: interrupt and say this now
            e.Handled = true;
            var text = Input.Text;
            Input.Clear();
            LocalInput();
            Interrupt(text, fromTelegram: false);
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            SendFromInput();
        }
        else if (e.Key == Key.Back && Input.CaretIndex == 0 && Input.SelectionLength == 0 && attachments.Count > 0)
        {
            e.Handled = true;
            RemoveAttachment(attachments[^1]);
        }
        else if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && TryPasteImage())
        {
            e.Handled = true;
        }
    }

    /// Ctrl+V with an image on the clipboard: attach it as a tag (text pastes normally into the input).
    bool TryPasteImage()
    {
        try
        {
            if (WF.Clipboard.ContainsText() || !WF.Clipboard.ContainsImage()) return false;
            using var img = WF.Clipboard.GetImage();
            if (img == null) return false;
            var jpeg = Img.ScaledJpeg(img, 1568, 1_250_000).b64;
            var thumb = new Border
            {
                Width = 34, Height = 22, CornerRadius = new CornerRadius(4),
                Background = new ImageBrush(Thumbnail(jpeg)) { Stretch = Stretch.UniformToFill },
                BorderBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AddAttachment("pasted", "Pasted image", thumb, $"{img.Width}×{img.Height} image from the clipboard", image: jpeg);
            Attachments.Visibility = Visibility.Visible;
            UpdatePlaceholder();
            return true;
        }
        catch (Exception ex) { Paths.Log("paste image: " + ex.Message); return false; }
    }

    void SendFromInput()
    {
        var text = Input.Text;
        if (text.Trim().Length > 0) LocalInput();
        if (ScheduleCommand(text)) { Input.Clear(); return; }   // /schedule 1h …, /schedule 20:00 … (BubbleWindow.Schedule.cs)
        if (ShiftCommand(text)) { Input.Clear(); return; }   // /shift 1h, /shift off
        // during a shift the agent is nearly always busy: take the message now, deliver it at the next step
        if ((streaming || acting) && OnShift && text.Trim().Length > 0) { Input.Clear(); StepIn(text.Trim()); return; }
        if (streaming) return;
        if (text.Trim().Length == 0 && attachments.Count == 0) return;
        if (ColdCheckFirst(text)) return;   // an old conversation: maybe it belongs in a new session (BubbleWindow.Cold.cs)
        Input.Clear();
        Send(text);
    }

    void Input_TextChanged(object sender, TextChangedEventArgs e) =>
        Placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset - e.Delta * 0.5);
        e.Handled = true;
    }

    async void Copy_Click(object sender, RoutedEventArgs e)
    {
        var text = current == null ? null : ReplyText;
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch { return; }
        CopyGlyph.Text = "";
        await Task.Delay(1100);
        CopyGlyph.Text = "";
    }

    // ---------- helpers ----------

    static ImageSource Thumbnail(string jpegB64)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.StreamSource = new MemoryStream(Convert.FromBase64String(jpegB64));
        bi.DecodePixelHeight = 66;
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    static string Preview(string s) => s.Length <= 600 ? s : s[..600] + "…";

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}
