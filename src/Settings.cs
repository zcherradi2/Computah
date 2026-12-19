using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Assist;

static class Paths
{
    public static readonly string Root =
        typeof(Paths).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "ProjectDir")?.Value is string d && Directory.Exists(d)
            ? d : AppContext.BaseDirectory;

    /// Full-size PNG of each capture that was sent, kept for Settings.KeepScreenshotsDays (private data: never in the
    /// project folder).
    public static string Screenshots =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "screenshots");

    /// Deletes screenshots older than `days` days (a negative value keeps them forever).
    public static void CleanScreenshots(int days)
    {
        if (days < 0 || !Directory.Exists(Screenshots)) return;
        var cutoff = DateTime.Now.AddDays(-days);
        foreach (var f in Directory.EnumerateFiles(Screenshots, "*.png"))
            try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { }
    }

    /// Empty folder Claude runs in: outside any git repo and away from the screenshots,
    /// so Claude can only see what the user actually attaches.
    public static string Workspace
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "workspace");
            Directory.CreateDirectory(d);
            return d;
        }
    }
    /// Per user, next to the database (%LOCALAPPDATA%\Computah, or COMPUTAH_DATA_DIR): works wherever the app is
    /// installed. The first run after the move copies the old one from the project/app folder.
    public static string SettingsFile => Path.Combine(Db.DataDir, "settings.json");
    public static string LegacySettingsFile => Path.Combine(Root, "settings.json");
    /// The project folder in a dev build; installed elsewhere (a beta build), next to the database.
    public static string LogFile => Path.Combine(Root == AppContext.BaseDirectory ? Db.DataDir : Root, "assist.log");

    public static void Log(string msg)
    {
        try { File.AppendAllText(LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}"); } catch { }
    }
}

/// Effort levels (settings.thinking per agent, or a session's own). The CLI agents take them as they are;
/// the built-in agent maps them (BuiltinSession.ThinkingLevel: xhigh and max send its highest).
public static class EffortLevels
{
    public static readonly string[] Levels = { "low", "medium", "high", "xhigh", "max" };

    /// The level to pass on the command line, or null to leave the agent's own default.
    public static string? For(Settings s, string agent) => s.ThinkingFor(agent) switch
    {
        "off" or "none" or "fast" => "low",
        "on" => "medium",
        var v when Levels.Contains(v) => v,
        _ => null,
    };
}

public sealed class Settings
{
    /// Which console agent answers: "claude", "qwen". Empty = ask on startup.
    public string Agent { get; set; } = "";

    /// Model per agent; "" means that agent's own default.
    /// Claude Code: "sonnet", "haiku", "opus" or a full model id.
    public Dictionary<string, string> Models { get; set; } = new() { ["claude"] = "sonnet", ["qwen"] = "" };

    /// Old single-model setting (Claude only); moved into Models on load.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    public string ModelFor(string agent) => Models.TryGetValue(agent, out var m) ? m : "";

    /// A model per role (Roles) for each agent, "agent/role" → model; empty or missing = the role's default (the
    /// tasks model, or the agent's small model for helpers). The tasks role is Models[agent] itself.
    public Dictionary<string, string> RoleModels { get; set; } = new();

    public string RoleModel(string agent, string role) =>
        role == Roles.Tasks ? ModelFor(agent) : RoleModels.TryGetValue(agent + "/" + role, out var m) ? m : "";

    public void SetRoleModel(string agent, string role, string? model)
    {
        model = (model ?? "").Trim();
        if (role == Roles.Tasks) { Models[agent] = model; return; }
        if (model.Length == 0) RoleModels.Remove(agent + "/" + role); else RoleModels[agent + "/" + role] = model;
    }

    /// What the agent is asked when you press Enter without typing anything.
    public string Instruction { get; set; } =
        "Look at my screen around the mouse pointer, plus any selected text and clipboard content. " +
        "Work out what I most likely need help with and help directly: answer, explain, fix, translate or suggest the next step. Be concise.";

    /// Extra instructions added after Computah's built-in ones (see Prompts.cs).
    public string SystemPrompt { get; set; } = "";

    /// Mouse and keyboard control by the agent: "off" (it must ask first), "ask" (approve each batch), "on".
    public string Control { get; set; } = "off";

    /// Built-in agent's shell commands: "ask" (read-only ones run, everything else asks), "auto" (run unless they look
    /// risky: deleting or writing outside shared folders, pushing, installing, system changes, secrets; see
    /// CommandRisk) or "all" (never ask).
    public string Commands { get; set; } = "auto";
    /// UltraTrust: Computah and its agent do whatever they need with no confirmations at all: every command,
    /// mouse/keyboard actions without cards, file access requests granted, Claude Code with bypassPermissions.
    /// Esc and the hotkey still stop on-screen actions.
    public bool UltraTrust { get; set; } = false;

    /// Beta: the agent proves each on-screen step with <action type="check" .../> (Checks.cs) and gets a screenshot
    /// only when a check fails, instead of after every batch.
    public bool DeterministicChecks { get; set; } = false;

