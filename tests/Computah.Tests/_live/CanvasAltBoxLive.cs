using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Computah.Tests;

/// Holding Alt shows the box of the part under the pointer (with its name), following the pointer; letting Alt go hides
/// it (and opens the chat about that part, as before). Trusted input through DevTools, off-screen. COMPUTAH_LIVE=1.
public class CanvasAltBoxLive
{
    [Fact]
    public void Holding_Alt_shows_the_hovered_parts_box()
    {
        if (!CanvasMouse.Live) return;
        var r = CanvasMouse.Run("""
            <div style="padding:40px">
              <h1 id="t" style="margin:0 0 20px">Title here</h1>
              <button id="b" style="width:160px;height:40px">Press me</button>
            </div>
            """, async m =>
        {
            Task Cdp(string method, object a) => m.W.Core!.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(a));
            async Task<string> Js(string s) { var raw = await m.W.Eval(s); return raw == null ? "" : raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw)! : raw; }
            const string Box = "(() => { const b = document.getElementById('__cz_altbox'); if (!b || b.style.display === 'none') return 'none'; const r = b.getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top) + ',' + Math.round(r.width) + ',' + Math.round(r.height) + ' ' + b.firstChild.textContent; })()";
            const string Rect = "(id => { const r = document.getElementById(id).getBoundingClientRect(); return Math.round(r.left) + ',' + Math.round(r.top) + ',' + Math.round(r.width) + ',' + Math.round(r.height); })";
            var res = new System.Text.StringBuilder();
            var bRect = await Js(Rect + "('b')"); var tRect = await Js(Rect + "('t')");
            var bx = bRect.Split(','); var tx = tRect.Split(',');
            await m.Move(double.Parse(bx[0]) + 20, double.Parse(bx[1]) + 10);
            res.Append("before Alt: " + await Js(Box) + "\n");
            await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key = "Alt", code = "AltLeft", windowsVirtualKeyCode = 18, modifiers = 1 });
            await Task.Delay(100);
            res.Append("Alt on the button: " + await Js(Box) + " | button " + bRect + "\n");
            // moving with Alt held: the box follows
            await m.Move(double.Parse(tx[0]) + 10, double.Parse(tx[1]) + 10, "alt");
            await Task.Delay(100);
            res.Append("Alt on the title: " + await Js(Box) + " | title " + tRect + "\n");
            await m.Shot("altbox");
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key = "Alt", code = "AltLeft", windowsVirtualKeyCode = 18 });
            await Task.Delay(150);
            res.Append("Alt let go: " + await Js(Box) + "\n");
            return res.ToString();
        });
        var lines = r.Split('\n');
        Assert.True(lines[0].EndsWith("none"), r);
        Assert.Contains("button \"Press me\"", lines[1]);
        Assert.StartsWith("Alt on the button: " + lines[1].Split(" | button ")[1].Trim(), lines[1].Replace(" button \"Press me\"", ""));
        Assert.Contains("h1 \"Title here\"", lines[2]);
        Assert.StartsWith("Alt on the title: " + lines[2].Split(" | title ")[1].Trim(), lines[2].Replace(" h1 \"Title here\"", ""));
        Assert.EndsWith("none", lines[3].Trim());
    }
}
