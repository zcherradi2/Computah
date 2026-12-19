using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Assist;

/// An app canvas's staged changes: what the agent mapped from the canvas to the project's source, shown on the running
/// app as a preview, and written into the project only when the user commits (then kept, or restored exactly).
/// The agent writes the stage file (`changes`); Computah keeps what was committed in a file of its own beside it.
public sealed class StageChange
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    /// A merge of the project's side of a clash: the image's start of those files before it and after it (taking it back
    /// puts the start back, so the next commit never writes the canvas's old text over the user's project edit).
    [JsonPropertyName("baseWas")] public Dictionary<string, string?>? BaseWas { get; set; }
    [JsonPropertyName("baseNow")] public Dictionary<string, string?>? BaseNow { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    /// What makes the running page look like the result until it's committed (the selector's elements, re-applied when
    /// the app re-renders).
    [JsonPropertyName("previews")] public List<StagePreview> Previews { get; set; } = new();
    /// CSS rules that preview it (the compiled form of what the edits write).
    [JsonPropertyName("css")] public string? Css { get; set; }
    [JsonPropertyName("edits")] public List<StageEdit> Edits { get; set; } = new();
    /// What the source change will be (the agent's words, for a change it showed from the chat).
    [JsonPropertyName("note")] public string? Note { get; set; }
    /// A change the user made on the canvas: what they did (the canvas's own description), and the part and thing it
    /// changed (one entry per part and thing).
    [JsonPropertyName("intent")] public JsonObject? Intent { get; set; }
    [JsonPropertyName("key")] public string? Key { get; set; }
    [JsonPropertyName("at")] public DateTime? At { get; set; }
    /// The page of the app it was made on (its path): shown and checked there.
    [JsonPropertyName("route")] public string? Route { get; set; }
    /// What the user did in the app to reach the part (clicked “Modifier”, tab “Coûts”…): the agent finds it by context too.
    [JsonPropertyName("trail")] public List<string>? Trail { get; set; }
    /// In the canvas's image (a worktree of the repository): the files this change wrote there, as they were and are
    /// (paths from the repository's root). ↶ puts them back; Commit merges the image into the repository.
    [JsonPropertyName("writes")] public List<StageFileState>? Writes { get; set; }
    /// Where the part is in the image's source (its data-cz-src mark).
    [JsonPropertyName("mark")] public string? Mark { get; set; }
}

public sealed class StagePreview
{
    [JsonPropertyName("selector")] public string Selector { get; set; } = "";
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("addClass")] public string? AddClass { get; set; }
    [JsonPropertyName("removeClass")] public string? RemoveClass { get; set; }
    [JsonPropertyName("style")] public Dictionary<string, string>? Style { get; set; }
    [JsonPropertyName("attr")] public Dictionary<string, string>? Attr { get; set; }
    [JsonPropertyName("hide")] public bool? Hide { get; set; }
    /// A move: the element goes just before / just after the first element this selector matches.
    [JsonPropertyName("before")] public string? Before { get; set; }
    [JsonPropertyName("after")] public string? After { get; set; }
    /// The element goes in this one, last.
    [JsonPropertyName("into")] public string? Into { get; set; }
    /// A new element (HTML), placed by before / after / into.
    [JsonPropertyName("insert")] public string? Insert { get; set; }
    /// The part's words as the app has them: with the selector, they pick the part (positions shift when others move).
    [JsonPropertyName("words")] public string? Words { get; set; }
    /// The words of the part a move or an addition goes next to.
    [JsonPropertyName("refWords")] public string? RefWords { get; set; }
    /// Only checked on the rebuilt app (computed styles), never applied: a rule's look, shown by `css`.
    [JsonPropertyName("checkOnly")] public bool? CheckOnly { get; set; }
    [JsonPropertyName("check")] public Dictionary<string, string>? Check { get; set; }
    /// How many parts like a new one the app had (the rebuilt app has one more).
    [JsonPropertyName("base")] public int? Base { get; set; }
    /// How many other parts show the same words (a change of one stays one: they keep theirs).
    [JsonPropertyName("others")] public int? Others { get; set; }
    /// The parts like this one (the selector they share): the change is to this one only, so the check also looks
    /// that those didn't take its new look (a shared rule changed instead of this part's own).
    [JsonPropertyName("spare")] public string? Spare { get; set; }
}