    /// Computah's windows show in screen recordings and screen sharing (demos); they're still left out of its own
    /// screenshots (OwnWindows). Off: they never appear in any capture.
    public bool VisibleInRecordings { get; set; } = false;

    /// Beta: the agent works beside the user instead of taking their mouse (SecondMouse.cs): element steps run in the
    /// background through UI Automation, other steps borrow the mouse/keyboard while the user pauses.
    public bool SecondMouse { get; set; } = false;

    /// Changes-only screenshots after actions (ScreenDiff.cs): the screen is compared with the previous one in an
    /// N×N grid and only the changed cells are sent. 0 = off (always whole screenshots).
    public int ScreenGrid { get; set; } = 8;

    /// First Look (FirstLook.cs): how many of the person's first messages still get starter chips and a short,
    /// pointing answer. Set to 3 by the first-run picker only (an existing install never sees it).
    public int OnboardingTurns { get; set; } = 0;
    /// Placeholder tips (Tips.cs): on, and how many times each was shown.
    public bool Tips { get; set; } = true;
    /// A reply stopping on an offer or a question carries on by itself (FollowThrough), up to twice per message.
    public bool AutoFollowThrough { get; set; } = true;
    /// The app canvas's quick helper (a small model) before the session's agent: off, every canvas message the canvas
    /// can't do by itself goes straight to the agent (one model, the least waiting; the helper comes back when tuned).
    public bool CanvasHelper { get; set; } = false;
    public Dictionary<string, int> TipsSeen { get; set; } = new();

    /// branchingContext (BranchContext.cs): the subtask being worked on stays in full, finished ones are merged into
    /// their summaries at the subtask's end (a small judge before each request). The built-in agent and Claude Code.
    public bool ContextBranches { get; set; } = true;

    /// Compact a conversation automatically (BubbleWindow.Model.cs) once its last request read this many tokens,
    /// before the next message goes out. 0 = never.
    public int AutoCompactTokens { get; set; } = AutoCompactDefault;

    /// Imaginations (mockups) one session may have (tray > Imaginations per session). Hidden ones cost no memory.
    public int MaxImaginations { get; set; } = 20;
    /// An imagination's own mini chat keeps its own history (with its versions) instead of going into the session
    /// (tray > Imaginations keep their own history).
    public bool ImaginationOwnHistory { get; set; }
    public const int MaxImaginationsLimit = 100;
    public const int AutoCompactDefault = 120_000;

    /// Telegram control (Telegram.cs): the group the bot posts Responsible's decisions to (set by /link) and who may
    /// answer there. The bot token is in the COMPUTAH_TELEGRAM_TOKEN user environment variable, not here.
    public long? TelegramChatId { get; set; }
    public string? TelegramChatTitle { get; set; }
    public List<long> TelegramUsers { get; set; } = new();
    /// The linked group has Topics on: each session gets its own topic (seen on /link and every message after).
    public bool TelegramTopics { get; set; }
    /// Replies on Telegram as voice notes: "auto" (when the person sent a voice note), "always", "off" (/voice).
    public string TelegramVoiceReplies { get; set; } = "auto";
    /// The control mode in effect: UltraTrust means "on".
    [JsonIgnore] public string EffectiveControl => UltraTrust ? "on" : Control;
    [JsonIgnore] public string CommandMode => Commands?.Trim().ToLowerInvariant() is "ask" or "all" ? Commands.Trim().ToLowerInvariant() : "auto";

    public bool ShowDock { get; set; } = true;
    /// The chat bubble's size after the person resized it (DIPs; null = the default: 488 wide, conversation up to 440 high).
    public double? ChatWidth { get; set; }
    public double? ChatHeight { get; set; }           // floating Computah button with the sessions list

    /// Attach whatever is on the clipboard automatically. Off by default: paste it yourself with Ctrl+V.
    public bool AttachClipboard { get; set; } = false;

    /// Days to keep the full-size screenshots of sent captures (-1 = forever). Unsent captures are deleted right away.
    public int KeepScreenshotsDays { get; set; } = 7;

    /// Process names never shown to the agent (PrivateApps.cs). Null: the preset (password managers).
    public List<string>? PrivateApps { get; set; }

    public bool CaptureSelection { get; set; } = true;// sends Ctrl+C to grab selected text (clipboard is restored)
    public bool SendCursorCrop { get; set; } = true;     // extra full-resolution crop around the pointer

    /// What the agent sees with each capture: "perfect" (whole screen + crop + element list), "narrow" (only a
    /// full-resolution view around the pointer, movable by the agent, + element list) or "none" (element list only).
    public string Sight { get; set; } = "perfect";
    [JsonIgnore] public string SightMode => Sight?.Trim().ToLowerInvariant() is "narrow" or "none" or "blurry" ? Sight.Trim().ToLowerInvariant() : "perfect";
    /// Send a window the agent saw recently as its changes only, instead of its whole element list again
    /// (see ScreenMemory). Element numbers stay stable either way.
    public bool ScreenDiff { get; set; } = true;
    /// Voice input: hold the hotkey (keep A down) and talk, or click the mic in the bubble. Transcribed on this machine.
    public bool Voice { get; set; } = true;
    /// Call mode: the agent's replies are spoken (Speaker: Kokoro, a local voice). CallVoice: its English voice.
    public bool CallSpeaks { get; set; } = true;
    public string CallVoice { get; set; } = "af_heart";
    public string VoiceModel { get; set; } = "base";      // see Voice.Models: "base" (fast), "small" (more accurate), "turbo" (most accurate, slow)
    public string VoiceLanguage { get; set; } = "auto";   // or a language code: "en", "fr", "ar"...
    public bool LoadMcpServers { get; set; } = false;    // MCP servers slow down startup
    public string AllowedTools { get; set; } = "";       // e.g. "Read WebSearch WebFetch"

