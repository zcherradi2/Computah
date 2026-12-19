using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Assist;

/// A message that reached the bot.
public sealed record TelegramIncoming(long ChatId, string ChatTitle, long FromId, string FromName, bool FromBot,
                                      long MessageId, long? ReplyTo, string Text, string? VoiceFileId = null,
                                      long? ThreadId = null, bool IsForum = false);

/// Telegram Bot API over long polling (no server, no webhook): getUpdates in a loop, sendMessage to post. The token
/// lives in the COMPUTAH_TELEGRAM_TOKEN user environment variable (like the API keys), never in settings.json; the
/// agent's shell never sees it (SecretEnv strips *TOKEN*). Messages arrive on the UI thread.
sealed class TelegramBridge : IDisposable
{
    public const string TokenEnv = "COMPUTAH_TELEGRAM_TOKEN";
    readonly string token;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(75) };
    readonly CancellationTokenSource cts = new();
    readonly Dispatcher ui;
    long offset;

    public event Action<TelegramIncoming>? Received;

    public static string? Token()
    {
        if (KeyStore.Get(TokenEnv) is { } stored) return stored;
        foreach (var t in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User })
            if (Environment.GetEnvironmentVariable(TokenEnv, t) is { Length: > 0 } v) return v.Trim();
        return null;
    }

    public static void SaveToken(string? token)
    {
        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        KeyStore.Save(TokenEnv, token);
        if (token == null)
        {
            // "Remove": also the variable Computah used to write (older versions), so it really stops
            Environment.SetEnvironmentVariable(TokenEnv, null, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(TokenEnv, null, EnvironmentVariableTarget.Process);
        }
    }

    public TelegramBridge(string token, Dispatcher ui)
    {
        this.token = token;
        this.ui = ui;
        _ = Task.Run(PollLoop);
    }

    string Url(string method) => $"https://api.telegram.org/bot{token}/{method}";

    async Task PollLoop()
    {
        int failures = 0;
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var url = Url("getUpdates") + $"?timeout=50&offset={offset}&allowed_updates=%5B%22message%22%5D";
                using var res = await http.GetAsync(url, cts.Token);
                var body = await res.Content.ReadAsStringAsync(cts.Token);
                if (!res.IsSuccessStatusCode) throw new HttpRequestException($"{(int)res.StatusCode}: {Describe(body)}");
                failures = 0;
                using var doc = JsonDocument.Parse(body);
                foreach (var u in doc.RootElement.GetProperty("result").EnumerateArray())
                {
                    offset = Math.Max(offset, u.GetProperty("update_id").GetInt64() + 1);
                    if (Parse(u) is { } msg) await ui.InvokeAsync(() => Received?.Invoke(msg));
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                failures++;
                Paths.Log("telegram poll: " + ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(300, 5 * failures)), cts.Token); } catch { return; }
            }
        }
    }

    internal static TelegramIncoming? Parse(JsonElement update)
    {
        if (!update.TryGetProperty("message", out var m)) return null;
        string? voice = m.TryGetProperty("voice", out var v) ? v.GetProperty("file_id").GetString()
                      : m.TryGetProperty("audio", out var au) ? au.GetProperty("file_id").GetString() : null;
        var text = m.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : m.TryGetProperty("caption", out var cp) ? cp.GetString() ?? "" : "";
        if (voice == null && !m.TryGetProperty("text", out _)) return null;
        var chat = m.GetProperty("chat");
        var from = m.TryGetProperty("from", out var f) ? f : default;
        string Str(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        long? replyTo = m.TryGetProperty("reply_to_message", out var r) ? r.GetProperty("message_id").GetInt64() : null;
        // in a forum topic, a plain message "replies" to the topic's first message: that's not a real reply
        long? thread = m.TryGetProperty("is_topic_message", out var itm) && itm.ValueKind == JsonValueKind.True &&
                       m.TryGetProperty("message_thread_id", out var th) ? th.GetInt64() : null;
        if (thread != null && replyTo == thread) replyTo = null;
        bool forum = chat.TryGetProperty("is_forum", out var isf) && isf.ValueKind == JsonValueKind.True;
        return new TelegramIncoming(
            chat.GetProperty("id").GetInt64(),
            Str(chat, "title") is { Length: > 0 } t ? t : Str(chat, "first_name"),
            from.ValueKind == JsonValueKind.Object ? from.GetProperty("id").GetInt64() : 0,
            (Str(from, "first_name") + " " + Str(from, "last_name")).Trim(),
            from.ValueKind == JsonValueKind.Object && from.TryGetProperty("is_bot", out var b) && b.GetBoolean(),
            m.GetProperty("message_id").GetInt64(), replyTo, text, voice, thread, forum);
    }

    /// Posts a message; `reply`: asks the client to open a reply to it (each decision). Returns its message id: when it
    /// is too long for one Telegram message it goes as several, in order, and the id is the LAST part's (the one a
    /// person replies to; the reply box opens there too).
    public async Task<long?> SendAsync(long chatId, string text, long? replyTo = null, string? replyPlaceholder = null, long? thread = null)
    {
        var parts = Chunks(text);
        long? last = null;
        for (int i = 0; i < parts.Count; i++)
        {
            bool isLast = i == parts.Count - 1;
            var id = await SendOneAsync(chatId, parts[i], i == 0 ? replyTo : null, isLast ? replyPlaceholder : null, thread);
            if (id == null) return last;   // a failed part: the rest would read out of order
            last = id;
        }
        return last;
    }

    /// Telegram takes 4096 characters per message: longer text goes in parts, cut at a paragraph, else a line, else a
    /// space, never inside a character made of two code units (an emoji).
    internal static List<string> Chunks(string text, int max = 4000)
    {
        var parts = new List<string>();
        var rest = text;
        while (rest.Length > max)
        {
            int cut = rest.LastIndexOf("\n\n", max, StringComparison.Ordinal);
            if (cut < max / 2) cut = rest.LastIndexOf('\n', max - 1);
            if (cut < max / 2) cut = rest.LastIndexOf(' ', max - 1);
            if (cut < max / 2) cut = max;
            if (char.IsHighSurrogate(rest[cut - 1])) cut--;
            var part = rest[..cut].TrimEnd();
            if (part.Trim().Length > 0) parts.Add(part);   // a part of only spaces would be refused (and stop the rest)
            rest = rest[cut..].TrimStart('\n', ' ');
        }
        if (rest.Trim().Length > 0 || parts.Count == 0) parts.Add(rest);
        return parts;
    }

    async Task<long?> SendOneAsync(long chatId, string text, long? replyTo, string? replyPlaceholder, long? thread)
    {
        var payload = new Dictionary<string, object?> { ["chat_id"] = chatId, ["text"] = text };
        if (thread != null) payload["message_thread_id"] = thread;
        if (replyTo != null) payload["reply_parameters"] = new { message_id = replyTo, allow_sending_without_reply = true };
        if (replyPlaceholder != null) payload["reply_markup"] = new { force_reply = true, input_field_placeholder = replyPlaceholder };
        try
        {
            using var res = await http.PostAsync(Url("sendMessage"),
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), cts.Token);
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) { Paths.Log("telegram send: " + Describe(body)); return null; }
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("result").GetProperty("message_id").GetInt64();
        }
        catch (Exception ex) { Paths.Log("telegram send: " + ex.Message); return null; }
    }

    /// Downloads a file the user sent (a voice note). Telegram bots may fetch up to 20 MB.
    public async Task<byte[]?> DownloadAsync(string fileId)
    {
        try
        {
            using var res = await http.GetAsync(Url("getFile") + "?file_id=" + Uri.EscapeDataString(fileId), cts.Token);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var path = doc.RootElement.GetProperty("result").GetProperty("file_path").GetString();
            return await http.GetByteArrayAsync($"https://api.telegram.org/file/bot{token}/{path}", cts.Token);
        }
        catch (Exception ex) { Paths.Log("telegram download: " + ex.Message); return null; }
    }

    /// Posts a file as a document (anything the agent sends with <send-to-phone path=.../> that isn't an image).
    public async Task<bool> SendDocumentAsync(long chatId, string path, string caption, long? thread = null)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString()), "chat_id");
            if (thread != null) form.Add(new StringContent(thread.ToString()!), "message_thread_id");
            if (caption.Length > 0) form.Add(new StringContent(caption.Length > 1000 ? caption[..1000] : caption), "caption");
            var file = new ByteArrayContent(await System.IO.File.ReadAllBytesAsync(path));
            form.Add(file, "document", System.IO.Path.GetFileName(path));
            using var res = await http.PostAsync(Url("sendDocument"), form, cts.Token);
            if (!res.IsSuccessStatusCode) { Paths.Log("telegram document: " + Describe(await res.Content.ReadAsStringAsync())); return false; }
            return true;
        }
        catch (Exception ex) { Paths.Log("telegram document: " + ex.Message); return false; }
    }

    /// Posts a JPEG (screenshots for /tellme).
    public async Task<bool> SendPhotoAsync(long chatId, byte[] jpeg, string caption, long? replyTo = null, long? thread = null)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString()), "chat_id");
            if (thread != null) form.Add(new StringContent(thread.ToString()!), "message_thread_id");
            form.Add(new StringContent(caption.Length > 1000 ? caption[..1000] : caption), "caption");
            if (replyTo != null) form.Add(new StringContent(JsonSerializer.Serialize(new { message_id = replyTo, allow_sending_without_reply = true })), "reply_parameters");
            var file = new ByteArrayContent(jpeg);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            form.Add(file, "photo", "screen.jpg");
            using var res = await http.PostAsync(Url("sendPhoto"), form, cts.Token);
            if (!res.IsSuccessStatusCode) { Paths.Log("telegram photo: " + Describe(await res.Content.ReadAsStringAsync())); return false; }
            return true;
        }
        catch (Exception ex) { Paths.Log("telegram photo: " + ex.Message); return false; }
    }

    /// A voice note (OGG/Opus), with the reply's text as its caption.
    public async Task<long?> SendVoiceAsync(long chatId, byte[] ogg, int seconds, string caption, long? thread = null)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString()), "chat_id");
            if (thread != null) form.Add(new StringContent(thread.ToString()!), "message_thread_id");
            form.Add(new StringContent(seconds.ToString()), "duration");
            if (caption.Length > 0) form.Add(new StringContent(caption.Length > 1000 ? caption[..997] + "…" : caption), "caption");
            var file = new ByteArrayContent(ogg);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/ogg");
            form.Add(file, "voice", "reply.ogg");
            using var res = await http.PostAsync(Url("sendVoice"), form, cts.Token);
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) { Paths.Log("telegram voice: " + Describe(body)); return null; }
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("result").GetProperty("message_id").GetInt64();
        }
        catch (Exception ex) { Paths.Log("telegram voice: " + ex.Message); return null; }
    }

    /// "Recording voice…" / "sending a voice message…" under the chat's name (for 5 s, or until the next message).
    public Task SendChatActionAsync(long chatId, string action, long? thread = null) =>
        CallAsync("sendChatAction", thread != null ? new { chat_id = chatId, action, message_thread_id = thread } : (object)new { chat_id = chatId, action });

    /// Forum topics (a group with Topics on, the bot an admin allowed to manage topics): one per session.
    public async Task<long?> CreateTopicAsync(long chatId, string name)
    {
        var body = await CallAsync("createForumTopic", new { chat_id = chatId, name = TopicName(name) });
        if (body == null) return null;
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("result").GetProperty("message_thread_id").GetInt64();
    }

    public Task<string?> EditTopicAsync(long chatId, long thread, string name) =>
        CallAsync("editForumTopic", new { chat_id = chatId, message_thread_id = thread, name = TopicName(name) });

    public Task<string?> DeleteTopicAsync(long chatId, long thread) =>
        CallAsync("deleteForumTopic", new { chat_id = chatId, message_thread_id = thread });

    static string TopicName(string name) => name.Length <= 128 ? name : name[..127] + "…";

    /// The last error a call got (shown to the user when topics can't be created).
    public string? LastError { get; private set; }

    async Task<string?> CallAsync(string method, object payload)
    {
        try
        {
            using var res = await http.PostAsync(Url(method),
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), cts.Token);
            var body = await res.Content.ReadAsStringAsync();
            if (res.IsSuccessStatusCode) return body;
            LastError = Describe(body);
            Paths.Log($"telegram {method}: {LastError}");
            return null;
        }
        catch (Exception ex) { LastError = ex.Message; Paths.Log($"telegram {method}: {ex.Message}"); return null; }
    }

    static string Describe(string body)
    {
        try { using var d = JsonDocument.Parse(body); return d.RootElement.GetProperty("description").GetString() ?? body; }
        catch { return body.Length > 200 ? body[..200] : body; }
    }

    public void Dispose() { cts.Cancel(); http.Dispose(); }
}

