using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// Draws imaginations into pictures: a small pool of hidden WebView2 browsers (off-screen) that load an
/// imagination's page at its size and capture it, transparency kept. Imaginations on screen are then plain
/// windows showing that picture (MockupWindow): a few browsers for any number of them. UI thread only.
static class MockupRenderer
{
    const int PoolSize = 2;

    sealed class Worker
    {
        public required Window Window;
        public required WebView2 Web;
        public bool Busy;
        public bool Closed;
        public Task? Ready;
    }

    sealed record Job(string Html, int W, int H, bool Background, TaskCompletionSource<BitmapSource?> Done);

    static readonly List<Worker> workers = new();
    internal static int Workers => workers.Count;
    static readonly List<Job> jobs = new();   // imaginations on screen first, then background work (history thumbnails)

    /// The page drawn at w×h physical pixels (null when it couldn't be).
    public static Task<BitmapSource?> Render(string html, int w, int h, bool background = false)
    {
        var job = new Job(html, Math.Clamp(w, 8, 4096), Math.Clamp(h, 8, 4096), background, new(TaskCreationOptions.RunContinuationsAsynchronously));
        int at = background ? jobs.Count : jobs.FindIndex(j => j.Background);   // ahead of all background work
        jobs.Insert(at < 0 ? jobs.Count : at, job);
        Pump();
        return job.Done.Task;
    }

    static void Pump()
    {
        // a renderer that was closed, or belongs to a UI thread that has ended, can't draw any more: replace it
        workers.RemoveAll(x => x.Closed || x.Window.Dispatcher != System.Windows.Threading.Dispatcher.CurrentDispatcher ||
                               x.Window.Dispatcher.HasShutdownStarted);
        while (jobs.Count > 0)
        {
            var worker = workers.FirstOrDefault(x => !x.Busy);
            if (worker == null)
            {
                if (workers.Count >= PoolSize) return;   // all busy: the next free one takes the next job
                worker = NewWorker();
            }
            worker.Busy = true;
            var next = jobs[0];
            jobs.RemoveAt(0);
            _ = Run(worker, next);
        }
    }

    /// Closes the renderers of this thread (tests end their UI threads; the app keeps its own for good).
    internal static void Shutdown()
    {
        foreach (var w in workers.Where(x => x.Window.Dispatcher == System.Windows.Threading.Dispatcher.CurrentDispatcher).ToList())
        {
            try { w.Web.Dispose(); } catch { }
            try { w.Window.Close(); } catch { }
            workers.Remove(w);
        }
    }

    static Worker NewWorker()
    {
        var web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
        var win = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, Width = 100, Height = 100,
            Title = "Computah renderer", Content = web, Background = Brushes.Transparent,
        };
        var w = new Worker { Window = win, Web = web };
        win.Closed += (_, _) => w.Closed = true;
        win.Show();
        w.Ready = Init(w);
        workers.Add(w);
        return w;
    }

    static async Task Init(Worker w)
    {
        await w.Web.EnsureCoreWebView2Async(await LiveMockupWindow.Env());
        var c = w.Web.CoreWebView2;
        c.Settings.AreDevToolsEnabled = false;
        c.Settings.AreDefaultContextMenusEnabled = false;
        c.Settings.IsStatusBarEnabled = false;
        c.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && e.Uri != "about:blank") e.Cancel = true; };
        c.NewWindowRequested += (_, e) => e.Handled = true;
        c.DownloadStarting += (_, e) => e.Cancel = true;
    }

    static async Task Run(Worker w, Job job)
    {
        BitmapSource? result = null;
        try
        {
            await w.Ready!;
            // the viewport at the picture's size (the window's DIPs on the monitor it is on)
            double dpi = VisualTreeHelper.GetDpi(w.Window).DpiScaleX;
            w.Window.Width = job.W / dpi;
            w.Window.Height = job.H / dpi;
            w.Window.UpdateLayout();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult();
            w.Web.CoreWebView2.NavigationCompleted += Done;
            try
            {
                w.Web.CoreWebView2.NavigateToString(LiveMockupWindow.Page(job.Html));
                await Task.WhenAny(loaded.Task, Task.Delay(5000));
            }
            finally { w.Web.CoreWebView2.NavigationCompleted -= Done; }
            await Task.Delay(60);   // fonts and the first paint
            using var ms = new MemoryStream();
            var capture = w.Web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            if (await Task.WhenAny(capture, Task.Delay(8000)) != capture)
            {
                // a page that never paints (a runaway script): this renderer is dropped, a fresh one takes the next job
                Paths.Log("mockup render: a page didn't finish drawing in 8 s; that renderer is replaced");
                w.Closed = true;
                try { w.Web.Dispose(); w.Window.Close(); } catch { }
                return;
            }
            ms.Position = 0;
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            result = frame;
        }
        catch (Exception ex) { Paths.Log("mockup render: " + ex.Message); }
        finally
        {
            w.Busy = false;
            job.Done.TrySetResult(result);
            Pump();
        }
    }
}
