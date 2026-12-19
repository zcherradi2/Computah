using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A desktop app on the canvas: its window served as a page (picture, parts by UI Automation, XAML marks), used
/// through UI Automation, never the real mouse or keyboard.
public class WindowBridgeTests
{
    const string Xaml = """
        <Window x:Class="Cz.MainWindow"
                xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                Title="Tasks" Height="400" Width="600" ShowActivated="False">
            <Window.Resources>
                <Style TargetType="Button"><Setter Property="Padding" Value="6"/></Style>
            </Window.Resources>
            <StackPanel Margin="24">
                <TextBlock Text="My tasks" FontSize="28"/>
                <TextBox x:Name="NewTask" Text="Buy milk" Width="300" HorizontalAlignment="Left" KeyDown="NewTask_KeyDown"/>
                <Button x:Name="Add" Content="Add task" Width="120" HorizontalAlignment="Left" Click="Add_Click"/>
                <ListBox x:Name="List" Height="120"/>
                <Button x:Name="Ask" Content="Ask" Width="80" HorizontalAlignment="Left" Click="Ask_Click"/>
                <ComboBox x:Name="Pick" Width="120" HorizontalAlignment="Left" SelectedIndex="0"><ComboBoxItem>Low</ComboBoxItem><ComboBoxItem>High</ComboBoxItem></ComboBox>
            </StackPanel>
        </Window>
        """;

