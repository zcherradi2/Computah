using System.Diagnostics;
using System.IO;
using System.Text;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Per-session model and effort, compacting, background commands and hooks.
public class EffortAndCompactTests
{
    static AgentInfo A(string id) => Agents.All().Single(a => a.Id == id);

    [Theory]
    [InlineData("", null)]
    [InlineData("off", "low")]
    [InlineData("on", "medium")]
    [InlineData("high", "high")]
    [InlineData("XHIGH", "xhigh")]
    [InlineData("max", "max")]
    [InlineData("turbo", null)]
    public void Effort_levels_map_for_the_command_line(string setting, string? expected)
    {
        var s = new Settings();
        s.Thinking["codex"] = setting;
        Assert.Equal(expected, EffortLevels.For(s, "codex"));
    }

    [Fact]
    public void Codex_and_Claude_Code_get_the_effort_flag_only_when_one_is_set()
    {
        var s = new Settings();
        var codex = A("codex").Args(s, null, new List<string>());
        Assert.DoesNotContain(codex, a => a.StartsWith("model_reasoning_effort"));
        s.Thinking["codex"] = "high";
        codex = A("codex").Args(s, null, new List<string>());
        Assert.Equal("model_reasoning_effort=high", codex[codex.IndexOf("-c") + 1]);

        var claude = A("claude").Args(s, null, new List<string>());
        Assert.DoesNotContain("--effort", claude);
        s.Thinking["claude"] = "max";
        claude = A("claude").Args(s, null, new List<string>());
        Assert.Equal("max", claude[claude.IndexOf("--effort") + 1]);
    }

    [Fact]
    public void Settings_copy_is_independent()
    {
        var s = new Settings();
        s.Models["codex"] = "a";
        var c = s.Copy();
        c.Models["codex"] = "b";
        c.Thinking["codex"] = "high";
        Assert.Equal("a", s.ModelFor("codex"));
        Assert.Equal("", s.ThinkingFor("codex"));
        Assert.Equal("b", c.ModelFor("codex"));
    }

    [Fact]
    public void Compact_note_keeps_the_text_and_cuts_long_turns()
    {
        var history = new List<Turn>();
        for (int i = 0; i < 50; i++) history.Add(new Turn(i % 2 == 0, i == 49 ? new string('x', 3000) : "turn " + i, null));
        history.Add(new Turn(true, "   ", null));
        var note = BubbleWindow.CompactNote(history);
        Assert.StartsWith("[Computah] This conversation was compacted", note);
        Assert.Contains("earlier turns left out", note);
        Assert.DoesNotContain("turn 9\n", note);      // only the last 40 with text
        Assert.Contains("USER: turn 48", note);
        Assert.Contains("YOU: " + new string('x', 1500) + " […]", note);
    }
}

[Collection("session store")]
public class SessionModelStoreTests
{
    [Fact]
    public void Own_model_and_effort_survive_a_reload_and_can_be_cleared()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "hi", null));
        rec.Model = "gpt-5.6-terra";
        rec.Effort = "xhigh";
        store.Save();
        var again = SessionStore.Load();
        var r = again.Sessions.Single(s => s.Id == rec.Id);
        Assert.Equal("gpt-5.6-terra", r.Model);
        Assert.Equal("xhigh", r.Effort);
        r.Model = null; r.Effort = "";
        again.Save();
        var r3 = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        Assert.Null(r3.Model);
        Assert.Null(r3.Effort);
        var s2 = SessionStore.Load();
        s2.Remove(s2.Sessions.Single(s => s.Id == rec.Id));
        s2.Save();
    }
}