/// What the group can do: /link (once, connects the group and its sender), replies to a decision message (ok/keep =
/// keep it, anything else = the new answer), /notifyAgent (start the agents that have changed decisions waiting),
/// /status. Only the linked group, and only the people allowed in it (the one who linked, plus settings), count.
sealed class TelegramControl
{
    readonly SessionStore store;
    readonly Func<SessionRecord, BubbleWindow?> ensureWindow;  // opens the session's bubble (hidden) when it has none
    readonly Action refresh;
    TelegramBridge? bridge;

    /// Starts a new session (in the background) with this first message; null if none could be started.
    public Func<string, SessionRecord?>? NewSession { get; set; }

    /// A new session (bubble opened hidden, nothing sent yet), for /shift with a task.
    public Func<SessionRecord?>? CreateSession { get; set; }

    /// Settings were changed from Telegram (the app refreshes what shows them, like the floating button).
    public Action? SettingsChanged { get; set; }

    /// Changes /tellme proposed that give agents more power: applied only after /confirm, within 3 minutes.
    (List<MetaSettings.Change> Changes, DateTime Until)? toConfirm;

    public TelegramControl(SessionStore store, Func<SessionRecord, BubbleWindow?> ensureWindow, Action refresh)
    {
        this.store = store;
        this.ensureWindow = ensureWindow;
        this.refresh = refresh;
    }

    public bool Running => bridge != null;

    string? pairingCode;
    DateTime pairingUntil;
    int pairingMisses;

    /// A fresh one-time code for /link, valid 10 minutes (shown in the tray; the old one stops working).
    public string NewPairingCode()
    {
        pairingCode = System.Security.Cryptography.RandomNumberGenerator.GetInt32(10_000_000, 100_000_000).ToString();
        pairingUntil = DateTime.Now.AddMinutes(10);
        pairingMisses = 0;
        return pairingCode;
    }