    [Fact]
    public void XAML_controls_are_marked_by_an_automation_property_and_unmarked_back()
    {
        var marked = CanvasMirror.Marked("App/MainWindow.xaml", Xaml);
        Assert.Contains("<Window AutomationProperties.ItemStatus=\"App/MainWindow.xaml:1\"", marked);
        Assert.Contains("<TextBlock AutomationProperties.ItemStatus=\"App/MainWindow.xaml:2\" Text=\"My tasks\"", marked);
        Assert.DoesNotContain("<Style AutomationProperties", marked);     // (a style or setter can't take it)
        Assert.DoesNotContain("<StackPanel AutomationProperties", marked); // (no automation part: nothing to point at)
        Assert.Equal(Xaml, CanvasMirror.Unmarked(marked));
        Assert.Equal(marked, CanvasMirror.Marked("App/MainWindow.xaml", marked));   // marked once
        // the app's own ItemStatus stays: only a .xaml place is ours
        var own = Xaml.Replace("<TextBlock Text", "<TextBlock AutomationProperties.ItemStatus=\"busy\" Text");
        Assert.Contains("ItemStatus=\"busy\"", CanvasMirror.Unmarked(CanvasMirror.Marked("App/MainWindow.xaml", own)));
        // words are an attribute: changed there
        var e = CanvasMirror.Find("App/MainWindow.xaml", marked, "App/MainWindow.xaml:2")!;
        Assert.Contains("Text=\"Our tasks\"", CanvasMirror.SetText(marked, e, "My tasks", "Our tasks"));
        var b = CanvasMirror.Find("App/MainWindow.xaml", marked, "App/MainWindow.xaml:4")!;
        Assert.Contains("Content=\"Add &amp; go\"", CanvasMirror.SetText(marked, b, "Add task", "Add & go"));
        // a copy doesn't take the name (two of one name don't build)
        var dup = CanvasMirror.Duplicate(marked, b);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(dup, "x:Name=\"Add\"").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(dup, "Content=\"Add task\"").Count);
        // looks a control can't take go to the agent (a picture has no padding; plain text no frame)
        Assert.False(CanvasMirror.XamlTakes("Image", "Padding"));
        Assert.False(CanvasMirror.XamlTakes("TextBlock", "BorderBrush"));
        Assert.True(CanvasMirror.XamlTakes("Button", "Padding"));
        Assert.Contains("Window", CanvasMirror.XamlOneChild);
        // what holds a part: a copy or a move is written only among a panel's children
        Assert.Equal("StackPanel", CanvasMirror.ParentTag(marked, b.Start));
        Assert.Equal("Window", CanvasMirror.ParentTag(marked, marked.IndexOf("<StackPanel", StringComparison.Ordinal)));
        Assert.Null(CanvasMirror.ParentTag(marked, 0));
        var inButton = marked.Replace("<ListBox ", "<Button><TextBlock Text=\"x\"/></Button><ListBox ");
        Assert.Equal("Button", CanvasMirror.ParentTag(inButton, inButton.IndexOf("<TextBlock Text=\"x\"", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_build_error_is_said_in_plain_words()
    {
        var f = Path.Combine(Path.GetTempPath(), "czlog-" + Guid.NewGuid().ToString("N")[..8] + ".log");
        try
        {
            File.WriteAllText(f, "  Determining projects to restore...\r\nC:\\img\\App\\MainWindow.xaml(12,5): error MC3072: The property 'Fooo' does not exist in XML namespace 'http://schemas.microsoft.com/winfx/2006/xaml/presentation'. Line 12 Position 5. [C:\\img\\App\\App.csproj]\r\n\r\nThe build failed. Fix the build errors and run again.\r\n");
            Assert.Equal("It didn't build: MainWindow.xaml, line 12: The property 'Fooo' does not exist in XML namespace 'http://schemas.microsoft.com/winfx/2006/xaml/presentation'. Line 12 Position 5. (MC3072)", CanvasMirror.WhyStopped(f));
            // a later run: only its own words count (an error fixed since isn't said again), its last error
            var from = new FileInfo(f).Length;
            File.AppendAllText(f, "C:/img/App/A.xaml(3,1): error MC1000: first\r\nC:/img/App/B.xaml(7,2): error MC2000: second\r\n");
            Assert.StartsWith("It didn't build: B.xaml, line 7: second", CanvasMirror.WhyStopped(f, from));
            // no error said: this run's own last lines, never an earlier run's
            var from2 = new FileInfo(f).Length;
            File.AppendAllText(f, "Unhandled exception. System.IO.IOException: disk gone\r\n");
            Assert.Equal("Unhandled exception. System.IO.IOException: disk gone", CanvasMirror.WhyStopped(f, from2));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void A_WPF_or_WinForms_app_has_its_window_prototype()
    {
        var d = Path.Combine(Path.GetTempPath(), "czwin-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(d, "App"));
        try
        {
            File.WriteAllText(Path.Combine(d, "App", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup></Project>");
            var p = CanvasPrototype.For(d)!;
            Assert.Equal("WPF", p.Name);
            Assert.True(p.IsWindow);
            Assert.Equal("dotnet run --project \"App\\App.csproj\"", p.Command(d, 5000));
            Assert.Equal("http://127.0.0.1:5000", p.Address(5000, p.Command(d, 5000)!));
            File.WriteAllText(Path.Combine(d, "App", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><UseWindowsForms>true</UseWindowsForms></PropertyGroup></Project>");
            Assert.Equal("WinForms", CanvasPrototype.For(d)!.Name);
            // a library isn't an app to show
            File.WriteAllText(Path.Combine(d, "App", "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><UseWPF>true</UseWPF></PropertyGroup></Project>");
            Assert.NotEqual("WPF", CanvasPrototype.For(d)?.Name);
            // an agent's: window kind, XAML marks only there
            string? Why(string json) { CanvasPrototype.Parse(json, out var w); return w; }
            const string win = """{ "name": "Avalonia", "kind": "window", "detect": [ { "file": "*.csproj", "contains": "Avalonia" } ], "run": "dotnet run", "liveReload": false, "rebuild": "restart", "marks": [ ".axaml" ] }""";
            Assert.Null(Why(win));
            Assert.Contains("XAML", Why(win.Replace("\"window\"", "\"page\"")));
            Assert.Contains("only be XAML", Why(win.Replace(".axaml", ".html")));
            Assert.Contains("kind should be", Why(win.Replace("\"window\"", "\"desktop\"")));
        }
        finally { try { Directory.Delete(d, true); } catch { } }
    }

    [Fact]
    public async Task A_WPF_window_is_a_page_with_its_marked_parts_and_takes_clicks_and_keys()
    {
        var d = Path.Combine(Path.GetTempPath(), "czwpf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        Process? app = null; WindowBridge? bridge = null;
        try
        {
            File.WriteAllText(Path.Combine(d, "Cz.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><Nullable>disable</Nullable></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(d, "App.xaml"), "<Application x:Class=\"Cz.App\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" StartupUri=\"MainWindow.xaml\"/>");
            File.WriteAllText(Path.Combine(d, "App.xaml.cs"), "namespace Cz; public partial class App : System.Windows.Application { }");
            File.WriteAllText(Path.Combine(d, "MainWindow.xaml"), CanvasMirror.Marked("MainWindow.xaml", Xaml));
            File.WriteAllText(Path.Combine(d, "MainWindow.xaml.cs"), "namespace Cz; public partial class MainWindow : System.Windows.Window { public MainWindow() { InitializeComponent(); } void Add_Click(object s, System.Windows.RoutedEventArgs e) { List.Items.Add(NewTask.Text); } void NewTask_KeyDown(object s, System.Windows.Input.KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Enter) List.Items.Add(NewTask.Text + \"!\"); } void Ask_Click(object s, System.Windows.RoutedEventArgs e) { new System.Windows.Window { Title = \"Sure?\", Width = 300, Height = 160, Owner = this, ShowActivated = false, Content = new System.Windows.Controls.TextBlock { Text = \"Really?\" } }.ShowDialog(); } }");
            // the bridge first: the app's build and run get its hook (as the canvas starts it)
            var port = new Random().Next(42000, 48000);
            var pid = 0;
            bridge = WindowBridge.Start(port, () => pid);
            Assert.NotEmpty(bridge.InEnv());
            var psi = new ProcessStartInfo("cmd.exe", "/d /s /c \"dotnet run\"") { WorkingDirectory = d, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var (k, v) in bridge.InEnv()) psi.Environment[k] = v;
            app = Process.Start(psi)!;
            pid = app.Id;
            var log = new System.Text.StringBuilder();
            app.OutputDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); }; app.ErrorDataReceived += (_, e) => { lock (log) log.AppendLine(e.Data); };
            app.BeginOutputReadLine(); app.BeginErrorReadLine();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var ready = false;
            for (var t = DateTime.UtcNow; DateTime.UtcNow - t < TimeSpan.FromSeconds(180) && !app.HasExited; await Task.Delay(500))
                if ((await http.GetAsync(bridge.Url + "/ready")).IsSuccessStatusCode) { ready = true; break; }
            Assert.True(ready, "no window: " + log);
            Assert.Contains("czk", await http.GetStringAsync(bridge.Url + "/"));   // (the page)

            async Task<JsonArray> Parts()
            {
                for (var i = 0; i < 40; i++)
                {
                    var s = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!;
                    if (s["els"] is JsonArray a && a.Any(x => x?["m"] != null)) return a;
                    await Task.Delay(300);
                }
                throw new Exception("no marked parts");
            }
            var parts = await Parts();
            JsonNode Part(string words) => parts.First(x => (string?)x!["n"] == words)!;
            Assert.Equal("MainWindow.xaml:2", (string?)Part("My tasks")["m"]);
            Assert.Equal("MainWindow.xaml:4", (string?)Part("Add task")["m"]);
            Assert.True((bool?)Part("Buy milk")["ed"]);
            // the window off the screen, its picture painted (not one colour)
            // its first paint can come a moment after the window (a busy machine): the picture as soon as it's painted
            int Colours(byte[] b) { using var bm = new System.Drawing.Bitmap(new MemoryStream(b)); return Enumerable.Range(0, 400).Select(i => bm.GetPixel(i * 7919 % bm.Width, i * 104729 % bm.Height).ToArgb()).Distinct().Count(); }
            var png = await http.GetByteArrayAsync(bridge.Url + "/frame");
            for (var i = 0; i < 30 && Colours(png) <= 2; i++) { await Task.Delay(300); await http.GetStringAsync(bridge.Url + "/state?e=0"); png = await http.GetByteArrayAsync(bridge.Url + "/frame"); }
            if (Environment.GetEnvironmentVariable("CZ_DUMP") is { Length: > 0 } dump) File.WriteAllBytes(dump, png);
            using (var bmp = new System.Drawing.Bitmap(new MemoryStream(png)))
            {
                Assert.True(bmp.Width > 300 && bmp.Height > 200);
                var colours = Enumerable.Range(0, 400).Select(i => bmp.GetPixel(i * 7919 % bmp.Width, i * 104729 % bmp.Height).ToArgb()).Distinct().Count();
                Assert.True(colours > 2, "a blank picture");
            }
            var w = bridge.Window();
            // out of sight: at most its first pixel column on a screen (its invisible border: a window wholly off them stops painting)
            var wr = Rect(w);
            var seen0 = System.Windows.Forms.Screen.AllScreens.Select(s => System.Drawing.Rectangle.Intersect(s.Bounds, wr)).Where(x => !x.IsEmpty).ToList();
            Assert.True(seen0.Count == 1 && seen0[0].Width == 1, "the window shows on a screen: " + wr);
            // the page's size: the window's client area follows it
            await http.PostAsync(bridge.Url + "/act", new StringContent("""{ "a": "size", "w": 700, "h": 500 }"""));
            var st = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!;
            for (var i = 0; i < 10 && (int?)st["w"] != 700; i++) { await Task.Delay(300); st = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!; }
            Assert.Equal(700, (int?)st["w"]); Assert.Equal(500, (int?)st["h"]);
            // keys into the text box (clicked first: the caret at its end), Enter (the app's own KeyDown handler), then the
            // button pressed: the list has what was typed. The app never took the keyboard meanwhile (the hook in it
            // types: no key messages, no focus)
            parts = await Parts();
            uint appPid = 0; GetWindowThreadProcessId(bridge.Window(), out appPid);
            var tookIt = false; var watching = true; var tookAt = ""; GetWindowThreadProcessId(GetForegroundWindow(), out var fp0); var wasIn = fp0 == appPid;
            var watch = Task.Run(async () => { while (watching) { GetWindowThreadProcessId(GetForegroundWindow(), out var fp); if (fp == appPid && !tookIt) { tookIt = true; tookAt = DateTime.Now.ToString("HH:mm:ss.fff"); } await Task.Delay(10); } });
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{Part("Buy milk")["k"]}}" }"""));
            foreach (var k in new[] { "Backspace", "Backspace", "Backspace", "Backspace", "t", "e", "a", "Enter" })
                await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "key", "key": "{{k}}" }"""));
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{Part("Add task")["k"]}}" }"""));
            var seen = false; var had = "";
            for (var i = 0; i < 20 && !seen; i++)
            {
                await Task.Delay(400);
                var s = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!;
                seen = s["els"] is JsonArray a && a.Any(x => (string?)x!["n"] == "Buy tea" && (string?)x["t"] == "ListItem") && a.Any(x => (string?)x!["n"] == "Buy tea!" && (string?)x["t"] == "ListItem");
                had = s["els"] is JsonArray a2 ? string.Join(" | ", a2.Select(x => $"{x!["t"]}:{x["n"]}")) : "";
            }
            watching = false; await watch;
            Assert.True(seen, "the typed task (by Enter and by the button) didn't reach the list: " + had);
            Assert.False(tookIt, $"the app took the keyboard while typed into (at {tookAt}; in front before: {wasIn})");
            // and the picture shows it (the window keeps painting where the canvas reads it): a new frame, with the new item
            var before = png;
            byte[] now = before;
            for (var i = 0; i < 20 && now.AsSpan().SequenceEqual(before); i++)
            {
                await Task.Delay(300);
                await http.GetStringAsync(bridge.Url + "/state?e=0");
                now = await http.GetByteArrayAsync(bridge.Url + "/frame");
            }
            if (Environment.GetEnvironmentVariable("CZ_DUMP") is { Length: > 0 } dump2) File.WriteAllBytes(dump2 + ".after.png", now);
            Assert.False(now.AsSpan().SequenceEqual(before), "the picture didn't follow the app");
            JsonArray Els(JsonNode st) => st["els"] as JsonArray ?? new();
            async Task<JsonNode> Until(Func<JsonNode, bool> ok) { JsonNode st = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!; for (var i = 0; i < 20 && !ok(st); i++) { await Task.Delay(300); st = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!; } return st; }
            // the combo opened: its list is on the page (drawn where the app meant it, under the combo), its pick closes it
            parts = await Parts();
            var combo = parts.First(x => (string?)x!["t"] == "ComboBox");
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{combo["k"]}}" }"""));
            var open = await Until(st => Els(st).Any(x => (bool?)x!["pop"] == true && (string?)x["n"] == "High"));
            var high = Els(open).FirstOrDefault(x => (bool?)x!["pop"] == true && (string?)x["n"] == "High");
            Assert.True(high != null, "the combo's list isn't on the page: " + string.Join(" | ", Els(open).Select(x => $"{x!["t"]}:{x["n"]}{((bool?)x["pop"] == true ? "(pop)" : "")}")));
            Assert.True((int)high!["y"]! >= (int)combo["y"]! + (int)combo["h"]! - 2, $"the list isn't under the combo: item y {high["y"]}, combo y {combo["y"]} h {combo["h"]}");
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{high["k"]}}" }"""));
            var closed = await Until(st => !Els(st).Any(x => (bool?)x!["pop"] == true));
            Assert.False(Els(closed).Any(x => (bool?)x!["pop"] == true), "the list stayed open: " + string.Join(" | ", Els(closed).Where(x => (bool?)x!["pop"] == true).Select(x => $"{x!["t"]}:{x["n"]}")));
            parts = await Parts();
            var fgBefore = GetForegroundWindow();
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{Part("Ask")["k"]}}" }"""));
            JsonNode dlg = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!;
            for (var i = 0; i < 20 && (string?)dlg["title"] != "Sure?"; i++) { await Task.Delay(300); dlg = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!; }
            Assert.Equal("Sure?", (string?)dlg["title"]);
            Assert.True((int?)dlg["w"] < 400, "the dialog was stretched to the page: " + dlg["w"]);
            Assert.Contains(((JsonArray)dlg["els"]!), x => (string?)x!["n"] == "Really?");
            Assert.NotEqual(bridge.Window(), GetForegroundWindow());
            using (var after = new System.Drawing.Bitmap(new MemoryStream(now)))
            {
                Assert.Equal(700, after.Width);
                // painted all the way to its new size (no unpainted strip at the right or bottom edge)
                var edge = Enumerable.Range(0, 50).Select(i => after.GetPixel(after.Width - 3, i * (after.Height - 1) / 50).ToArgb()).Distinct().Count();
                var inside = after.GetPixel(after.Width - 3, after.Height - 3).ToArgb();
                Assert.Equal(after.GetPixel(after.Width / 2, after.Height - 3).ToArgb(), inside);
            }
        }
        finally
        {
            bridge?.Dispose();
            if (app is { HasExited: false }) Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {app.Id}") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000);
            try { Directory.Delete(d, true); } catch { }
        }
    }

    /// The agent's window prototype for a WPF project, tried on its image as the canvas does: the app starts, its window
    /// carries the XAML marks, a words edit of the XAML reaches the window (a restart: it builds again).
    [Fact]
    public async Task A_window_prototype_passes_its_trial_on_a_real_WPF_project()
    {
        var root = Path.Combine(Path.GetTempPath(), "czwtrial-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        var home = root + "-images";
        var protos = root + "-protos"; Directory.CreateDirectory(protos);
        CanvasPrototype.HomeOverride = protos;
        CanvasMirror? m = null;
        try
        {
            File.WriteAllText(Path.Combine(root, "Cz.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><Nullable>disable</Nullable></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(root, "App.xaml"), "<Application x:Class=\"Cz.App\" xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" StartupUri=\"MainWindow.xaml\"/>");
            File.WriteAllText(Path.Combine(root, "App.xaml.cs"), "namespace Cz; public partial class App : System.Windows.Application { }");
            File.WriteAllText(Path.Combine(root, "MainWindow.xaml"), Xaml);
            File.WriteAllText(Path.Combine(root, "MainWindow.xaml.cs"), "namespace Cz; public partial class MainWindow : System.Windows.Window { public MainWindow() { InitializeComponent(); } void Add_Click(object s, System.Windows.RoutedEventArgs e) { List.Items.Add(NewTask.Text); } void NewTask_KeyDown(object s, System.Windows.Input.KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Enter) List.Items.Add(NewTask.Text + \"!\"); } void Ask_Click(object s, System.Windows.RoutedEventArgs e) { new System.Windows.Window { Title = \"Sure?\", Width = 300, Height = 160, Owner = this, ShowActivated = false, Content = new System.Windows.Controls.TextBlock { Text = \"Really?\" } }.ShowDialog(); } }");
            File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n");
            CanvasMirror.Git(root, "init -q"); CanvasMirror.Git(root, "add -A");
            CanvasMirror.Git(root, "-c user.name=t -c user.email=t@t commit -qm first");

            m = CanvasMirror.Open(root, "w1", home);
            var p = CanvasPrototype.Parse("""
                { "name": "WPF app", "kind": "window", "detect": [ { "file": "*.csproj", "contains": "<UseWPF>true" } ], "run": "dotnet run",
                  "liveReload": false, "rebuild": "restart", "marks": [ ".xaml" ], "watch": [ ".xaml", ".cs" ], "buildError": "error (CS|MC)\\d{4}" }
                """, out var why);
            Assert.True(p != null, why);
            m.Prototype = p;
            m.MarkAll();
            Assert.Contains("AutomationProperties.ItemStatus=\"MainWindow.xaml:2\"", m.Read("MainWindow.xaml"));
            // a part the code names isn't taken out by hand (it wouldn't build); one only its handler's name shares a word with is
            var mx = m.Read("MainWindow.xaml")!;
            Assert.Equal("NewTask", m.NameInCode(mx, CanvasMirror.Find("MainWindow.xaml", mx, "MainWindow.xaml:3")!));
            Assert.Null(m.NameInCode(mx, CanvasMirror.Find("MainWindow.xaml", mx, "MainWindow.xaml:6")!));

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string url = "";
            async Task<JsonArray> Els() { try { return JsonNode.Parse(await http.GetStringAsync(url + "/state?e=-1"))?["els"] as JsonArray ?? new(); } catch { return new(); } }
            var trial = new PrototypeTrial
            {
                AppDir = m.AppDir,
                Serve = async () => url = await m.Serve(180),
                Open = _ => Task.CompletedTask,
                CountMarks = async () => (await Els()).Count(x => x?["m"] != null),
                PickText = async () => (await Els()).FirstOrDefault(x => x?["m"] != null && ((string?)x["n"])?.Length >= 2) is { } x ? ((string)x["m"]!, (string)x["n"]!) : null,
                TextOf = async mark => (string?)(await Els()).FirstOrDefault(x => (string?)x?["m"] == mark)?["n"],
                Read = m.Read,
                Write = (rel, t) => m.Write(rel, t),
                Rebuild = m.Rebuild,
                Wait = TimeSpan.FromSeconds(120),
            };
            var r = await trial.Run(p);
            Assert.True(r.Ok, r.Report);
            Assert.Contains("an edit of MainWindow.xaml reached the page", r.Report);
            Assert.DoesNotContain("(cz)", m.Read("MainWindow.xaml"));
            Assert.Equal(Xaml, CanvasMirror.Unmarked(m.Read("MainWindow.xaml")!));   // (the project's file: as it was)
        }
        finally
        {
            m?.Stop();
            CanvasPrototype.HomeOverride = null;
            try { foreach (var d in Directory.GetDirectories(home)) CanvasMirror.Discard(root, d); } catch { }
            foreach (var d in new[] { root, home, protos }) try { Directory.Delete(d, true); } catch { }
        }
    }

    /// A WinForms window (its UI in code: no marks) shown by its picture: the picture settles (nothing of the app's
    /// own blinks on it: the keyboard isn't the hidden app's), so an edit can be seen by look.
    [Fact]
    public async Task A_WinForms_window_settles_and_doesnt_keep_the_keyboard()
    {
        var d = Path.Combine(Path.GetTempPath(), "czwf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        Process? app = null; WindowBridge? bridge = null;
        try
        {
            File.WriteAllText(Path.Combine(d, "Cz.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>WinExe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(d, "Program.cs"), "ApplicationConfiguration.Initialize(); var f = new F { Text = \"Greeter\", ClientSize = new Size(500, 300) }; var l = new Label { Text = \"Hello there\", Location = new Point(20, 20), AutoSize = true }; var t = new TextBox { Text = \"Sam\", Location = new Point(20, 60), Width = 200 }; var b = new Button { Text = \"Greet\", Location = new Point(20, 100) }; b.Click += (_, _) => l.Text = \"Hi \" + t.Text; f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(b); f.AcceptButton = b; Application.Run(f); class F : Form { protected override bool ShowWithoutActivation => true; }");
            var pid = 0;
            bridge = WindowBridge.Start(new Random().Next(42000, 48000), () => pid);
            var psi = new ProcessStartInfo("cmd.exe", "/d /s /c \"dotnet run\"") { WorkingDirectory = d, UseShellExecute = false, CreateNoWindow = true };
            foreach (var (k, v) in bridge.InEnv()) psi.Environment[k] = v;   // (the canvas hook in it)
            app = Process.Start(psi)!;
            pid = app.Id;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var ready = false;
            for (var t = DateTime.UtcNow; DateTime.UtcNow - t < TimeSpan.FromSeconds(180) && !app.HasExited; await Task.Delay(500))
                if ((await http.GetAsync(bridge.Url + "/ready")).IsSuccessStatusCode) { ready = true; break; }
            Assert.True(ready, "no window");
            await Task.Delay(1500);
            byte[]? last = null; var changes = 0; var diffs = new System.Collections.Generic.List<string>();
            for (var i = 0; i < 10; i++)
            {
                await http.GetStringAsync(bridge.Url + "/state?e=0");
                var f = await http.GetByteArrayAsync(bridge.Url + "/frame");
                if (last != null && !f.AsSpan().SequenceEqual(last))
                {
                    changes++;
                    using var a = new System.Drawing.Bitmap(new MemoryStream(last)); using var b = new System.Drawing.Bitmap(new MemoryStream(f));
                    int n = 0, x0 = 9999, y0 = 9999, x1 = 0, y1 = 0;
                    for (var y = 0; y < Math.Min(a.Height, b.Height); y++) for (var x = 0; x < Math.Min(a.Width, b.Width); x++)
                        if (a.GetPixel(x, y) != b.GetPixel(x, y)) { n++; x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
                    diffs.Add($"{n} px in {x0},{y0}-{x1},{y1} ({a.Width}x{a.Height} vs {b.Width}x{b.Height})");
                }
                last = f;
                await Task.Delay(300);
            }
            Assert.True(changes == 0, "the picture kept changing: " + string.Join("; ", diffs));
            GetWindowThreadProcessId(GetForegroundWindow(), out var fgPid);
            Assert.NotEqual(bridge.Window(), GetForegroundWindow());
            // typed into (the caret at the box's end), Enter: the form's default button, the app never in front meanwhile
            uint appPid = 0; GetWindowThreadProcessId(bridge.Window(), out appPid);
            var tookIt = false; var watching = true;
            var watch = Task.Run(async () => { while (watching) { GetWindowThreadProcessId(GetForegroundWindow(), out var fp); if (fp == appPid) tookIt = true; await Task.Delay(10); } });
            var els = JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!["els"]!.AsArray();
            var box = els.First(x => (bool?)x!["ed"] == true)!;
            await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "click", "k": "{{box["k"]}}" }"""));
            foreach (var k in new[] { " ", "X", "Enter" })
                await http.PostAsync(bridge.Url + "/act", new StringContent($$"""{ "a": "key", "key": "{{k}}" }"""));
            var said = "";
            for (var i = 0; i < 20 && !said.Contains("Hi Sam X"); i++)
            {
                await Task.Delay(300);
                said = string.Join(" | ", JsonNode.Parse(await http.GetStringAsync(bridge.Url + "/state?e=-1"))!["els"]!.AsArray().Select(x => (string?)x!["n"]));
            }
            watching = false; await watch;
            Assert.True(said.Contains("Hi Sam X"), "Enter didn't press the default button with the typed words: " + said);
            Assert.False(tookIt, "the app took the keyboard while typed into");
        }
        finally
        {
            bridge?.Dispose();
            if (app is { HasExited: false }) Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {app.Id}") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000);
            try { Directory.Delete(d, true); } catch { }
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    static System.Drawing.Rectangle Rect(IntPtr h) { GetWindowRect(h, out var r); return System.Drawing.Rectangle.FromLTRB(r.L, r.T, r.Rt, r.B); }
    struct WinRect { public int L, T, Rt, B; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out WinRect r);
}
