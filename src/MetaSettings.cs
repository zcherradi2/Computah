using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Assist;

/// Settings /tellme may change ("switch to Codex", "make vision narrow", "turn voice off"…). Only these keys, each
/// validated; anything that loosens safety (UltraTrust or MCP servers on, more mouse/keyboard control, fewer command
/// confirmations, clipboard or selection sent along) is held until the
/// person sends /confirm, because the state the model reads includes session replies that could carry injected text.
static class MetaSettings
{
    public sealed record Change(string Key, string Value, string Description, bool Risky);

    static readonly string[] Bools = { "ultraTrust", "deterministicChecks", "screenDiff", "voice", "attachClipboard", "captureSelection", "sendCursorCrop", "showDock", "loadMcpServers", "visibleInRecordings", "secondMouse", "canvasHelper", "callSpeaks" };

    /// What the model is told it can change, with the current values.
    public static string Describe(Settings s)
    {
        var agents = Agents.All().Select(a =>
        {
            var found = a.BuiltIn ? a.HasKey : Agents.ById(a.Id) != null;
            return $"{a.Id} ({a.Name}{(found ? "" : ", NOT available")})";
        });
        var sb = new StringBuilder();
        sb.AppendLine("CHANGEABLE SETTINGS (key: allowed values; current value)");
        sb.AppendLine($"- agent: the agent for NEW sessions, one of {string.Join(", ", agents)}; now {s.Agent}");
        sb.AppendLine($"- sight: perfect | blurry | narrow | none (what the agent sees of the screen; blurry: low-res screen + sharp crop, cheaper); now {s.SightMode}");
        sb.AppendLine($"- control: off | ask | on (mouse/keyboard); now {s.Control}");
        sb.AppendLine($"- commands: ask | auto | all (built-in agent's shell); now {s.CommandMode}");
        sb.AppendLine($"- ultraTrust: true | false (no confirmations at all); now {s.UltraTrust.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- voice: true | false; now {s.Voice.ToString().ToLowerInvariant()}. voiceModel: base | small | turbo (most accurate, slow live); now {s.VoiceModel}. voiceLanguage: auto or a code like en, fr, ar; now {s.VoiceLanguage}");
        sb.AppendLine($"- callSpeaks: true | false (on a call, replies are spoken aloud by a local voice); now {s.CallSpeaks.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- deterministicChecks: true | false (beta: the agent proves each on-screen step with checks; a screenshot only when one fails); now {s.DeterministicChecks.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- secondMouse: true | false (beta: the agent works beside the user in the background instead of taking their mouse); now {s.SecondMouse.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- visibleInRecordings: true | false (Computah's bubbles and cards show in screen recordings / screen sharing); now {s.VisibleInRecordings.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- screenDiff: true | false (send only what changed on screen); now {s.ScreenDiff.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- canvasHelper: true | false (the app canvas asks a quick small-model helper before the session's agent; off: straight to the agent); now {s.CanvasHelper.ToString().ToLowerInvariant()}");
        sb.AppendLine($"- screenGrid: 0-32 (after actions only the changed cells of an N x N grid are sent; 0 = whole screenshots); now {s.ScreenGrid}");
        sb.AppendLine($"- keepScreenshotsDays: a number of days, -1 = forever; now {s.KeepScreenshotsDays}");
        sb.AppendLine($"- attachClipboard, captureSelection, sendCursorCrop, showDock (floating button), loadMcpServers: true | false; now " +
                      $"{s.AttachClipboard}, {s.CaptureSelection}, {s.SendCursorCrop}, {s.ShowDock}, {s.LoadMcpServers}".ToLowerInvariant());
        sb.AppendLine("- role:<role>: the model one of Computah's roles uses with the chosen agent (empty = default); roles: " +
                      string.Join(", ", Roles.All.Select(r => $"{r.Id} ({r.What}; now {(s.RoleModel(s.Agent, r.Id) is { Length: > 0 } rm ? rm : "default")})")));
        sb.AppendLine("- model:<agent id>: the model name for that agent (empty = its default); thinking:<agent id>: off | low | medium | high. " +
                      "Now: " + string.Join(", ", s.Models.Where(m => m.Value.Length > 0).Select(m => $"model:{m.Key}={m.Value}")
                                    .Concat(s.Thinking.Select(t => $"thinking:{t.Key}={t.Value}"))) );
        return sb.ToString();
    }

