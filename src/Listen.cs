using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;

namespace Assist;

/// The agent's ears: computah_listen transcribes an audio or video file, a media URL, or what the computer plays
/// (Windows' loopback of the speakers), on this machine with the same Whisper as voice input, but its own copy of the
/// model so a long file never holds up what the user says. Timestamped segments come back, and the transcript is
/// written as .txt, .srt and .json. A long run is a job: each call waits up to ~4 minutes (Claude Code's HTTP client
/// gives up on a longer call), then says how far it got and how to wait for the rest.
public static class ListenTool
{
    public const string Name = "computah_listen";

    public const string Description =
        "Hear audio: transcribe speech on this computer (local Whisper, nothing uploaded), with timestamps. Actions: " +
        "file (path: an audio or video file, mp3/wav/m4a/mp4/ogg/opus/webm…; or url: a direct link to one; from/to: " +
        "seconds, to transcribe a part), record (seconds, up to 600: records what the computer plays (videos, calls, " +
        "music) for that long, then transcribes it), start / stop (record the computer's sound from start until stop, " +
        "up to 30 minutes: start, play the video or let the meeting run with your other tools, then stop), wait (job: " +
        "a long transcription goes on in the background; wait gets its result), cancel (job, or the running recording). " +
        "A web page (YouTube…) isn't a media file: play it and record the computer's sound instead. Options: language " +
        "(en, fr, ar… default: the user's voice setting, auto-detect), model (fast, accurate, best; default best up " +
        "to 5 minutes of audio, accurate past that), words (names and terms likely said, so they're spelled right). " +
        "Sound tags like [music] or (laughing) are kept. The result lists segments [start–end] text, and the files " +
        "written (transcript.txt, captions.srt, transcript.json) for anything longer.";