public sealed class StageEdit
{
    /// The project file, relative to the project folder (or a full path inside it).
    [JsonPropertyName("file")] public string File { get; set; } = "";
    /// Text that is in the file exactly once now; empty with a file that doesn't exist yet: a new file.
    [JsonPropertyName("find")] public string Find { get; set; } = "";
    [JsonPropertyName("replace")] public string Replace { get; set; } = "";
}

public sealed class StageFile
{
    [JsonPropertyName("changes")] public List<StageChange> Changes { get; set; } = new();
}

/// What a commit wrote: each file before and after, to restore it exactly.
public sealed class StageCommit
{
    [JsonPropertyName("changes")] public List<StageChange> Changes { get; set; } = new();
    [JsonPropertyName("files")] public List<StageFileState> Files { get; set; } = new();
    [JsonPropertyName("at")] public DateTime At { get; set; }
    /// The rebuilt app was checked against the image (a canvas opened again checks an unchecked one first).
    [JsonPropertyName("checked")] public bool Checked { get; set; }
    /// Changes the rebuilt app didn't show, and changes on pages not looked at yet (by id).
    [JsonPropertyName("missing")] public List<string> Missing { get; set; } = new();
    [JsonPropertyName("unchecked")] public List<string> Unchecked { get; set; } = new();
    /// The image's start before this commit (Restore takes the image back to it: its changes pending again).
    [JsonPropertyName("mirrorBase")] public string? MirrorBase { get; set; }
}

public sealed class StageFileState
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    /// null: the commit created the file.
    [JsonPropertyName("before")] public string? Before { get; set; }
    [JsonPropertyName("after")] public string After { get; set; } = "";
    /// The file existed but Computah didn't know it before the commit (a very big project): it can't be put back.
    [JsonPropertyName("unknown")] public bool? Unknown { get; set; }
    /// The commit deleted the file (Restore writes it back).
    [JsonPropertyName("deleted")] public bool? Deleted { get; set; }
}

public static class CanvasStage
{
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string Empty => "{\n  \"changes\": []\n}\n";