    /// Checks a /link code and uses it up.
    internal bool UsePairingCode(string code)
    {
        if (pairingCode == null || DateTime.Now > pairingUntil) return false;
        if (code != pairingCode)
        {
            if (code.Length > 0 && ++pairingMisses >= 5) pairingCode = null; // guessing: the code dies, get a new one
            return false;
        }
        pairingCode = null;
        return true;
    }

    readonly Dictionary<string, Task<long?>> topicTasks = new(); // one createForumTopic per session, even if two posts race
    bool topicsFailed;                                          // told the user once; everything stays in the main chat

    internal static string TopicTitle(SessionRecord rec) => $"{rec.Title} [{Code(rec)}]";

    /// The session's topic (created on first use) when the group has Topics; null = post in the main chat.
    async Task<long?> TopicFor(SessionRecord rec)
    {
        var s = Settings.Load();
        if (!s.TelegramTopics || bridge == null || s.TelegramChatId is not long chat) return null;
        if (rec.TelegramTopicId is long t) return t;
        if (topicsFailed) return null;
        if (!topicTasks.TryGetValue(rec.Id, out var task))
            topicTasks[rec.Id] = task = bridge.CreateTopicAsync(chat, TopicTitle(rec));
        var id = await task;
        topicTasks.Remove(rec.Id);
        if (id == null)
        {
            topicsFailed = true;
            await bridge.SendAsync(chat, "I couldn't create a topic for a session (" + (bridge.LastError ?? "unknown error") + "). Make me an admin " +
                                         "allowed to manage topics; until then everything stays here.");
            return null;
        }
        rec.TelegramTopicId = id;
        store.Save();
        return id;
    }

    /// The session was deleted in Computah: its topic goes too.
    public async void DeleteTopic(SessionRecord rec)
    {
        if (bridge != null && rec.TelegramTopicId is long t && Settings.Load().TelegramChatId is long chat)
            await bridge.DeleteTopicAsync(chat, t);
    }

    /// The session got a (new) name: so does its topic.
    public async void RenameTopic(SessionRecord rec)
    {
        if (bridge != null && rec.TelegramTopicId is long t && Settings.Load().TelegramChatId is long chat)
            await bridge.EditTopicAsync(chat, t, TopicTitle(rec));
    }

    /// Answers the person where they wrote (their topic, or the main chat).
    Task<long?> Reply(TelegramIncoming m, string text) => bridge!.SendAsync(m.ChatId, text, m.MessageId, thread: m.ThreadId);

    public void Restart(Dispatcher ui)
    {
        bridge?.Dispose();
        bridge = null;
        if (TelegramBridge.Token() is not { } t) return;
        bridge = new TelegramBridge(t, ui);
        bridge.Received += OnMessage;
        topicsFailed = false;
        PostPending(onlyUnsent: true); // decisions made while Telegram wasn't set up or Computah was offline
    }

    /// Posts pending decisions. onlyUnsent: those never posted; else all of them again (/decisions), so the latest
    /// message is the one to reply to (older ones still count).
    public async void PostPending(bool onlyUnsent)
    {
        if (bridge == null || Settings.Load().TelegramChatId == null) return;
        foreach (var rec in store.Sessions.ToList())
        {
            var ds = rec.Decisions.Where(d => d.Status == "pending" && (!onlyUnsent || d.TelegramMessageId == null)).ToList();
            if (ds.Count > 0) await PostDecisionsAsync(rec, ds);
        }
    }

    public void Stop() { bridge?.Dispose(); bridge = null; }

    /// A reply to a decision's message: "ok" keeps it, anything else is the new answer. Null if it answers no decision.
    internal static (SessionRecord Rec, Decision D)? Answer(IEnumerable<SessionRecord> sessions, long replyTo, string text)
    {
        var hit = sessions.SelectMany(r => r.Decisions.Select(d => (Rec: r, D: d)))
                          .FirstOrDefault(x => x.D.TelegramMessageId == replyTo || x.D.OlderTelegramMessageIds.Contains(replyTo));
        if (hit.D == null || text.Trim().Length == 0) return null;
        var answer = text.Trim();
        if (IsKeep(answer)) { hit.D.Status = "accepted"; hit.D.NewAnswer = null; }
        else { hit.D.Status = "changed"; hit.D.NewAnswer = answer; hit.D.Delivered = false; }
        hit.D.Reviewed = true;   // a reply to this one decision
        return hit;
    }

    /// A session's short code in the group (first 4 characters of its id): shown on each decision and in /status.
    internal static string Code(SessionRecord r) => r.Id[..Math.Min(4, r.Id.Length)];

