using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Media3D;

namespace Assist;

/// The 3D engine behind 3D imaginations: Sculta (github.com/wrong-nebula/sculta, GPL-3.0, formerly "Forma"), a small
/// headless modeler made for agents. It ships with Computah as its own program (tools\sculta\sculta.exe, built from
/// its source unchanged, see tools\sculta\SOURCE.md) and Computah only runs it: a script becomes a model (.glb), which
/// Computah draws itself (Scene3D: the picture and the live view, from the imagination's own view).
/// Scripts come from the model: --no-fs keeps them from reading files.
static class Sculta
{
    public const string Version = "0.4.6";
    static readonly SemaphoreSlim slots = new(2);   // at most two drawings at once

    /// Where its working files go (scripts, drawings).
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "tools", "sculta");

    /// The program: COMPUTAH_SCULTA for another copy, else the one beside Computah (or in the project, for dev builds).
    public static string Cli
    {
        get
        {
            if (Environment.GetEnvironmentVariable("COMPUTAH_SCULTA") is { Length: > 0 } p) return p;
            var beside = Path.Combine(AppContext.BaseDirectory, "tools", "sculta", "sculta.exe");
            if (File.Exists(beside)) return beside;
            var project = Path.Combine(Paths.Root, "tools", "sculta", "sculta.exe");
            return File.Exists(project) ? project : beside;
        }
    }

    /// How the agent runs it itself (its prompt).
    public static string Command => $"\"{Cli}\"";

    public static bool Installed => File.Exists(Cli);

    /// Null when it's there, otherwise why not.
    public static Task<string?> Ensure() =>
        Task.FromResult(Installed ? null : @"The 3D engine (tools\sculta\sculta.exe) is missing from Computah's folder: reinstall Computah.");

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();
    static string Work => Path.Combine(Dir, "work");

    // the last few models read (a view change or a resize draws the same model again)
    static readonly Dictionary<string, Model3DGroup> models = new();
    static readonly List<string> recent = new();

    /// The script as a 3D model, ready to draw (frozen: any thread), or why it couldn't be made (Sculta's ERR lines).
    public static async Task<(Model3DGroup? Model, string? Error)> Load(string script)
    {
        var key = Hash(script);
        lock (models) if (models.TryGetValue(key, out var m)) return (m, null);
        var (glb, error) = await Model(script);
        if (glb == null) return (null, error);
        try
        {
            var model = await Task.Run(() => Glb.Read(glb));
            lock (models)
            {
                models[key] = model;
                recent.Remove(key); recent.Add(key);
                while (recent.Count > 12) { models.Remove(recent[0]); recent.RemoveAt(0); }
            }
            return (model, null);
        }
        catch (Exception ex) { return (null, "Its model couldn't be read: " + ex.Message); }
    }

    /// The model saved as a file (.glb, .stl, .obj, .3mf, .step): null, or why it couldn't be.
    public static async Task<string?> Export(string script, string path)
    {
        if (await Ensure() is { } why) return why;
        Directory.CreateDirectory(Work);
        var src = Path.Combine(Work, Hash(script) + ".sculta");
        await File.WriteAllTextAsync(src, script);
        var (code, output) = await Run(Cli, $"eval --scene --no-strict --no-fs --out \"{path}\" \"{src}\"", Work, 60_000);
        return File.Exists(path) && code == 0 ? null : Problem(code, output) ?? "It couldn't be saved.";
    }

    /// The model as a .glb (live mode), made once per script.
    public static async Task<(byte[]? Glb, string? Error)> Model(string script)
    {
        if (await Ensure() is { } why) return (null, why);
        Directory.CreateDirectory(Work);
        var glb = Path.Combine(Work, Hash(script) + ".glb");
        if (!File.Exists(glb))
        {
            await slots.WaitAsync();
            try { if (!File.Exists(glb) && await Export(script, glb) is { } error) return (null, error); }
            finally { slots.Release(); Tidy(); }
        }
        try { return (await File.ReadAllBytesAsync(glb), null); }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// What went wrong, from its output: its ERR lines (null when it worked).
    internal static string? Problem(int code, string output)
    {
        var errs = output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("ERR", StringComparison.Ordinal)).Distinct().Take(3).ToList();
        if (errs.Count > 0) return string.Join(" ", errs.Select(e => e.Length > 400 ? e[..400] + "…" : e));
        if (code == -1) return "It took too long to draw (over 30 s): make it simpler (fewer segments, fewer parts).";
        if (code != 0) { var tail = output.Trim(); return $"It stopped with code {code}: " + (tail.Length > 300 ? tail[^300..] : tail); }
        return null;
    }

    static async Task<(int Code, string Output)> Run(string exe, string args, string dir, int timeoutMs)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        var exited = p.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(timeoutMs)) != exited)
        {
            try { p.Kill(true); } catch { }
            return (-1, "");
        }
        return (p.ExitCode, await o + "\n" + await e);
    }

    /// Old drawings go (the newest 200 stay).
    static void Tidy()
    {
        try
        {
            var files = new DirectoryInfo(Work).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(400).ToList();
            foreach (var f in files) try { f.Delete(); } catch { }
        }
        catch { }
    }
}
