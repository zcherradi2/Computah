using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Anthropic.Models.Messages;

namespace Assist;

/// "Someday" notes: things the user says they want to do sometime, said to Computah from Telegram (a voice note, a
/// message, /tellme) without asking for it to be done now. They're saved instead of starting a session; /notes lists
/// them, /do N starts a session from one, /done N removes it. Responsible sees them (ideas for what to do next on a
/// shift), and /tellme can answer "what did I want to do?". Stored in %LOCALAPPDATA%\Computah\notes.json.
public static class Notes
{
    public sealed class Note
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
        public DateTime Created { get; set; } = DateTime.Now;
        public string Source { get; set; } = "telegram";
    }

    static readonly object gate = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string FilePath => Path.Combine(Db.DataDir, "notes.json");

    public static List<Note> All()
    {
        lock (gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Note>>(File.ReadAllText(FilePath)) ?? new() : new(); }
            catch (Exception ex) { Paths.Log("notes.json unreadable: " + ex.Message); try { File.Copy(FilePath, FilePath + ".unreadable", true); } catch { } return new(); }
        }
    }

    static void Save(List<Note> notes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(notes, Json));
        File.Move(tmp, FilePath, true);
    }

    public static Note Add(string text, string source)
    {
        lock (gate)
        {
            var notes = All();
            var n = new Note { Id = notes.Count == 0 ? 1 : notes.Max(x => x.Id) + 1, Text = text.Trim(), Source = source };
            notes.Add(n);
            Save(notes);
            return n;
        }
    }

    public static Note? Remove(int id)
    {
        lock (gate)
        {
            var notes = All();
            var n = notes.FirstOrDefault(x => x.Id == id);
            if (n == null) return null;
            notes.Remove(n);
            Save(notes);
            return n;
        }
    }

    public static Note? Get(int id) => All().FirstOrDefault(x => x.Id == id);

    /// "N3 (Nov 22): learn Rust" lines, or "" when there are none.
    public static string List(int max = 30) =>
        string.Join("\n", All().TakeLast(max).Select(n => $"N{n.Id} ({n.Created:MMM d}): {n.Text}"));

    // ---------- is this "do it now" or "someday"? ----------

    /// Words that may mean a plan for later (only then is the model asked; anything else starts a session at once).
    static readonly Regex Later = new(@"\bidea\s*:|\b(some ?day|some ?time|one day|at some point|eventually|later|in the future|next (week|month|year)|" +
                                      @"tomorrow|this (weekend|summer|year)|i (want|wanna|would like|['’]d like|need|have|should|plan|hope|intend)( to)?|" +
                                      @"i['’]?m (thinking|planning|going) (of|about|to)|remind me|note (that|this|down)|don['’]?t forget|" +
                                      @"un jour|plus tard|je (veux|voudrais|dois|devrais|pense)|rappelle|bientôt)\b", RegexOptions.IgnoreCase);

    public sealed record Intent(bool Later, string Note);

    /// Whether a message that would start a new session is really a note for later. Without a model, or when unsure: now.
    public static async Task<Intent> ClassifyAsync(string message)
    {
        if (!Later.IsMatch(message)) return new Intent(false, "");
        try
        {
            if (AgentCall.Chosen() is not { } agent) return new Intent(false, "");
            var text = await AgentCall.AskAsync(agent, ClassifyPrompt(message), Roles.Helpers, 300, "notes classify");
            return text == null ? new Intent(false, "") : ParseIntent(text);
        }
        catch (Exception ex) { Paths.Log("notes classify: " + ex.Message); return new Intent(false, ""); }
    }

    internal static string ClassifyPrompt(string message) => $$"""
        The owner of Computah (an AI assistant that runs tasks on their computer) sent this message from their phone. Decide
        whether they want a task done NOW, or are telling about something they want to do SOMEDAY / at some later time (a
        wish, plan, idea or reminder they're not asking to be started now).
        - "now": a request or question to act on now, even if it says "I want you to…", "I need…" or mentions a later
          deadline ("prepare the report for tomorrow" is now).
        - "later": "someday I want to learn Rust", "I should redo my portfolio at some point", "remind me to call the bank
          next week", "idea: an app that…", "I'd like to visit Japan one day".
        MESSAGE: {{message}}
        Reply with ONLY this JSON: {"kind": "now" | "later", "note": "for later: the plan as a short note in their own language, else empty"}
        """;

    internal static Intent ParseIntent(string text)
    {
        int a = text.IndexOf('{'), b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return new Intent(false, "");
        try
        {
            using var doc = JsonDocument.Parse(text[a..(b + 1)]);
            var kind = doc.RootElement.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            var note = doc.RootElement.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            return kind == "later" && note.Trim().Length > 0 ? new Intent(true, note.Trim()) : new Intent(false, "");
        }
        catch (JsonException) { return new Intent(false, ""); }
    }
}
