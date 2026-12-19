using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using WF = System.Windows.Forms;

namespace Assist;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        using var mutex = new Mutex(true, "Computah_SingleInstance_v1", out bool first);
        if (!first)
        {
            // already running: launching it again shows the running one's sessions instead of doing nothing
            try { using var ev = EventWaitHandle.OpenExisting("Computah_ShowPanel_v1"); ev.Set(); } catch { }
            return;
        }
        using var showPanel = new EventWaitHandle(false, EventResetMode.AutoReset, "Computah_ShowPanel_v1");

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Paths.Log("UI error: " + e.Exception); e.Handled = true; };
        // every menu and tooltip in Computah's dark look (Theme.xaml), the tray menu too (TrayTheme)
        try { app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/Computah;component/src/Theme.xaml", UriKind.Relative) }); }
        catch (Exception ex) { Paths.Log("theme: " + ex.Message); }
        TrayTheme.Apply();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Paths.Log("Fatal: " + e.ExceptionObject);

        using var host = new AssistHost(app);
        new Thread(() => { while (showPanel.WaitOne()) app.Dispatcher.BeginInvoke(host.ShowPanelOnLaunch); })
            { IsBackground = true, Name = "second launch" }.Start();
        app.Run();
    }
}

sealed class AssistHost : IDisposable
{
    const int HotkeyContinue = 1; // Ctrl+Alt+A: add to the target session
    const int HotkeyNew = 2;      // Alt+A: start a new session
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "Computah";

    readonly Application app;
    readonly HwndSource msgWindow;
    readonly WF.NotifyIcon tray;
    readonly SessionStore store = SessionStore.Load();
    DockWindow? dock;
    BackgroundStrip? strip; // ghost icons of sessions working with their bubble closed
    ListeningBadge? listening; // shown while the computer's sound is being recorded (computah_listen)
    TelegramControl? telegram; // decisions to a Telegram group, answers back (Telegram.cs)
    SessionsPanel? panel;
    PickerWindow? picker;
    bool busy, sendQueued;
    readonly System.Windows.Threading.DispatcherTimer retention = new() { Interval = TimeSpan.FromHours(6) };
    int busyHotkey;

