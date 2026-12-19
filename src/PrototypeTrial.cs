using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Assist;

/// A prototype tried on a project's image before it's used: its rules know the project, its command runs only what the
/// project has, its server starts and answers, and an edit reaches the page (the words of a marked element; for a page
/// drawn on a canvas, the prototype's probe edit, seen as a change of the page's picture). Each step says what it saw,
/// so a prototype that fails goes back to the agent with the reason.
public sealed class PrototypeTrial
{
    public required string AppDir;
    public string AppRel = "";                                        // the app's folder in the repository ("" at its root)
    public required Func<Task<string>> Serve;                         // starts the server with the prototype, its address (throws if it can't)
    public required Func<string, Task> Open;                          // the page at that address, in the canvas
    public required Func<Task<int>> CountMarks;                       // marked elements on the page
    public required Func<Task<(string mark, string text)?>> PickText; // a marked element with words of its own
    public required Func<string, Task<string?>> TextOf;               // the words of the element with that mark now
    public required Func<string, string?> Read;                       // an image file (by its path in the repository)
    public required Action<string, string> Write;
    public Func<Task>? Reload;                                        // the page again
    public Func<Task>? Rebuild;                                       // the prototype's own rebuild (keys typed into its server, a restart)
    public Func<Task<byte[]?>>? Picture;                              // the page as an image
    public Func<byte[], bool>? Blank;                                 // a picture of one colour (nothing painted yet)
    public Func<long>? LogLength;                                     // how long the server's output is now
    public Func<long, string>? LogSince;                              // the server's output after that point
    public System.Threading.CancellationToken Stop;                   // the user's Stop, the canvas closed
    public TimeSpan Wait = TimeSpan.FromSeconds(60);
    public TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    public TimeSpan Settle = TimeSpan.FromSeconds(2);

    public sealed record Result(bool Ok, string Report, bool LookOnly);

    readonly StringBuilder said = new();
    void Say(string s) => said.AppendLine("- " + s);
    Result Fail(string s) { Say("FAILED: " + s); return new(false, said.ToString(), false); }
    Result Pass(bool lookOnly = false) => new(true, said.ToString(), lookOnly);

    public async Task<Result> Run(CanvasPrototype p)
    {
        said.Clear();
        try { return await Steps(p); }
        catch (OperationCanceledException) { return Fail("stopped"); }
    }

