using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A visual tour of the canvas by mouse, with screenshots at each step (read them to see what the user sees).
[Collection("webview2")]
public class CanvasTourLive
{
    internal const string Landing = """
        <!doctype html><html><head><meta charset="utf-8"><title>Landing</title>
        <style id="cz-styles">
        :root{--brand:#4f46e5;--ink:#111827;--muted:#6b7280}
        body{margin:0;font:16px/1.5 'Segoe UI',system-ui,sans-serif;color:var(--ink);background:#f8fafc}
        header{display:flex;align-items:center;justify-content:space-between;padding:16px 40px;background:#fff;border-bottom:1px solid #e5e7eb}
        nav{display:flex;gap:20px} nav a{color:var(--muted);text-decoration:none}
        .hero{padding:56px 40px;max-width:760px} .hero h1{font-size:40px;margin:0 0 12px}
        .btn{display:inline-block;background:var(--brand);color:#fff;padding:10px 18px;border-radius:8px;border:0;font:inherit}
        .grid{display:grid;grid-template-columns:repeat(3,1fr);gap:20px;padding:0 40px 40px}
        .card{background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:20px}
        </style></head><body>
        <header data-cz-id="top"><b data-cz-id="logo">Acme</b><nav data-cz-id="nav"><a href="#">Product</a><a href="#">Pricing</a><a href="#">Docs</a></nav></header>
        <section class="hero" data-cz-id="hero"><h1>Build faster</h1><p>Everything you need to ship, in one place.</p><button class="btn" data-cz-id="cta">Get started</button></section>
        <section class="grid" data-cz-id="grid"><div class="card" data-cz-id="c1"><h3>Fast</h3><p>Instant previews.</p></div><div class="card" data-cz-id="c2"><h3>Simple</h3><p>No setup.</p></div><div class="card" data-cz-id="c3"><h3>Safe</h3><p>Undo anything.</p></div></section>
        </body></html>
        """;

    [Fact]
    public void Tour()
    {
        if (!CanvasMouse.Live) return;
        var log = CanvasMouse.Run(Landing, async m =>
        {
            var notes = new List<string>();
            await m.Shot("t01-open");
            // the agent adds a sketch: a badge
            m.W.Add("badge", "<span style=\"display:inline-block;background:#fde68a;padding:4px 10px;border-radius:999px;font-size:13px\">New</span>", 600, 120, null, null, false);
            await Task.Delay(300);
            await m.Shot("t02-overlay");
            // drag it by mouse next to the button, pausing mid-way to see the guides and the drop line
            var b = await m.Box("[data-cz-id=badge]");
            var cta = await m.Box("[data-cz-id=cta]");
            double sx = b.x + 8, sy = b.y + 8, tx = cta.x + cta.w + 30, ty = cta.y + cta.h / 2;
            await m.Move(sx, sy); await m.Down(sx, sy);
            for (int i = 1; i <= 10; i++) { await m.Move(sx + (tx - sx) * i / 10, sy + (ty - sy) * i / 10, pressed: true); await Task.Delay(20); }
            await m.Shot("t03-dragging");
            await m.Up(tx, ty, "ctrl");   // Ctrl+drop: bake there
            await Task.Delay(400);
            await m.Shot("t04-baked");
            notes.Add("badge parent: " + await m.Js("(() => { const n = document.querySelector('[data-cz-id=badge]'); return n ? n.parentElement.dataset.czId + ' prev=' + (n.previousElementSibling && n.previousElementSibling.dataset.czId) : 'gone'; })()"));
            // select a card and open the style panel with S
            var c2 = await m.Box("[data-cz-id=c2]");
            await m.Click(c2.x + 30, c2.y + 30);
            await m.Key("s", code: "KeyS", vk: 83);
            await Task.Delay(200);
            await m.Shot("t05-panel");
            notes.Add("panel: " + await m.Js("!!document.getElementById('__cz_insp')"));
            await m.Key("Escape", code: "Escape", vk: 27);
            return string.Join("\n", notes);
        }, 1100, 720);
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("COMPUTAH_SHOTS") ?? Path.GetTempPath(), "tour.txt"), log);
    }
}
