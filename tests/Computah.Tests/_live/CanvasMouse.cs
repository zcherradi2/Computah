using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Drives a canvas the way a person does: real (trusted) mouse and key input through the browser's input pipeline
/// (DevTools Input.dispatch*, no OS cursor involved), and screenshots of what it looks like. Off-screen window.
/// Shots go to %COMPUTAH_SHOTS% (or the temp folder). COMPUTAH_LIVE=1 only.
public sealed class CanvasMouse
{
    public CanvasWindow W { get; }
    public string Path { get; }
    readonly string shots;
    CanvasMouse(CanvasWindow w, string path) { W = w; Path = path; shots = Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? System.IO.Path.GetTempPath(); Directory.CreateDirectory(shots); }

    public static bool Live => Environment.GetEnvironmentVariable("COMPUTAH_LIVE") == "1";

    /// Opens a canvas on this HTML (a whole document or a body), runs the script, closes it. Returns the script's result.
    public static string Run(string html, Func<CanvasMouse, Task<string>> act, int width = 1000, int height = 700, Action<string>? before = null)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "computah-mouse-" + Guid.NewGuid().ToString("N")[..6] + ".html");
        File.WriteAllText(path, html.TrimStart().StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ? html : CanvasBoard.EmptyPage("Mouse").Replace("<body></body>", "<body>" + html + "</body>"));
        before?.Invoke(path);
        string result = "", error = "";
        var t = new Thread(() =>
        {
            var win = new CanvasWindow(new CanvasRef { Id = "m", Title = "Mouse", Path = path })
            { Left = -4000, Top = -4000, Width = width, Height = height, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, ShowActivated = false };
            async void Go()
            {
                try
                {
                    win.Show();
                    for (int i = 0; i < 80 && await win.Eval("typeof __czApi") != "\"object\""; i++) await Task.Delay(150);
                    await Task.Delay(300);
                    result = await act(new CanvasMouse(win, path));
                }
                catch (Exception ex) { error = ex.ToString(); }
                finally { win.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            }
            Dispatcher.CurrentDispatcher.BeginInvoke(Go);
            Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(120_000);
        foreach (var f in Directory.GetFiles(System.IO.Path.GetTempPath(), System.IO.Path.GetFileNameWithoutExtension(path) + "*")) try { File.Delete(f); } catch { }
        Assert.True(error == "", error);
        return result;
    }

    static int Mods(string mods) => (mods.Contains("alt") ? 1 : 0) | (mods.Contains("ctrl") ? 2 : 0) | (mods.Contains("shift") ? 8 : 0);

    Task Cdp(string method, object args) => W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));

    public async Task Move(double x, double y, string mods = "", bool pressed = false) =>
        await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, modifiers = Mods(mods), button = pressed ? "left" : "none", buttons = pressed ? 1 : 0 });
    public async Task Down(double x, double y, string mods = "", int clicks = 1) =>
        await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, modifiers = Mods(mods), button = "left", buttons = 1, clickCount = clicks });
    public async Task Up(double x, double y, string mods = "", int clicks = 1) =>
        await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, modifiers = Mods(mods), button = "left", buttons = 0, clickCount = clicks });

    /// A drag in small steps, like a hand: press, move along the way, release.
    public async Task Drag(double x0, double y0, double x1, double y1, string mods = "", int steps = 12)
    {
        await Move(x0, y0); await Down(x0, y0, mods);
        for (int i = 1; i <= steps; i++) { await Move(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps, mods, pressed: true); await Task.Delay(16); }
        await Up(x1, y1, mods);
        await Task.Delay(120);
    }

    public async Task Click(double x, double y, string mods = "") { await Move(x, y, mods); await Down(x, y, mods); await Up(x, y, mods); await Task.Delay(80); }
    public async Task DoubleClick(double x, double y) { await Click(x, y); await Down(x, y, "", 2); await Up(x, y, "", 2); await Task.Delay(120); }

    public async Task Key(string key, string mods = "", string? code = null, int vk = 0)
    {
        if (key == "Enter" && mods == "") await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key, code = code ?? key, windowsVirtualKeyCode = vk, text = "\r" });   // real Enter (submits forms)
        else await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
        await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code = code ?? key, modifiers = Mods(mods), windowsVirtualKeyCode = vk });
        await Task.Delay(60);
    }
    public Task Type(string text) => Cdp("Input.insertText", new { text });

    /// The page's view-relative box of the first element matching the selector: (x, y, w, h).
    public async Task<(double x, double y, double w, double h)> Box(string selector)
    {
        var raw = await W.Eval($"(() => {{ const r = document.querySelector({JsonSerializer.Serialize(selector)}).getBoundingClientRect(); return [r.left, r.top, r.width, r.height].join(','); }})()");
        var p = JsonSerializer.Deserialize<string>(raw!)!.Split(',').Select(double.Parse).ToArray();
        return (p[0], p[1], p[2], p[3]);
    }

    public async Task<string> Js(string script) { var raw = await W.Eval(script); return raw == null ? "" : raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw)! : raw; }

    /// A screenshot of the canvas as it looks now, saved as <name>.png in the shots folder. Returns its path.
    public async Task<string> Shot(string name)
    {
        await Task.Delay(150);
        var file = System.IO.Path.Combine(shots, name + ".png");
        using (var fs = File.Create(file)) await W.Core!.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs);
        return file;
    }
}