    public static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            action = new { type = "string", @enum = new[] { "file", "record", "start", "stop", "wait", "cancel" } },
            path = new { type = "string", description = "file: the audio or video file (absolute path)" },
            url = new { type = "string", description = "file: a direct http(s) link to an audio or video file" },
            from = new { type = "number", description = "file: start at this second" },
            to = new { type = "number", description = "file: stop at this second" },
            seconds = new { type = "number", description = "record: how long to record the computer's sound (1–600)" },
            job = new { type = "string", description = "wait / cancel: the job id (l1, l2…)" },
            language = new { type = "string", description = "en, fr, ar… or auto" },
            model = new { type = "string", @enum = new[] { "fast", "accurate", "best" } },
            words = new { type = "string", description = "names and terms likely said, comma-separated" },
        },
        required = new[] { "action" },
    });

    /// One line for the chat and the logs.
    public static string Summary(string? action, string? path, string? url, string? job) => action switch
    {
        "file" => "transcribe " + (path is { Length: > 0 } ? Path.GetFileName(path) : url),
        "record" => "record the computer's sound",
        "start" => "start recording the computer's sound",
        "stop" => "stop recording and transcribe",
        "wait" or "cancel" => action + " " + job,
        _ => action ?? "",
    };

    internal const int Rate = 16000;
    internal static TimeSpan CallWait = TimeSpan.FromSeconds(240);
    internal static readonly TimeSpan MaxRecording = TimeSpan.FromMinutes(30), MaxFile = TimeSpan.FromHours(4);

    sealed class Job
    {
        public required string Id, Source;
        public required CancellationTokenSource Stop;
        public Task<(string Text, bool Failed)> Work = Task.FromResult(("", false));
        public volatile string Progress = "starting";
        public readonly DateTime Started = DateTime.Now;
    }
    static readonly ConcurrentDictionary<string, Job> jobs = new();
    static int nextJob;

    public static async Task<(string Text, bool Failed)> Run(JsonElement a, CancellationToken ct = default, string? owner = null)
    {
        string? S(string k) => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Trim() : null;
        double? D(string k) => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(k, out var v) ? v.ValueKind == JsonValueKind.Number ? v.GetDouble()
                               : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null : null;
        var opts = new Options(S("language"), S("model"), S("words"));
        try
        {
            switch (S("action"))
            {
                case "file":
                {
                    var path = S("path"); var url = S("url");
                    if (path == null && url == null) return ("file needs path (a file on this computer) or url (a direct link to a media file).", true);
                    if (path != null && !File.Exists(path)) return ($"No file at {path}.", true);
                    double? from = D("from"), to = D("to");
                    if (from < 0 || to <= (from ?? 0)) return ("from and to are seconds, from < to.", true);
                    return await Await(StartJob(path ?? url!, (job, stop) => FromFile(job, path, url, from, to, opts, stop)), ct);
                }
                case "record":
                {
                    var secs = D("seconds") ?? 30;
                    if (secs is < 1 or > 600) return ("record takes seconds from 1 to 600 (longer: start, then stop).", true);
                    if (SystemAudio.Running) return ("The computer's sound is already being recorded (start was called): use stop.", true);
                    return await Await(StartJob("the computer's sound", async (job, stop) =>
                    {
                        SystemAudio.Start(owner);
                        try
                        {
                            for (var left = secs; left > 0 && SystemAudio.Running; left -= 1)
                            {
                                job.Progress = $"recording the computer's sound, {Math.Ceiling(left)} s left";
                                await Task.Delay(TimeSpan.FromSeconds(Math.Min(1, left)), stop);
                            }
                        }
                        catch { SystemAudio.Stop(out _); throw; }
                        var why = SystemAudio.EndedBecause;
                        var samples = SystemAudio.Stop(out var heard);
                        var (t, f) = await FromSamples(job, samples, heard, "the computer's sound", opts, stop);
                        return (Ended(why) + t, f);
                    }), ct);
                }
                case "start":
                    if (SystemAudio.Running) return ("Already recording the computer's sound (since " + SystemAudio.Since?.ToString("HH:mm:ss") + "): use stop.", true);
                    SystemAudio.Start(owner);
                    return ("Recording the computer's sound (up to 30 minutes; the user sees a listening icon and can stop it). " +
                            "Play what you want to hear, then call stop to get the transcript.", false);
                case "stop":
                {
                    if (!SystemAudio.Running && SystemAudio.Since == null) return ("Nothing is being recorded: call start first (or record with seconds).", true);
                    var why = SystemAudio.EndedBecause;
                    var samples = SystemAudio.Stop(out var heard);
                    Paths.Log($"listen: stopped recording ({samples.Length / Rate} s)");
                    return await Await(StartJob("the computer's sound", async (job, stop) =>
                    {
                        var (t, f) = await FromSamples(job, samples, heard, "the computer's sound", opts, stop);
                        return (Ended(why) + t, f);
                    }), ct);
                }
                case "wait":
                    return S("job") is { } id && jobs.TryGetValue(id, out var j) ? await Await(j, ct) : ($"No job {S("job")}." + JobList(), true);
                case "cancel":
                    if (S("job") is { } cid && jobs.TryGetValue(cid, out var c)) { c.Stop.Cancel(); jobs.TryRemove(cid, out _); return ($"Job {cid} cancelled.", false); }
                    if (SystemAudio.Running || SystemAudio.Since != null) { SystemAudio.Stop(out _); return ("Stopped recording the computer's sound (nothing transcribed).", false); }
                    return ("Nothing to cancel." + JobList(), true);
                default:
                    return ("action must be file, record, start, stop, wait or cancel.", true);
            }
        }
        catch (Exception ex) { Paths.Log("listen: " + ex); return ("Listening failed: " + ex.Message, true); }
    }

    static string Ended(string? why) => why == null ? "" : $"The recording ended before your stop: {why}. ";

    static string JobList() => jobs.IsEmpty ? "" : " Jobs: " + string.Join(", ", jobs.Values.Select(j => $"{j.Id} ({j.Source}: {j.Progress})"));

    static Job StartJob(string source, Func<Job, CancellationToken, Task<(string, bool)>> work)
    {
        var job = new Job { Id = "l" + Interlocked.Increment(ref nextJob), Source = source, Stop = new CancellationTokenSource() };
        jobs[job.Id] = job;
        job.Work = Task.Run(async () =>
        {
            try { return await work(job, job.Stop.Token); }
            catch (OperationCanceledException) { return ("Cancelled.", true); }
            catch (Exception ex) { Paths.Log("listen: " + ex); return ("Listening failed: " + ex.Message, true); }
        });
        return job;
    }

    /// The job's result if it ends within a call's wait; else how far it got (it goes on: wait gets the rest).
    static async Task<(string, bool)> Await(Job job, CancellationToken ct)
    {
        try { await Task.WhenAny(job.Work, Task.Delay(CallWait, ct)); } catch (OperationCanceledException) { }
        if (job.Work.IsCompleted) { jobs.TryRemove(job.Id, out _); return await job.Work; }
        return ($"Still working on {job.Source} (job {job.Id}, {(DateTime.Now - job.Started):m\\:ss} so far): {job.Progress}. " +
                $"It goes on in the background: call {Name} with action wait and job {job.Id} for the result (or cancel).", false);
    }

    internal sealed record Options(string? Language, string? Model, string? Words);
    internal sealed record Seg(TimeSpan Start, TimeSpan End, string Text);

    // ---------- sources ----------

    static async Task<(string, bool)> FromFile(Job job, string? path, string? url, double? from, double? to, Options o, CancellationToken stop)
    {
        string? temp = null;
        try
        {
            if (path == null)
            {
                job.Progress = "downloading";
                (path, temp) = await Download(url!, job, stop);
            }
            using var src = Open(path, from, to);
            var name = url ?? Path.GetFileName(path);
            if (src.Length > MaxFile) return ($"{name} is {Clock(src.Length)} long: transcribe it in parts of up to 4 hours (from/to).", true);
            return await Transcribe(job, src.Samples, src.Length, from ?? 0, name, path, o, stop);
        }
        finally { if (temp != null) try { Directory.Delete(temp, true); } catch { } }
    }

    static Task<(string, bool)> FromSamples(Job job, float[] samples, bool heard, string name, Options o, CancellationToken stop)
    {
        if (!heard || samples.Length < Rate / 2)
            return Task.FromResult(("Nothing was heard: the computer played no sound while recording (is it muted, or the sound going to another device?).", false));
        var len = TimeSpan.FromSeconds(samples.Length / (double)Rate);
        return Transcribe(job, new ArraySource(samples), len, 0, name, null, o, stop);
    }

    static async Task<(string path, string dir)> Download(string url, Job job, CancellationToken stop)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new InvalidOperationException("url must be an http(s) link.");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Computah");
        using var resp = await http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, stop);
        resp.EnsureSuccessStatusCode();
        var type = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (type.Contains("html") || type.StartsWith("text/"))
            throw new InvalidOperationException("that link is a web page, not an audio or video file. Play it and record the computer's sound (record, or start/stop), or find the media file's own link.");
        var total = resp.Content.Headers.ContentLength;
        if (total > 2_000_000_000) throw new InvalidOperationException("the file is over 2 GB.");
        var ext = Path.GetExtension(u.AbsolutePath) is { Length: > 1 and < 7 } e ? e : type switch
        {
            "audio/mpeg" => ".mp3", "audio/ogg" or "audio/opus" => ".ogg", "audio/wav" or "audio/x-wav" => ".wav", "video/webm" or "audio/webm" => ".webm",
            "audio/mp4" or "audio/x-m4a" => ".m4a", _ => ".mp4",
        };
        var dir = Path.Combine(Path.GetTempPath(), "computah-listen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "media" + ext);
        await using (var s = await resp.Content.ReadAsStreamAsync(stop))
        await using (var d = File.Create(file))
        {
            var buf = new byte[1 << 16]; long done = 0; int n;
            while ((n = await s.ReadAsync(buf, stop)) > 0)
            {
                await d.WriteAsync(buf.AsMemory(0, n), stop);
                done += n;
                if (done > 2_000_000_000) throw new InvalidOperationException("the file is over 2 GB.");
                job.Progress = total > 0 ? $"downloading, {done * 100 / total}%" : $"downloading, {done / 1_000_000} MB";
            }
        }
        return (file, dir);
    }

    internal sealed class Source(ISampleProvider samples, TimeSpan length, IDisposable? owner) : IDisposable
    {
        public ISampleProvider Samples { get; } = samples;
        public TimeSpan Length { get; } = length;
        public void Dispose() => owner?.Dispose();
    }

    /// A file as 16 kHz mono samples. Ogg/Opus through Concentus (Windows can't read it); everything else through
    /// Media Foundation (mp3, wav, m4a/aac, mp4, wma, webm on recent Windows).
    internal static Source Open(string path, double? from, double? to)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".ogg" or ".opus" or ".oga")
        {
            var all = TelegramVoice.Decode(File.ReadAllBytes(path));
            int a = (int)Math.Min(all.Length, (from ?? 0) * Rate), b = (int)Math.Min(all.Length, (to ?? double.MaxValue / Rate) * Rate);
            var part = all[a..Math.Max(a, b)];
            return new Source(new ArraySource(part), TimeSpan.FromSeconds(part.Length / (double)Rate), null);
        }
        MediaFoundationReader reader;
        try { reader = new MediaFoundationReader(path); }
        catch (Exception ex) { throw new InvalidOperationException($"Windows can't read {Path.GetFileName(path)} as audio ({ex.Message}).", ex); }
        var total = reader.TotalTime;
        var start = TimeSpan.FromSeconds(Math.Min(from ?? 0, total.TotalSeconds));
        if (start > TimeSpan.Zero) reader.CurrentTime = start;
        var end = to is { } t ? TimeSpan.FromSeconds(Math.Min(t, total.TotalSeconds)) : total;
        ISampleProvider p = new MonoMix(reader.ToSampleProvider());
        if (p.WaveFormat.SampleRate != Rate) p = new WdlResamplingSampleProvider(p, Rate);
        var length = end - start;
        if (to != null) p = new OffsetSampleProvider(p) { Take = length };
        return new Source(p, length, reader);
    }

    // ---------- transcription ----------

    static WhisperFactory? factory;
    static string? factoryPath;
    static readonly SemaphoreSlim gate = new(1, 1);

    internal static Voice.Model ModelFor(string? choice, TimeSpan length) => choice switch
    {
        "fast" => Voice.Models.First(m => m.Id == "base"),
        "accurate" => Voice.Models.First(m => m.Id == "small"),
        "best" => Voice.Models.First(m => m.Id == "turbo"),
        _ => Voice.Models.First(m => m.Id == (length <= TimeSpan.FromMinutes(5) ? "turbo" : "small")),
    };

    static async Task<(string, bool)> Transcribe(Job job, ISampleProvider samples, TimeSpan length, double offset, string name, string? path, Options o, CancellationToken stop)
    {
        var started = DateTime.Now;
        var model = ModelFor(o.Model, length);
        if (!Voice.IsReady(model))
        {
            job.Progress = $"downloading the speech model ({model.Label}) the first time";
            await Voice.EnsureModelAsync(model, new Progress<double>(p => job.Progress = $"downloading the speech model ({model.Label}), {p:P0}"), stop);
        }
        var language = o.Language ?? Settings.Load().VoiceLanguage;
        if (string.IsNullOrWhiteSpace(language)) language = "auto";
        job.Progress = "waiting for another transcription to finish";
        await gate.WaitAsync(stop);
        var segs = new List<Seg>();
        var langs = new Dictionary<string, int>();
        try
        {
            factory = Voice.Load(factory, ref factoryPath, model);
            var at = TimeSpan.FromSeconds(offset);
            foreach (var chunk in Chunks(samples, Rate * 600, Rate * 10))
            {
                stop.ThrowIfCancellationRequested();
                job.Progress = $"transcribing with {model.Label.Split(':')[0]}, {Clock(at - TimeSpan.FromSeconds(offset))} of {Clock(length)} done";
                if (Peak(chunk) >= 0.005f)
                {
                    // the words to spell right, then the end of what was said so far (whisper reads the prompt's end)
                    var context = string.Join(" ", segs.TakeLast(6).Select(s => s.Text));
                    var prompt = ((o.Words ?? "") + " " + (context.Length > 300 ? context[^300..] : context)).Trim();
                    var b = factory.CreateBuilder()
                                   .WithLanguage(language)
                                   .WithThreads(Math.Clamp(Environment.ProcessorCount - 2, 2, 12))
                                   .WithNoSpeechThreshold(0.6f);
                    if (prompt.Length > 0) b = b.WithPrompt(prompt);
                    await using var p = b.Build();
                    await foreach (var s in p.ProcessAsync(chunk, stop))
                    {
                        var text = Tidy(s.Text);
                        if (s.NoSpeechProbability >= 0.6f || text.Length == 0) continue;
                        if (segs.Count > 0 && segs[^1].Text == text && (s.Start + at - segs[^1].End).TotalSeconds < 2) continue; // whisper repeating itself
                        segs.Add(new Seg(at + s.Start, at + s.End, text));
                        if (!string.IsNullOrEmpty(s.Language)) langs[s.Language] = langs.GetValueOrDefault(s.Language) + 1;
                        job.Progress = $"transcribing with {model.Label.Split(':')[0]}, {Clock(at + s.End - TimeSpan.FromSeconds(offset))} of {Clock(length)} done";
                    }
                }
                at += TimeSpan.FromSeconds(chunk.Length / (double)Rate);
            }
        }
        finally { gate.Release(); }
        var heardLang = langs.Count > 0 ? langs.MaxBy(kv => kv.Value).Key : language;
        var took = DateTime.Now - started;
        Paths.Log($"listen: {name}, {Clock(length)} with {model.Id} in {Clock(took)}, {segs.Count} segments");
        var dir = Write(name, segs, model, heardLang, length);
        return (Report(name, segs, model, heardLang, length, took, dir), false);
    }

    /// The audio in pieces of about `size` samples, each cut at the quietest tenth of a second within `window` past
    /// it, so a word is rarely split in two.
    internal static IEnumerable<float[]> Chunks(ISampleProvider src, int size, int window)
    {
        var carry = new List<float>(size + window);
        var buf = new float[Rate];
        var end = false;
        while (true)
        {
            while (!end && carry.Count < size + window)
            {
                var n = src.Read(buf.AsSpan());
                if (n <= 0) end = true;
                else for (var i = 0; i < n; i++) carry.Add(buf[i]);
            }
            if (carry.Count == 0) yield break;
            var cut = carry.Count <= size ? carry.Count : QuietCut(carry, size, Math.Min(window, carry.Count - size));
            yield return carry.GetRange(0, cut).ToArray();
            carry.RemoveRange(0, cut);
            if (end && carry.Count == 0) yield break;
        }
    }

    internal static int QuietCut(List<float> s, int from, int window)
    {
        const int frame = Rate / 10;
        int best = from + window; double least = double.MaxValue;
        for (var f = from; f + frame <= from + window; f += frame / 2)
        {
            double e = 0;
            for (var i = f; i < f + frame; i++) e += s[i] * s[i];
            if (e < least) { least = e; best = f + frame / 2; }
        }
        return Math.Min(best, s.Count);
    }

    static float Peak(float[] s) { float p = 0; foreach (var v in s) p = Math.Max(p, Math.Abs(v)); return p; }

    internal static string Tidy(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[BLANK_AUDIO\]", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
    }

    internal static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{(int)t.TotalMinutes}:{t:ss}";
    static string Stamp(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss\\.f}" : $"{(int)t.TotalMinutes:00}:{t:ss\\.f}";
    internal static string Srt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t:mm\\:ss\\,fff}";

    internal static string SrtOf(IReadOnlyList<Seg> segs)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < segs.Count; i++)
            sb.Append(i + 1).Append('\n').Append(Srt(segs[i].Start)).Append(" --> ").Append(Srt(segs[i].End)).Append('\n').Append(segs[i].Text).Append("\n\n");
        return sb.ToString();
    }

    static string Write(string name, List<Seg> segs, Voice.Model model, string language, TimeSpan length)
    {
        var safe = new string(Path.GetFileNameWithoutExtension(name.Split('?')[0]).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').Take(40).ToArray()).Trim('-');
        var dir = Path.Combine(Db.DataDir, "listen", DateTime.Now.ToString("yyyy-MM-dd_HHmmss") + (safe.Length > 0 ? "_" + safe : ""));
        Directory.CreateDirectory(dir);
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(dir, "transcript.txt"), string.Join("\n", segs.Select(s => $"[{Stamp(s.Start)}–{Stamp(s.End)}] {s.Text}")) + "\n", utf8);
        File.WriteAllText(Path.Combine(dir, "captions.srt"), SrtOf(segs), utf8);
        var json = new JsonObject
        {
            ["source"] = name, ["model"] = model.File, ["language"] = language, ["seconds"] = Math.Round(length.TotalSeconds, 1),
            ["segments"] = new JsonArray(segs.Select(s => (JsonNode)new JsonObject { ["start"] = Math.Round(s.Start.TotalSeconds, 2), ["end"] = Math.Round(s.End.TotalSeconds, 2), ["text"] = s.Text }).ToArray()),
        };
        File.WriteAllText(Path.Combine(dir, "transcript.json"), json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), utf8);
        return dir;
    }

    const int MaxReply = 30_000;

    static string Report(string name, List<Seg> segs, Voice.Model model, string language, TimeSpan length, TimeSpan took, string dir)
    {
        var sb = new StringBuilder($"Transcribed {name} ({Clock(length)}, language {language}, model {model.Label.Split(':')[0]}, took {Clock(took)}). " +
                                   $"Files: {dir} (transcript.txt, captions.srt, transcript.json).\n");
        if (segs.Count == 0) return sb.Append("No speech was heard.").ToString();
        foreach (var s in segs)
        {
            var line = $"[{Stamp(s.Start)}–{Stamp(s.End)}] {s.Text}\n";
            if (sb.Length + line.Length > MaxReply) { sb.Append($"… (cut here: the rest is in {Path.Combine(dir, "transcript.txt")})\n"); break; }
            sb.Append(line);
        }
        return sb.ToString();
    }

    /// Stereo (or more) mixed down to one channel.
    internal sealed class MonoMix(ISampleProvider src) : ISampleProvider
    {
        readonly int channels = src.WaveFormat.Channels;
        float[] wide = Array.Empty<float>();
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(src.WaveFormat.SampleRate, 1);
        public int Read(Span<float> buffer)
        {
            if (channels == 1) return src.Read(buffer);
            var need = buffer.Length * channels;
            if (wide.Length < need) wide = new float[need];
            var n = src.Read(wide.AsSpan(0, need)) / channels;
            for (var i = 0; i < n; i++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++) sum += wide[i * channels + c];
                buffer[i] = sum / channels;
            }
            return n;
        }
    }

    internal sealed class ArraySource(float[] all) : ISampleProvider
    {
        int at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);
        public int Read(Span<float> buffer)
        {
            var n = Math.Min(buffer.Length, all.Length - at);
            all.AsSpan(at, n).CopyTo(buffer);
            at += n;
            return n;
        }
    }
}

