using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Assist;

/// API keys and the Telegram token pasted into Computah: kept in %LOCALAPPDATA%\Computah\keys.dat, encrypted with
/// Windows DPAPI for this Windows user (another user, or the file copied to another PC, can't read it; programs
/// running as this same user can). Not in the user's environment variables any more: those reach every program
/// (a person's own Claude Code or SDK scripts would quietly use the key) and stay after Computah is deleted.
/// Variables someone set themselves are still read as a fallback, never deleted.
public static class KeyStore
{
    static readonly object gate = new();
    public static string FilePath => Path.Combine(Db.DataDir, "keys.dat");

    public static string? Get(string name)
    {
        lock (gate) return Load().TryGetValue(name, out var v) && v.Length > 0 ? v : null;
    }

    /// Saves (or with null/empty, removes) one value.
    public static void Save(string name, string? value)
    {
        lock (gate)
        {
            var all = Load();
            if (loadFailed)
            {
                // the stored keys couldn't be read: a copy is kept before this key replaces them (nothing lost quietly,
                // and the person who re-pastes a key isn't stuck)
                try { File.Copy(FilePath, FilePath + ".unreadable", overwrite: true); } catch { }
                Paths.Log("keys.dat unreadable: kept a copy as keys.dat.unreadable before saving the new key");
            }
            if (string.IsNullOrWhiteSpace(value)) all.Remove(name); else all[name] = value.Trim();
            Write(all);
        }
    }

    /// Everything stored (names only matter to callers that clean up).
    public static IReadOnlyDictionary<string, string> All() { lock (gate) return Load(); }

    public static void ForgetAll()
    {
        lock (gate)
        {
            try { File.Delete(FilePath); } catch { }
            try { File.Delete(FilePath + ".unreadable"); } catch { }   // the kept copy of an unreadable file holds keys too
        }
    }

    static bool loadFailed;

    static Dictionary<string, string> Load()
    {
        loadFailed = false;
        try
        {
            if (!File.Exists(FilePath)) return new();
            var plain = Unprotect(File.ReadAllBytes(FilePath));
            return JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plain)) ?? new();
        }
        catch (Exception ex) { Paths.Log("keys.dat unreadable: " + ex.Message); loadFailed = true; return new(); }
    }

    static void Write(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (all.Count == 0) { try { File.Delete(FilePath); } catch { } return; }
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(all))));
        File.Move(tmp, FilePath, true);
    }

    // ---------- DPAPI (crypt32), current user ----------

    [StructLayout(LayoutKind.Sequential)]
    struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DATA_BLOB input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB output);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DATA_BLOB input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DATA_BLOB output);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    const int UiForbidden = 0x1;

    internal static byte[] Protect(byte[] data) => Run(data, true);
    internal static byte[] Unprotect(byte[] data) => Run(data, false);

    static byte[] Run(byte[] data, bool protect)
    {
        var input = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        var output = new DATA_BLOB();
        try
        {
            Marshal.Copy(data, 0, input.pbData, data.Length);
            bool ok = protect ? CryptProtectData(ref input, "Computah", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)
                              : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output);
            if (!ok) throw new InvalidOperationException("DPAPI error " + Marshal.GetLastWin32Error());
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }
}