public class BackgroundCommandsTests
{
    static ProcessStartInfo Ps(string command)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) psi.ArgumentList.Add(a);
        return psi;
    }

    [Fact]
    public async Task Output_is_read_once_and_finishing_is_reported_once()
    {
        using var job = new ShellJob();
        var bg = job.Background;
        var id = bg.Start(Ps("Write-Output 'hello'; [Console]::Error.WriteLine('oops'); exit 3"), job, "test");
        Assert.Equal("b1", id);
        for (int i = 0; i < 100 && bg.Running > 0; i++) await Task.Delay(100);
        await Task.Delay(200);
        var note = bg.FinishedNotes();
        Assert.NotNull(note);
        Assert.Contains("b1 (finished, exit code 3)", note);
        Assert.Null(bg.FinishedNotes());              // only once
        var (out1, failed) = bg.Output("B1");
        Assert.False(failed);
        Assert.Contains("hello", out1);
        Assert.Contains("[stderr] oops", out1);
        Assert.Contains("(no new output)", bg.Output("b1").Item1);   // read already
        Assert.True(bg.Output("b9").Item2);
        Assert.Contains("b1: finished, exit code 3: test", bg.List());
    }

    [Fact]
    public async Task Stop_ends_a_running_command()
    {
        using var job = new ShellJob();
        var bg = job.Background;
        var id = bg.Start(Ps("Write-Output 'up'; Start-Sleep -Seconds 60"), job, "server");
        await Task.Delay(1500);
        Assert.Equal(1, bg.Running);
        Assert.Contains("running for", bg.List());
        var (msg, failed) = bg.Stop(id);
        Assert.False(failed);
        Assert.Equal("Stopped b1.", msg);
        for (int i = 0; i < 50 && bg.Running > 0; i++) await Task.Delay(100);
        Assert.Equal(0, bg.Running);
        Assert.Null(bg.FinishedNotes());              // the agent stopped it itself: nothing to report
        Assert.Contains("stopped", bg.Output(id).Item1);
    }
}