    static readonly System.Text.RegularExpressions.Regex IdSpec =
        new(@"^D?(\d+)(?:(?:\.\.|-|–)D?(\d+))?,?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// "D1..D3 D5 8-10" → {1,2,3,5,8,9,10}; the words that aren't decision numbers are returned as the session selector.
    internal static (SortedSet<int> Ids, string Selector) ParseKeepArgs(string args)
    {
        var ids = new SortedSet<int>();
        var rest = new List<string>();
        foreach (var tok in args.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var m = IdSpec.Match(tok);
            // a bare 4+ digit number is a session code (they can be all digits), not decision 4821
            if (!m.Success || System.Text.RegularExpressions.Regex.IsMatch(tok.TrimEnd(','), @"^\d{4,}$")) { rest.Add(tok); continue; }
            // numbers too big for a decision are not decisions (no overflow, no wrap-around)
            if (!int.TryParse(m.Groups[1].Value, out var a)) { rest.Add(tok); continue; }
            int b = a;
            if (m.Groups[2].Success && !int.TryParse(m.Groups[2].Value, out b)) b = int.MaxValue;
            if (b < a) (a, b) = (b, a);
            for (long n = a; n <= b && n - a < 500; n++) ids.Add((int)n);
        }
        return (ids, string.Join(" ", rest));
    }

    /// The session a command means: by code or a piece of its title; else the one whose decision was replied to;
    /// else the only session with decisions waiting. Null with the reason when it can't tell.
    internal static (SessionRecord? Rec, string? Problem) FindSession(IReadOnlyList<SessionRecord> sessions, string selector, long? replyTo)
    {
        var waiting = sessions.Where(r => r.Decisions.Any(d => d.Status == "pending")).ToList();
        string List() => string.Join("\n", waiting.Select(r => $"• {Code(r)}  {r.Title}"));
        selector = selector.Trim();
        if (selector.Length > 0)
        {
            var byCode = sessions.Where(r => r.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byCode.Count == 1) return (byCode[0], null);
            var byTitle = sessions.Where(r => r.Title.Contains(selector, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byTitle.Count == 1) return (byTitle[0], null);
            var pool = byTitle.Count > 1 ? byTitle : byCode;
            return (null, pool.Count > 1
                ? $"\"{selector}\" matches several sessions:\n" + string.Join("\n", pool.Select(r => $"• {Code(r)}  {r.Title}")) + "\nUse its code."
                : $"No session matches \"{selector}\"." + (waiting.Count > 0 ? "\nSessions with decisions waiting:\n" + List() : ""));
        }
        if (replyTo is long rt && sessions.FirstOrDefault(r => r.Decisions.Any(d => d.TelegramMessageId == rt || d.OlderTelegramMessageIds.Contains(rt))) is { } hit)
            return (hit, null);
        if (waiting.Count == 1) return (waiting[0], null);
        return (null, waiting.Count == 0 ? "No decisions are waiting." :
            "Which session? Add its code (or reply to one of its decisions):\n" + List());
    }

    /// Keeps waiting decisions of one session: these numbers, or all of them (ids null). Returns kept and skipped ids.
    internal static (List<Decision> Kept, List<string> Skipped) Keep(SessionRecord rec, ISet<int>? ids)
    {
        var kept = new List<Decision>();
        var skipped = new List<string>();
        if (ids == null) kept.AddRange(rec.Decisions.Where(d => d.Status == "pending"));
        else
            foreach (var n in ids)
            {
                var d = rec.Decisions.FirstOrDefault(x => x.Id.Equals("D" + n, StringComparison.OrdinalIgnoreCase));
                if (d == null) skipped.Add($"D{n} (no such decision)");
                else if (d.Status != "pending") skipped.Add($"D{n} (already {(d.Status == "accepted" ? "kept" : "changed")})");
                else kept.Add(d);
            }
        foreach (var d in kept) { d.Status = "accepted"; d.NewAnswer = null; d.Reviewed = ids != null; } // named one by one: reviewed
        return (kept, skipped);
    }

    static readonly string[] KeepWords = { "ok", "okay", "keep", "yes", "y", "accept", "accepted", "fine", "good", "👍", "✅", "👌" };

    static readonly string[] SkinTones = { "🏻", "🏼", "🏽", "🏾", "🏿", "️" };
    static readonly string[] KeepFiller = { "it", "that", "thanks", "thank you", "thx", "please", "sounds good", "good", "fine", "great", "perfect", "👍", "🙏" };

    /// "ok", "keep it", "ok thanks", "sounds good", 👍🏻: the person keeps Responsible's answer.
    internal static bool IsKeep(string text)
    {
        // no skin tones, no trailing punctuation
        var t = text.Trim();
        foreach (var mark in SkinTones) t = t.Replace(mark, "");
        t = t.Trim().TrimEnd('.', '!', ',').ToLowerInvariant();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s*,\s*", " ");   // "ok, thanks" = "ok thanks"
        if (KeepWords.Contains(t) || t is "sounds good" or "looks good" or "go ahead" or "agreed") return true;
        foreach (var w in KeepWords.Concat(new[] { "sounds good", "looks good", "go ahead" }))
            if (t.StartsWith(w + " ") && KeepFiller.Contains(t[(w.Length + 1)..].Trim().TrimEnd('.', '!', ','))) return true;
        return false;
    }

    /// Posts Responsible's new decisions to the group, one message each; replies to them are the person's answers.
    public async void PostDecisions(SessionRecord rec, List<Decision> ds) => await PostDecisionsAsync(rec, ds);

    async Task PostDecisionsAsync(SessionRecord rec, List<Decision> ds)
    {
        var s = Settings.Load();
        if (bridge == null || s.TelegramChatId is not long chat) return;
        var topic = await TopicFor(rec);
        foreach (var d in ds)
        {
            // in the session's own topic no name tag is needed
            var text = (topic != null ? "🧭 " : $"🧭 {rec.Title}  [{Code(rec)}]\n") + $"{d.Id}: {d.Question}\n\nResponsible chose: {d.Answer}" +
                       (d.Why.Length > 0 ? $"\nWhy: {d.Why}" : "") + (d.Confidence == "low" ? "\n(unsure)" : "") +
                       "\n\nReply to this message with your answer, or \"ok\" to keep it.";
            var id = await bridge.SendAsync(chat, text, replyPlaceholder: $"{d.Id}: your answer, or ok", thread: topic);
            if (id != null)
            {
                if (d.TelegramMessageId is long old && old != id) d.OlderTelegramMessageIds.Add(old);
                d.TelegramMessageId = id;
                store.Save();
            }
        }
    }

    /// A reply a Telegram-driven session finished.
    /// The person's last message was a voice note (a typed one turns it off): with "auto", replies are spoken.
    public static bool VoiceIn { get; set; }
    /// The language Whisper heard in their last voice note (the reply's voice, when the reply doesn't say).
    static string? voiceLang;

    /// Replies go back as voice notes now (/voice: auto when they spoke, always, or off).
    public static bool SpeakReplies => Settings.Load().TelegramVoiceReplies switch { "always" => true, "off" => false, _ => VoiceIn };

    System.Threading.CancellationTokenSource? recording;

    /// While the agent works on a voice note: "recording voice…" in the chat, until the reply (3 minutes at most).
    void ShowRecording(long chat, long? thread)
    {
        recording?.Cancel();
        var cts = recording = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(3));
        _ = Task.Run(async () =>
        {
            try { while (!cts.IsCancellationRequested) { await bridge!.SendChatActionAsync(chat, "record_voice", thread); await Task.Delay(4500, cts.Token); } }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Paths.Log("telegram action: " + ex.Message); }
        });
    }

    public async void PostReply(SessionRecord rec, string text)
    {
        if (bridge == null || Settings.Load().TelegramChatId is not long chat) return;
        var topic = await TopicFor(rec);
        recording?.Cancel();
        if (SpeakReplies && Speaker.ModelReady && await SpeakReply(rec, text, chat, topic)) return;
        // in its own topic the session needs no name tag
        if (await bridge.SendAsync(chat, topic != null ? "💬 " + text : $"💬 {rec.Title}  [{Code(rec)}]\n\n{text}", thread: topic) is long id)
            sessionMessages[id] = rec.Id;
    }

    /// The reply as a voice note, its text under it (all of it as a message too when it's long): false when it can't be
    /// spoken (no voice for its language, nothing sayable), and then it goes as text.
    async Task<bool> SpeakReply(SessionRecord rec, string text, long chat, long? topic)
    {
        (byte[] Ogg, int Seconds)? note;
        try
        {
            _ = bridge!.SendChatActionAsync(chat, "upload_voice", topic);
            note = await Task.Run(() => TelegramSpeech.Speak(text, voiceLang, Settings.Load().CallVoice));
        }
        catch (Exception ex) { Paths.Log("telegram speak: " + ex.Message); return false; }
        if (note is not { } n) return false;
        var caption = topic != null ? text : $"{rec.Title}  [{Code(rec)}]\n\n{text}";
        if (await bridge!.SendVoiceAsync(chat, n.Ogg, n.Seconds, caption.Length <= 1000 ? caption : "", topic) is not long id) return false;
        sessionMessages[id] = rec.Id;
        if (caption.Length > 1000 && await bridge.SendAsync(chat, topic != null ? "💬 " + text : $"💬 {rec.Title}  [{Code(rec)}]\n\n{text}", thread: topic) is long tid)
            sessionMessages[tid] = rec.Id;
        return true;
    }

    /// Group messages that belong to a session (its replies, "Started…"): replying to one continues that session.
    readonly Dictionary<long, string> sessionMessages = new();

