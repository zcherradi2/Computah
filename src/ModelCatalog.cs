using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// The roles Computah gives a model, each with its own choice inside the chosen agent (Settings.RoleModels):
/// the main tasks, Responsible on shifts, control-block workers, /tellme, and the small helpers.
public static class Roles
{
    public const string Tasks = "tasks", Responsible = "responsible", Blocks = "blocks", TellMe = "tellme", Helpers = "helpers";

    public static readonly (string Id, string Name, string What)[] All =
    {
        (Tasks, "Tasks", "your conversations: what the agent itself runs on"),
        (Responsible, "Responsible", "answers the agent's questions in your name during shifts"),
        (Blocks, "Control blocks", "the worker that does on-screen tasks for the agent (built-in agent only)"),
        (TellMe, "/tellme", "answers questions about Computah from Telegram"),
        (Helpers, "Helpers", "session titles, profile learning, someday notes: small, frequent jobs"),
    };
}

/// Which models the chosen harness offers, from the harness itself: the provider's model list (built-in agent, with its
/// key), Codex's own models cache, Claude Code's model aliases. Qwen: whatever is typed.
public static class ModelCatalog
{
    public sealed record Choice(string Id, string Label);

    public static async Task<List<Choice>> ListAsync(AgentInfo agent, CancellationToken ct = default)
    {
        try
        {
            if (agent.BuiltIn && agent.Provider.Id == "anthropic") return await Anthropic(agent, ct);
            if (agent.BuiltIn && agent.Provider.Id == "deepseek") return await DeepSeek(agent, ct);
            if (agent.BuiltIn && agent.Provider is { Custom: true, OpenAi: true } api)
                return (await OpenAiChat.ModelsAsync(api.BaseUrl!, BuiltinProviders.Key(api), ct)).Select(id => new Choice(id, id)).ToList();
            if (agent.Id == "codex") return Codex();
            if (agent.Id == "claude") return ClaudeCode();
        }
        catch (Exception ex) { Paths.Log($"model list ({agent.Name}): {ex.Message.Split('\n')[0]}"); }
        return new();
    }

    static async Task<List<Choice>> Anthropic(AgentInfo agent, CancellationToken ct)
    {
        var page = await BuiltinProviders.Client(agent.Provider).Models.List(new Anthropic.Models.Models.ModelListParams(), ct);
        return page.Items.Select(m => new Choice(m.ID, string.IsNullOrWhiteSpace(m.DisplayName) ? m.ID : $"{m.DisplayName} ({m.ID})")).ToList();
    }

    static async Task<List<Choice>> DeepSeek(AgentInfo agent, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BuiltinProviders.Key(agent.Provider));
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("data").EnumerateArray()
                  .Select(m => m.GetProperty("id").GetString()).Where(id => !string.IsNullOrEmpty(id))
                  .Select(id => new Choice(id!, id!)).ToList();
    }

    /// Codex keeps the list it was given in ~/.codex/models_cache.json (hidden ones left out).
    internal static List<Choice> Codex(string? file = null)
    {
        file ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "models_cache.json");
        if (!File.Exists(file)) return new();
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        if (!doc.RootElement.TryGetProperty("models", out var models)) return new();
        string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        return models.EnumerateArray()
                     .Where(m => S(m, "visibility") != "hide" && S(m, "slug").Length > 0)
                     .Select(m => new Choice(S(m, "slug"), S(m, "display_name") is { Length: > 0 } d ? $"{d} ({S(m, "slug")})" : S(m, "slug")))
                     .ToList();
    }

    /// Claude Code takes these aliases (it maps them to the newest model of each family).
    static List<Choice> ClaudeCode() => new()
    {
        new("opus", "Opus (opus)"), new("sonnet", "Sonnet (sonnet)"), new("haiku", "Haiku (haiku)"),
    };
}