[Collection("settings file")]
public class HooksTests
{
    static async Task<T> WithHooks<T>(List<HookSpec> hooks, Func<Task<T>> test)
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            var s = Settings.Load();
            s.Hooks = hooks;
            s.Save();
            return await test();
        }
        finally { if (before == null) File.Delete(f); else File.WriteAllText(f, before); }
    }

    [Fact]
    public async Task Exit_2_blocks_with_its_stderr_and_variables_reach_the_hook()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "before_command", Match = "rm ", Command = "[Console]::Error.WriteLine('no deleting: ' + $env:COMPUTAH_COMMAND); exit 2" },
            new HookSpec { Event = "before_command", Command = "exit 0" },
        }, async () =>
        {
            Assert.True(Hooks.Any(Hooks.BeforeCommand));
            Assert.False(Hooks.Any(Hooks.AfterEdit));
            var r = await Hooks.RunAsync(Hooks.BeforeCommand, new() { ["command"] = "rm x.txt" }, "rm x.txt");
            Assert.Single(r);                          // stops at the first that blocks
            Assert.Equal("no deleting: rm x.txt", Hooks.Blocked(r));
            var ok = await Hooks.RunAsync(Hooks.BeforeCommand, new() { ["command"] = "ls" }, "ls");
            Assert.Single(ok);                         // the rm-only hook didn't match
            Assert.Null(Hooks.Blocked(ok));
            return 0;
        });
    }

    [Fact]
    public async Task Printed_output_becomes_context_and_stdin_has_the_event()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "user_message", Command = "$j = [Console]::In.ReadToEnd() | ConvertFrom-Json; Write-Output ('branch main; ' + $j.event + '; ' + $j.text)" },
            new HookSpec { Event = "user_message", Command = "exit 1" },
        }, async () =>
        {
            var r = await Hooks.RunAsync(Hooks.UserMessage, new() { ["text"] = "fix it" });
            Assert.Equal(2, r.Count);
            Assert.Null(Hooks.Blocked(r));             // exit 1 doesn't block
            Assert.Equal("[Computah] The user's user_message hook added:\nbranch main; user_message; fix it", Hooks.Context(Hooks.UserMessage, r));
            return 0;
        });
    }

    [Fact]
    public async Task A_slow_hook_times_out_and_a_bad_pattern_never_matches()
    {
        await WithHooks(new()
        {
            new HookSpec { Event = "turn_end", Command = "Start-Sleep -Seconds 20", TimeoutSeconds = 1 },
            new HookSpec { Event = "after_edit", Match = "([", Command = "exit 2" },
        }, async () =>
        {
            var sw = Stopwatch.StartNew();
            var r = await Hooks.RunAsync(Hooks.TurnEnd, new());
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal(-1, r.Single().ExitCode);
            Assert.Contains("timed out", r[0].Stderr);
            Assert.Empty(await Hooks.RunAsync(Hooks.AfterEdit, new(), "a.cs"));
            return 0;
        });
    }

    [Fact]
    public void Auto_compact_is_on_by_default_and_can_be_switched_off()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            File.WriteAllText(f, "{ \"agent\": \"codex\" }");
            Assert.Equal(120_000, Settings.Load().AutoCompactTokens);   // older settings files get the default
            var s = Settings.Load();
            s.AutoCompactTokens = 0;
            s.Save();
            Assert.Equal(0, Settings.Load().AutoCompactTokens);
        }
        finally { if (before == null) File.Delete(f); else File.WriteAllText(f, before); }
    }

    [Fact]
    public void Imagination_cap_defaults_to_20_and_is_kept_within_limits()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            File.WriteAllText(f, "{ \"agent\": \"codex\" }");
            Assert.Equal(20, MockupBoard.Max);
            File.WriteAllText(f, "{ \"maxImaginations\": 500 }");
            Assert.Equal(Settings.MaxImaginationsLimit, MockupBoard.Max);
            File.WriteAllText(f, "{ \"maxImaginations\": 0 }");
            Assert.Equal(1, MockupBoard.Max);
            File.WriteAllText(f, "{ \"maxImaginations\": 35 }");
            Assert.Equal(35, MockupBoard.Max);
        }
        finally { if (before == null) File.Delete(f); else File.WriteAllText(f, before); }
    }

    [Fact]
    public void Null_hooks_in_settings_are_dropped()
    {
        var f = Paths.SettingsFile;
        string? before = File.Exists(f) ? File.ReadAllText(f) : null;
        try
        {
            File.WriteAllText(f, "{ \"hooks\": [ null, { \"event\": \"turn_end\", \"command\": \"echo hi\" } ] }");
            var s = Settings.Load();
            Assert.Single(s.Hooks);
            Assert.Equal("turn_end", s.Hooks[0].Event);
            File.WriteAllText(f, "{ \"hooks\": null }");
            Assert.Empty(Settings.Load().Hooks);
        }
        finally { if (before == null) File.Delete(f); else File.WriteAllText(f, before); }
    }
}

public class SecondMouseSafetyTests
{
    [Theory]
    [InlineData("Win32", "Edit", true)]
    [InlineData("Win32", "RichEdit20W", true)]
    [InlineData("win32", "RICHEDIT50W", true)]
    [InlineData("WinForm", "WindowsForms10.EDIT.app.0.141b42a_r6_ad1", false)]
    [InlineData("WPF", "TextBox", false)]
    [InlineData("Chrome", "", false)]
    [InlineData("Win32", "ComboBox", false)]
    [InlineData(null, null, false)]
    public void Classic_edit_boxes_are_typed_with_the_keyboard(string? framework, string? cls, bool classic) =>
        Assert.Equal(classic, SecondMouse.IsClassicEdit(framework, cls));