    async Task<Result> Steps(CanvasPrototype p)
    {
        if (p.Problem() is { } bad) return Fail("the prototype " + bad);
        if (!p.Fits(AppDir)) return Fail("its detect rules don't hold for this project (" + string.Join("; ", p.Detect.ConvertAll(r => r.File + (r.Contains != null ? " containing /" + r.Contains + "/" : ""))) + ")");
        Say("its detect rules know this project");
        if (p.RunsHere(AppDir) is { } unsafeRun) return Fail("its run command " + unsafeRun);

        string url;
        try { url = await Serve(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Fail("the server: " + ex.Message); }
        Say("the server answers on " + url);
        await Open(url);
        return p.Marks.Count == 0 ? await ByLook(p) : await ByMarks(p);
    }

    // the way an edit gets onto the page when the server doesn't do it by itself: its rebuild (keys, a restart), then
    // the page again; at most every 4 s, counted from when the last one finished (a restart takes a while)
    DateTime pushed;
    async Task Push(CanvasPrototype p, DateTime since)
    {
        if (DateTime.UtcNow - pushed < TimeSpan.FromSeconds(4)) return;
        var rebuilt = false;
        if (p.Rebuild is { } r && r != "reload" && Rebuild != null) { await Rebuild(); rebuilt = true; }
        if ((rebuilt || !p.LiveReload || DateTime.UtcNow - since > Wait / 2) && Reload != null) await Reload();
        pushed = DateTime.UtcNow;
    }
    Task Tick() => Task.Delay(Poll, Stop);

    // the prototype's build words: if it names the end of a build, the server must say it after an edit (else every
    // later edit waits for words that never come)
    async Task<string?> BuildWordsProblem(CanvasPrototype p, long from)
    {
        if (p.BuildEnd == null || LogSince == null || p.IsWindow) return null;   // (a window's build ends when it's up again)
        var said = "";
        for (var i = 0; i < 6; i++)
        {
            said = LogSince(from);
            try { if (System.Text.RegularExpressions.Regex.IsMatch(said, p.BuildEnd, System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return null; } catch { return null; }
            await Task.Delay(Poll, Stop);
        }
        try { return System.Text.RegularExpressions.Regex.IsMatch(said, p.BuildEnd, System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? null
                : $"its buildEnd /{p.BuildEnd}/ never matched what the server said after the edit: \"{Clip(said.Trim().Replace('\n', ' '))}\""; }
        catch { return null; }
    }

    async Task<Result> ByMarks(CanvasPrototype p)
    {
        var marks = 0;
        for (var t = DateTime.UtcNow; DateTime.UtcNow - t < Wait; await Tick())
            if ((marks = await CountMarks()) > 0) break;
        if (marks == 0) return Fail($"the page has no marked element: the files named in marks ({string.Join(" ", p.Marks)}) don't become the page's elements, or the page didn't render");
        Say($"the page carries {marks} marked element{(marks == 1 ? "" : "s")}");

        var pick = await PickText();
        if (pick is not { } it) { Say("no marked element with words of its own to try an edit on: edits not tried"); return Pass(); }
        var rel = CanvasMirror.FileOf(it.mark);
        var src = Read(rel);
        var el = src == null ? null : CanvasMirror.Find(rel, src, it.mark);
        var probe = it.text + " (cz)";
        var changed = el == null ? null : CanvasMirror.SetText(src!, el, it.text, probe);
        if (changed == null) return Fail($"the element {it.mark} on the page isn't where its mark says in the source (its words \"{Clip(it.text)}\" weren't found there)");
        var logAt = LogLength?.Invoke() ?? 0;
        Write(rel, changed);
        try
        {
            pushed = DateTime.MinValue;
            for (var t = DateTime.UtcNow; DateTime.UtcNow - t < Wait; await Tick())
            {
                if ((await TextOf(it.mark))?.Contains(probe) == true)
                {
                    Say($"an edit of {rel} reached the page");
                    if (await BuildWordsProblem(p, logAt) is { } words) return Fail(words);
                    return Pass();
                }
                await Push(p, t);
            }
            return Fail($"an edit of {rel} (the words of {it.mark}) didn't reach the page in {Wait.TotalSeconds:0} s" + (p.LiveReload ? ": if the server doesn't update the page by itself, liveReload should be false (and rebuild says how)" : ""));
        }
        finally { Write(rel, src!); }
    }

    // a page drawn on a canvas: the probe edit must change the page's picture
    async Task<Result> ByLook(CanvasPrototype p)
    {
        if (Picture == null) return Fail("the page's picture can't be taken here");
        var rel = (AppRel.Length > 0 ? AppRel.TrimEnd('/') + "/" : "") + p.Probe!.File.Replace('\\', '/');
        var src = Read(rel);
        if (src == null) return Fail($"its probe's file {p.Probe.File} isn't in the project");
        var at = src.IndexOf(p.Probe.Find, StringComparison.Ordinal);
        if (at < 0 || src.IndexOf(p.Probe.Find, at + 1, StringComparison.Ordinal) >= 0) return Fail($"its probe's words \"{Clip(p.Probe.Find)}\" aren't once in {p.Probe.File}");

        // the page settled: two pictures alike in a row (a page that keeps moving can't show an edit by its picture)
        // (a canvas-drawn app paints a while after its page loads: alike for 2 s in a row, not just twice)
        byte[]? before = null;
        var settled = false;
        var same = DateTime.MaxValue;
        for (var t = DateTime.UtcNow; DateTime.UtcNow - t < Wait; await Task.Delay(Poll, Stop))
        {
            var a = await Picture();
            if (a == null || Blank?.Invoke(a) == true) { before = null; same = DateTime.MaxValue; continue; }
            if (before != null && Alike(a, before)) { if (same == DateTime.MaxValue) same = DateTime.UtcNow; if (DateTime.UtcNow - same >= Settle) { settled = true; break; } }
            else same = DateTime.MaxValue;
            before = a;
        }
        if (before == null) return Fail("the page stayed blank (nothing painted) or its picture couldn't be taken");
        if (!settled) return Fail("the page keeps changing by itself (an animation?): its picture can't show whether an edit reached it");

        var logAt = LogLength?.Invoke() ?? 0;
        Write(rel, src[..at] + p.Probe.Replace + src[(at + p.Probe.Find.Length)..]);
        var undone = false;
        try
        {
            pushed = DateTime.MinValue;
            var changed = false;
            for (var t = DateTime.UtcNow; DateTime.UtcNow - t < Wait; await Tick())
            {
                if (await Picture() is { } now && !Alike(now, before)) { changed = true; break; }
                await Push(p, t);
            }
            if (!changed) return Fail($"its probe edit of {p.Probe.File} didn't change the page in {Wait.TotalSeconds:0} s" + (p.Rebuild == null && !p.LiveReload ? ": say in rebuild how the server takes a change (\"keys:r\", \"restart\")" : ""));
            if (await BuildWordsProblem(p, logAt) is { } words) return Fail(words);
            // the proof: the edit taken back, the page is as before (the change was the edit's, not the app still painting)
            Write(rel, src); undone = true;
            pushed = DateTime.MinValue;
            for (var t = DateTime.UtcNow; DateTime.UtcNow - t < Wait; await Tick())
            {
                if (await Picture() is { } now && Alike(now, before)) { Say($"its probe edit of {p.Probe.File} changed the page, and taking it back brought the page back (no marks: the canvas works on it by look)"); return Pass(lookOnly: true); }
                await Push(p, t);
            }
            return Fail($"the page changed after its probe edit of {p.Probe.File}, but didn't come back when the edit was taken back: the change may not have been the edit's");
        }
        finally { if (!undone) Write(rel, src); }
    }

    // two pictures of a page alike (the same pixels make the same PNG)
    // (or all but a caret's blink: a thin upright strip, a text box's caret in one and not the other)
    internal static bool Alike(byte[] a, byte[] b)
    {
        if (a.AsSpan().SequenceEqual(b)) return true;
        try
        {
            using var x = new System.Drawing.Bitmap(new System.IO.MemoryStream(a)); using var y = new System.Drawing.Bitmap(new System.IO.MemoryStream(b));
            if (x.Width != y.Width || x.Height != y.Height) return false;
            var r = new System.Drawing.Rectangle(0, 0, x.Width, x.Height);
            var dx = x.LockBits(r, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var dy = y.LockBits(r, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var rx = new byte[r.Width * 4]; var ry = new byte[r.Width * 4];
                int x0 = int.MaxValue, x1 = -1, y0 = int.MaxValue, y1 = -1;
                for (var row = 0; row < r.Height; row++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(dx.Scan0 + row * dx.Stride, rx, 0, rx.Length);
                    System.Runtime.InteropServices.Marshal.Copy(dy.Scan0 + row * dy.Stride, ry, 0, ry.Length);
                    for (var i = 0; i < rx.Length; i += 4)
                        if (rx[i] != ry[i] || rx[i + 1] != ry[i + 1] || rx[i + 2] != ry[i + 2])
                        {
                            var c = i / 4;
                            if (c < x0) x0 = c; if (c > x1) x1 = c; if (row < y0) y0 = row; if (row > y1) y1 = row;
                            if (x1 - x0 > 4) return false;
                        }
                }
                return x1 < 0 || x1 - x0 <= 4 && y1 - y0 < 100;
            }
            finally { x.UnlockBits(dx); y.UnlockBits(dy); }
        }
        catch { return false; }
    }

    static string Clip(string s) => s.Length > 40 ? s[..40] + "…" : s;
}
