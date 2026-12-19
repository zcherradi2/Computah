using System.IO;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// What the widget script finds on a real page, and why (PROBE_URL, WIDGETS_OUT): the widgets and the video's path.
[Collection("browser widgets")]
public class WidgetsProbeLive
{
    [Fact]
    public async Task Probe()
    {
        if (Environment.GetEnvironmentVariable("PROBE_URL") is not { Length: > 0 } url || Environment.GetEnvironmentVariable("WIDGETS_OUT") is not { Length: > 0 } outDir) return;
        Directory.CreateDirectory(outDir);
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); });
        t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        try
        {
            await BrowserWindow.OpenForAgent(url, false);
            await ui.InvokeAsync(() => { BrowserWindow.Current!.Width = 1920; BrowserWindow.Current!.Height = 1040; });
            await Task.Delay(9000);
            var js = BrowserWindow.WidgetScript + """
                ;(() => {
                  const out = { widgets: __czWidgets.detect() };
                  const v = document.querySelector('video');
                  if (v) {
                    const path = [];
                    for (let n = v; n && n !== document.body; n = n.parentElement) {
                      const r = n.getBoundingClientRect(), s = getComputedStyle(n);
                      path.push(`${n.tagName.toLowerCase()}${n.id ? '#' + n.id : ''}.${(n.className && n.className.baseVal === undefined ? n.className : '').toString().split(' ').slice(0,2).join('.')} ${Math.round(r.width)}x${Math.round(r.height)} disp=${s.display} vis=${s.visibility} op=${s.opacity}`);
                    }
                    out.video = path;
                  }
                  out.why = (window.__probeSels || ['#primary-inner','#primary-inner > *','#below','#mwAQ','#bodyContent']).flatMap(s => [...document.querySelectorAll(s)].slice(0,6).map(e => [s, e.tagName + '#' + e.id, __czWidgets.why(s.endsWith('*') ? null : s)]));
                  out.media = [...document.querySelectorAll('#primary-inner video, #primary-inner canvas, #primary-inner iframe')].map(v => { const q = v.getBoundingClientRect(), s = getComputedStyle(v); return v.tagName + '#' + v.id + '.' + v.className + ' ' + Math.round(q.x) + ',' + Math.round(q.y) + ' ' + Math.round(q.width) + 'x' + Math.round(q.height) + ' ' + s.display + ' ' + s.visibility + ' ' + s.opacity; });
                  out.vw = innerWidth; out.vh = innerHeight;
                  return out;
                })()
                """;
            var r = await ui.InvokeAsync(() => BrowserWindow.Current!.EvalForTest(js)).Task.Unwrap();
            File.WriteAllText(Path.Combine(outDir, "probe.json"), r);
        }
        finally { await ui.InvokeAsync(() => BrowserWindow.Current?.Close()); }
    }
}