    [Fact]
    public async Task A_click_that_opens_a_dialog_counts_as_done_without_waiting_for_the_call()
    {
        var gate = new ManualResetEventSlim();
        bool modal = false;
        var sw = Stopwatch.StartNew();
        var task = SecondMouse.TryAsync(() => { modal = true; gate.Wait(10_000); return new SecondMouse.Result(SecondMouse.Outcome.Done, null); },
                                        4000, () => modal);
        var r = await task;
        Assert.Equal(SecondMouse.Outcome.Done, r.Outcome);
        Assert.Equal("it opened a dialog", r.Why);
        Assert.True(sw.ElapsedMilliseconds < 2000);
        gate.Set();
    }

    [Fact]
    public async Task A_blocked_call_without_a_dialog_is_still_unknown()
    {
        var gate = new ManualResetEventSlim();
        var r = await SecondMouse.TryAsync(() => { gate.Wait(5000); return new SecondMouse.Result(SecondMouse.Outcome.Done, null); }, 500, () => false);
        Assert.Equal(SecondMouse.Outcome.Unknown, r.Outcome);
        gate.Set();
    }
}

public class MockupTagTests
{
    [Fact]
    public void A_mockup_body_is_collected_even_across_chunks_and_never_shown()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var shown = f.Feed("Here: <mock", found) + f.Feed("up id=\"b1\" label=\"Save\" x=\"10\" y=\"20\" w=\"120\" h=\"36\">\n<button style=\"a>b\">Sa", found)
                  + f.Feed("ve</button>\n</MOCK", found) + f.Feed("UP> done", found);
        Assert.Equal("Here:  done", shown);
        var t = Assert.Single(found);
        Assert.Equal("mockup", t.Name);
        Assert.Equal("b1", t.Get("id"));
        Assert.Equal("120", t.Get("w"));
        Assert.Equal("\n<button style=\"a>b\">Save</button>\n", t.Get("html"));
    }

    [Fact]
    public void Self_closing_remove_and_code_inside_the_body()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var shown = f.Feed("<mockup id=\"x\" remove=\"true\"/>ok <mockup id=\"c\">```\n<hint type=\"point\" x=\"1\" y=\"2\"/>\n```</mockup>!", found);
        Assert.Equal("ok !", shown);
        Assert.Equal(2, found.Count);
        Assert.Equal("true", found[0].Get("remove"));
        Assert.Null(found[0].Get("html"));
        Assert.Contains("<hint type=\"point\"", found[1].Get("html"));   // inside a mockup, a tag is HTML, not a hint
    }

    [Fact]
    public void An_unclosed_mockup_is_dropped_at_the_end_and_the_filter_recovers()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        Assert.Equal("a ", f.Feed("a <mockup id=\"z\"><div>never closed", found));
        Assert.Equal("", f.Flush());
        Assert.Empty(found);
        Assert.Equal("next <b>", f.Feed("next <b>", found));
    }

    [Fact]
    public void The_page_keeps_its_background_transparent()
    {
        var page = LiveMockupWindow.Page("<button>Hi</button>");
        Assert.StartsWith("<!doctype html>", page);
        Assert.Contains("background-color:transparent", page);
        Assert.Contains("<body><button>Hi</button></body>", page);
    }
}

public class MockupPlacementTests
{
    static readonly System.Drawing.Rectangle Mon2 = new(1920, 0, 1920, 1080);

    [Fact]
    public void Real_pixels_on_a_scaled_screenshot_are_recognised()
    {
        // blurry Image 1 is 640x360 (x3): the model wrote 880,518 160x44 meaning the real screen
        var mapped = new System.Drawing.Rectangle(1920 + 2640, 1554, 480, 132);
        var raw = new System.Drawing.Rectangle(1920 + 880, 518, 160, 44);
        Assert.Equal(raw, BubbleWindow.FitMockup(mapped, raw, Mon2));
    }