    public AssistHost(Application app)
    {
        this.app = app;

        // Message-only window that receives WM_HOTKEY.
        msgWindow = new HwndSource(new HwndSourceParameters("ComputahHotkeys")
        { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        msgWindow.AddHook(WndProc);

        // Computah's own windows (bubbles, cards, the button, hints) never appear in screenshots: they'd send other
        // sessions' chats to the model and be mistaken for targets. "Visible in screen recordings" shows them in
        // recordings and leaves them out only of Computah's own screenshots (OwnWindows).
        var settings = Settings.Load(); // creates settings.json on first run
        OwnWindows.VisibleInRecordings = settings.VisibleInRecordings;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is Window w) OwnWindows.OnLoaded(w);
        }));
        // a session's imaginations changed (added, moved, shown, hidden): save it, update the bubble, list and button
        MockupBoard.Changed += _ => Application.Current.Dispatcher.BeginInvoke(() => { store.Save(); RefreshUi(); });
        // canvases: saved with their session; a message typed in a canvas goes to that session (text only)
        CanvasBoard.Changed += _ => Application.Current.Dispatcher.BeginInvoke(() => store.Save());
        SystemAudio.Changed += () => Application.Current.Dispatcher.BeginInvoke(RefreshListening);
        // an agent's edit about to land in a canvas's file: the canvas outlines the part it targets
        AgentSession.Aiming += (path, old) => Application.Current.Dispatcher.BeginInvoke(() => CanvasBoard.Aim(path, old));
        // a branch of a session merged (a canvas's requests): its chat is told with its next message
        SessionContext.Merged += (sessionId, line) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (store.Sessions.FirstOrDefault(r => r.Id == sessionId) is { } rec && EnsureWindow(rec) is { } w) w.AddNews("A branch of this session merged: " + line);
        });
        // a branch's messages (the browser's chat, a canvas's) in its session's chat as they happen, not only once merged
        SessionContext.BranchSaid += (sessionId, where, user, reply, transcript) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (store.Sessions.FirstOrDefault(r => r.Id == sessionId) is { } rec && EnsureWindow(rec) is { } w)
                w.MirrorBranch(where, user, reply, transcript, act: where == "the Computah browser");
        });
        CanvasBoard.ChatRequested += (rec, title, context, text, images, reply) =>
        {
            if (EnsureWindow(rec) is not { } w) { reply("That session's agent isn't available."); return; }
            w.SendFromCanvas(title, context, text, images, reply);
        };
        // "Chat about this" on an imagination: its session's chat opens beside it, the imagination attached to the message
        MockupBoard.AskRequested += (rec, id, text, images, reply) =>
        {
            if (EnsureWindow(rec) is not { } w) { reply("That session's agent isn't available."); return; }
            w.SendAboutImagination(id, text, images, reply);
        };
        // the Computah browser's chat (Alt on a part of a page): the target session, as a branch of it
        BrowserWindow.ChatSend = BrowserChat;
        BrowserWindow.FocusedSession = () => store.Focused?.Id;
        BrowserWindow.BrowserClosed += () => { foreach (var b in browserBranches.Values) b.Close(); browserBranches.Clear(); };
        MockupBoard.HistoryRequested += (rec, id) => ImaginationHistoryWindow.ShowFor(rec, id);
        MockupBoard.ChatRequested += (rec, id) =>
        {
            if (EnsureWindow(rec) is not { } w) return;
            SetFocused(rec);
            w.ChatAbout(id);
        };

        // screenshot retention: at start, then every 6 hours (Computah usually stays running for days)
        _ = Task.Run(() => Paths.CleanScreenshots(settings.KeepScreenshotsDays));
        retention.Tick += (_, _) => _ = Task.Run(() => Paths.CleanScreenshots(Settings.Load().KeepScreenshotsDays));
        retention.Start();
        StartTelegram(); // only does something once a bot token is set
        // shifts and a locked PC: keep the computer awake while any session is on a shift (the screen may still lock),
        // and tell the sessions on shift (and the phone) when Windows locks or unlocks
        awake.Tick += (_, _) => KeepAwakeForShifts();
        HealthLog.Start(); // one line a minute about RAM/CPU/biggest processes: evidence if the PC ever freezes again
        // a tripwire fired, expired or stopped: tray, and Telegram in its session's topic (even if that bubble is closed)
        Tripwires.Fired += (w, text) => app.Dispatcher.BeginInvoke(() =>
        {
            tray?.ShowBalloonTip(8000, "Computah", text, WF.ToolTipIcon.Info);
            if (store.Sessions.FirstOrDefault(r => r.Id == w.SessionId) is { } rec)
            {
                telegram?.PostReply(rec, text);
                // planned a next step: the agent is woken with it, like a message scheduled for now (opens a closed session)
                if (Tripwires.WakeText(w) is { } wake)
                {
                    rec.Scheduled.Add(new ScheduledMessage { At = DateTime.Now, Text = wake, Kind = "tripwire" });
                    store.Save();
                    SendDueMessages();
                }
            }
        });
        awake.Start();
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        // shifts that were running when Computah (or Windows) stopped: resume them once the network is likely up
        var resume = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        resume.Tick += (_, _) => { resume.Stop(); ResumeShifts(); };
        resume.Start();
        // scheduled messages ("/schedule 1h …"): checked every 10 s
        var scheduler = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        scheduler.Tick += (_, _) => SendDueMessages();
        scheduler.Start();

        tray = new WF.NotifyIcon { Icon = MakeIcon(), Text = "Computah: Alt+A new, Ctrl+Alt+A continue", Visible = true };
        var menu = new WF.ContextMenuStrip();
        menu.Items.Add("New session  (Alt+A)", null, (_, _) => Trigger(HotkeyNew));
        menu.Items.Add("Continue target session  (Ctrl+Alt+A)", null, (_, _) => Trigger(HotkeyContinue));
        menu.Items.Add("Sessions…", null, (_, _) => TogglePanel());
        // Canvases: every session's canvases (built when the menu opens), and a new one
        var ownHistory = new WF.ToolStripMenuItem("Imaginations keep their own history") { CheckOnClick = true, Checked = Settings.Load().ImaginationOwnHistory,
            ToolTipText = "An imagination's own mini chat (the Computah face on it) keeps its conversation and versions with it, out of the session: cheaper, and the agent looks it up only when needed." };
        ownHistory.CheckedChanged += (_, _) => { var st = Settings.Load(); st.ImaginationOwnHistory = ownHistory.Checked; st.Save(); };
        menu.Items.Add(ownHistory);
        menu.Items.Add("Private apps…", null, (_, _) =>
        {
            var st = Settings.Load();
            var answer = TextPrompt.Ask(null, "Private apps (never shown to the agent)", string.Join(", ", st.PrivateApps ?? PrivateApps.Preset.ToList()),
                "Process names, separated by commas (see Task Manager > Details, without .exe). They're greyed out in every screenshot; " +
                "their elements and selected text aren't read, and the agent can't watch or click them. Empty: none.");
            if (answer == null) return;
            st.PrivateApps = answer.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(PrivateApps.Norm).Where(n => n.Length > 0).Distinct().ToList();
            st.Save();
        });
        menu.Items.Add("Imaginations per session…", null, (_, _) =>
        {
            var st = Settings.Load();
            var answer = TextPrompt.Ask(null, "Imaginations one session may have", st.MaxImaginations.ToString(),
                $"1 to {Settings.MaxImaginationsLimit}. Only the ones on screen use memory (about 20 to 40 MB each); hidden ones cost nothing.");
            if (answer != null && int.TryParse(answer, out var n))
            {
                st.MaxImaginations = Math.Clamp(n, 1, Settings.MaxImaginationsLimit);
                st.Save();
            }
        });
        var canvases = new WF.ToolStripMenuItem("Canvases");
        canvases.DropDownItems.Add("(none yet)");   // so the arrow shows; replaced on opening
        canvases.DropDownOpening += (_, _) => FillCanvasMenu(canvases);
        menu.Items.Add(canvases);
        menu.Items.Add("Computah browser", null, (_, _) => BrowserWindow.OpenForUser());
        menu.Items.Add("Run an app through Computah…", null, async (_, _) =>
        {
            // an app made on Chromium (VS Code, Slack, Discord…): started with its windows open to the agent
            using var pick = new WF.OpenFileDialog { Title = "Run an app through Computah", Filter = "Programs (*.exe)|*.exe", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\Programs" };
            if (pick.ShowDialog() != WF.DialogResult.OK) return;
            var said = await AppWrapper.Launch(pick.FileName, null);
            tray.ShowBalloonTip(6000, "Computah", said.Length > 240 ? said[..240] + "…" : said, WF.ToolTipIcon.Info);
        });
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Choose agent…", null, (_, _) => ShowPicker(firstRun: false));
        menu.Items.Add("Models…", null, (_, _) => ModelsWindow.ShowFor(AgentCall.Chosen()));
        menu.Items.Add("Profile…", null, (_, _) => ProfileWindow.ShowEditor());
        menu.Items.Add("Take the tour", null, (_, _) => FirstLook.StartTour(DockRect()));
        menu.Items.Add("Forget my API keys…", null, (_, _) =>
        {
            if (WF.MessageBox.Show("Remove the API keys and Telegram token saved in Computah? You'll be asked for a key again next time.",
                                   "Computah", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Question) != WF.DialogResult.Yes) return;
            BuiltinProviders.ForgetKeys();
            TelegramBridge.SaveToken(null);
            // keys still in the Windows environment: older Computah versions saved them there (or the person set them
            // for other tools): ask, never remove silently
            var left = BuiltinProviders.All.Select(p => p.KeyEnv)
                .Where(n => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n, EnvironmentVariableTarget.User))).ToList();
            if (left.Count > 0 && WF.MessageBox.Show(
                    $"Your Windows environment still has {string.Join(" and ", left)} (older Computah versions saved keys there, or you set them for other tools). " +
                    "Remove them too? Other programs that use them would stop working.", "Computah", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Question) == WF.DialogResult.Yes)
                foreach (var n in left)
                {
                    Environment.SetEnvironmentVariable(n, null, EnvironmentVariableTarget.User);
                    Environment.SetEnvironmentVariable(n, null, EnvironmentVariableTarget.Process);
                }
            tray.ShowBalloonTip(3000, "Computah", "Keys removed.", WF.ToolTipIcon.Info);
        });
        var control = new WF.ToolStripMenuItem("Mouse && keyboard control");
        foreach (var (label, value) in new[] { ("Off (agent must ask)", "off"), ("Ask me each time", "ask"), ("On", "on") })
        {
            var item = new WF.ToolStripMenuItem(label) { Tag = value };
            item.Click += (_, _) => { var s = Settings.Load(); s.Control = value; s.Save(); };
            control.DropDownItems.Add(item);
        }
        control.DropDownItems.Add(new WF.ToolStripSeparator());
        var checks = new WF.ToolStripMenuItem("Beta: deterministic checks (screenshot only when a check fails)") { CheckOnClick = true };
        checks.Click += (_, _) => { var s = Settings.Load(); s.DeterministicChecks = checks.Checked; s.Save(); };
        control.DropDownItems.Add(checks);
        var second = new WF.ToolStripMenuItem("Beta: second mouse (the agent works beside you, in the background)") { CheckOnClick = true };
        second.Click += (_, _) => { var s = Settings.Load(); s.SecondMouse = second.Checked; s.Save(); };
        control.DropDownItems.Add(second);
        control.DropDownOpening += (_, _) =>
        {
            var st = Settings.Load();
            foreach (var i in control.DropDownItems.OfType<WF.ToolStripMenuItem>().Where(i => i.Tag is string)) i.Checked = (string)i.Tag! == st.Control;
            checks.Checked = st.DeterministicChecks;
            second.Checked = st.SecondMouse;
        };
        menu.Items.Add(control);
        var commands = new WF.ToolStripMenuItem("Agent commands (built-in agent)");
        foreach (var (label, value) in new[] { ("Ask before anything that changes files", "ask"),
                                               ("Auto: ask only for risky commands", "auto"),
                                               ("Never ask", "all") })
        {
            var item = new WF.ToolStripMenuItem(label) { Tag = value };
            item.Click += (_, _) => { var s = Settings.Load(); s.Commands = value; s.Save(); };
            commands.DropDownItems.Add(item);
        }
        commands.DropDownOpening += (_, _) =>
        {
            var current = Settings.Load().CommandMode;
            foreach (WF.ToolStripMenuItem i in commands.DropDownItems) i.Checked = (string)i.Tag! == current;
        };
        menu.Items.Add(commands);
        var ultra = new WF.ToolStripMenuItem("UltraTrust: never ask me anything");
        ultra.Click += (_, _) =>
        {
            var s = Settings.Load();
            if (!s.UltraTrust && WF.MessageBox.Show(
                    "With UltraTrust the agent runs any command, clicks and types anywhere without confirmation cards, " +
                    "and gets any file access it asks for. Claude Code runs with bypassPermissions.\n\n" +
                    "Esc and the hotkey still stop on-screen actions. Turn it on?",
                    "Computah: UltraTrust", WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Warning) != WF.DialogResult.Yes) return;
            s.UltraTrust = !s.UltraTrust;
            s.Save();
        };
        menu.Items.Add(ultra);
        menu.Items.Add(TelegramMenu());
        menu.Opening += (_, _) => ultra.Checked = Settings.Load().UltraTrust;
        var sight = new WF.ToolStripMenuItem("Sight");
        foreach (var (label, value) in new[] { ("Perfect: whole screen + elements", "perfect"), ("Blurry: low-res screen + sharp area + elements (about 4x cheaper)", "blurry"), ("Narrow: area around the pointer + elements", "narrow"), ("None: elements only, no image", "none") })
        {
            var item = new WF.ToolStripMenuItem(label) { Tag = value };
            item.Click += (_, _) => { var s = Settings.Load(); s.Sight = value; s.Save(); };
            sight.DropDownItems.Add(item);
        }
        sight.DropDownItems.Add(new WF.ToolStripSeparator());
        var diff = new WF.ToolStripMenuItem("Send only what changed (element lists)") { CheckOnClick = true };
        diff.Click += (_, _) => { var s = Settings.Load(); s.ScreenDiff = diff.Checked; s.Save(); };
        sight.DropDownItems.Add(diff);
        var grid = new WF.ToolStripMenuItem("After actions, send only what changed");
        foreach (var (label, n) in new[] { ("Off: always the whole screen", 0), ("Coarse grid (4x4)", 4), ("Grid 8x8 (default)", 8), ("Fine grid (12x12)", 12), ("Very fine (16x16)", 16) })
        {
            var gi = new WF.ToolStripMenuItem(label) { Tag = n };
            gi.Click += (_, _) => { var s = Settings.Load(); s.ScreenGrid = n; s.Save(); };
            grid.DropDownItems.Add(gi);
        }
        grid.DropDownOpening += (_, _) => { var g = Settings.Load().ScreenGrid; foreach (WF.ToolStripMenuItem i in grid.DropDownItems) i.Checked = (int)i.Tag! == g; };
        sight.DropDownItems.Add(grid);
        sight.DropDownOpening += (_, _) =>
        {
            var st = Settings.Load();
            foreach (var i in sight.DropDownItems.OfType<WF.ToolStripMenuItem>().Where(i => i.Tag is string))
                i.Checked = (string)i.Tag! == st.SightMode;
            diff.Checked = st.ScreenDiff;
        };
        menu.Items.Add(sight);
        var recordings = new WF.ToolStripMenuItem("Visible in screen recordings") { CheckOnClick = true,
            ToolTipText = "Show Computah's bubbles, cards and hints in screen recordings and screen sharing (they blink out for an instant when Computah takes its own screenshot)" };
        recordings.Click += (_, _) => { var s = Settings.Load(); s.VisibleInRecordings = recordings.Checked; s.Save(); OwnWindows.SetVisible(recordings.Checked); };
        menu.Opening += (_, _) => recordings.Checked = Settings.Load().VisibleInRecordings;
        var canvasHelper = new WF.ToolStripMenuItem("App canvas: quick helper first") { CheckOnClick = true,
            ToolTipText = "Off: the app canvas's messages go straight to the session's agent (the least waiting). On: a small model tries first and hands on what it can't do" };
        canvasHelper.Click += (_, _) => { var s = Settings.Load(); s.CanvasHelper = canvasHelper.Checked; s.Save(); };
        menu.Opening += (_, _) => canvasHelper.Checked = Settings.Load().CanvasHelper;
        menu.Items.Add(recordings);
        menu.Items.Add(canvasHelper);
        var voice = new WF.ToolStripMenuItem("Voice");
        var voiceOn = new WF.ToolStripMenuItem("Hold the hotkey to talk (and mic button)") { CheckOnClick = true };
        voiceOn.Click += (_, _) => { var s = Settings.Load(); s.Voice = voiceOn.Checked; s.Save(); };
        voice.DropDownItems.Add(voiceOn);
        voice.DropDownItems.Add(new WF.ToolStripSeparator());
        foreach (var m in Voice.Models)
        {
            var item = new WF.ToolStripMenuItem(m.Label) { Tag = m.Id };
            item.Click += (_, _) => { var s = Settings.Load(); s.VoiceModel = m.Id; s.Save(); };
            voice.DropDownItems.Add(item);
        }
        voice.DropDownOpening += (_, _) =>
        {
            var st = Settings.Load();
            voiceOn.Checked = st.Voice;
            var current = Voice.ModelFor(st);
            foreach (var i in voice.DropDownItems.OfType<WF.ToolStripMenuItem>().Where(i => i.Tag is string))
                i.Checked = (string)i.Tag! == current.Id;
        };
        menu.Items.Add(voice);
        var showDock = new WF.ToolStripMenuItem("Show floating button") { Checked = settings.ShowDock, CheckOnClick = true };
        showDock.CheckedChanged += (_, _) => { var s = Settings.Load(); s.ShowDock = showDock.Checked; s.Save(); SetDockVisible(showDock.Checked); };
        menu.Items.Add(showDock);
        menu.Items.Add("Open screenshots folder", null, (_, _) => Shell(Paths.Screenshots, true));
        menu.Items.Add("Command log", null, (_, _) =>
        {
            if (!File.Exists(CommandLog.File))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CommandLog.File)!);
                File.WriteAllText(CommandLog.File, "Computah command log: every command the agents ran and every mouse/keyboard action, with the session and its permissions.\n\n");
            }
            Shell(CommandLog.File, false);
        });
        menu.Items.Add("Edit settings", null, (_, _) => { Settings.Load(); Shell(Paths.SettingsFile, false); });
        var startup = new WF.ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled(), CheckOnClick = true };
        startup.CheckedChanged += (_, _) => SetStartup(startup.Checked);
        menu.Items.Add(startup);
        menu.Items.Add(new WF.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => app.Shutdown());
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) TogglePanel(); };

        var failed = new List<string>();
        if (!Native.RegisterHotKey(msgWindow.Handle, HotkeyContinue, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_A))
            failed.Add("Ctrl+Alt+A");
        if (!Native.RegisterHotKey(msgWindow.Handle, HotkeyNew, Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_A))
            failed.Add("Alt+A");
        if (failed.Count > 0)
            tray.ShowBalloonTip(4000, "Computah", string.Join(" and ", failed) + " already used by another app.", WF.ToolTipIcon.Warning);

        app.Dispatcher.BeginInvoke(() =>
        {
            SetDockVisible(settings.ShowDock);
            // Name older sessions that don't have a title yet.
            foreach (var rec in store.Sessions.Where(r => r.Name == null).ToList())
                if (Agents.ById(rec.AgentId) is { } a) MaybeNameSession(rec, a);
            // First start: who the user is (Profile.cs), then which agent to use.
            if (!Profile.Exists) ProfileWindow.FirstRun();
            // First run (or the chosen agent was uninstalled): ask which agent to use.
            if (Agents.Resolve(settings) == null) ShowPicker(firstRun: string.IsNullOrEmpty(settings.Agent));
        });
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            handled = true;
            Trigger(wParam.ToInt32());
        }
        return IntPtr.Zero;
    }

    // ---------- hotkeys ----------

    /// First press captures the screen into a compact input; pressing the same hotkey again sends it as is.
    /// Alt+A starts a new session. Ctrl+Alt+A adds to the target session (picked in the sessions panel, or
    /// the last one used), reopening its bubble with history if it was closed.
    async void Trigger(int hotkey)
    {
        FirstLook.Close(); // they pressed the hotkey: the coach card did its job
        // Double tap = A pressed again while the modifiers stayed held → send what's pending.
        // Pressing the whole chord again after letting go → re-capture (handled below).
        bool doubleTap = chordHeld && chordHotkey == hotkey;
        WatchChord(hotkey);

        var focusedWin = store.Focused?.Window;
        if (doubleTap)
        {
            if (busy) { if (hotkey == busyHotkey) sendQueued = true; }
            else if (focusedWin != null && focusedWin.CanSendAsIs(hotkey)) focusedWin.SendAsIs();
            return;
        }
        if (busy) return;

        var settings = Settings.Load();
        var agent = Agents.Resolve(settings);
        if (agent == null) { ShowPicker(firstRun: string.IsNullOrEmpty(settings.Agent)); return; }

        busy = true;
        busyHotkey = hotkey;
        sendQueued = false;
        holdWindow = null;
        if (settings.Voice) WatchHold(hotkey);
        try
        {
            // The hotkey during actions means "let me talk": stop them first (like Esc), so nothing types into the bubble.
            var actingWins = store.Sessions.Select(s => s.Window).Where(w => w is { IsActing: true }).ToList();
            foreach (var aw in actingWins) aw!.InterruptActions();
            for (int i = 0; i < 40 && actingWins.Any(w => w!.IsActing); i++) await Task.Delay(25);

            // The session this capture goes to. Alt+A pressed again while its popup is still unsent
            // re-captures into that same popup instead of opening another one.
            SessionRecord? rec = hotkey == HotkeyContinue ? store.Focused
                               : focusedWin != null && focusedWin.CanSendAsIs(hotkey) ? store.Focused : null;

            // Hide its popup so it isn't in the new screenshot.
            var existing = rec?.Window;
            if (existing is { IsVisible: true })
            {
                existing.Hide();
                await Task.Delay(120);
            }

            var ctx = await ContextCapture.CaptureAsync(settings);
            BubbleWindow w;
            if (rec?.Window != null) w = rec.Window;
            else if (rec != null && Agents.ById(rec.AgentId) is { } recAgent) w = OpenBubble(rec, recAgent, settings);
            else
            {
                rec = store.Create(agent.Id);
                w = OpenBubble(rec, agent, settings);
            }
            SetFocused(rec);
            holdWindow = w;

            // The window Computah was called from becomes (or refreshes) a playground of this session.
            if (Playgrounds.From(ctx) is { } pg)
            {
                rec.TouchPlayground(pg);
                store.Save();
                RefreshUi();
                if (pg.IsBrowser) _ = FillPlaygroundUrl(rec, pg, ctx.ForegroundHwnd);
            }

            w.AttachContext(ctx, hotkey);
            if (!w.IsVisible) w.Show();
            await ContextCapture.GrabSelectionAsync(ctx, settings);
            // A double tap can land at any point while we were busy: check only now, after the new
            // context is attached, so nothing resets it. It sends as soon as the bubble is ready.
            if (sendQueued) w.SendAsIs();
            w.ContextReady(ctx);
        }
        catch (Exception ex)
        {
            Paths.Log("trigger: " + ex);
            tray.ShowBalloonTip(4000, "Computah", ex.Message, WF.ToolTipIcon.Error);
        }
        finally { busy = false; }
    }

    BubbleWindow? holdWindow; // the bubble the current capture went to (hold-to-talk sends there)

    readonly Dictionary<string, BrowserBranch> browserBranches = new();   // session id → its browser branch

    /// A message from the Computah browser's chat: to the target session (the one Ctrl+Alt+A adds to; a new one when
    /// there's none). Claude Code: a branch of it (forked from its trunk, the session's chat not asked); otherwise the
    /// session's own chat takes it.
    async void BrowserChat(string context, string text, List<string> images, Action<string> reply)
    {
        try
        {
            var settings = Settings.Load();
            if (Agents.Resolve(settings) is not { } agent) { reply("Choose an agent first (tray → Agent)."); return; }
            // the session the chat was opened for (focus may have moved to another since), else the focused one
            var rec = BrowserWindow.ChatSession is { } pinned ? store.Sessions.FirstOrDefault(r => r.Id == pinned) ?? store.Focused : store.Focused;
            if (rec == null)
            {
                rec = store.Create(agent.Id);
                rec.Name = "Computah browser";
                store.Save(); SetFocused(rec); RefreshUi();
            }
            // "/shift 30m …": a shift in the session's chat, on this tab
            if (text.TrimStart().StartsWith("/shift", StringComparison.OrdinalIgnoreCase))
            {
                if (EnsureWindow(rec) is not { } sw) { reply("That session's agent isn't available."); return; }
                reply(sw.ShiftFrom("the Computah browser", context, text));
                return;
            }
            if (browserBranches.TryGetValue(rec.Id, out var cached) && cached.AgentId != agent.Id) { cached.Drop(); browserBranches.Remove(rec.Id); }
            if (!browserBranches.TryGetValue(rec.Id, out var branch) && BrowserBranch.ForChosen(rec.Id, rec.Title) is { } made)
                browserBranches[rec.Id] = branch = made;
            // carried through: its plan (or the time a long request gets) kept going until it's up or the chat is closed
            var chat = BrowserWindow.Current?.Chat;   // (on the app's UI thread, as its awaits resume)
            bool Open() => chat != null && BrowserWindow.Current?.Chat == chat;
            // its words only: its drawings, frames and mockups are shown from the session's chat (MirrorBranch)
            void Show(string s) => reply(HintFilter.Strip(s));
            if (branch != null && await branch.Converse(context, text, images, Show, Open) is { } answer)
            {
                answer = HintFilter.Strip(answer);
                reply(answer.Length > 0 ? answer : "Done.");
                return;
            }
            if (EnsureWindow(rec) is not { } w) { reply("That session's agent isn't available."); return; }
            w.SendFromCanvas("the Computah browser", context, text, images, reply, where: "the Computah browser");
        }
        catch (Exception ex) { Paths.Log("browser chat: " + ex.Message); reply("It couldn't be sent: " + ex.Message); }
    }

    /// Hold to talk: A still held 350 ms after the chord → record until it (or Alt) is released, then the bubble
    /// transcribes and sends it. Tapping (the usual press) or double-tapping is unaffected.
    async void WatchHold(int hotkey)
    {
        bool needCtrl = hotkey == HotkeyContinue;
        bool Held() => Native.IsDown(Native.VK_A) && Native.IsDown(Native.VK_MENU) && (!needCtrl || Native.IsDown(Native.VK_CONTROL));
        var sw = Stopwatch.StartNew();
        Recorder? rec = null;
        BubbleWindow? shown = null;
        try
        {
            // The microphone starts at the press, so the first word isn't lost; a release within 350 ms was a tap,
            // and that audio is thrown away.
            if (!Held() || !Recorder.HasMicrophone) return;
            rec = new Recorder();
            rec.Start();
            bool talking = false;
            var trace = new List<Pointing.Sample>();   // where the pointer is while they speak ("this", "here")
            while (Held())
            {
                if (Native.GetCursorPos(out var at) && Pointing.ShouldSample(trace, (int)sw.ElapsedMilliseconds, at.X, at.Y))
                    trace.Add(new((int)sw.ElapsedMilliseconds, at.X, at.Y));
                if (!talking && sw.ElapsedMilliseconds > 350) talking = true;
                if (talking && shown == null && holdWindow is { } w) { w.ShowListening(rec); shown = w; }
                if (sw.Elapsed > TimeSpan.FromMinutes(2)) break;
                await Task.Delay(15);
            }
            if (!talking) return;
            var samples = rec.Stop();
            while (busy) await Task.Delay(20); // the capture finishes (and the selection is grabbed) after the release
            var target = holdWindow ?? shown;
            if (Native.GetCursorPos(out var last)) trace.Add(new((int)sw.ElapsedMilliseconds, last.X, last.Y));
            if (target != null && !target.IsClosed) target.SendVoice(samples, trace, (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            Paths.Log("hold to talk: " + ex);
            tray.ShowBalloonTip(3000, "Computah", "Voice input: " + ex.Message, WF.ToolTipIcon.Warning);
        }
        finally { rec?.Dispose(); }
    }

    bool chordHeld;
    int chordHotkey, chordGen;

    /// Tracks whether the hotkey's modifiers stay held after a press (Alt, plus Ctrl for Ctrl+Alt+A).
    async void WatchChord(int hotkey)
    {
        int gen = ++chordGen;
        chordHeld = true;
        chordHotkey = hotkey;
        bool needCtrl = hotkey == HotkeyContinue;
        while (Native.IsDown(Native.VK_MENU) && (!needCtrl || Native.IsDown(Native.VK_CONTROL)))
        {
            await Task.Delay(15);
            if (gen != chordGen) return; // a newer press took over
        }
        if (gen == chordGen) chordHeld = false;
    }

    /// Browser playgrounds: read the tab's address in the background, then merge with an earlier entry for the same site.
    async Task FillPlaygroundUrl(SessionRecord rec, Playground pg, IntPtr hwnd)
    {
        var url = await Playgrounds.BrowserUrlAsync(hwnd);
        if (url == null) return;
        pg.Url = url;
        var dup = rec.Playgrounds.FirstOrDefault(x => x != pg && x.SameAs(pg));
        if (dup != null) { pg.Added = dup.Added; rec.Playgrounds.Remove(dup); }
        store.Save();
        RefreshUi();
    }

    BubbleWindow OpenBubble(SessionRecord rec, AgentInfo agent, Settings settings)
    {
        var w = new BubbleWindow(settings, agent, rec.AgentSessionId, rec.History, rec.SharedPaths);
        rec.Window = w;
        w.Record = rec;
        w.RefreshSetup();
        w.SetupChanged += () => { store.Save(); RefreshUi(); };
        w.AccessPaths = () => rec.AccessPaths;
        w.SessionContext = () => Playgrounds.Describe(rec, withNotes: true, codex: w.AgentId == "codex");
        w.WorkspaceAdded += (path, edit) => { rec.AddWorkspace(path, edit); store.Save(); RefreshUi(); };
        w.LogName = () => $"\"{rec.Title}\" (session {rec.Id[..8]})";
        w.Changed += () =>
        {
            rec.History = w.History.ToList();
            if (w.SessionId != null) rec.AgentSessionId = w.SessionId;
            if (w.HasConversation) rec.Updated = DateTime.Now;
            store.Save();
            RefreshUi();
            MaybeNameSession(rec, agent);
        };
        w.UserFocused += () => { if (store.FocusedId != rec.Id) SetFocused(rec); };
        w.ToolUsed += (tool, detail) => dock?.ShowCommand(rec, tool, detail);
        w.ChangeListed = (change, open) => dock?.ShowChange(rec, change, open) == true;
        w.TurnFinished += () => { dock?.CommandsDone(rec); Profile.Learner.Consider(rec); };
        w.BackgroundChanged += RefreshStrip;
        w.DecisionsMade += ds => telegram?.PostDecisions(rec, ds);
        w.DecisionsRequested += () => ShowDecisions(rec);
        w.AssistantReplied += text => telegram?.PostReply(rec, text);
        w.Notify += text => telegram?.PostReply(rec, text);
        w.MoveToNewSession += (text, ctx, hotkey) =>
        {
            // the cold-session check: this message starts a new session instead (its capture goes along)
            var st = Settings.Load();
            if (Agents.Resolve(st) is not { } chosen) { w.Notice("No agent is chosen: pick one in the tray first."); return; }
            var nrec = store.Create(chosen.Id);
            var nw = OpenBubble(nrec, chosen, st);
            SetFocused(nrec);
            w.Hide();
            nw.SendMoved(text, ctx, hotkey);
            store.Save();
            RefreshUi();
        };
        w.AgentChanged += a => { rec.AgentId = a.Id; rec.AgentSessionId = null; store.Save(); RefreshUi(); };
        w.SendToPhone += tag => { if (telegram != null) telegram.SendFromAgent(rec, tag); else w.Notice("Telegram isn't set up: nothing was sent."); };
        w.NeedsAttention += () => tray.ShowBalloonTip(5000, "Computah", $"\"{rec.Title}\" needs you: click its icon next to the Computah button.", WF.ToolTipIcon.Info);
        w.Closed += (_, _) =>
        {
            rec.Window = null;
            if (rec.History.Count > 0) Profile.Learner.Consider(rec, closing: true);
            if (rec.History.Count == 0) store.Remove(rec); // opened and closed without sending: don't keep it
            store.Save();
            RefreshUi();
        };
        return w;
    }

    // ---------- sessions ----------

    /// After the first answer, ask the agent for a short title and use it in the sessions list.
    async void MaybeNameSession(SessionRecord rec, AgentInfo agent)
    {
        if (rec.Name != null || rec.TitleRequested) return;
        var user = rec.History.FirstOrDefault(t => t.User);
        var answer = rec.History.FirstOrDefault(t => !t.User);
        if (user == null || answer == null) return;
        rec.TitleRequested = true;

        var userText = user.Text.Length > 0 ? user.Text : $"(shared {user.Attach ?? "their screen"} without typing anything)";
        var title = await Titles.GenerateAsync(agent, userText, answer.Text);
        if (title == null || rec.Name != null || !store.Sessions.Contains(rec)) return; // renamed meanwhile
        rec.Name = title;
        store.Save();
        telegram?.RenameTopic(rec);
        RefreshUi();
    }

    /// Files/folders dropped on the Computah button: share them with the target session (or a new one) and open it.
    /// `to`: a specific session (from the drag fan), null = the target. `newSession`: start a fresh one.
    void ShareWithTarget(string[] paths, SessionRecord? to, bool newSession)
    {
        var settings = Settings.Load();
        var rec = newSession ? null : to ?? store.Focused;
        if (rec != null && !store.Sessions.Contains(rec)) rec = null;
        var w = rec?.Window;
        if (w == null)
        {
            var agent = rec != null ? Agents.ById(rec.AgentId) : Agents.Resolve(settings);
            if (agent == null) { ShowPicker(firstRun: string.IsNullOrEmpty(settings.Agent)); return; }
            rec ??= store.Create(agent.Id);
            w = OpenBubble(rec, agent, settings);
        }
        SetFocused(rec!);
        // Folders dropped on the button become the session's workspaces; files are shared with the next message.
        var folders = paths.Where(System.IO.Directory.Exists).ToList();
        var added = folders.Where(f => rec!.AddWorkspace(f)).ToList();
        if (added.Count > 0)
            w.Notice("Workspace: " + string.Join(", ", added.Select(f => System.IO.Path.GetFileName(f.TrimEnd('\\')))) +
                     ". The agent will focus its work there and can edit it (every change shows up with Undo).");
        else if (folders.Count > 0) w.Notice("Already a workspace of this session.");
        var files = paths.Except(folders).ToArray();
        if (files.Length > 0) w.ShareFiles(files);
        store.Save();
        RefreshUi();
        Native.GetCursorPos(out var pt);
        w.ShowFocused(pt.X, pt.Y);
    }

    /// From the sessions panel: show the conversation as it is, next to the mouse, without capturing anything.
    void OpenSession(SessionRecord rec)
    {
        var w = rec.Window;
        if (w == null)
        {
            var agent = Agents.ById(rec.AgentId);
            if (agent == null)
            {
                tray.ShowBalloonTip(3000, "Computah", $"{Agents.NameOf(rec.AgentId)} isn't installed any more.", WF.ToolTipIcon.Warning);
                return;
            }
            w = OpenBubble(rec, agent, Settings.Load());
        }
        SetFocused(rec);
        Native.GetCursorPos(out var pt);
        w.ShowFocused(pt.X, pt.Y);
    }

    void SetFocused(SessionRecord rec)
    {
        if (!store.Sessions.Contains(rec)) store.Sessions.Add(rec);
        store.FocusedId = rec.Id;
        store.Save();
        RefreshUi();
    }

    void RefreshUi()
    {
        RefreshStrip();
        dock?.Refresh();
        panel?.Refresh();
        foreach (var s in store.Sessions) s.Window?.RefreshSetup();
    }

    // ---------- Telegram ----------

    /// The session's bubble, opened (hidden) if it has none: Telegram can start an agent without anything on screen.
    /// Scheduled messages that are due: each goes to its session (opened in the background if its chat is closed),
    /// as if typed then. One per session per tick; a session busy with a reply tries again in 30 s.
    void SendDueMessages()
    {
        var now = DateTime.Now;
        bool changed = false;
        foreach (var rec in store.Sessions.ToList())
        {
            var due = rec.Scheduled.Where(s => s.At <= now).OrderBy(s => s.At).FirstOrDefault();
            if (due == null) continue;
            var w = EnsureWindow(rec);
            if (w == null) { due.At = now.AddMinutes(5); changed = true; continue; }
            try
            {
                if (w.RunScheduled(due)) { rec.Scheduled.Remove(due); Paths.Log($"schedule: sent \"{rec.Title}\" message set at {due.Created:HH:mm}"); }
                else due.At = now.AddSeconds(30);
            }
            catch (Exception ex) { Paths.Log("schedule: " + ex.Message); rec.Scheduled.Remove(due); }
            changed = true;
        }
        if (changed) { store.Save(); RefreshUi(); }
    }

    /// Tray > Canvases: one entry per canvas (newest sessions first), then "New canvas".
    void FillCanvasMenu(WF.ToolStripMenuItem root)
    {
        root.DropDownItems.Clear();
        foreach (var rec in store.NewestFirst.Where(r => r.Canvases.Count > 0))
            foreach (var c in rec.Canvases)
            {
                var r = rec; var cr = c;
                var item = new WF.ToolStripMenuItem($"{(c.Icon != null ? c.Icon + "  " : "")}{c.Title}   ·   {rec.Title}") { ToolTipText = c.Path, Enabled = System.IO.File.Exists(c.Path) };
                item.Click += (_, _) => CanvasBoard.For(r).Open(cr).Activate();
                root.DropDownItems.Add(item);
            }
        if (root.DropDownItems.Count == 0) root.DropDownItems.Add(new WF.ToolStripMenuItem("No canvases yet") { Enabled = false });
        root.DropDownItems.Add(new WF.ToolStripSeparator());
        root.DropDownItems.Add("New canvas", null, (_, _) => NewCanvas());
    }

    /// Tray > New canvas: an empty canvas for the target session (a new session when there is none).
    void NewCanvas()
    {
        var rec = store.Focused;
        if (rec == null)
        {
            var st = Settings.Load();
            if (Agents.Resolve(st) is not { } agent) { ShowPicker(firstRun: false); return; }
            rec = store.Create(agent.Id);
            rec.Name = "Canvas";
            SetFocused(rec);
        }
        CanvasBoard.For(rec).OpenNew().Activate();
        store.Save();
    }

    BubbleWindow? EnsureWindow(SessionRecord rec)
    {
        if (rec.Window is { IsClosed: false } w) return w;
        var agent = Agents.ById(rec.AgentId);
        return agent == null ? null : OpenBubble(rec, agent, Settings.Load());
    }

    /// The Decisions window of a session (from the bubble, the Sessions list or a ghost icon).
    void ShowDecisions(SessionRecord rec)
    {
        DecisionsWindow.allDecisions = () => store.Sessions.SelectMany(r => r.Decisions).ToList();
        _ = DecisionsWindow.ShowFor(rec, EnsureWindow, () => { store.Save(); RefreshUi(); });
    }

    /// /computah <message> from Telegram: a new session with the default agent, working in the background.
    SessionRecord? NewRemoteSession(string message)
    {
        var settings = Settings.Load();
        var agent = Agents.Resolve(settings);
        if (agent == null) return null;
        var rec = store.Create(agent.Id);
        rec.Name = message.Length <= 40 ? message : message[..40].TrimEnd() + "…"; // until the agent names it
        var w = OpenBubble(rec, agent, settings);
        if (!w.SendRemote(message)) return null;
        store.Save();
        RefreshUi();
        return rec;
    }

    void StartTelegram()
    {
        telegram ??= new TelegramControl(store, EnsureWindow, RefreshUi)
        {
            NewSession = NewRemoteSession,
            CreateSession = () =>
            {
                var st = Settings.Load();
                if (Agents.Resolve(st) is not { } ag) return null;
                var r = store.Create(ag.Id);
                OpenBubble(r, ag, st);
                return r;
            },
            SettingsChanged = () => { SetDockVisible(Settings.Load().ShowDock); RefreshUi(); },
        };
        telegram.Restart(app.Dispatcher);
    }

    WF.ToolStripMenuItem TelegramMenu()
    {
        var root = new WF.ToolStripMenuItem("Telegram");
        var status = new WF.ToolStripMenuItem("") { Enabled = false };
        var token = new WF.ToolStripMenuItem("Set bot token…");
        token.Click += (_, _) =>
        {
            if (TelegramSetup.Show()) StartTelegram();
        };
        var link = new WF.ToolStripMenuItem("Link a group…");
        link.Click += (_, _) =>
        {
            if (telegram is not { Running: true }) { WF.MessageBox.Show("Set the bot token first.", "Computah: Telegram"); return; }
            var code = telegram.NewPairingCode();
            WF.MessageBox.Show($"In the Telegram group (with the bot added), send:\n\n/link {code}\n\nThe code works once, expires in 10 minutes and dies after 5 wrong tries. " +
                               "Whoever sends it gets remote control of Computah, so send it yourself.", "Computah: link a Telegram group",
                               WF.MessageBoxButtons.OK, WF.MessageBoxIcon.Information);
        };
        var test = new WF.ToolStripMenuItem("Send a test message");
        test.Click += (_, _) => telegram?.PostText("Computah is connected. Decisions from shifts will show up here.");
        var unlink = new WF.ToolStripMenuItem("Unlink the group");
        unlink.Click += (_, _) =>
        {
            var s = Settings.Load();
            s.TelegramChatId = null; s.TelegramChatTitle = null; s.TelegramUsers.Clear();
            s.Save();
        };
        root.DropDownItems.AddRange(new WF.ToolStripItem[] { status, new WF.ToolStripSeparator(), token, link, test, unlink });
        root.DropDownOpening += (_, _) =>
        {
            var s = Settings.Load();
            bool hasToken = TelegramBridge.Token() != null;
            status.Text = !hasToken ? "Not set up: set a bot token first"
                        : s.TelegramChatId == null ? "Bot ready: Link a group… gives the code to send"
                        : $"Linked to \"{s.TelegramChatTitle}\"";
            test.Enabled = hasToken && s.TelegramChatId != null;
            link.Enabled = hasToken;
            unlink.Enabled = s.TelegramChatId != null;
        };
        return root;
    }

    /// Reopens (hidden, as background sessions) every session whose saved shift was still running, and resumes it.
    void ResumeShifts()
    {
        foreach (var rec in store.Sessions.Where(r => r.Shift != null).ToList())
        {
            var st = rec.Shift!;
            var w = EnsureWindow(rec);
            if (w == null) { Paths.Log($"shift resume: {rec.Title}: its agent isn't available"); continue; }
            try { w.ResumeShift(st); }
            catch (Exception ex) { Paths.Log("shift resume: " + ex.Message); }
        }
        RefreshUi();
    }

    readonly System.Windows.Threading.DispatcherTimer awake = new() { Interval = TimeSpan.FromSeconds(30) };

    void KeepAwakeForShifts()
    {
        bool shift = store.Sessions.Any(r => r.Window?.OnShift == true);
        Native.SetThreadExecutionState(shift ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED : Native.ES_CONTINUOUS);
    }

    void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        bool? locked = e.Reason switch
        {
            Microsoft.Win32.SessionSwitchReason.SessionLock => true,
            Microsoft.Win32.SessionSwitchReason.SessionUnlock => false,
            _ => null,
        };
        if (locked is not bool l) return;
        app.Dispatcher.BeginInvoke(() =>
        {
            var onShift = store.Sessions.Where(r => r.Window?.OnShift == true).ToList();
            foreach (var r in onShift) r.Window!.ScreenLocked(l);
            if (onShift.Count > 0)
                telegram?.PostText(l ? $"🔒 The PC was locked: {onShift.Count} session(s) on a shift carry on with non-screen work."
                                     : "🔓 The PC was unlocked: on-screen work is possible again.");
        });
    }

    /// The session that started the recording: by its record id, or its Claude Code process's MCP key.
    SessionRecord? ListeningOwner() =>
        SystemAudio.Owner is not { } key ? null : store.Sessions.FirstOrDefault(r => r.Id == key || r.Window?.McpProcKey == key);

    /// The floating "listening" icon is up exactly while the computer's sound is being recorded.
    void RefreshListening()
    {
        if (!SystemAudio.Running) { listening?.Close(); listening = null; return; }
        if (listening is { IsClosed: false }) return;
        listening = new ListeningBadge(() => ListeningOwner() is { } r ? $"for “{r.Title}”" : "");
        listening.CanOpen = () => ListeningOwner() != null;
        listening.OpenRequested += () => { if (ListeningOwner() is { } r) OpenSession(r); };
        listening.StopRequested += () => SystemAudio.Hold($"the user stopped it at {DateTime.Now:HH:mm}");
        listening.Show();
    }

    void RefreshStrip()
    {
        var recs = store.Sessions.Where(s => s.Window is { InBackground: true, IsClosed: false }).ToList();
        if (strip is { IsClosed: true }) strip = null;   // a closed window can't be shown again: make a new one
        if (strip == null)
        {
            if (recs.Count == 0) return;
            strip = new BackgroundStrip(() => dock != null ? dock.ScreenRect : null);
            strip.OpenRequested += OpenSession;
            strip.StopRequested += rec => rec.Window?.StopWork();
            strip.CloseRequested += rec => rec.Window?.Close();
            strip.HangUpRequested += rec =>
            {
                if (rec.Window is not { } w) return;
                w.EndCall();
                if (!w.IsWorking) w.Close(); else RefreshStrip();   // hung up and nothing left to do: the hidden chat closes
            };
            strip.ReviewRequested += ShowDecisions;
        }
        strip.Show(recs);
    }

    void SetDockVisible(bool visible)
    {
        if (visible && dock == null)
        {
            dock = new DockWindow(store);
            dock.Clicked += TogglePanel;
            dock.ImaginationToggled += () => { if (store.Focused is { } f) MockupBoard.For(f).Toggle(); };
            dock.FilesDropped += ShareWithTarget;
            dock.Moved += RefreshStrip; // the ghosts follow the button (and may switch sides)
            dock.Show();
            dock.Refresh();
        }
        else if (!visible && dock != null)
        {
            panel?.SafeClose();
            dock.Close();
            dock = null;
        }
    }

    /// Computah was launched again while running: its sessions panel comes up (opened, not toggled closed).
    public void ShowPanelOnLaunch()
    {
        if (panel != null) { panel.Activate(); return; }
        TogglePanel();
    }

    void TogglePanel()
    {
        if (panel != null) { panel.SafeClose(); return; }
        if (dock == null) SetDockVisible(true); // the panel is anchored to the button
        panel = new SessionsPanel(store, dock!);
        panel.FocusRequested += SetFocused;
        panel.ImaginationToggled += rec => MockupBoard.For(rec).Toggle();
        panel.DecisionsRequested += rec => { panel?.SafeClose(); ShowDecisions(rec); };
        panel.OpenRequested += rec =>
        {
            panel?.SafeClose();
            OpenSession(rec);
        };
        panel.DeleteRequested += rec =>
        {
            telegram?.DeleteTopic(rec); // its Telegram topic goes with it
            MockupBoard.Drop(rec.Id);   // and its imaginations
            CanvasBoard.Drop(rec.Id);   // and its canvas windows (the files stay)
            var w = rec.Window;
            store.Remove(rec);
            store.Save();
            w?.Close();
            RefreshUi();
        };
        panel.SessionChanged += rec =>
        {
            store.Save();
            RefreshUi(); // an open bubble picks up the new access with its next message
        };
        panel.RenameRequested += (rec, name) =>
        {
            rec.Name = name;
            rec.TitleRequested = true; // the user's name wins over the automatic one
            store.Save();
            telegram?.RenameTopic(rec);
            RefreshUi();
        };
        panel.NewRequested += async () =>
        {
            panel?.SafeClose();
            await Task.Delay(160);
            Trigger(HotkeyNew);
        };
        panel.Closed += (_, _) => panel = null;
        panel.Show();
        panel.Activate();
    }

    // ---------- agent picker ----------

    void ShowPicker(bool firstRun)
    {
        if (picker != null) { picker.Activate(); return; }
        picker = new PickerWindow(Settings.Load().Agent, firstRun);
        picker.Closed += (_, _) =>
        {
            var chosen = picker.Chosen;
            picker = null;
            if (chosen == null) return;
            var s = Settings.Load();
            s.Agent = chosen;
            s.Save();
            if (firstRun) s.OnboardingTurns = FirstLook.Turns;   // First Look, for a new install only
            s.Save();
            var name = Agents.NameOf(chosen);
            tray.ShowBalloonTip(2500, $"Computah will use {name}", "Alt+A: new session · Ctrl+Alt+A: continue", WF.ToolTipIcon.None);
            if (firstRun) ShowWelcome();
        };
        picker.Show();
        picker.Activate();
    }

    System.Windows.Rect? DockRect() => dock is { IsVisible: true } d ? new System.Windows.Rect(d.Left, d.Top, d.Width, d.Height) : null;

    /// First run, after the agent picker: what Computah does, how much it may do with the mouse and keyboard, and the
    /// tour (WelcomeWindow, FirstLook.StartTour).
    void ShowWelcome()
    {
        var w = new WelcomeWindow(Profile.Load().Name.Trim());
        w.Closed += (_, _) =>
        {
            if (w.Control != null) { var s = Settings.Load(); s.Control = w.Control; s.Save(); }
            Paths.Log($"welcome: control {w.Control ?? "(unchanged)"}, tour {(w.Tour ? "yes" : "no")}");
            if (w.Tour) FirstLook.StartTour(DockRect());
            else FirstLook.ShowCoach(DockRect());
        };
        w.Show();
        w.Activate();
    }

    // ---------- misc ----------

    static void Shell(string path, bool folder)
    {
        try
        {
            if (folder) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { Paths.Log("open: " + ex.Message); }
    }

    static bool IsStartupEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunName) != null;
    }

    static void SetStartup(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue(RunName, false);
    }

    /// The embedded computah.ico at the tray's size for the current DPI.
    static Icon MakeIcon()
    {
        using var s = typeof(AssistHost).Assembly.GetManifestResourceStream("computah.ico")!;
        return new Icon(s, WF.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        telegram?.Stop();
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        store.Save();
        Native.UnregisterHotKey(msgWindow.Handle, HotkeyContinue);
        Native.UnregisterHotKey(msgWindow.Handle, HotkeyNew);
        tray.Visible = false;
        tray.Dispose();
        msgWindow.Dispose();
    }
}