    /// The stage file: its changes, or why it can't be read (the last good list is then kept by the caller).
    public static (StageFile? stage, string? error) Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (new StageFile(), null);
        try
        {
            var s = JsonSerializer.Deserialize<StageFile>(text, new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) ?? new StageFile();
            // ids: given, unique (a change without one gets its label's)
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int n = 0;
            foreach (var c in s.Changes)
            {
                n++;
                if (string.IsNullOrWhiteSpace(c.Id)) c.Id = string.IsNullOrWhiteSpace(c.Label) ? "change-" + n : c.Label.Trim();
                if (string.IsNullOrWhiteSpace(c.Label)) c.Label = c.Id;
                var id = c.Id; for (int k = 2; !seen.Add(c.Id); k++) c.Id = id + "-" + k;
                c.Edits ??= new(); c.Previews ??= new();
            }
            return (s, null);
        }
        catch (JsonException ex) { return (null, ex.LineNumber is long l ? $"line {l + 1}: {ex.Message.Split(". Path")[0]}" : ex.Message); }
    }

    public static string Write(StageFile s) => JsonSerializer.Serialize(s, Opts) + "\n";
    public static string WriteCommit(StageCommit c) => JsonSerializer.Serialize(c, Opts);
    public static StageCommit? ReadCommit(string text) { try { return JsonSerializer.Deserialize<StageCommit>(text); } catch { return null; } }

    /// A project file named by an edit, inside the project folder (never outside it).
    public static string? Resolve(string root, string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        try
        {
            var r = System.IO.Path.GetFullPath(root).TrimEnd('\\', '/');
            var f = System.IO.Path.GetFullPath(System.IO.Path.IsPathFullyQualified(file) ? file : System.IO.Path.Combine(r, file.Replace('/', '\\')));
            return f.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase) ? f : null;
        }
        catch { return null; }
    }

    static int Count(string s, string find)
    {
        if (find.Length == 0) return 0;
        int n = 0;
        for (int i = s.IndexOf(find, StringComparison.Ordinal); i >= 0; i = s.IndexOf(find, i + find.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // the file's own line endings for text written with \n (or \r\n)
    static string Fit(string text, string file) => file.Contains("\r\n") ? text.Replace("\r\n", "\n").Replace("\n", "\r\n") : text.Replace("\r\n", "\n");

    /// The files as the given changes would leave them (in order), or why not: the first edit that doesn't apply.
    /// `read` gives a file's text (null: there is none).
    public static (Dictionary<string, (string? before, string after)> files, string? problem) Apply(string root, IEnumerable<StageChange> changes, Func<string, string?> read)
    {
        var files = new Dictionary<string, (string? before, string after)>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in changes)
        {
            if (c.Edits.Count == 0) return (files, $"\"{c.Label}\" has no edit to write");
            foreach (var e in c.Edits)
            {
                var full = Resolve(root, e.File);
                if (full == null) return (files, $"\"{c.Label}\": {e.File} isn't in the project folder");
                if (!files.TryGetValue(full, out var f))
                {
                    var t = read(full);
                    f = (t, t ?? "");
                }
                if (f.before == null && f.after.Length == 0 && e.Find.Length == 0) { files[full] = (null, e.Replace); continue; }   // a new file
                if (e.Find.Length == 0) return (files, $"\"{c.Label}\": the edit of {e.File} has no text to find");
                var find = Fit(e.Find, f.after); var rep = Fit(e.Replace, f.after);
                int n = Count(f.after, find);
                if (n != 1)
                {
                    if (n == 0 && rep.Length > 0 && Count(f.after, rep) == 1 && f.before != null && Count(f.before, rep) == 1)
                        return (files, $"\"{c.Label}\" is already in {e.File}");
                    return (files, f.before == null && f.after.Length == 0 ? $"\"{c.Label}\": {e.File} doesn't exist"
                                 : n == 0 ? $"\"{c.Label}\": its text isn't in {e.File} (the file changed, or it was copied inexactly)"
                                 : $"\"{c.Label}\": its text is in {e.File} {n} times (it must be there once)");
                }
                int at = f.after.IndexOf(find, StringComparison.Ordinal);
                f.after = f.after[..at] + rep + f.after[(at + find.Length)..];
                files[full] = f;
            }
        }
        return (files, null);
    }

    /// Why one change can't be written now (null: it can), each on its own against the project as it is.
    public static string? Problem(string root, StageChange c, Func<string, string?> read) => Apply(root, new[] { c }, read).problem;

    /// Each change's problem as a commit would meet it: in order, after the ones before it that can be written. Two
    /// changes of the same text collide: the later one is named as such (not as a file that changed).
    public static List<string?> Problems(string root, IReadOnlyList<StageChange> changes, Func<string, string?> read)
    {
        var res = new List<string?>(); var ok = new List<StageChange>();
        foreach (var c in changes)
        {
            var alone = Problem(root, c, read);
            if (alone != null) { res.Add(alone); continue; }
            var p = Apply(root, ok.Append(c), read).problem;
            if (p != null)
            {
                var other = ok.LastOrDefault(o => o.Edits.Any(oe => c.Edits.Any(ce => string.Equals(Resolve(root, oe.File), Resolve(root, ce.File), StringComparison.OrdinalIgnoreCase))));
                res.Add($"\"{c.Label}\" collides with \"{other?.Label ?? "a change staged before it"}\" (both change the same text): take one back, or ask for them as one");
                continue;
            }
            res.Add(null); ok.Add(c);
        }
        return res;
    }

    /// Writes the changes into the project, all or none. The record restores them.
    public static (StageCommit? commit, string? problem) Commit(string root, IReadOnlyList<StageChange> changes, Func<string, string?> read, Action<string, string> write)
    {
        if (changes.Count == 0) return (null, "Nothing to commit.");
        var (files, problem) = Apply(root, changes, read);
        if (problem != null) return (null, problem);
        var done = new List<StageFileState>();
        try
        {
            foreach (var (path, f) in files)
            {
                if (f.before == f.after) continue;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                write(path, f.after);
                done.Add(new StageFileState { Path = path, Before = f.before, After = f.after });
            }
        }
        catch (Exception ex)
        {
            // half written: put back what was
            foreach (var d in done) try { if (d.Before == null) File.Delete(d.Path); else write(d.Path, d.Before); } catch { }
            return (null, "Couldn't write the project files: " + ex.Message);
        }
        return (new StageCommit { Changes = changes.ToList(), Files = done, At = DateTime.UtcNow }, null);
    }

    /// Puts the committed files back as they were, unless one changed since (then nothing is touched): the names.
    public static (bool ok, List<string> changedSince) Restore(StageCommit c, Func<string, string?> read, Action<string, string> write, Action<string> delete)
    {
        var moved = c.Files.Where(f => read(f.Path) is var now && now != f.After).Select(f => f.Path).ToList();
        if (moved.Count > 0) return (false, moved);
        foreach (var f in c.Files) { if (f.Before == null) delete(f.Path); else write(f.Path, f.Before); }
        return (true, moved);
    }
}