/// What the computer plays (the default speakers' loopback), kept as 16 kHz mono in memory, up to 30 minutes.
/// Never silent about it: while it records, Changed lets the app show the floating "listening" icon (ListeningBadge),
/// from which the person stops it or opens the session that started it. Stopped by the person (or at 30 minutes),
/// what was recorded is held for the agent's stop, which is told why it ended.
static class SystemAudio
{
    static readonly object gate = new();
    static WasapiLoopbackCapture? capture;
    static BufferedWaveProvider? buffer;
    static ISampleProvider? pipe;
    static List<float> samples = new();
    static bool heard;
    /// When recording started (still set after a stop by the person, until the agent collects the recording).
    public static DateTime? Since { get; private set; }
    public static bool Running { get { lock (gate) return capture != null; } }
    /// The session that started it: a session record id, or a Claude Code process's MCP key.
    public static string? Owner { get; private set; }
    /// Why it ended before the agent's stop ("the user stopped it at 14:02"); null while running or stopped by the agent.
    public static string? EndedBecause { get; private set; }
    /// Started or ended (on the recording's thread or the caller's: listeners dispatch to their own).
    public static event Action? Changed;

    public static void Start(string? owner = null)
    {
        lock (gate)
        {
            if (capture != null) return;
            samples = new();
            heard = false;
            EndedBecause = null;
            var c = new WasapiLoopbackCapture();
            buffer = new BufferedWaveProvider(c.WaveFormat, TimeSpan.FromSeconds(10)) { ReadFully = false, DiscardOnBufferOverflow = true };
            ISampleProvider p = new ListenTool.MonoMix(buffer.ToSampleProvider());
            pipe = p.WaveFormat.SampleRate == ListenTool.Rate ? p : new WdlResamplingSampleProvider(p, ListenTool.Rate);
            var max = (int)(ListenTool.MaxRecording.TotalSeconds * ListenTool.Rate);
            var tmp = new float[ListenTool.Rate];
            c.DataAvailable += (_, e) =>
            {
                lock (gate)
                {
                    if (capture != c || buffer == null || pipe == null) return;
                    buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    int n;
                    while ((n = pipe.Read(tmp.AsSpan())) > 0)
                        for (var i = 0; i < n && samples.Count < max; i++)
                        {
                            samples.Add(tmp[i]);
                            if (!heard && Math.Abs(tmp[i]) > 0.003f) heard = true;
                        }
                    if (samples.Count >= max) _ = Task.Run(() => Hold("it reached the 30-minute limit"));
                }
            };
            c.StartRecording();
            capture = c;
            Owner = owner;
            Since = DateTime.Now;
        }
        Paths.Log("listen: recording the computer's sound" + (owner != null ? " for " + owner : ""));
        Changed?.Invoke();
    }

    /// Ends the recording but keeps it for the agent's stop (the person's Stop on the icon, or the 30-minute limit).
    public static void Hold(string because)
    {
        WasapiLoopbackCapture? c;
        lock (gate) { c = capture; capture = null; if (c != null) EndedBecause = because; }
        if (c == null) return;
        try { c.StopRecording(); } catch { }
        c.Dispose();
        Paths.Log("listen: stopped, " + because);
        Changed?.Invoke();
    }

    /// Stops (if it's running) and gives what was recorded since Start; heard: anything louder than silence.
    public static float[] Stop(out bool anything)
    {
        WasapiLoopbackCapture? c;
        lock (gate) { c = capture; capture = null; }
        if (c != null) { try { c.StopRecording(); } catch { } c.Dispose(); }
        float[] all;
        lock (gate)
        {
            anything = heard;
            all = samples.ToArray();
            samples = new();
            buffer = null; pipe = null;
            Since = null;
            Owner = null;
        }
        if (c != null) Changed?.Invoke();
        return all;
    }
}