    /// Built-in agents: how hard the model thinks before answering, per agent id: "off", "low", "medium", "high".
    /// Missing = the agent's default (Claude: medium; DeepSeek: off, i.e. its fast non-reasoning mode).
    public Dictionary<string, string> Thinking { get; set; } = new();
    /// The person's hooks (Hooks.cs): their commands run on session events. Not changeable from Telegram or by agents.
    public List<HookSpec> Hooks { get; set; } = new();
    public string ThinkingFor(string agent) => Thinking.TryGetValue(agent, out var t) ? t.Trim().ToLowerInvariant() : "";

    static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep ' readable
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// A hand-edited file can hold null where a list or map belongs: make them empty (and drop null entries).
    internal void Normalize()
    {
        Models = (Models ?? new()).Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
        RoleModels = (RoleModels ?? new()).Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
        Thinking = (Thinking ?? new()).Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => kv.Value);
        Hooks = (Hooks ?? new()).Where(h => h != null).ToList();
        // a text set to null in settings.json gets its default (code reads them without checking)
        var defaults = new Settings();
        foreach (var prop in typeof(Settings).GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanRead && p.CanWrite))
            if (prop.GetValue(this) == null && prop.GetValue(defaults) is string d) prop.SetValue(this, d);
        TelegramUsers ??= new();
    }

    /// A copy (sessions change their own model/effort on it without touching anyone else's).
    public Settings Copy()
    {
        var c = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, Opts), Opts) ?? new();
        c.ReadFailed = ReadFailed;   // a copy of stand-in defaults mustn't be saveable either
        return c;
    }

    public static Settings Load()
    {
        try
        {
            // moved to AppData: bring the old file along once (not in tests, which use their own data folder)
            if (!File.Exists(Paths.SettingsFile) && File.Exists(Paths.LegacySettingsFile) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPUTAH_DATA_DIR")))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.SettingsFile)!);
                File.Copy(Paths.LegacySettingsFile, Paths.SettingsFile);
            }
            if (File.Exists(Paths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<Settings>(ReadSettingsText(), Opts) ?? new Settings();
                s.Normalize();
                lastGood = s.Copy();
                if (s.Model != null)
                {
                    s.Models["claude"] = s.Model;
                    s.Model = null;
                    s.Save();
                }
                return s;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the file is there but couldn't be read (antivirus, sync, a save swapping it in): not broken, so its
            // settings aren't replaced with defaults — the last ones read stand in
            Paths.Log("settings.json unreadable for now: " + ex.Message);
            if (lastGood != null) return lastGood.Copy();
            return new Settings { ReadFailed = true };
        }
        catch (Exception ex)
        {
            // keep the user's file: the next save would otherwise replace it (Telegram link, models, trust) with defaults
            Paths.Log("settings.json invalid, using defaults: " + ex.Message);
            try
            {
                var bad = Paths.SettingsFile + ".unreadable";
                if (!File.Exists(bad)) File.Copy(Paths.SettingsFile, bad);
            }
            catch { }
            return new Settings();
        }

        var fresh = new Settings();
        fresh.Save();
        return fresh;
    }

    static Settings? lastGood;

    /// Set on defaults handed out because the file couldn't be read: saving them would overwrite the real ones.
    [System.Text.Json.Serialization.JsonIgnore] public bool ReadFailed { get; private set; }

    static string ReadSettingsText()
    {
        for (int i = 0; ; i++)
        {
            try { return File.ReadAllText(Paths.SettingsFile); }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && i < 4) { System.Threading.Thread.Sleep(50 * (i + 1)); }
        }
    }

    public void Save()
    {
        if (ReadFailed) { Paths.Log("settings save skipped: the file couldn't be read, so these are only defaults"); return; }
        try
        {
            // write a temporary file, then swap it in: a crash mid-write can't leave half a settings file
            Directory.CreateDirectory(Path.GetDirectoryName(Paths.SettingsFile)!);
            var tmp = Paths.SettingsFile + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";   // one per save: saves on two threads don't share it
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
            for (int i = 0; ; i++)
            {
                try { File.Move(tmp, Paths.SettingsFile, overwrite: true); break; }
                // another reader has it open (UnauthorizedAccess), antivirus or sync (IO): try again shortly
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && i < 9) { System.Threading.Thread.Sleep(30 * (i + 1)); }
                catch { try { File.Delete(tmp); } catch { } throw; }
            }
            lastGood = Copy();
        }
        catch (Exception ex) { Paths.Log("settings save: " + ex.Message); }
    }
}
