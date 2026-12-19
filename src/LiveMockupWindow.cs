using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Assist;

/// An imagination in LIVE mode (double-click its picture, or "Make it live"): the real page in WebView2, so hover
/// effects, animations and inputs work. Normally imaginations are pictures (MockupWindow, drawn by MockupRenderer);
/// this one takes over at the same place while the person uses it and closes when they click away. Drag anywhere to
/// move, the bottom-right corner to resize; its background is a capture of what's under it.
public sealed class LiveMockupWindow : Window
{
    public string Id { get; }
    public string Html { get; private set; }
    public string? Label { get; private set; }
    /// Where it is, in physical screen pixels.
    public Rectangle PxRect { get; private set; }
    /// The person moved or resized it (the agent's coordinates no longer win when it sends this id again).
    public bool MovedByUser { get; private set; }
    public bool ResizedByUser { get; private set; }
    /// Changed since the agent was last told where the mockups are.
    public bool Dirty { get; set; } = true;

    public event Action<LiveMockupWindow>? RemoveRequested;
    public event Action? RemoveAllRequested;
    public event Action? HideAllRequested;
    /// "Chat about this": the person wants to talk to the session about this imagination.
    public event Action<LiveMockupWindow>? ChatRequested;
    /// Not closed yet (it may still be loading).
    public bool IsLoadedOrPending => !isClosed;
    bool isClosed;
    public event Action<LiveMockupWindow>? Changed;
    /// The Computah face on its hover bar: a mini chat about this imagination.
    public event Action<LiveMockupWindow>? MiniChatRequested;

    readonly WebView2 web = new();
    IntPtr hwnd;
    bool ready, dragging;

    // our script in every page: drag to move, the bottom-right corner to resize, right-click for the menu, an outline on hover
    const string Chrome = """
        (() => {
          const E = 14;
          addEventListener('mousedown', e => {
            if (e.button !== 0) return;
            const tool = e.target && e.target.closest ? e.target.closest('#__computah_tools button') : null;
            if (tool) { e.preventDefault(); chrome.webview.postMessage(tool.dataset.a); return; }
            // live mode is for using it: fields take the click (focus, caret, selection), everything else drags
            if (e.target && e.target.closest && e.target.closest('input,textarea,select,option,[contenteditable]:not([contenteditable="false"])')) return;
            e.preventDefault();
            const corner = innerWidth - e.clientX < E && innerHeight - e.clientY < E;
            chrome.webview.postMessage(corner ? 'resize' : 'move');
          }, true);
          addEventListener('contextmenu', e => { e.preventDefault(); chrome.webview.postMessage('menu'); }, true);
          addEventListener('DOMContentLoaded', () => {
            const s = document.createElement('style');
            s.textContent = 'html:hover{outline:1px dashed rgba(92,225,255,.95);outline-offset:-1px}' +
              '#__computah_grip{position:fixed;right:2px;bottom:2px;width:8px;height:8px;border-right:2px solid rgba(92,225,255,.95);' +
              'border-bottom:2px solid rgba(92,225,255,.95);pointer-events:none;display:none;z-index:2147483647}' +
              'html:hover #__computah_grip{display:block}' +
              '#__computah_tools{position:fixed;top:3px;right:3px;display:none;gap:3px;z-index:2147483647}' +
              'html:hover #__computah_tools{display:flex}' +
              '#__computah_tools button{all:unset;box-sizing:border-box;width:20px;height:20px;border-radius:10px;background:rgba(28,30,40,.94);' +
              'border:1px solid rgba(92,225,255,.75);display:flex;align-items:center;justify-content:center;cursor:pointer;' +
              'color:#ECECEE;font:600 11px "Segoe UI",sans-serif;line-height:1}' +
              '#__computah_tools button:hover{background:#2c3140;border-color:#5CE1FF}' +
              '#__computah_tools img{width:15px;height:15px;pointer-events:none}';
            document.head.appendChild(s);
            const g = document.createElement('div'); g.id = '__computah_grip'; document.body.appendChild(g);
            // on hover: the Computah face (talk about it) and x (remove it)
            const t = document.createElement('div'); t.id = '__computah_tools';
            const face = '__FACE__';
            t.innerHTML = '<button data-a="chat" title="Talk about this imagination">' + (face ? '<img src="' + face + '">' : 'C') + '</button>' +
                          '<button data-a="remove" title="Remove this imagination">\u2715</button>';
            document.body.appendChild(t);
          });
        })();
        """;