    /// Checks what the model asked for. Returns the valid changes (risky ones flagged) and the rejected ones with why.
    public static (List<Change> Ok, List<string> Rejected) Validate(Dictionary<string, string> asked, Settings s)
    {
        var ok = new List<Change>();
        var bad = new List<string>();
        foreach (var (rawKey, rawVal) in asked)
        {
            var key = rawKey.Trim();
            var v = rawVal.Trim();
            var lower = v.ToLowerInvariant();
            string? Enum(params string[] allowed) => allowed.Contains(lower) ? lower : null;
            switch (key)
            {
                case "agent":
                    var a = Agents.All().FirstOrDefault(x => x.Id.Equals(lower, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(v, StringComparison.OrdinalIgnoreCase));
                    if (a == null) { bad.Add($"agent \"{v}\": no such agent"); break; }
                    if (a.BuiltIn ? !a.HasKey : Agents.ById(a.Id) == null) { bad.Add($"{a.Name} isn't available on this computer"); break; }
                    ok.Add(new Change("agent", a.Id, $"agent for new sessions → {a.Name}", false));
                    break;
                case "sight":
                    if (Enum("perfect", "blurry", "narrow", "none") is { } sight) ok.Add(new Change(key, sight, $"sight → {sight}", false)); else bad.Add($"sight \"{v}\"");
                    break;
                case "control":
                    if (Enum("off", "ask", "on") is { } c) ok.Add(new Change(key, c, $"mouse/keyboard control → {c}", Looser(new[] { "off", "ask", "on" }, s.Control, c))); else bad.Add($"control \"{v}\"");
                    break;
                case "commands":
                    if (Enum("ask", "auto", "all") is { } cm) ok.Add(new Change(key, cm, $"agent commands → {cm}", Looser(new[] { "ask", "auto", "all" }, s.CommandMode, cm))); else bad.Add($"commands \"{v}\"");
                    break;
                case "voiceModel":
                    if (Enum("base", "small") is { } vm) ok.Add(new Change(key, vm, $"voice model → {vm}", false)); else bad.Add($"voiceModel \"{v}\"");
                    break;
                case "voiceLanguage":
                    if (System.Text.RegularExpressions.Regex.IsMatch(lower, "^(auto|[a-z]{2,3})$")) ok.Add(new Change(key, lower, $"voice language → {lower}", false));
                    else bad.Add($"voiceLanguage \"{v}\"");
                    break;
                case "screenGrid":
                    if (int.TryParse(v, out var grid) && grid >= 0 && grid <= 32) ok.Add(new Change(key, grid.ToString(), grid == 0 ? "changes-only screenshots → off" : $"changes-only screenshots → {grid}x{grid} grid", false));
                    else bad.Add($"screenGrid \"{v}\"");
                    break;
                case "keepScreenshotsDays":
                    if (int.TryParse(v, out var days) && days >= -1 && days <= 3650) ok.Add(new Change(key, days.ToString(), $"keep screenshots → {(days < 0 ? "forever" : days + " days")}", false));
                    else bad.Add($"keepScreenshotsDays \"{v}\"");
                    break;
                case var b when Bools.Contains(b):
                    if (lower is "true" or "false")
                        ok.Add(new Change(b, lower, $"{b} → {(lower == "true" ? "on" : "off")}",
                                          lower == "true" && (b == "ultraTrust" && !s.UltraTrust || b == "loadMcpServers" && !s.LoadMcpServers ||
                                                              b == "attachClipboard" && !s.AttachClipboard || b == "captureSelection" && !s.CaptureSelection)));
                    else bad.Add($"{b} \"{v}\"");
                    break;
                case var m when m.StartsWith("model:"):
                    var mid = m[6..];
                    if (Agents.All().All(x => x.Id != mid)) { bad.Add($"{m}: no such agent"); break; }
                    if (v.Length > 80 || !System.Text.RegularExpressions.Regex.IsMatch(v, @"^([A-Za-z0-9][\w.:\-\[\]/]*)?$")) { bad.Add($"{m} \"{v}\""); break; }
                    ok.Add(new Change(m, v, $"model for {Agents.NameOf(mid)} → {(v.Length == 0 ? "its default" : v)}", false));
                    break;
                case var r when r.StartsWith("role:"):
                    var role = r[5..];
                    if (Roles.All.All(x => x.Id != role)) { bad.Add($"{r}: no such role"); break; }
                    if (v.Length > 80 || !System.Text.RegularExpressions.Regex.IsMatch(v, @"^([A-Za-z0-9][\w.:\-\[\]/]*)?$")) { bad.Add($"{r} \"{v}\""); break; }
                    ok.Add(new Change(r, v, $"{Roles.All.First(x => x.Id == role).Name} model → {(v.Length == 0 ? "its default" : v)}", false));
                    break;
                case var t when t.StartsWith("thinking:"):
                    var tid = t[9..];
                    if (Agents.All().All(x => x.Id != tid)) { bad.Add($"{t}: no such agent"); break; }
                    if (Enum("off", "low", "medium", "high") is { } th) ok.Add(new Change(t, th, $"thinking for {Agents.NameOf(tid)} → {th}", false));
                    else bad.Add($"{t} \"{v}\"");
                    break;
                default:
                    bad.Add($"\"{key}\" can't be changed from here");
                    break;
            }
        }
        return (ok, bad);
    }

    /// Whether moving from `from` to `to` along a scale (strictest first) loosens it.
    static bool Looser(string[] scale, string from, string to) => Array.IndexOf(scale, to) > Array.IndexOf(scale, from);

    /// Writes the changes to settings.json.
    public static void Apply(IEnumerable<Change> changes)
    {
        var s = Settings.Load();
        foreach (var c in changes)
        {
            bool B() => c.Value == "true";
            switch (c.Key)
            {
                case "agent": s.Agent = c.Value; break;
                case "sight": s.Sight = c.Value; break;
                case "control": s.Control = c.Value; break;
                case "commands": s.Commands = c.Value; break;
                case "voiceModel": s.VoiceModel = c.Value; break;
                case "voiceLanguage": s.VoiceLanguage = c.Value; break;
                case "keepScreenshotsDays": s.KeepScreenshotsDays = int.Parse(c.Value); break;
                case "screenGrid": s.ScreenGrid = int.Parse(c.Value); break;
                case "ultraTrust": s.UltraTrust = B(); break;
                case "screenDiff": s.ScreenDiff = B(); break;
                case "canvasHelper": s.CanvasHelper = B(); break;
                case "deterministicChecks": s.DeterministicChecks = B(); break;
                case "voice": s.Voice = B(); break;
                case "callSpeaks": s.CallSpeaks = B(); break;
                case "attachClipboard": s.AttachClipboard = B(); break;
                case "captureSelection": s.CaptureSelection = B(); break;
                case "sendCursorCrop": s.SendCursorCrop = B(); break;
                case "showDock": s.ShowDock = B(); break;
                case "loadMcpServers": s.LoadMcpServers = B(); break;
                case "visibleInRecordings": s.VisibleInRecordings = B(); OwnWindows.SetVisible(s.VisibleInRecordings); break;
                case "secondMouse": s.SecondMouse = B(); break;
                case var m when m.StartsWith("model:"): s.Models[m[6..]] = c.Value; break;
                case var r when r.StartsWith("role:"): s.SetRoleModel(s.Agent, r[5..], c.Value); break;
                case var t when t.StartsWith("thinking:"): s.Thinking[t[9..]] = c.Value; break;
            }
        }
        s.Save();
    }
}