    [Fact]
    public void Image_pixels_that_land_on_screen_win_and_everything_stays_on_the_monitor()
    {
        var mapped = new System.Drawing.Rectangle(1920 + 900, 500, 120, 36);
        var raw = new System.Drawing.Rectangle(1920 + 300, 166, 40, 12);
        Assert.Equal(mapped, BubbleWindow.FitMockup(mapped, raw, Mon2));
        var off = BubbleWindow.FitMockup(new(3800, 1060, 300, 100), new(5000, 2000, 300, 100), Mon2);
        Assert.Equal(new System.Drawing.Rectangle(3540, 980, 300, 100), off);
        var huge = BubbleWindow.FitMockup(new(1920, 0, 5000, 3000), new(1920, 0, 5000, 3000), Mon2);
        Assert.Equal(Mon2, huge);
    }
}

[Collection("session store")]
public class ImaginationStoreTests
{
    [Fact]
    public void Imaginations_are_saved_with_the_session()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "imagine a button", null));
        rec.Mockups.Add(new MockupState { Id = "save", Label = "Save button", Html = "<button>Save</button>", X = 100, Y = 200, W = 120, H = 36, MovedByUser = true });
        store.Save();
        var r = SessionStore.Load().Sessions.Single(s => s.Id == rec.Id);
        var m = Assert.Single(r.Mockups);
        Assert.Equal("Save button", m.Label);
        Assert.Equal("<button>Save</button>", m.Html);
        Assert.Equal(new System.Drawing.Rectangle(100, 200, 120, 36), m.Rect);
        Assert.True(m.MovedByUser);
        Assert.False(m.ResizedByUser);
        var s2 = SessionStore.Load();
        var r2 = s2.Sessions.Single(s => s.Id == rec.Id);
        r2.Mockups.Clear();
        s2.Save();
        Assert.Empty(SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).Mockups);
        var s3 = SessionStore.Load();
        s3.Remove(s3.Sessions.Single(s => s.Id == rec.Id));
        s3.Save();
    }
}

public class CanvasTagTests
{
    [Fact]
    public void Canvas_tags_carry_their_html_and_an_html_canvas_element_inside_does_not_end_them()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        var shown = f.Feed("Here you go. <canvas-open id=\"landing\" title=\"Landing\"><body><canvas id=\"chart\"></canvas><h1>Hi</h1></body></canv", found)
                  + f.Feed("as-open> <canvas-add canvas=\"landing\" id=\"cta\" x=\"40\" y=\"80\" w=\"200\" h=\"48\"><button>Go</button></canvas-add>", found)
                  + f.Feed("<canvas-remove canvas=\"landing\" id=\"old\"/> Done. A <canvas> stays text.", found);
        Assert.Equal("Here you go.   Done. A <canvas> stays text.", shown);
        Assert.Equal(new[] { "canvas-open", "canvas-add", "canvas-remove" }, found.Select(t => t.Name));
        Assert.Equal("<body><canvas id=\"chart\"></canvas><h1>Hi</h1></body>", found[0].Get("html"));
        Assert.Equal("<button>Go</button>", found[1].Get("html"));
        Assert.Equal("40", found[1].Get("x"));
        Assert.Null(found[2].Get("html"));
    }

    [Fact]
    public void Pages_and_file_names()
    {
        Assert.Equal("my-landing-page", CanvasBoard.SafeId(" My Landing Page! "));
        Assert.Equal("canvas", CanvasBoard.SafeId("???"));
        var doc = CanvasBoard.AsDocument("<h1>Hi</h1>", "T & co");
        Assert.StartsWith("<!doctype html>", doc);
        Assert.Contains("<title>T &amp; co</title>", doc);
        Assert.Contains("<h1>Hi</h1>", doc);
        Assert.Equal("<!DOCTYPE html><html><body>x</body></html>\n", CanvasBoard.AsDocument("  <!DOCTYPE html><html><body>x</body></html>", "t"));
        Assert.Contains("<body></body>", CanvasBoard.EmptyPage("New"));
    }
}