    public LiveMockupWindow(string id, string html, string? label, Rectangle px)
    {
        Id = id;
        Html = html;
        Label = label;
        PxRect = px;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000; Top = -32000; Width = 10; Height = 10;
        Title = "Computah mockup (live): " + (label ?? id);
        // live while the person uses it: clicking anywhere else turns it back into a picture
        Deactivated += (_, _) => { if (!menuOpen && !dragging) Dispatcher.BeginInvoke(() => { if (!IsActive && !isClosed) Close(); }); };
        Background = System.Windows.Media.Brushes.Transparent;
        web.DefaultBackgroundColor = System.Drawing.Color.Transparent;
        Content = web;
        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Place(PxRect);
        };
        // after OwnWindows' class handler (which hides Computah's windows from captures): mockups stay in screenshots
        Loaded += async (_, _) =>
        {
            Native.SetCaptureExcluded(hwnd, false);
            await Init();
        };
    }

    /// The WebView2 environment, one per UI thread (WebView2 objects belong to the thread that made them; the app
    /// has one UI thread, tests have several).
    internal static Task<CoreWebView2Environment> Env()
    {
        var key = System.Windows.Threading.Dispatcher.CurrentDispatcher;   // not the thread id: ids are reused
        lock (envs)
        {
            // the first UI thread (the app's only one) uses the usual folder; another thread (tests) gets its own, so two
            // threads never share one browser's data
            if (!envs.TryGetValue(key, out var e))
                envs[key] = e = CoreWebView2Environment.CreateAsync(null, Path.Combine(Db.DataDir, envs.Count == 0 ? "webview2" : $"webview2-{envs.Count}"));
            return e;
        }
    }
    static readonly System.Collections.Generic.Dictionary<System.Windows.Threading.Dispatcher, Task<CoreWebView2Environment>> envs = new();

    async Task Init()
    {
        try
        {
            await web.EnsureCoreWebView2Async(await Env());
            var c = web.CoreWebView2;
            c.Settings.AreDevToolsEnabled = false;
            c.Settings.AreDefaultContextMenusEnabled = false;
            c.Settings.IsStatusBarEnabled = false;
            c.Settings.IsZoomControlEnabled = false;
            c.Settings.AreBrowserAcceleratorKeysEnabled = false;
            // a design, not a browser: no following links, no popups, no downloads
            c.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && e.Uri != "about:blank") e.Cancel = true; };
            c.NewWindowRequested += (_, e) => e.Handled = true;
            c.DownloadStarting += (_, e) => e.Cancel = true;
            c.WebMessageReceived += (_, e) => OnMessage(e.TryGetWebMessageAsString());
            c.NavigationCompleted += async (_, _) => await RefreshBackground();
            await c.AddScriptToExecuteOnDocumentCreatedAsync(Chrome.Replace("__FACE__", FaceUri()));
            ready = true;
            c.NavigateToString(Page(Html));
        }
        catch (Exception ex)
        {
            Paths.Log("mockup: WebView2 failed: " + ex.Message);
            Content = new TextBlock
            {
                Text = "Mockups need the Microsoft Edge WebView2 Runtime (it comes with Windows 11).",
                TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(8),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x30, 0x20, 0x20)),
            };
        }
    }

    /// The agent's HTML in a page whose own background is transparent (the window shows what's under it).
    internal static string Page(string html) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><style>html,body{margin:0;padding:0;width:100%;height:100%;overflow:hidden;" +
        "background-color:transparent}html{background-repeat:no-repeat;background-size:100% 100%}*{box-sizing:border-box}</style></head>" +
        "<body>" + LocalImages(html) + "</body></html>";

    // an image file the agent saved (in its workspace or the temp folder), named by its path in src="…" or url(…):
    // embedded when shown, so the agent never writes out base64 (thousands of tokens) and the conversation keeps
    // only the short path
    static readonly System.Text.RegularExpressions.Regex LocalImage = new(
        @"(?<pre>\bsrc\s*=\s*|url\(\s*)(?<q>[""']?)(?:file:///?)?(?<p>[A-Za-z]:[\\/][^""'()<>]+?\.(?:png|jpe?g|gif|webp|svg|bmp|ico))\k<q>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static string LocalImages(string html) => LocalImage.Replace(html, m =>
    {
        try
        {
            var full = System.IO.Path.GetFullPath(System.Uri.UnescapeDataString(m.Groups["p"].Value));
            var roots = new[] { Paths.Workspace, System.IO.Path.GetTempPath() }.Select(BuiltinSession.Full);
            if (!BuiltinSession.Under(full, roots) || !System.IO.File.Exists(full)) return m.Value;
            var bytes = System.IO.File.ReadAllBytes(full);
            if (bytes.Length > 8_000_000) return m.Value;
            var ext = System.IO.Path.GetExtension(full).ToLowerInvariant().TrimStart('.');
            var type = ext switch { "jpg" or "jpeg" => "image/jpeg", "svg" => "image/svg+xml", "ico" => "image/x-icon", _ => "image/" + ext };
            var q = m.Groups["q"].Value.Length > 0 ? m.Groups["q"].Value : "\"";
            return m.Groups["pre"].Value + q + "data:" + type + ";base64," + System.Convert.ToBase64String(bytes) + q;
        }
        catch { return m.Value; }
    });

    /// New content from the agent (same id). Position and size follow the agent only until the person changes them.
    public void Update(string html, string? label, Rectangle? px)
    {
        Label = label ?? Label;
        if (px is { } r)
        {
            var next = new Rectangle(MovedByUser ? PxRect.X : r.X, MovedByUser ? PxRect.Y : r.Y,
                                     ResizedByUser ? PxRect.Width : r.Width, ResizedByUser ? PxRect.Height : r.Height);
            Place(next);
        }
        Dirty = true;
        if (html == Html) return;
        Html = html;
        if (ready) web.CoreWebView2?.NavigateToString(Page(html));
    }

    void Place(Rectangle r)
    {
        PxRect = new Rectangle(r.X, r.Y, Math.Max(16, r.Width), Math.Max(12, r.Height));
        if (hwnd != IntPtr.Zero)
            Native.SetWindowPos(hwnd, IntPtr.Zero, PxRect.X, PxRect.Y, PxRect.Width, PxRect.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    /// Paints what's under the window as the page's background: the window leaves captures for a moment.
    async Task RefreshBackground()
    {
        if (!ready || hwnd == IntPtr.Zero || web.CoreWebView2 == null) return;
        string? b64 = null;
        try
        {
            Native.SetCaptureExcluded(hwnd, true);
            await Task.Delay(80);   // the compositor applies it on its next frames
            var r = PxRect;
            b64 = await Task.Run(() =>
            {
                using var bmp = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size);
                using var ms = new MemoryStream();
                var codec = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
                using var p = new EncoderParameters(1);
                p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
                bmp.Save(ms, codec, p);
                return Convert.ToBase64String(ms.ToArray());
            });
        }
        catch (Exception ex) { Paths.Log("mockup background: " + ex.Message); }
        finally { if (hwnd != IntPtr.Zero) Native.SetCaptureExcluded(hwnd, false); }
        if (b64 == null || web.CoreWebView2 == null) return;
        try { await web.CoreWebView2.ExecuteScriptAsync($"document.documentElement.style.backgroundImage=\"url(data:image/jpeg;base64,{b64})\""); }
        catch { }
    }

    void OnMessage(string? msg)
    {
        switch (msg)
        {
            case "move": StartDrag(resize: false); break;
            case "resize": StartDrag(resize: true); break;
            case "menu": ShowMenu(); break;
            case "chat": MiniChatRequested?.Invoke(this); break;
            case "remove": RemoveRequested?.Invoke(this); break;
        }
    }

    /// Runs a script in the page (tests).
    internal async Task<string?> Eval(string script)
    {
        if (!ready || web.CoreWebView2 == null) return null;
        try { return await web.CoreWebView2.ExecuteScriptAsync(script); } catch { return null; }
    }

    /// A picture of the page (tests).
    internal async Task Snapshot(string path)
    {
        if (web.CoreWebView2 == null) return;
        using var f = File.Create(path);
        await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f);
    }

    static string? faceUri;

    /// Computah's face as a small PNG data URI, for the hover bar.
    static string FaceUri()
    {
        if (faceUri != null) return faceUri;
        try
        {
            if (DockWindow.LoadFace() is System.Windows.Media.Imaging.BitmapSource src)
            {
                var scaled = new System.Windows.Media.Imaging.TransformedBitmap(src,
                    new System.Windows.Media.ScaleTransform(32.0 / src.PixelWidth, 32.0 / src.PixelHeight));
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(scaled));
                using var ms = new MemoryStream();
                enc.Save(ms);
                faceUri = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
            }
        }
        catch (Exception ex) { Paths.Log("mockup face: " + ex.Message); }
        return faceUri ??= "";
    }

    /// Follows the pointer while the left button is held (WebView2 has the mouse: polled, not mouse events).
    void StartDrag(bool resize)
    {
        if (dragging) return;
        dragging = true;
        Native.GetCursorPos(out var start);
        var from = PxRect;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += async (_, _) =>
        {
            Native.GetCursorPos(out var now);
            int dx = now.X - start.X, dy = now.Y - start.Y;
            Place(resize ? new Rectangle(from.X, from.Y, from.Width + dx, from.Height + dy)
                         : new Rectangle(from.X + dx, from.Y + dy, from.Width, from.Height));
            if (Native.IsDown(0x01 /* VK_LBUTTON */)) return;
            timer.Stop();
            dragging = false;
            if (PxRect == from) return;   // a plain click
            if (resize) ResizedByUser = true; else MovedByUser = true;
            Dirty = true;
            Changed?.Invoke(this);
            await RefreshBackground();
        };
        timer.Start();
    }

    bool menuOpen;

    void ShowMenu()
    {
        var menu = new ContextMenu();
        menuOpen = true;
        menu.Closed += (_, _) => menuOpen = false;
        void Item(string header, Action a) { var m = new MenuItem { Header = header }; m.Click += (_, _) => a(); menu.Items.Add(m); }
        menu.Items.Add(new MenuItem { Header = "Imagination: " + (Label ?? Id), IsEnabled = false });
        Item("Chat about this", () => ChatRequested?.Invoke(this));
        Item("Done (back to a picture)", Close);
        Item("Copy its HTML", () => { try { Clipboard.SetText(Html); } catch { } });
        Item("Refresh what's behind it", () => _ = RefreshBackground());
        menu.Items.Add(new Separator());
        Item("Hide all imaginations", () => HideAllRequested?.Invoke());
        Item("Remove", () => RemoveRequested?.Invoke(this));
        Item("Remove all imaginations", () => RemoveAllRequested?.Invoke());
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        isClosed = true;
        base.OnClosed(e);
        try { web.Dispose(); } catch { }
    }
}
