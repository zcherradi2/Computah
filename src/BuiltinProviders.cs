using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Anthropic;

namespace Assist;

/// Where Computah's built-in agent sends its requests. All speak the Anthropic Messages API (same SDK), but differ in
/// endpoint, key, models and which Anthropic-specific features they accept.
public sealed record BuiltinProvider(
    string Id,
    string Name,
    string? BaseUrl,        // null = Anthropic itself
    string KeyEnv,          // environment variable holding the key
    string DefaultModel,
    string TitleModel,      // small, fast model for session titles
    bool NativeEditor,      // accepts Anthropic's text_editor tool type (else the same tool is defined as a custom tool)
    bool Effort,            // send output_config.effort
    string KeySite)
{
    /// Speaks OpenAI's /chat/completions (OpenAiChat), not Anthropic's Messages API.
    public bool OpenAi { get; init; }
    /// Added by the person (CustomApis).
    public bool Custom { get; init; }
}

static class BuiltinProviders
{

    public static readonly BuiltinProvider Anthropic = new(
        "anthropic", "Claude API", null, "ANTHROPIC_API_KEY", "claude-sonnet-5-5", "claude-haiku-5-5",
        NativeEditor: true, Effort: true, "console.anthropic.com");

    /// DeepSeek's Anthropic-compatible endpoint (checked: custom tools, images and cache hints work;
    /// Anthropic's text_editor tool type is rejected; output_config.effort switches on its reasoning).
    public static readonly BuiltinProvider DeepSeek = new(
        "deepseek", "DeepSeek", "https://api.deepseek.com/anthropic", "DEEPSEEK_API_KEY", "deepseek-chat", "deepseek-chat",
        NativeEditor: false, Effort: false, "platform.deepseek.com");

    static readonly BuiltinProvider[] Fixed = { Anthropic, DeepSeek };

    /// The built-in providers and the APIs the person added.
    public static BuiltinProvider[] All => Fixed.Concat(CustomApis.Providers()).ToArray();

    public static BuiltinProvider ById(string? id) =>
        Fixed.FirstOrDefault(p => p.Id == id) ?? CustomApis.Providers().FirstOrDefault(p => p.Id == id) ?? Anthropic;

    /// The key: the one pasted into Computah (KeyStore) first — Computah's own environment is a copy of the user's
    /// variables from when it started, so an older key there must not win — then a variable the person set themselves.
    public static string? Key(BuiltinProvider p)
    {
        if (KeyStore.Get(p.KeyEnv) is { } stored) return stored;
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User })
            if (Environment.GetEnvironmentVariable(p.KeyEnv, target) is { Length: > 0 } k) return k.Trim();
        return null;
    }

    public static bool HasKey(BuiltinProvider p) =>
        Key(p) != null || p.Custom && CustomApis.IsLocal(p.BaseUrl) ||
        p == Anthropic && (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN")) ||
                           Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "anthropic")));

    /// A client for this provider. Other providers always get their own key, never Anthropic credentials.
    /// One client per provider and key, reused: each new client opens its own HTTP connections, and a turn (or a
    /// call) made one every time, so a long shift piled up sockets.
    public static AnthropicClient Client(BuiltinProvider p, string? key = null)
    {
        if (p.OpenAi) throw new InvalidOperationException($"{p.Name} speaks the OpenAI API (OpenAiChat), not Anthropic's.");
        key ??= Key(p);
        if (p.BaseUrl != null && key == null) throw new InvalidOperationException($"No {p.Name} API key ({p.KeyEnv}).");
        lock (clients)
        {
            var id = (p.BaseUrl ?? "", key ?? "");
            if (clients.TryGetValue(id, out var c)) return c;
            if (clients.Count >= 8) clients.Clear();   // keys changed many times: start over (the old ones are collected)
            c = p.BaseUrl == null ? (key != null ? new AnthropicClient { ApiKey = key } : new AnthropicClient())
                                  : new AnthropicClient { ApiKey = key, BaseUrl = p.BaseUrl };
            clients[id] = c;
            return c;
        }
    }

    static readonly Dictionary<(string, string), AnthropicClient> clients = new();

    /// Saves a key encrypted for this Windows user (KeyStore), not as an environment variable other programs would see.
    public static void SaveKey(BuiltinProvider p, string key)
    {
        KeyStore.Save(p.KeyEnv, key.Trim());
    }

    /// Tray → "Forget my keys": removes what Computah stored, plus user variables only where they hold that same value
    /// (one the person set themselves for other tools stays).
    public static void ForgetKeys()
    {
        foreach (var (name, value) in KeyStore.All())
        {
            if (Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)?.Trim() == value)
                Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            if (Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process)?.Trim() == value)
                Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
        }
        KeyStore.ForgetAll();
    }
}