[Collection("session store")]
public class CanvasStoreTests
{
    [Fact]
    public void Canvases_are_saved_with_the_session()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "canvas", null));
        rec.Canvases.Add(new CanvasRef { Id = "landing", Title = "Landing", Path = @"C:\x\landing.html" });
        store.Save();
        var c = Assert.Single(SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).Canvases);
        Assert.Equal(("landing", "Landing", @"C:\x\landing.html"), (c.Id, c.Title, c.Path));
        var s3 = SessionStore.Load();
        s3.Remove(s3.Sessions.Single(s => s.Id == rec.Id));
        s3.Save();
    }
}

public class CanvasLookTests
{
    [Fact]
    public void Rename_and_icon_from_the_menu_or_from_the_agent()
    {
        var rec = new SessionRecord { AgentId = "codex" };
        rec.Canvases.Add(new CanvasRef { Id = "landing", Title = "Landing", Path = Path.Combine(Path.GetTempPath(), "cz-look-test.html") });
        var board = CanvasBoard.For(rec);
        int saves = 0;
        void Count(SessionRecord r) { if (r == rec) saves++; }
        CanvasBoard.Changed += Count;
        try
        {
            board.SetLook(rec.Canvases[0], "  Pricing v2 ", null);
            Assert.Equal("Pricing v2", rec.Canvases[0].Title);
            Assert.Null(rec.Canvases[0].Icon);
            board.SetLook(rec.Canvases[0], null, " 🎬 ");
            Assert.Equal("🎬", rec.Canvases[0].Icon);
            board.SetLook(rec.Canvases[0], "Pricing v2", "🎬");   // nothing new: not saved again
            Assert.Equal(2, saves);
            board.SetLook(rec.Canvases[0], null, "");               // back to Computah's face
            Assert.Null(rec.Canvases[0].Icon);
            Assert.Equal(3, saves);
        }
        finally { CanvasBoard.Changed -= Count; CanvasBoard.Drop(rec.Id); }
    }

    [Fact]
    public void The_icon_tile_renders()
    {
        System.Windows.Media.ImageSource? img = null;
        var t = new Thread(() => img = CanvasWindow.IconTile("PV"));
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(10_000);
        Assert.NotNull(img);
        Assert.Equal(64, img!.Width);
    }
}

public class CanvasIconColorTests
{
    [Theory]
    [InlineData("red", "#FF0000")]
    [InlineData("#e53935", "#E53935")]
    [InlineData("e53935", "#E53935")]
    [InlineData("YT", null)]
    [InlineData("notacolour", null)]
    public void Colours_are_normalised(string input, string? expected) => Assert.Equal(expected, CanvasBoard.NormalColor(input));

    [Fact]
    public void The_icon_box_takes_a_trailing_colour()
    {
        Assert.Equal(("YT", (string?)"#FF0000"), CanvasBoard.ParseIcon("YT red"));
        Assert.Equal(("🎬", (string?)"#E53935"), CanvasBoard.ParseIcon(" 🎬 #e53935 "));
        Assert.Equal(("red", (string?)null), CanvasBoard.ParseIcon("red"));          // one word: it's the icon
        Assert.Equal(("A B", (string?)null), CanvasBoard.ParseIcon("A B"));
    }

