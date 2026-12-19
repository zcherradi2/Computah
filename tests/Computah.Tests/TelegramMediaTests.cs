using System.IO;
using System.Text.Json;
using Assist;
using Concentus;
using Concentus.Oggfile;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")] // read/write the shared settings.json: not in parallel
public class TelegramMediaTests
{
    [Fact]
    public void Voice_notes_decode_to_16kHz()
    {
        // 1 s of a 440 Hz tone, encoded as Telegram does (OGG/Opus 48 kHz mono)
        var enc = OpusCodecFactory.CreateEncoder(48000, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP);
        var ms = new MemoryStream();
        var ogg = new OpusOggWriteStream(enc, ms);
        var pcm = new short[48000];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000.0) * 12000);
        ogg.WriteSamples(pcm, 0, pcm.Length);
        ogg.Finish();

        var samples = TelegramVoice.Decode(ms.ToArray());
        Assert.InRange(samples.Length, 15000, 17000);        // about one second at 16 kHz
        Assert.True(samples.Max(Math.Abs) > 0.2f);            // the tone survived
    }

    [Fact]
    public void Parses_a_voice_message()
    {
        using var doc = JsonDocument.Parse("""
            {"update_id": 9, "message": {"message_id": 12, "chat": {"id": -5, "title": "ops"}, "from": {"id": 42, "is_bot": false, "first_name": "Z"},
              "voice": {"file_id": "AwACAgQ", "duration": 3, "mime_type": "audio/ogg"}, "reply_to_message": {"message_id": 10}}}
            """);
        var m = TelegramBridge.Parse(doc.RootElement)!;
        Assert.Equal("AwACAgQ", m.VoiceFileId);
        Assert.Equal(10, m.ReplyTo);
        Assert.Equal("", m.Text);
    }

    [Fact]
    public void Agents_may_send_only_files_their_session_can_read()
    {
        var dir = Path.Combine(Path.GetTempPath(), "computah-send-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        var inside = Path.Combine(dir, "report.txt");
        File.WriteAllText(inside, "hi");
        var outside = Path.Combine(Path.GetTempPath(), "computah-outside-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(outside, "secret");
        try
        {
            var rec = new SessionRecord();
            rec.AddWorkspace(dir);
            if (!Settings.Load().UltraTrust) Assert.Null(TelegramControl.SendablePath(rec, outside));
            Assert.Equal(inside, TelegramControl.SendablePath(rec, inside), ignoreCase: true);
            Assert.Null(TelegramControl.SendablePath(rec, Path.Combine(dir, "missing.txt")));
            Assert.Null(TelegramControl.SendablePath(rec, Paths.SettingsFile)); // never Computah's own settings
        }
        finally { Directory.Delete(dir, true); File.Delete(outside); }
    }

    [Fact]
    public void The_send_to_phone_tag_is_recognised()
    {
        var tags = new List<HintTag>();
        var shown = new HintFilter().Feed("Here it is <send-to-phone screenshot=\"current\"/> done", tags);
        Assert.Single(tags);
        Assert.Equal("send-to-phone", tags[0].Name);
        Assert.Equal("current", tags[0].Get("screenshot"));
        Assert.DoesNotContain("send-to-phone", shown);
    }
}
