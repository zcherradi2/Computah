using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Assist;
using NAudio.Wave;
using Xunit;

namespace Computah.Tests;

/// computah_listen: the agent's ears (files, media links, the computer's sound → timestamped transcript).
public class ListenToolTests
{
    static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void Pieces_are_cut_at_the_quietest_moment_after_the_size()
    {
        // 3 s of tone, 0.2 s of silence at 3.5 s, tone again: a 3 s piece with a 1 s window cuts in the silence
        var s = new float[ListenTool.Rate * 6];
        for (int i = 0; i < s.Length; i++) s[i] = (float)(0.5 * System.Math.Sin(i * 0.05));
        for (int i = (int)(3.5 * ListenTool.Rate); i < 3.7 * ListenTool.Rate; i++) s[i] = 0;
        var pieces = ListenTool.Chunks(new ListenTool.ArraySource(s), ListenTool.Rate * 3, ListenTool.Rate).ToList();
        Assert.Equal(s.Length, pieces.Sum(p => p.Length));
        Assert.InRange(pieces[0].Length / (double)ListenTool.Rate, 3.5, 3.7);
        // short audio: one piece, all of it
        Assert.Single(ListenTool.Chunks(new ListenTool.ArraySource(new float[1000]), ListenTool.Rate * 3, ListenTool.Rate));
    }

    [Fact]
    public void Captions_and_model_choice()
    {
        var srt = ListenTool.SrtOf(new[] { new ListenTool.Seg(System.TimeSpan.FromSeconds(1.2), System.TimeSpan.FromSeconds(63.45), "Hello") });
        Assert.Equal("1\n00:00:01,200 --> 00:01:03,450\nHello\n\n", srt);
        Assert.Equal("turbo", ListenTool.ModelFor(null, System.TimeSpan.FromMinutes(4)).Id);
        Assert.Equal("small", ListenTool.ModelFor(null, System.TimeSpan.FromMinutes(6)).Id);
        Assert.Equal("base", ListenTool.ModelFor("fast", System.TimeSpan.FromMinutes(1)).Id);
        Assert.Equal("[music] Hi there", ListenTool.Tidy(" [BLANK_AUDIO] [music]  Hi\nthere "));
    }

    [Fact]
    public async Task Wrong_input_is_said_plainly()
    {
        Assert.True((await ListenTool.Run(Args(new { action = "file" }))).Failed);
        Assert.Contains("No file", (await ListenTool.Run(Args(new { action = "file", path = @"C:\nope\missing.mp3" }))).Text);
        Assert.True((await ListenTool.Run(Args(new { action = "record", seconds = 9000 }))).Failed);
        Assert.True((await ListenTool.Run(Args(new { action = "stop" }))).Failed);
        Assert.True((await ListenTool.Run(Args(new { action = "wait", job = "l999" }))).Failed);
        Assert.True((await ListenTool.Run(Args(new { action = "dance" }))).Failed);
    }

    [Fact]
    public async Task Claude_Code_gets_the_tool_and_may_use_it()
    {
        var list = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        Assert.Contains(list!["result"]!["tools"]!.AsArray(), t => (string?)t!["name"] == ListenTool.Name);
        var call = await McpServer.Answer(JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"computah_listen","arguments":{"action":"wait","job":"l404"}}}"""));
        Assert.True((bool)call!["result"]!["isError"]!);
        Assert.Contains("transcribe a.mp3", ListenTool.Summary("file", @"C:\x\a.mp3", null, null));
    }

    /// Kokoro reads two sentences, written as a 24 kHz WAV (so the resampling runs); the tool transcribes the file
    /// with timestamps and writes the transcript files. Where both models are on this machine.
    [Fact]
    public async Task A_spoken_file_comes_back_as_timestamped_text_and_files()
    {
        if (!TestModels.Kokoro() || !TestModels.Whisper()) return;
        var a = await Task.Run(() => Speaker.Synthesize("Sure, I opened your downloads folder.", "af_heart"));
        var b = await Task.Run(() => Speaker.Synthesize("The invoice from March is missing.", "af_heart"));
        var dir = Path.Combine(Path.GetTempPath(), "listen-test-" + System.Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var wav = Path.Combine(dir, "two sentences.wav");
        using (var w = new WaveFileWriter(wav, WaveFormat.CreateIeeeFloatWaveFormat(Speaker.Rate, 2)))
        {
            var gap = new float[Speaker.Rate * 2];  // 2 s of silence between them
            foreach (var v in a.Concat(gap).Concat(b)) { w.WriteSample(v); w.WriteSample(v); } // stereo: the mixdown runs too
        }
        var (text, failed) = await ListenTool.Run(Args(new { action = "file", path = wav, model = "fast", language = "en" }));
        Assert.False(failed, text);
        Assert.Contains("download", text, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invoice", text, System.StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"\[00:0\d\.\d–00:0\d\.\d\]", text);
        var outDir = System.Text.RegularExpressions.Regex.Match(text, @"Files: (.+?) \(transcript").Groups[1].Value;
        Assert.True(File.Exists(Path.Combine(outDir, "captions.srt")));
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(outDir, "transcript.json")))!;
        Assert.True(json["segments"]!.AsArray().Count >= 1);
        // a part of it: from 3 s on, only the second sentence
        var (part, _) = await ListenTool.Run(Args(new { action = "file", path = wav, model = "fast", language = "en", from = a.Length / (double)Speaker.Rate + 1 }));
        Assert.Contains("invoice", part, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("download", part, System.StringComparison.OrdinalIgnoreCase);
        try { Directory.Delete(dir, true); } catch { }
    }

    /// Recording the computer's sound starts and stops without error; with nothing playing it says nothing was heard.
    [Fact]
    public async Task Recording_the_computers_sound_starts_and_stops()
    {
        var (text, failed) = await ListenTool.Run(Args(new { action = "start" }));
        if (failed && text.Contains("failed")) return;   // no audio output device (a server, a VM)
        Assert.True(SystemAudio.Running);
        Assert.True((await ListenTool.Run(Args(new { action = "start" }))).Failed);
        await Task.Delay(600);
        var (cancel, _) = await ListenTool.Run(Args(new { action = "cancel" }));
        Assert.Contains("Stopped recording", cancel);
        Assert.False(SystemAudio.Running);
    }

    /// The recording belongs to the session that started it (the floating icon opens that one), and the person can end
    /// it from the icon: the recording is kept, and the agent's stop is told the user ended it.
    [Fact]
    public async Task The_person_stops_the_listening_and_the_agent_is_told()
    {
        int changes = 0;
        void Count() => Interlocked.Increment(ref changes);
        SystemAudio.Changed += Count;
        try
        {
            var (text, failed) = await ListenTool.Run(Args(new { action = "start" }), default, "rec-42");
            if (failed && text.Contains("failed")) return;   // no audio output device
            Assert.Equal("rec-42", SystemAudio.Owner);
            Assert.Contains("listening icon", text);
            await Task.Delay(400);
            SystemAudio.Hold("the user stopped it at 10:00");
            Assert.False(SystemAudio.Running);
            Assert.NotNull(SystemAudio.Since);   // kept for the agent's stop
            var (after, _) = await ListenTool.Run(Args(new { action = "stop" }), default, "rec-42");
            Assert.StartsWith("The recording ended before your stop: the user stopped it at 10:00.", after);
            Assert.Null(SystemAudio.Since);
            Assert.Null(SystemAudio.Owner);
            Assert.Equal(2, changes);   // shown, then hidden (the agent's stop after it changes nothing on screen)
        }
        finally { SystemAudio.Changed -= Count; SystemAudio.Stop(out _); }
    }
}
