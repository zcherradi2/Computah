using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Assist;

/// The built-in agent on an OpenAI-compatible API (Venice, OpenRouter, Groq, Ollama, …: /chat/completions). The
/// session builds its request in Anthropic's shape as always (same history, trimming, tools); this turns that into
/// the OpenAI chat format, streams the answer, and gives back the same assistant turn the Anthropic path makes.
static class OpenAiChat
{
    /// An error answer from the API. The message carries the status code (BuiltinSession's retry and key checks read it).
    public sealed class ApiError(int status, string body, string? say = null)
        : Exception(say ?? $"{status}: {Short(body)}")
    {
        public int Status { get; } = status;
    }

    public sealed record Step(BuiltinSession.Turn Turn, string StopReason, long? InputTokens);

    static readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// What a provider's model turned out not to accept (a 400 naming it): left out of its later requests.
    static readonly ConcurrentDictionary<string, byte> refused = new();
    static string Refusal(BuiltinProvider p, string model, string what) => $"{p.BaseUrl}|{model}|{what}";

    internal static string Url(string baseUrl, string path) => baseUrl.TrimEnd('/') + "/" + path;

    /// One streamed step. messages and tools are in Anthropic's wire shape (what the SDK serializes).
    public static async Task<Step> StreamAsync(BuiltinProvider p, string model, string? system, JsonArray messages, JsonArray? tools,
        bool toolChoiceNone, string? effort, int maxTokens, Action<string>? text, Action<string>? toolStart, Action? thinking,
        CancellationToken ct, string? key = null)
    {
        key ??= BuiltinProviders.Key(p);
        if (key == null && !CustomApis.IsLocal(p.BaseUrl)) throw new InvalidOperationException($"No {p.Name} API key ({p.KeyEnv}).");
        for (int attempt = 0; ; attempt++)
        {
            var drop = new HashSet<string>(new[] { "images", "max_tokens", "stream_options", "reasoning_effort", "venice_parameters" }
                .Where(w => refused.ContainsKey(Refusal(p, model, w))));
            var body = Body(p, model, system, messages, tools, toolChoiceNone, effort, maxTokens, drop);
            using var req = new HttpRequestMessage(HttpMethod.Post, Url(p.BaseUrl!, "chat/completions"))
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync(ct);
                int status = (int)res.StatusCode;
                if (status is 400 or 404 or 415 or 422 && attempt < 5 && Unaccepted(err, body) is { } what)
                {
                    if (what == "tools")
                        throw new ApiError(status, err, $"{model} on {p.Name} doesn't take tool calls, which Computah's agent needs. " +
                                                       $"Choose another model (the model chip under the chat, or tray → Models…). ({status}: {Short(err)})");
                    refused[Refusal(p, model, what)] = 1;
                    Paths.Log($"openai-compatible: {p.Name} {model} doesn't accept {what}; sent again without it");
                    continue;
                }
                throw new ApiError(status, err);
            }
            return await Read(res, text, toolStart, thinking, ct);
        }
    }

    /// A one-shot text answer (helpers, titles, the key check).
    public static async Task<string> OnceAsync(BuiltinProvider p, string model, string prompt, IReadOnlyList<string>? jpegs, int maxTokens,
        CancellationToken ct = default, string? key = null)
    {
        var content = new JsonArray();
        foreach (var img in jpegs ?? Array.Empty<string>())
            content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = img } });
        content.Add(new JsonObject { ["type"] = "text", ["text"] = prompt });
        var msgs = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = content } };
        var step = await StreamAsync(p, model, null, msgs, null, false, null, maxTokens, null, null, null, ct, key);
        return string.Concat(step.Turn.Blocks.Where(b => b.Type == "text").Select(b => b.Text));
    }

    /// The models the API lists (GET /models), sorted.
    public static async Task<List<string>> ModelsAsync(string baseUrl, string? key, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Url(baseUrl, "models"));
        if (!string.IsNullOrWhiteSpace(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await http.SendAsync(req, cts.Token);
        var text = await res.Content.ReadAsStringAsync(cts.Token);
        if (!res.IsSuccessStatusCode) throw new ApiError((int)res.StatusCode, text);
        using var doc = JsonDocument.Parse(text);
        var list = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement
                 : doc.RootElement.TryGetProperty("data", out var d) ? d
                 : doc.RootElement.TryGetProperty("models", out var m) ? m : default;
        if (list.ValueKind != JsonValueKind.Array) return new();
        return list.EnumerateArray()
                   .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()
                              : e.TryGetProperty("id", out var id) ? id.GetString()
                              : e.TryGetProperty("name", out var n) ? n.GetString() : null)
                   .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!)
                   .Distinct().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------- request ----------

    internal static JsonObject Body(BuiltinProvider p, string model, string? system, JsonArray messages, JsonArray? tools,
        bool toolChoiceNone, string? effort, int maxTokens, ISet<string> drop)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = Messages(system, messages, images: !drop.Contains("images")),
            ["stream"] = true,
        };
        if (!drop.Contains("stream_options")) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (!drop.Contains("max_tokens")) body["max_tokens"] = maxTokens;
        var fns = tools == null ? new JsonArray() : Tools(tools);
        if (fns.Count > 0)
        {
            body["tools"] = fns;
            if (toolChoiceNone) body["tool_choice"] = "none";
        }
        if (effort != null && !drop.Contains("reasoning_effort")) body["reasoning_effort"] = effort;
        // Venice puts its own system prompt before ours unless told not to
        if (p.BaseUrl?.Contains("venice.ai", StringComparison.OrdinalIgnoreCase) == true && !drop.Contains("venice_parameters"))
            body["venice_parameters"] = new JsonObject { ["include_venice_system_prompt"] = false };
        return body;
    }

    /// Which optional part of the request a 400 complains about (null = something else).
    internal static string? Unaccepted(string error, JsonObject body)
    {
        var e = error.ToLowerInvariant();
        bool HasImages() => body["messages"]!.AsArray().Any(m => m?["content"] is JsonArray parts && parts.Any(x => (string?)x?["type"] == "image_url"));
        if (HasImages() && Regex.IsMatch(e, @"image|vision|multimodal|multi-modal|modalit")) return "images";
        if (body.ContainsKey("tools") && Regex.IsMatch(e, @"\btools?\b|function.?call|tool_choice")) return "tools";
        foreach (var f in new[] { "stream_options", "reasoning_effort", "venice_parameters", "max_tokens" })
            if (body.ContainsKey(f) && (e.Contains(f) || f == "max_tokens" && Regex.IsMatch(e, @"max.?tokens|maximum context|too (many|large)")))
                return f;
        return null;
    }

    /// Anthropic messages → OpenAI chat messages. Tool results become "tool" messages right after the call they answer
    /// (OpenAI's order); images and text in the same user message follow as one user message. Thinking is left out.
    internal static JsonArray Messages(string? system, JsonArray messages, bool images)
    {
        var o = new JsonArray();
        if (!string.IsNullOrEmpty(system)) o.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        foreach (var m in messages)
        {
            var role = (string?)m?["role"] ?? "user";
            var content = m?["content"];
            if (content is JsonValue v) { o.Add(new JsonObject { ["role"] = role, ["content"] = v.ToString() }); continue; }
            var blocks = content as JsonArray ?? new JsonArray();
            if (role == "assistant")
            {
                var text = string.Join("\n\n", blocks.Where(b => (string?)b?["type"] == "text").Select(b => (string?)b!["text"]).Where(t => !string.IsNullOrEmpty(t)));
                var calls = new JsonArray();
                foreach (var b in blocks.Where(b => (string?)b?["type"] == "tool_use"))
                    calls.Add(new JsonObject
                    {
                        ["id"] = (string?)b!["id"], ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = (string?)b["name"], ["arguments"] = (b["input"] ?? new JsonObject()).ToJsonString() },
                    });
                var a = new JsonObject { ["role"] = "assistant", ["content"] = text.Length > 0 ? text : calls.Count > 0 ? null : "…" };
                if (calls.Count > 0) a["tool_calls"] = calls;
                o.Add(a);
                continue;
            }
            var parts = new JsonArray();
            bool imageNoted = false;
            void AddImage(JsonNode? b)
            {
                if (images)
                {
                    var src = b?["source"];
                    parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{(string?)src?["media_type"] ?? "image/jpeg"};base64,{(string?)src?["data"]}" } });
                }
                else if (!imageNoted)
                {
                    imageNoted = true;
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = "[Computah: a screenshot was left out here: this model can't take images. Rely on the element list and text.]" });
                }
            }
            foreach (var b in blocks)
            {
                switch ((string?)b?["type"])
                {
                    case "tool_result":
                        var r = b!["content"];
                        var said = new StringBuilder();
                        if (r is JsonValue rv) said.Append(rv.ToString());
                        else if (r is JsonArray ra)
                            foreach (var x in ra)
                                if ((string?)x?["type"] == "text") said.Append((said.Length > 0 ? "\n" : "") + (string?)x!["text"]);
                                else if ((string?)x?["type"] == "image") AddImage(x);
                        o.Add(new JsonObject
                        {
                            ["role"] = "tool", ["tool_call_id"] = (string?)b["tool_use_id"],
                            ["content"] = ((bool?)b["is_error"] == true ? "Error: " : "") + (said.Length > 0 ? said.ToString() : "(no output)"),
                        });
                        break;
                    case "text": parts.Add(new JsonObject { ["type"] = "text", ["text"] = (string?)b!["text"] ?? "" }); break;
                    case "image": AddImage(b); break;
                }
            }
            if (parts.Count == 0) continue;
            // text only: a plain string (some local servers take no content arrays)
            if (parts.All(x => (string?)x?["type"] == "text"))
                o.Add(new JsonObject { ["role"] = "user", ["content"] = string.Join("\n\n", parts.Select(x => (string?)x!["text"])) });
            else o.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
        }
        return o;
    }

    /// Anthropic tool definitions (name, description, input_schema) → OpenAI functions.
    internal static JsonArray Tools(JsonArray tools)
    {
        var o = new JsonArray();
        foreach (var t in tools)
        {
            if (t?["input_schema"] is not JsonNode schema) continue;   // Anthropic's own tool types: not defined here
            o.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = (string?)t["name"], ["description"] = (string?)t["description"] ?? "", ["parameters"] = schema.DeepClone() },
            });
        }
        return o;
    }

    // ---------- answer ----------

    static async Task<Step> Read(HttpResponseMessage res, Action<string>? text, Action<string>? toolStart, Action? thinking, CancellationToken ct)
    {
        var acc = new Accumulator(text, toolStart, thinking);
        if (res.Content.Headers.ContentType?.MediaType?.Contains("json") == true)
        {
            // stream ignored: one JSON answer
            var whole = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
            acc.Add(whole, final: true);
            return acc.Result();
        }
        using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("data:")) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            if (data.Length == 0) continue;
            JsonNode? chunk;
            try { chunk = JsonNode.Parse(data); } catch { continue; }
            acc.Add(chunk, final: false);
        }
        return acc.Result();
    }

    /// Builds the turn from stream chunks (or one whole answer).
    internal sealed class Accumulator(Action<string>? text, Action<string>? toolStart, Action? thinking)
    {
        readonly StringBuilder content = new();
        readonly SortedDictionary<int, (string? Id, string? Name, StringBuilder Args)> calls = new();
        string? finish;
        long? input;
        string shown = "";

        public void Add(JsonNode? chunk, bool final)
        {
            if (chunk?["error"] is JsonNode err)
                throw new ApiError(err["code"] is JsonValue cv0 && cv0.TryGetValue<int>(out var c) && c >= 400 ? c : 500, err.ToJsonString());
            if (chunk?["usage"]?["prompt_tokens"] is JsonNode pt && pt.GetValueKind() == JsonValueKind.Number) input = (long)pt;
            if (chunk?["choices"] is not JsonArray choices || choices.Count == 0) return;
            var choice = choices[0]!;
            var delta = choice[final ? "message" : "delta"];
            if (delta?["content"] is JsonValue cv && cv.GetValueKind() == JsonValueKind.String && ((string?)cv) is { Length: > 0 } s)
            {
                content.Append(s);
                var now = Visible(content.ToString(), streaming: true);
                if (now.Length > shown.Length && now.StartsWith(shown, StringComparison.Ordinal)) text?.Invoke(now[shown.Length..]);
                shown = now;
            }
            foreach (var k in new[] { "reasoning_content", "reasoning" })
                if (delta?[k] is JsonValue rv && rv.GetValueKind() == JsonValueKind.String && ((string?)rv)?.Length > 0) thinking?.Invoke();
            if (delta?["tool_calls"] is JsonArray tcs)
                foreach (var tc in tcs)
                {
                    if (tc == null) continue;
                    // the index says which call a piece belongs to; without one, a new id starts a call and the rest continue the last
                    var tid = (string?)tc["id"];
                    int idx = tc["index"] is JsonNode ix && ix.GetValueKind() == JsonValueKind.Number ? (int)ix
                            : tid != null && calls.FirstOrDefault(kv => kv.Value.Id == tid) is { Value.Name: not null } same ? same.Key
                            : tid != null || final || calls.Count == 0 ? (calls.Count == 0 ? 0 : calls.Keys.Max() + 1)
                            : calls.Keys.Max();
                    if (!calls.TryGetValue(idx, out var c)) c = (null, null, new StringBuilder());
                    if ((string?)tc["id"] is { Length: > 0 } id && c.Id == null) c.Id = id;
                    if ((string?)tc["function"]?["name"] is { Length: > 0 } name && c.Name == null) { c.Name = name; toolStart?.Invoke(name); }
                    var args = tc["function"]?["arguments"];
                    if (args is JsonValue av && av.GetValueKind() == JsonValueKind.String) c.Args.Append((string?)av);
                    else if (args is JsonObject ao) c.Args.Append(ao.ToJsonString());
                    calls[idx] = c;
                }
            if ((string?)choice["finish_reason"] is { Length: > 0 } f) finish = f;
        }

        public Step Result()
        {
            var turn = new BuiltinSession.Turn { Role = "assistant" };
            var said = Visible(content.ToString(), streaming: false);
            if (said.Trim().Length > 0) turn.Blocks.Add(new BuiltinSession.Block { Type = "text", Text = said });
            foreach (var (_, c) in calls)
            {
                if (string.IsNullOrEmpty(c.Name)) continue;
                turn.Blocks.Add(new BuiltinSession.Block
                {
                    Type = "tool_use", Id = c.Id ?? "call_" + Guid.NewGuid().ToString("N")[..12], Name = c.Name, InputJson = ArgsJson(c.Args.ToString()),
                });
            }
            bool called = turn.Blocks.Any(b => b.Type == "tool_use");
            var stop = finish switch
            {
                "length" => "max_tokens",
                "content_filter" => "refusal",
                _ when called => "tool_use",
                _ => "end_turn",
            };
            return new Step(turn, stop, input);
        }
    }

    /// A call's arguments as a JSON object (empty → {}; not JSON → kept as text, so the tool says what's wrong).
    internal static string ArgsJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        try
        {
            var n = JsonNode.Parse(raw);
            if (n is JsonObject) return n.ToJsonString();
            if (n is JsonValue v && v.GetValueKind() == JsonValueKind.String && JsonNode.Parse((string)v!) is JsonObject inner) return inner.ToJsonString();   // double-encoded
        }
        catch { }
        return new JsonObject { ["_unparsed_arguments"] = raw }.ToJsonString();
    }

    static readonly Regex ThinkBlock = new(@"<think>[\s\S]*?</think>\s*", RegexOptions.Compiled);

    /// The reply without the reasoning some models write in it (<think>…</think>). While streaming, an unfinished
    /// <think> and a tag still arriving ("<thi") are held back.
    internal static string Visible(string s, bool streaming)
    {
        s = ThinkBlock.Replace(s, "");
        int open = s.IndexOf("<think>", StringComparison.Ordinal);
        if (open >= 0) s = s[..open];
        if (streaming)
            for (int k = Math.Min(6, s.Length); k > 0; k--)
                if ("<think>".StartsWith(s[^k..], StringComparison.Ordinal)) { s = s[..^k]; break; }
        return s.TrimStart();
    }

    static string Short(string s)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length > 300 ? s[..300] + "…" : s;
    }
}