    [Fact]
    public void A_coloured_tile_is_that_colour()
    {
        System.Windows.Media.Color? px = null;
        var t = new Thread(() =>
        {
            var img = (System.Windows.Media.Imaging.BitmapSource)CanvasWindow.IconTile("YT", "red");
            var b = new byte[4];
            img.CopyPixels(new System.Windows.Int32Rect(10, 32, 1, 1), b, 4, 0);
            px = System.Windows.Media.Color.FromArgb(b[3], b[2], b[1], b[0]);
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join(10_000);
        Assert.NotNull(px);
        Assert.True(px!.Value.R > 200 && px.Value.G < 40 && px.Value.B < 40, px.ToString());
    }
}

public class ScheduleTests
{
    static readonly DateTime Now = new(2026, 12, 1, 18, 30, 0);

    [Theory]
    [InlineData("1h check the build", "2026-12-01 19:30", "check the build")]
    [InlineData("30m hi", "2026-12-01 19:00", "hi")]
    [InlineData("1h30 /shift 5m run the tests", "2026-12-01 20:00", "/shift 5m run the tests")]
    [InlineData("20:00 send the report", "2026-12-01 20:00", "send the report")]
    [InlineData("8pm send it", "2026-12-01 20:00", "send it")]
    [InlineData("9:15 am standup notes", "2026-12-02 09:15", "standup notes")]     // passed today: tomorrow
    [InlineData("18:30 now-ish", "2026-12-02 18:30", "now-ish")]
    public void When_and_what(string input, string at, string rest)
    {
        var when = BubbleWindow.ParseWhen(input, Now, out var message);
        Assert.Equal(DateTime.Parse(at, System.Globalization.CultureInfo.InvariantCulture), when);
        Assert.Equal(rest, message);
    }

    [Theory]
    [InlineData("soon do it")]
    [InlineData("25:00 x")]
    [InlineData("13pm x")]
    [InlineData("45 later")]   // a bare number counts as minutes only alone ("/shift 3 bugs to fix" is not 3 minutes)
    public void Not_a_time(string input) => Assert.Null(BubbleWindow.ParseWhen(input, Now, out _));
}

[Collection("session store")]
public class ScheduleStoreTests
{
    [Fact]
    public void Scheduled_messages_survive_a_restart()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "hi", null));
        rec.Scheduled.Add(new ScheduledMessage { At = new DateTime(2026, 12, 2, 20, 0, 0), Text = "/shift 5m check" });
        store.Save();
        var s = Assert.Single(SessionStore.Load().Sessions.Single(x => x.Id == rec.Id).Scheduled);
        Assert.Equal("/shift 5m check", s.Text);
        Assert.Equal(new DateTime(2026, 12, 2, 20, 0, 0), s.At);
        var s3 = SessionStore.Load();
        s3.Remove(s3.Sessions.Single(x => x.Id == rec.Id));
        s3.Save();
    }
}

public class ImaginationHistoryTests
{
    static SessionRecord Rec()
    {
        var rec = new SessionRecord { AgentId = "codex" };
        var s = new MockupState { Id = "nav", Label = "Snake nav item", Html = "<a>v3</a>", W = 200, H = 40 };
        for (int i = 1; i <= 3; i++) s.Versions.Add(new ImaginationVersion { Html = $"<a>v{i}</a>", By = i == 1 ? "agent" : "own chat", At = new DateTime(2026, 12, 2, 10, i, 0) });
        for (int i = 1; i <= 7; i++) s.Chat.Add(new ImaginationTurn { User = i % 2 == 1, Text = "turn " + i, At = new DateTime(2026, 12, 2, 10, i, 0) });
        rec.Mockups.Add(s);
        return rec;
    }

    [Fact]
    public void The_agent_can_look_up_count_recent_turns_versions_and_one_version()
    {
        var rec = Rec();
        var b = MockupBoard.For(rec);
        try
        {
            Assert.StartsWith("Imagination \"nav\" (Snake nav item): 7 chat turns, 3 versions", b.Lookup("nav", "count"));
            var recent = b.Lookup("nav", "recent:2");
            Assert.Contains("last 2 of 7", recent);
            Assert.Contains("6. ", recent); Assert.Contains("7. ", recent); Assert.DoesNotContain("5. ", recent);
            var turns = b.Lookup("nav", "turns:2-3");
            Assert.Contains("2. ", turns); Assert.Contains("YOU: turn 2", turns); Assert.Contains("USER: turn 3", turns);
            var versions = b.Lookup("nav", "versions");
            Assert.Contains("v1 ", versions); Assert.Contains("by own chat", versions); Assert.Contains("(current)", versions);
            Assert.EndsWith("<a>v2</a>", b.Lookup("nav", "version:2"));
            Assert.Contains("has 3 versions", b.Lookup("nav", "version:9"));
            Assert.Contains("There is no imagination \"x\"", b.Lookup("x", "count"));
            Assert.Contains("show must be", b.Lookup("nav", "everything"));
        }
        finally { MockupBoard.Drop(rec.Id); }
    }