    /// What an agent asked to send with <send-to-phone/>: screenshots of monitors, or a file the session may read.
    public async void SendFromAgent(SessionRecord rec, HintTag tag)
    {
        if (bridge == null || Settings.Load().TelegramChatId is not long chat) { rec.Window?.Notice("Telegram isn't linked: nothing was sent."); return; }
        var topic = await TopicFor(rec);
        var caption = (topic != null ? "" : $"{rec.Title}  [{Code(rec)}]") + (tag.Get("caption") is { Length: > 0 } c ? "\n" + c : "");
        if (tag.Get("screenshot") is { Length: > 0 } which)
        {
            var mons = Monitors.All();
            var list = which.Trim().ToLowerInvariant() switch
            {
                "all" => Enumerable.Range(1, mons.Count).ToList(),
                "current" or "active" or "" => new List<int> { Monitors.NumberOf(Monitors.MonitorOf(Native.GetForegroundWindow())) },
                var n when int.TryParse(n, out var k) => new List<int> { k },
                _ => new List<int> { 1 },
            };
            foreach (var n in list)
                if (Meta.Screenshot(n) is { } jpeg) await bridge.SendPhotoAsync(chat, jpeg, (caption + $"\nMonitor {n} at {DateTime.Now:HH:mm}").Trim(), thread: topic);
            return;
        }
        if (tag.Get("path") is not { Length: > 0 } raw) return;
        if (SendablePath(rec, raw) is not { } path) { await bridge.SendAsync(chat, $"{caption}\nNot sent: {raw} isn't a file this session may read.".Trim(), thread: topic); return; }
        if (new System.IO.FileInfo(path).Length > 45_000_000) { await bridge.SendAsync(chat, $"{caption}\nNot sent: {System.IO.Path.GetFileName(path)} is over 45 MB.".Trim(), thread: topic); return; }
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".png" && new System.IO.FileInfo(path).Length < 9_000_000)
            await bridge.SendPhotoAsync(chat, await System.IO.File.ReadAllBytesAsync(path), (caption + "\n" + System.IO.Path.GetFileName(path)).Trim(), thread: topic);
        else await bridge.SendDocumentAsync(chat, path, caption.Trim(), topic);
    }

    /// A file the agent may send: an existing file inside what the session can read (or anywhere with UltraTrust),
    /// never Computah's own settings, database or logs.
    internal static string? SendablePath(SessionRecord rec, string raw)
    {
        try
        {
            var full = BuiltinSession.Full(Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')).Replace('/', '\\'));
            if (!System.IO.File.Exists(full) || BuiltinSession.Protected(full)) return null;
            if (Settings.Load().UltraTrust) return full;
            var roots = rec.AccessPaths.Select(p => BuiltinSession.Full(p.StartsWith(SharedAccess.EditPrefix) ? p[SharedAccess.EditPrefix.Length..] : p))
                                       .Append(BuiltinSession.Full(Paths.Workspace));
            return BuiltinSession.Under(full, roots) ? full : null;
        }
        catch { return null; }
    }

    /// "/computah a3f9 do this" → (a3f9's session, "do this"); "/computah do this" → (null, "do this").
    internal static (SessionRecord? Rec, string Message) ParseComputah(IReadOnlyList<SessionRecord> sessions, string args)
    {
        args = args.Trim();
        var first = System.Text.RegularExpressions.Regex.Split(args, @"\s+", System.Text.RegularExpressions.RegexOptions.None)[0];
        if (first.Length >= 4 && first.Length <= 32 && System.Text.RegularExpressions.Regex.IsMatch(first, "^[0-9a-fA-F]+$"))
        {
            var hits = sessions.Where(r => r.Id.StartsWith(first, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 1) return (hits[0], args.Length > first.Length ? args[first.Length..].Trim() : "");
        }
        return (null, args);
    }

    public async void PostText(string text)
    {
        if (bridge != null && Settings.Load().TelegramChatId is long chat) await bridge.SendAsync(chat, text);
    }

    async void OnMessage(TelegramIncoming m)
    {
        if (bridge == null || m.FromBot) return;
        var s = Settings.Load();
        // the group turned Topics on or off: follow it
        if (s.TelegramChatId == m.ChatId && s.TelegramTopics != m.IsForum) { s.TelegramTopics = m.IsForum; s.Save(); topicsFailed = false; }
        var topicRec = m.ThreadId is long th ? store.Sessions.FirstOrDefault(r => r.TelegramTopicId == th) : null;
        bool heardVoice = m.VoiceFileId != null;
        if (m.VoiceFileId != null)
        {
            if (s.TelegramChatId != m.ChatId || !s.TelegramUsers.Contains(m.FromId)) return;
            var audio = await bridge.DownloadAsync(m.VoiceFileId);
            string heard = "";
            VoiceIn = true;
            if (SpeakReplies) ShowRecording(m.ChatId, m.ThreadId);
            try { if (audio != null) heard = await TelegramVoice.TranscribeAsync(audio, CancellationToken.None, lang => voiceLang = lang); }
            catch (Exception ex) { Paths.Log("telegram voice: " + ex.Message); }
            if (heard.Trim().Length == 0) { await Reply(m, "🎤 I couldn't make out any words in that voice message."); return; }
            await Reply(m, $"🎤 \"{heard.Trim()}\"");
            // a voice note is handled like the same text: a reply answers/continues, otherwise a new session
            // "excuse me Computah, …": an interrupt; otherwise in a session's topic a message to it, elsewhere a new session
            if (TelegramVoice.IsInterrupt(heard, out var said))
                m = m with { Text = "/interrupt " + (said.Length > 0 ? said : "Stop and wait: I want to tell you something."), VoiceFileId = null };
            else
                m = m with { Text = m.ReplyTo == null && topicRec == null && !heard.TrimStart().StartsWith("/") ? "/computah " + heard.Trim() : heard.Trim(), VoiceFileId = null };
        }
        else if (!m.Text.TrimStart().StartsWith("/")) VoiceIn = false;   // they typed: replies in text again (with "auto")
        // "/computah\nfix it" is "/computah fix it": the first whitespace after the command is the separator
        if (m.Text.TrimStart().StartsWith("/")) m = m with { Text = System.Text.RegularExpressions.Regex.Replace(m.Text.Trim(), @"^(/\S+)\s+", "$1 ") };
        var cmd = m.Text.Trim().Split(' ', 2)[0].Split('@')[0].ToLowerInvariant();

        if (cmd == "/voice")
        {
            if (!s.TelegramUsers.Contains(m.FromId) || s.TelegramChatId != m.ChatId) return;
            var arg = m.Text.Trim().Split(' ', 2) is { Length: 2 } va ? va[1].Trim().ToLowerInvariant() : "";
            if (arg is "on" or "always" or "off" or "auto") { s.TelegramVoiceReplies = arg == "on" ? "always" : arg; s.Save(); }
            var mode = s.TelegramVoiceReplies switch
            {
                "always" => "every reply comes as a voice note",
                "off" => "replies come as text",
                _ => "a voice note gets a voice note back, a typed message gets text",
            };
            await Reply(m, $"🔊 Voice replies: {mode}. (/voice on, /voice off, /voice auto)");
            if (s.TelegramVoiceReplies != "off" && !Speaker.ModelReady)
            {
                await Reply(m, "The voice is downloading to the computer (164 MB, only once)…");
                try { await Speaker.EnsureModelAsync(null, CancellationToken.None); await Reply(m, "🔊 The voice is ready."); }
                catch (Exception ex) { await Reply(m, "The voice couldn't be downloaded: " + ex.Message); }
            }
            return;
        }

        if (cmd == "/link")
        {
            // Linking hands over remote control of this PC, so it needs a one-time code shown on the PC (tray → Telegram
            // → Link a group). Only someone already allowed may move the link without one (turning Topics on can give the
            // group a new id). Anyone else in the group, or a stranger messaging the bot, gets nothing.
            bool allowed = s.TelegramUsers.Contains(m.FromId);
            var code = m.Text.Trim().Split(' ', 2) is { Length: 2 } lp ? lp[1].Trim() : "";
            if (!allowed && !UsePairingCode(code))
            {
                await Reply(m, code.Length == 0
                    ? "To link, send /link followed by the code shown in Computah (tray menu → Telegram → Link a group…)."
                    : "That code isn't valid (codes work once and expire after 10 minutes). Get a new one in Computah: tray menu → Telegram → Link a group….");
                return;
            }
            if (s.TelegramChatId != m.ChatId)
                foreach (var r in store.Sessions) r.TelegramTopicId = null; // topics of the old chat don't exist here
            s.TelegramChatId = m.ChatId;
            s.TelegramChatTitle = m.ChatTitle;
            s.TelegramTopics = m.IsForum;
            if (!s.TelegramUsers.Contains(m.FromId)) s.TelegramUsers.Add(m.FromId);
            s.Save();
            await bridge.SendAsync(m.ChatId, $"Linked to Computah. Decisions Responsible makes during shifts will be posted here; reply to one to answer it. " +
                                             $"Only {m.FromName} can answer. /decisions shows the ones waiting, /keep D1..D3 or /keepall (per session) keeps them, /notifyAgent starts the " +
                                             "agents that have changed decisions waiting, /status sums it up. /computah <message> starts a session " +
                                             "(/computah <code> <message> continues one), /shift 1h <task> starts one on a shift (/shift off ends it), " +
                                             "/agent <code> <agent> hands a session to another agent (e.g. when one hits its limit), " +
                                             "/interrupt <code> <message> breaks into a working session, /stop <code> " +
                                             "stops one, /notes lists what you said you want to do someday (/do N starts one), " +
                                             "and /tellme <question> answers questions about Computah, screenshots included. " +
                                             "Send a voice note and the answer comes back as one (/voice on, off or auto)." +
                                             (m.IsForum ? "\n\nTopics are on: each session gets its own topic (make me an admin allowed to manage topics). " +
                                                          "Write in a session's topic to talk to it."
                                                        : "\n\nTip: turn on Topics in this group's settings and make me an admin: each session then gets its own topic."), m.MessageId, thread: m.ThreadId);
            PostPending(onlyUnsent: true);
            return;
        }
        // everything else: only the linked chat and its allowed people
        if (s.TelegramChatId != m.ChatId || !s.TelegramUsers.Contains(m.FromId)) return;

        if (cmd == "/computah")
        {
            var args = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1] : "";
            // in a session's topic, /computah talks to that session (no code); elsewhere a code picks one, none starts a new one
            var (target, message) = topicRec != null ? (topicRec, args.Trim()) : ParseComputah(store.Sessions, args);
            if (message.Length == 0)
            {
                await Reply(m, "Write the message after the command: /computah <message> starts a new session, " +
                                                 "/computah <code> <message> continues one (codes: /status).");
                return;
            }
            if (target == null)
            {
                // "someday I want to…": a note for later, not a session ("/computah ! …" starts it anyway)
                if (message.StartsWith('!')) message = message[1..].Trim();
                else if (await Notes.ClassifyAsync(message) is { Later: true } later)
                {
                    var note = Notes.Add(later.Note, m.VoiceFileId != null || heardVoice ? "voice" : "telegram");
                    await Reply(m, $"📝 Saved as a note for later (N{note.Id}): {note.Text}\nNothing was started. /do {note.Id} starts it now, /notes lists your notes.");
                    return;
                }
                var rec = NewSession?.Invoke(message);
                if (rec == null) { await Reply(m, "Couldn't start a session: choose an agent in Computah first."); return; }
                var topic = await TopicFor(rec);
                if (topic != null)
                {
                    await bridge.SendAsync(m.ChatId, $"Started from Telegram:\n{message}", thread: topic);
                    await Reply(m, $"Started \"{rec.Title}\" [{Code(rec)}] in its own topic: write there to talk to it.");
                    return;
                }
                var started = await Reply(m, $"Started \"{rec.Title}\" [{Code(rec)}]. Its replies will come here: reply to any of them to continue it.");
                if (started is long sm) sessionMessages[sm] = rec.Id;
                return;
            }
            var w = ensureWindow(target);
            bool ok = w != null && w.SendRemote(message);
            refresh();
            await Reply(m, ok ? (topicRec != null ? "Sent. Replies will come here." : $"Sent to \"{target.Title}\" [{Code(target)}]. Replies will come here.")
                                                : "Couldn't start that session's agent.");
            return;
        }
        // /stop [code] · /interrupt [code] <message>: in a session's topic the code isn't needed
        if (cmd is "/stop" or "/interrupt" or "/now")
        {
            var args = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1] : "";
            // in a session's topic it's always that session: the whole text is the message, no code needed
            var (target, message) = topicRec != null ? (topicRec, args.Trim()) : ParseComputah(store.Sessions, args);
            // a reply to one of a session's messages (or decisions) means that session
            if (target == null && m.ReplyTo is long rt)
                target = sessionMessages.TryGetValue(rt, out var rsid) ? store.Sessions.FirstOrDefault(r => r.Id == rsid)
                       : store.Sessions.FirstOrDefault(r => r.Decisions.Any(d => d.TelegramMessageId == rt || d.OlderTelegramMessageIds.Contains(rt)));
            if (target == null)
            {
                var working = store.Sessions.Where(r => r.Window?.IsWorking == true).ToList();
                if (working.Count == 1) target = working[0];
                else
                {
                    await Reply(m, working.Count == 0 ? "No session is working right now." :
                        "Which session? Add its code:\n" + string.Join("\n", working.Select(r => $"• {Code(r)}  {r.Title}")));
                    return;
                }
            }
            if (cmd == "/stop")
            {
                if (target.Window is not { } sw || !sw.IsWorking) { await Reply(m, topicRec != null ? "It isn't working." : $"\"{target.Title}\" [{Code(target)}] isn't working."); return; }
                sw.StopWork();
                refresh();
                await Reply(m, (topicRec != null ? "⏹ Stopped." : $"⏹ Stopped \"{target.Title}\" [{Code(target)}].") + " Its shift (if any) ended; the conversation is kept.");
                return;
            }
            if (message.Length == 0) { await Reply(m, topicRec != null ? "What should it hear? /interrupt <message>" : "What should it hear? /interrupt <code> <message> (in its topic, no code needed)."); return; }
            var iw = ensureWindow(target);
            if (iw == null) { await Reply(m, "Couldn't start that session's agent."); return; }
            bool wasWorking = iw.IsWorking;
            iw.Interrupt(message, fromTelegram: true);
            refresh();
            var label = topicRec != null ? "" : $" \"{target.Title}\" [{Code(target)}]";
            await Reply(m, wasWorking ? $"⚡ Interrupted{label}: it gets your message now." : $"Sent{(label.Length > 0 ? " to" + label : "")} (it wasn't busy).");
            return;
        }
        // /shift [code] 1h [task] · /shift off · /shift (status). In a session's topic: that session, no code.
        if (cmd == "/shift")
        {
            var args = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1].Trim() : "";
            var (target, rest) = topicRec != null ? (topicRec, args) : ParseComputah(store.Sessions, args);
            var onShift = store.Sessions.Where(r => r.Window?.OnShift == true).ToList();
            if (target == null)
            {
                bool off = System.Text.RegularExpressions.Regex.IsMatch(rest, @"^(off|end|stop|done)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (rest.Length == 0)
                {
                    await Reply(m, onShift.Count == 0 ? "No session is on a shift. Start one: /shift 1h <task> (new session) or /shift <code> 1h." :
                        "On shift:\n" + string.Join("\n", onShift.Select(r => $"• {Code(r)}  {r.Title}: {r.Window!.WorkState}")));
                    return;
                }
                if (off)
                {
                    if (onShift.Count != 1)
                    {
                        await Reply(m, onShift.Count == 0 ? "No session is on a shift." :
                            "Which one? /shift <code> off\n" + string.Join("\n", onShift.Select(r => $"• {Code(r)}  {r.Title}")));
                        return;
                    }
                    target = onShift[0];
                }
                else
                {
                    // "/shift 1h <task>": a new session on a shift; a length alone needs a session
                    if (BubbleWindow.ParseDuration(rest, out var task) == null)
                    { await Reply(m, "Give a length: /shift 1h <task> (new session), or /shift <code> 1h (existing one)."); return; }
                    if (task.Length == 0)
                    { await Reply(m, "On which session? /shift <code> 1h, or /shift 1h <task> for a new session (codes: /status)."); return; }
                    var rec = CreateSession?.Invoke();
                    if (rec == null) { await Reply(m, "Couldn't start a session: choose an agent in Computah first."); return; }
                    rec.Name = task.Length <= 40 ? task : task[..40].TrimEnd() + "…";
                    store.Save();
                    var nw = ensureWindow(rec);
                    var started = nw?.ShiftFromTelegram(rest) ?? "Couldn't start that session's agent.";
                    var topic = await TopicFor(rec);
                    if (topic != null) await bridge.SendAsync(m.ChatId, $"⏱ {started}\nTask: {task}", thread: topic);
                    refresh();
                    await Reply(m, topic != null ? $"New session \"{rec.Title}\" [{Code(rec)}] is on a shift, in its own topic." : $"New session [{Code(rec)}]: {started}");
                    return;
                }
            }
            var w = ensureWindow(target);
            var said = w?.ShiftFromTelegram(rest) ?? "Couldn't start that session's agent.";
            refresh();
            await Reply(m, (topicRec != null ? "" : $"{target.Title} [{Code(target)}]: ") + "⏱ " + said);
            return;
        }
        // /agent [code] <agent>: hand a session over to another agent (in its topic, no code)
        if (cmd == "/agent")
        {
            var args = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1].Trim() : "";
            var (target, wanted) = topicRec != null ? (topicRec, args) : ParseComputah(store.Sessions, args);
            var available = Agents.Detect().Where(a => a.BuiltIn ? a.HasKey : a.Installed).ToList();
            string Names() => string.Join(", ", available.Select(a => a.Id));
            if (target == null || wanted.Length == 0)
            {
                await Reply(m, (target == null ? "Which session? /agent <code> <agent> (in its topic: /agent <agent>). " : "Which agent? ") + "Available: " + Names());
                return;
            }
            var w0 = wanted.ToLowerInvariant();
            var to = available.FirstOrDefault(a => a.Id == w0) ?? available.FirstOrDefault(a => a.Id.Contains(w0) || a.Name.ToLowerInvariant().Contains(w0));
            if (to == null) { await Reply(m, $"No agent \"{wanted}\" is set up here. Available: " + Names()); return; }
            var chosenNow = Settings.Load(); chosenNow.Agent = to.Id; chosenNow.Save();   // choosing it here chooses it everywhere
            var bw = ensureWindow(target);
            bw?.SendRemoteFlag();
            var said = bw?.HandOver(to, continueNow: true) ?? "Couldn't open that session.";
            refresh();
            await Reply(m, "🔁 " + said);
            return;
        }
        if (cmd is "/confirm" or "/cancel")
        {
            if (toConfirm is not { } pending || DateTime.Now > pending.Until)
            {
                toConfirm = null;
                await Reply(m, "Nothing is waiting for confirmation.");
                return;
            }
            toConfirm = null;
            if (cmd == "/cancel") { await Reply(m, "Cancelled: nothing was changed."); return; }
            MetaSettings.Apply(pending.Changes);
            SettingsChanged?.Invoke();
            await Reply(m, "✓ Changed: " + string.Join("; ", pending.Changes.Select(c => c.Description)) + ".");
            return;
        }
        // /tripwires · /disarm N (Tripwires.cs)
        if (cmd is "/tripwires" or "/disarm")
        {
            var arg = m.Text.Trim().Split(' ', 2) is { Length: 2 } tp ? tp[1].Trim().TrimStart('#') : "";
            if (cmd == "/disarm")
            {
                await Reply(m, int.TryParse(arg, out var wid) && Tripwires.Disarm(wid) is { } gone ? $"✓ Tripwire #{gone.Id} disarmed ({gone.Order})." : "Which one? /disarm N (numbers: /tripwires)");
                return;
            }
            var armedNow = Tripwires.Armed;
            await Reply(m, armedNow.Count == 0 ? "No tripwires are armed. Ask a session to watch something (\"tell me when this build finishes\")."
                : "👁 Watching:\n" + string.Join("\n", armedNow.Select(w => $"#{w.Id} in \"{w.Title}\" ({w.SessionTitle}), until {w.Expires:HH:mm}: {w.Order}")) + "\n\n/disarm N stops one.");
            return;
        }
        // /notes · /note <text> · /do N · /done N: the someday notes (Notes.cs)
        if (cmd is "/notes" or "/note" or "/do" or "/done")
        {
            var arg = m.Text.Trim().Split(' ', 2) is { Length: 2 } np ? np[1].Trim() : "";
            int.TryParse(arg.TrimStart('N', 'n'), out var id);
            if (cmd == "/note" && arg.Length > 0) { var n = Notes.Add(arg, "telegram"); await Reply(m, $"📝 Saved (N{n.Id})."); return; }
            if (cmd == "/done")
            {
                await Reply(m, Notes.Remove(id) is { } gone ? $"✓ Removed N{gone.Id}: {gone.Text}" : "Which note? /done N (numbers: /notes)");
                return;
            }
            if (cmd == "/do")
            {
                if (Notes.Get(id) is not { } todo) { await Reply(m, "Which note? /do N (numbers: /notes)"); return; }
                var rec = NewSession?.Invoke(todo.Text);
                if (rec == null) { await Reply(m, "Couldn't start a session: choose an agent in Computah first."); return; }
                Notes.Remove(todo.Id);
                var topic = await TopicFor(rec);
                if (topic != null) await bridge.SendAsync(m.ChatId, $"Started from note N{todo.Id}:\n{todo.Text}", thread: topic);
                var started = await Reply(m, $"Started \"{rec.Title}\" [{Code(rec)}] from N{todo.Id} (removed from your notes)." +
                                             (topic != null ? " Write in its topic to talk to it." : " Reply to its messages to continue it."));
                if (topic == null && started is long sm) sessionMessages[sm] = rec.Id;
                return;
            }
            var list = Notes.List(50);
            await Reply(m, list.Length == 0 ? "No notes yet. Tell me (or send a voice note) about something you want to do someday, and I'll keep it here."
                                            : "📝 Your notes:\n" + list + "\n\n/do N starts one, /done N removes it.");
            return;
        }
        if (cmd is "/tellme" or "/computahmeta" or "/meta")
        {
            var question = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1].Trim() : "";
            if (question.Length == 0) question = "Give me a short overview: what is running and what waits for me?";
            var meta = await Meta.AskAsync(question, store);
            var reply = meta.Reply.Length > 0 ? meta.Reply : "(no answer)";
            if (meta.Set is { Count: > 0 } asked)
            {
                var (ok, rejected) = MetaSettings.Validate(asked, Settings.Load());
                var safe = ok.Where(c => !c.Risky).ToList();
                var risky = ok.Where(c => c.Risky).ToList();
                if (safe.Count > 0) { MetaSettings.Apply(safe); SettingsChanged?.Invoke(); reply += "\n\n✓ Changed: " + string.Join("; ", safe.Select(c => c.Description)) + "."; }
                if (risky.Count > 0)
                {
                    toConfirm = (risky, DateTime.Now.AddMinutes(3));
                    reply += "\n\n⚠ Needs your OK (gives agents more power): " + string.Join("; ", risky.Select(c => c.Description)) +
                             ". Send /confirm within 3 minutes, or /cancel.";
                }
                if (rejected.Count > 0) reply += "\n\nNot changed: " + string.Join("; ", rejected) + ".";
            }
            if (meta.Note is { } saveNote) { var sn = Notes.Add(saveNote, "tellme"); reply += $"\n\n📝 Saved as N{sn.Id}. /notes lists them, /do {sn.Id} starts it."; }
            await Reply(m, reply);
            foreach (var n in meta.Screenshots)
            {
                var jpeg = Meta.Screenshot(n);
                if (jpeg == null) await Reply(m, $"There's no monitor {n}.");
                else await bridge.SendPhotoAsync(m.ChatId, jpeg, $"Monitor {n} at {DateTime.Now:HH:mm}", m.MessageId, m.ThreadId);
            }
            return;
        }
        if (cmd is "/notifyagent" or "/notify")
        {
            var started = new List<string>();
            foreach (var rec in store.Sessions.Where(r => r.Decisions.Any(d => d.Status == "changed" && !d.Delivered)).ToList())
            {
                var w = ensureWindow(rec);
                if (w == null) { started.Add($"{rec.Title}: couldn't start its agent"); continue; }
                int n = w.ApplyPendingCorrections();
                if (n > 0) started.Add($"{rec.Title}: {n} change(s) sent");
            }
            refresh();
            await Reply(m, started.Count == 0 ? "Nothing to apply: no changed decisions are waiting." :
                                             "Started:\n" + string.Join("\n", started.Select(x => "• " + x)));
            return;
        }
        // /keepall [session]  ·  /keep [session] D1..D3 D5
        if (cmd is "/keepall" or "/keep_all" or "/keep")
        {
            var args = m.Text.Trim().Split(' ', 2) is { Length: 2 } parts ? parts[1] : "";
            var (ids, selector) = ParseKeepArgs(args);
            bool all = cmd != "/keep";
            if (!all && ids.Count == 0)
            {
                await Reply(m, "Which decisions? For example: /keep D1..D3 D5 (add the session's code if several have decisions waiting). /keepall keeps all of one session.");
                return;
            }
            var (rec, problem) = topicRec != null ? (topicRec, null) : FindSession(store.Sessions, selector, m.ReplyTo);
            if (rec == null) { await Reply(m, problem!); return; }
            var (kept, skipped) = Keep(rec, all ? null : ids);
            if (kept.Count > 0) { store.Save(); rec.Window?.ReceiveKeptAll(kept); refresh(); }
            var who = topicRec != null ? "" : $"{rec.Title} [{Code(rec)}]: ";
            var reply = kept.Count > 0 ? $"✓ {who}kept {string.Join(", ", kept.Select(d => d.Id))}." : $"{who}nothing kept.";
            if (skipped.Count > 0) reply += "\nSkipped: " + string.Join(", ", skipped) + ".";
            int left = rec.Decisions.Count(d => d.Status == "pending");
            if (left > 0) reply += $"\n{left} still waiting.";
            await Reply(m, reply);
            return;
        }
        if (cmd == "/decisions")
        {
            if (!store.Sessions.Any(r => r.Decisions.Any(d => d.Status == "pending")))
                await Reply(m, "No decisions waiting for you.");
            else PostPending(onlyUnsent: false);
            return;
        }
        if (cmd == "/status")
        {
            var lines = store.Sessions.Where(r => r.Decisions.Any(d => d.Status == "pending" || (d.Status == "changed" && !d.Delivered)))
                .Select(r => $"• {Code(r)}  {r.Title}: {r.Decisions.Count(d => d.Status == "pending")} to answer, " +
                             $"{r.Decisions.Count(d => d.Status == "changed" && !d.Delivered)} changed and waiting for /notifyAgent" +
                             (r.Window?.OnShift == true ? " (on shift)" : "")).ToList();
            await Reply(m, lines.Count == 0 ? "Nothing waiting." : string.Join("\n", lines) + "\n\n/decisions posts the ones to answer. /keep <code> D1..D3 keeps some, /keepall <code> all of one session.");
            return;
        }

        if (m.ReplyTo is not long replyTo)
        {
            // plain text in a session's topic: a message to that session
            if (topicRec != null && m.Text.Trim().Length > 0 && !m.Text.TrimStart().StartsWith("/"))
            {
                var tw = ensureWindow(topicRec);
                bool busy = tw?.IsWorking == true;
                if (tw == null || !tw.SendRemote(m.Text.Trim())) await Reply(m, "Couldn't start this session's agent.");
                else if (busy) await Reply(m, "It's working: it gets this at its next step. To break in now: /interrupt <message>.");
                refresh();
            }
            return;
        }
        // a reply to one of a session's messages continues that session
        if (sessionMessages.TryGetValue(replyTo, out var sid) && store.Sessions.FirstOrDefault(r => r.Id == sid) is { } cont)
        {
            var cw = ensureWindow(cont);
            bool sent = cw != null && cw.SendRemote(m.Text.Trim());
            refresh();
            await Reply(m, sent ? $"Sent to \"{cont.Title}\" [{Code(cont)}]." : "Couldn't start that session's agent.");
            return;
        }
        if (Answer(store.Sessions, replyTo, m.Text) is not var (recHit, dec)) return; // a reply to something else
        var answer = m.Text.Trim();
        store.Save();

        var win = recHit.Window;
        string outcome;
        if (win != null && win.OnShift)
        {
            win.ReceiveRemoteAnswer(dec);
            outcome = dec.Status == "changed" ? $"✓ {dec.Id} changed to \"{answer}\". The agent is on shift and gets it at its next step."
                                              : $"✓ {dec.Id} kept. The agent is told.";
        }
        else
        {
            win?.RefreshDecisions();
            outcome = dec.Status == "changed" ? $"✓ {dec.Id} saved as \"{answer}\". The shift is over: send /notifyAgent to have the agent apply it."
                                              : $"✓ {dec.Id} kept.";
        }
        refresh();
        await Reply(m, outcome);
    }
}
