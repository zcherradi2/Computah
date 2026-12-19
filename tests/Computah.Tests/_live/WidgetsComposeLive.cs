using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Widgets with the person's chosen agent arranging them, on real pages, on the real screen (COMPUTAH_LIVE=1 and
/// WIDGETS_OUT=<folder>): each page's prompt, answer and a picture of the screen once the layout has glided in.
[Collection("browser widgets")]
public class WidgetsComposeLive
{
    [Fact]
    public async Task The_chosen_agent_arranges_real_pages()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("WIDGETS_OUT") is not { Length: > 0 } outDir) return;
        Directory.CreateDirectory(outDir);
        // the person's own choice of agent (copies: the tests' data folder stays the tests')
        var real = Path.GetDirectoryName(Paths.Workspace)!;
        foreach (var f in new[] { "settings.json", "apis.json", "keys.dat" })
            if (File.Exists(Path.Combine(real, f))) File.Copy(Path.Combine(real, f), Path.Combine(Db.DataDir, f), true);
        var agent = AgentCall.Chosen();
        Assert.NotNull(agent);
        var log = new StringBuilder($"agent: {agent!.Name} ({agent.Id}), model {AgentCall.ModelFor(agent, Roles.Tasks, Settings.Load())}\n");
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = false;
        var sites = (Environment.GetEnvironmentVariable("WIDGETS_SITES") ?? "news.ycombinator.com,en.wikipedia.org/wiki/Morocco").Split(',');
        try
        {
            var n = 0;
            foreach (var site in sites)
            {
                n++;
                string? prompt = null, answer = null; var took = TimeSpan.Zero;
                BrowserWindow.Composer = async (p, imgs) =>
                {
                    prompt = p;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    answer = await AgentCall.AskWithImagesAsync(agent, p, imgs, Roles.Tasks, 4000, "widget layout (live test)");
                    took = sw.Elapsed;
                    return answer;
                };
                await BrowserWindow.OpenForAgent(site, n > 1);
                await ui.InvokeAsync(() => { var b = BrowserWindow.Current!; b.WindowState = System.Windows.WindowState.Maximized; b.Activate(); });
                await Task.Delay(4000);   // the page settles
                await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
                await Task.Delay(2500);   // the glide, the frames
                var names = await ui.InvokeAsync(() => BrowserWindow.Current!.Widgets.Select(m => m.HeaderText).ToArray());
                var placed = await ui.InvokeAsync(() => BrowserWindow.Current!.LastPlaced?.Select(r => $"{r.X:0},{r.Y:0} {r.Width:0}×{r.Height:0}").ToArray());
                log.Append($"\n===== {site} ({took.TotalSeconds:0.0}s)\nfound: {await ui.InvokeAsync(() => BrowserWindow.Current!.LastWidgets?.Count)}\nwidgets now: {string.Join(" | ", names)}\nplaced: {string.Join(" | ", placed ?? [])}\n--- answer\n{answer}\n");
                File.WriteAllText(Path.Combine(outDir, $"{n}-prompt.txt"), prompt ?? "(no prompt)");
                Shot(Path.Combine(outDir, $"{n}-screen.png"));
                await ui.InvokeAsync(() => BrowserWindow.Current!.ToggleWidgets()).Task.Unwrap();
            }
        }
        finally
        {
            File.WriteAllText(Path.Combine(outDir, "log.txt"), log.ToString());
            await ui.InvokeAsync(() => BrowserWindow.Current?.Close());
            BrowserWindow.Composer = null;
        }
    }

    static void Shot(string file)
    {
        var b = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        using var bmp = new System.Drawing.Bitmap(b.Width, b.Height);
        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size);
        bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
    }
}