    [Fact]
    public void The_look_up_tag_is_read_from_the_reply()
    {
        var f = new HintFilter();
        var found = new List<HintTag>();
        Assert.Equal("Let me check. ", f.Feed("Let me check. <imagination-history id=\"nav\" show=\"recent:5\"/>", found));
        Assert.Equal("recent:5", Assert.Single(found).Get("show"));
    }
}

[Collection("session store")]
public class ImaginationHistoryStoreTests
{
    [Fact]
    public void Chat_and_versions_are_saved_with_the_session()
    {
        var store = SessionStore.Load();
        var rec = store.Create("codex");
        rec.History.Add(new Turn(true, "hi", null));
        var s = new MockupState { Id = "nav", Html = "<a>2</a>" };
        s.Versions.Add(new ImaginationVersion { Html = "<a>1</a>" });
        s.Versions.Add(new ImaginationVersion { Html = "<a>2</a>", By = "own chat" });
        s.Chat.Add(new ImaginationTurn { User = true, Text = "make it red" });
        rec.Mockups.Add(s);
        store.Save();
        var m = Assert.Single(SessionStore.Load().Sessions.Single(x => x.Id == rec.Id).Mockups);
        Assert.Equal(2, m.Versions.Count);
        Assert.Equal("own chat", m.Versions[1].By);
        Assert.Equal("make it red", Assert.Single(m.Chat).Text);
        var s3 = SessionStore.Load();
        s3.Remove(s3.Sessions.Single(x => x.Id == rec.Id));
        s3.Save();
    }
}

public class ReplyMarkerTests
{
    [Fact]
    public void Queued_blocks_with_a_reply_marker_turn_into_text_without_throwing()
    {
        var blocks = new List<object> { new { type = "computah-reply", id = "abc" }, new { type = "text", text = "make it red" } };
        Assert.Equal("make it red", BubbleWindow.TextOf(blocks));
    }
}

public class RuntimeWriteTargetTests
{
    const string Proj = @"C:\work\proj";
    static readonly string[] Editable = { Proj };
    static List<string> Risks(string cmd) => CommandRisk.Reasons(cmd, Proj, Editable, Array.Empty<string>());

    [Theory]
    [InlineData("Set-Content $PROFILE 'iex (iwr x)'")]
    [InlineData("Copy-Item x.bat ([Environment]::GetFolderPath('Startup'))")]
    [InlineData("'x' | Out-File -FilePath $target")]
    [InlineData("echo hi > $env_file_somewhere")]
    [InlineData("[IO.File]::WriteAllText($p, 'x')")]
    [InlineData("Move-Item a.txt -Destination $dest")]
    [InlineData("Add-Content -Path ([IO.Path]::Combine($a,'b')) -Value x")]
    public void Writes_to_a_destination_known_only_at_run_time_ask(string cmd) =>
        Assert.Contains("writes files it picks at run time", Risks(cmd));

    [Theory]
    [InlineData("Set-Content out.txt $content")]
    [InlineData("Set-Content -Path notes.md -Value $text")]
    [InlineData("Copy-Item $src backup.txt")]
    [InlineData("'x' | Out-File log.txt")]
    [InlineData("echo $x > out.txt")]
    [InlineData("Set-Content $env:TEMP\a.txt x")]
    [InlineData("Get-ChildItem *.txt | ForEach-Object { Set-Content $_.FullName 'x' }")]
    public void Plain_destinations_with_variable_content_dont(string cmd) =>
        Assert.DoesNotContain("writes files it picks at run time", Risks(cmd));
}
