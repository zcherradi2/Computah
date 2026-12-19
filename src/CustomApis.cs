using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Assist;

/// An API the person added for the built-in agent (picker → "Add an API"): any OpenAI-compatible endpoint (Venice,
/// OpenRouter, Groq, Ollama…), or an Anthropic-compatible one (its URL ends in /anthropic). The key is in KeyStore.
public sealed class CustomApi
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
}

/// Kept in their own file (apis.json next to settings.json): a window holding an older Settings copy can't save over them.
static class CustomApis
{
    public sealed record Preset(string Name, string Url, string KeySite);

    /// Services with an OpenAI-compatible API, ready to fill in.
    public static readonly Preset[] Presets =
    {
        new("Venice", "https://api.venice.ai/api/v1", "venice.ai/settings/api"),
        new("OpenRouter", "https://openrouter.ai/api/v1", "openrouter.ai/keys"),
        new("Groq", "https://api.groq.com/openai/v1", "console.groq.com/keys"),
        new("Together", "https://api.together.xyz/v1", "api.together.ai/settings/api-keys"),
        new("Mistral", "https://api.mistral.ai/v1", "console.mistral.ai/api-keys"),
        new("xAI", "https://api.x.ai/v1", "console.x.ai"),
        new("Moonshot", "https://api.moonshot.ai/v1", "platform.moonshot.ai"),
        new("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "aistudio.google.com/apikey"),
        new("OpenAI", "https://api.openai.com/v1", "platform.openai.com/api-keys"),
        new("Ollama", "http://localhost:11434/v1", "no key needed (runs on this PC)"),
        new("LM Studio", "http://localhost:1234/v1", "no key needed (runs on this PC)"),
    };

    static string FilePath => Path.Combine(Db.DataDir, "apis.json");
    static readonly object gate = new();
    static List<CustomApi>? cache;
    static string? cachedFor;
    static DateTime cachedStamp, checkedAt;

    public static List<CustomApi> Load()
    {
        lock (gate)
        {
            var file = FilePath;
            // re-read when the file changed (checked at most every 2 s: Provider is looked up often)
            if (cache != null && cachedFor == file && (DateTime.UtcNow - checkedAt).TotalSeconds < 2) return cache;
            checkedAt = DateTime.UtcNow;
            var stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
            if (cache != null && cachedFor == file && stamp == cachedStamp) return cache;
            try { cache = File.Exists(file) ? JsonSerializer.Deserialize<List<CustomApi>>(File.ReadAllText(file)) ?? new() : new(); }
            catch (Exception ex) { Paths.Log("apis.json: " + ex.Message); cache = new(); }
            cache = cache.Where(a => a.Id.Length > 0 && a.BaseUrl.Length > 0).ToList();
            cachedFor = file; cachedStamp = stamp;
            return cache;
        }
    }

    static void Save(List<CustomApi> list)
    {
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
            cache = null;
        }
    }

    /// Adds (or, same name, replaces) an API and saves its key. Returns its provider.
    public static BuiltinProvider Add(string name, string baseUrl, string model, string? key)
    {
        name = name.Trim();
        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length == 0) slug = "api";
        var list = Load().Where(a => a.Id != "api-" + slug).ToList();
        var api = new CustomApi { Id = "api-" + slug, Name = name, BaseUrl = baseUrl.Trim().TrimEnd('/'), Model = model.Trim() };
        list.Add(api);
        Save(list);
        var p = ToProvider(api);
        if (!string.IsNullOrWhiteSpace(key)) BuiltinProviders.SaveKey(p, key);
        return p;
    }

    public static void Remove(string providerId)
    {
        var list = Load();
        var api = list.FirstOrDefault(a => a.Id == providerId);
        if (api == null) return;
        KeyStore.Save(ToProvider(api).KeyEnv, null);
        Save(list.Where(a => a != api).ToList());
    }

    /// Changes the default model (the picker's check found the one it was added with gone, or the person chose another).
    public static void SetModel(string providerId, string model)
    {
        var list = Load().Select(a => new CustomApi { Id = a.Id, Name = a.Name, BaseUrl = a.BaseUrl, Model = a.Id == providerId ? model : a.Model }).ToList();
        Save(list);
    }

    public static IEnumerable<BuiltinProvider> Providers() => Load().Select(ToProvider);

    public static BuiltinProvider ToProvider(CustomApi a) => new(
        a.Id, a.Name, a.BaseUrl, "COMPUTAH_KEY_" + a.Id[4..].ToUpperInvariant().Replace('-', '_'), a.Model, a.Model,
        NativeEditor: false, Effort: false, KeySite(a.BaseUrl))
    {
        OpenAi = IsOpenAi(a.BaseUrl), Custom = true,
    };

    /// An Anthropic-compatible endpoint ends in /anthropic (DeepSeek, Moonshot, Zhipu…); everything else is OpenAI's shape.
    public static bool IsOpenAi(string url) => !Regex.IsMatch(url.Trim().TrimEnd('/'), @"/anthropic(/v1)?$", RegexOptions.IgnoreCase);

    public static bool IsLocal(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    static string KeySite(string url) =>
        Presets.FirstOrDefault(p => url.TrimEnd('/').Equals(p.Url, StringComparison.OrdinalIgnoreCase))?.KeySite
        ?? (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url);
}
