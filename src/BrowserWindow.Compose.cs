using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Assist;

/// Widgets, second step: the chosen agent arranges what the script found. It sees the page (a screenshot) and the
/// widgets (each with the parts it could be split into) and answers with a layout: which widgets stay, merged or
/// split, their names, widths and places on the screen. The deterministic split shows at once; the agent's layout
/// glides in when it answers. No agent, or an answer that can't be used: the deterministic split stays.
public sealed partial class BrowserWindow
{
    /// Tests: stands in for the agent (prompt, screenshots → its answer). Null: the agent the person chose.
    internal static Func<string, List<string>, Task<string?>>? Composer;
    /// What the agent's layout says for one widget: the selectors it shows (one, or several merged into their common
    /// container), the script's widgets it stands for (a part stands for the widget it came from), its name, place
    /// (canvas DIPs) and width.
    internal record Placement(string[] Sels, string[] Stands, string Name, double X, double Y, double W, bool Pin = false, Rect Box = default);

    internal static async Task<string?> Shot(CoreWebView2 c)
    {
        try
        {
            using var d = JsonDocument.Parse(await c.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", "{\"format\":\"jpeg\",\"quality\":60}").WaitAsync(TimeSpan.FromSeconds(5)));
            return d.RootElement.TryGetProperty("data", out var data) ? data.GetString() : null;
        }
        catch (Exception ex) { Paths.Log("widgets layout shot: " + ex.Message); return null; }
    }

    internal static async Task<string?> Common(CoreWebView2 c, string[] sels)
    {
        try
        {
            var r = JsonNode.Parse(await c.ExecuteScriptAsync($"window.__czWidgets ? __czWidgets.common({JsonSerializer.Serialize(sels)}) : null").WaitAsync(TimeSpan.FromSeconds(5)));
            return r?.GetValueKind() == JsonValueKind.String ? (string?)r : null;
        }
        catch { return null; }
    }

    internal static string ComposePrompt(JsonArray found, double width, double height, string? title, string? url, double viewTop = 0, double viewHeight = 0, double pageHeight = 0, string? background = null)
    {
        var b = new StringBuilder();
        b.AppendLine("You are the designer of Computah's \"floating page\": a web page split into widgets, each a live mirror of a part of the page floating on the screen (what the person does in it happens on the page). A deterministic script found the widgets below, on the whole page; the image is the part of the page in view now. Design how this page looks and how it scrolls, like a website from the future: calm, airy, clearly ordered, smooth, like a well-designed app, not a pile of boxes.");
        b.AppendLine();
        b.AppendLine($"Page: {title} ({url})");
        if (pageHeight > 0) b.AppendLine($"The page is {Math.Round(pageHeight)} px tall; the view shows y {Math.Round(viewTop)} to {Math.Round(viewTop + viewHeight)} of it now.");
        if (!string.IsNullOrEmpty(background)) b.AppendLine($"The page's own background color: {background}.");
        b.AppendLine($"Screen (where the widgets go): {Math.Round(width)}×{Math.Round(height)} px, origin at its top left. Its right edge holds the scroll rail: keep the rightmost 64 px free.");
        b.AppendLine();
        b.AppendLine("Widgets found, in page order (id · kind · \"label\" · size w×h · place on the page x,y · \"fixed\" when the page keeps it in view):");
        foreach (var w in found)
        {
            if (w == null) continue;
            b.AppendLine(Line(w, ""));
            if (w["parts"] is JsonArray parts)
            {
                b.AppendLine("   could be split into:");
                foreach (var p in parts) if (p != null) b.AppendLine(Line(p, "     "));
            }
        }
        b.AppendLine();
        b.AppendLine("""
            How scrolling works: the person scrolls the page with a rail at the screen's right edge (the wheel over a widget doesn't scroll the page). You plan it now, for the whole page:
            - "scroll":"pin" keeps a widget where you put it on the screen whatever the scroll: navigation, a search box, the video player, a cart, a page's title. Its x, y are on the screen. A "fixed" widget is always pinned. Keep pins few and out of the way of the rest (a top bar, a side rail, a column).
            - "scroll":"flow" puts a widget on a tall canvas that scrolls with the page: its x, y are on that canvas (y may go far below the screen's height). The canvas moves so that a widget reaches the top of the screen when the page scrolls to its part; flow widgets fade in from the bottom of the screen as their part comes into view and fade out at the top (under the pins at the top) as it leaves. Lay flow widgets out in page order (a widget lower on the page never higher on the canvas), in the space the pins leave free.

            Decide:
            - Which widgets matter. Leave out noise: cookie and consent banners, ads, legal footers, empty decoration, menus shown twice.
            - How they are divided. Merge small fragments that belong together by listing several ids in "use" (their nearest common container is shown). Split a big widget that mixes unrelated things by using its part ids instead of its own id.
            - Sizes and places. A clear hierarchy: the main content biggest; navigation slim; secondary things smaller, to the side. Align to a few columns, even gaps of 24 to 40 px, generous margins, nothing overlapping.
            - A widget keeps its shape: you choose its width, its height follows (width × its h/w on the page). Keep text readable: a widget with text not narrower than about 60% of its page width. Pictures may shrink or grow freely.
            - A short name for each ("Top stories", "Search", "Cart").

            Answer with JSON only, no other text:
            {"widgets":[{"use":["w1"],"name":"Menu","scroll":"pin","x":40,"y":16,"w":900},{"use":["w2"],"name":"Top stories","scroll":"flow","x":40,"y":96,"w":880}]}
            """);
        return b.ToString();
    }

    static string Line(JsonNode w, string indent) =>
        $"{indent}{(string?)w["id"]} · {(string?)w["kind"]} · \"{(string?)w["label"]}\" · {(int?)w["w"]}×{(int?)w["h"]} · at {(int?)(w["dx"] ?? w["x"])},{(int?)(w["dy"] ?? w["y"])}{((bool?)w["fixed"] == true ? " · fixed" : "")}";

    /// The agent's answer as placements: ids turned into the script's selectors (a widget's or a part's), unknown ids
    /// and ids already used dropped, widths at least 60 px. Empty when there's nothing usable.
    internal static List<Placement> ParseLayout(string? answer, JsonArray found)
    {
        var plan = new List<Placement>();
        if (string.IsNullOrWhiteSpace(answer)) return plan;
        int a = answer.IndexOf('{'), z = answer.LastIndexOf('}');
        if (a < 0 || z <= a) return plan;
        JsonNode? root;
        try { root = JsonNode.Parse(answer[a..(z + 1)]); } catch { return plan; }
        if (root?["widgets"] is not JsonArray list) return plan;
        var sels = new Dictionary<string, (string Sel, string Stands, Rect Box, bool Fixed)>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in found)
        {
            if ((string?)w?["id"] is not { } id || (string?)w["sel"] is not { } sel) continue;
            sels[id] = (sel, sel, Box(w), (bool?)w["fixed"] == true);
            if (w["parts"] is JsonArray parts)
                foreach (var p in parts) if ((string?)p?["id"] is { } pid && (string?)p["sel"] is { } ps) sels[pid] = (ps, sel, Box(p), (bool?)w["fixed"] == true);
        }
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list)
        {
            if (e is not JsonObject o) continue;
            var ids = o["use"] switch
            {
                JsonArray arr => arr.Select(x => x?.GetValueKind() == JsonValueKind.String ? (string?)x : null).OfType<string>().ToList(),
                JsonValue v when v.GetValueKind() == JsonValueKind.String => new List<string> { (string)v! },
                _ => new List<string>(),
            };
            var use = ids.Where(i => sels.ContainsKey(i) && !taken.Contains(i)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (use.Count == 0) continue;
            foreach (var i in use) taken.Add(i);
            double Num(string k) => o[k] is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : double.NaN;
            double x = Num("x"), y = Num("y"), width = Num("w");
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(width)) continue;
            string Str(string k) => o[k] is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? ((string?)sv ?? "").Trim() : "";
            var name = Str("name");
            if (name.Length > 40) name = name[..40] + "…";
            var box = use.Select(i => sels[i].Box).Aggregate(Rect.Union);
            plan.Add(new Placement(use.Select(i => sels[i].Sel).ToArray(), use.Select(i => sels[i].Stands).Distinct().ToArray(), name, x, y, Math.Max(60, width),
                                   Str("scroll").Equals("pin", StringComparison.OrdinalIgnoreCase) || use.All(i => sels[i].Fixed), box));
            if (plan.Count >= 40) break;
        }
        return plan;
    }

    /// A widget's place and size on the page (CSS px; the page's own coordinates when the script gave them).
    internal static Rect Box(JsonNode w) =>
        new((double?)(w["dx"] ?? w["x"]) ?? 0, (double?)(w["dy"] ?? w["y"]) ?? 0, Math.Max(1, (double?)w["w"] ?? 1), Math.Max(1, (double?)w["h"] ?? 1));

    /// Places as asked, made to fit: inside the canvas, and a widget that would overlap one before it goes below
    /// that one (the sizes are the real ones, which the agent could only estimate).
    internal static List<Rect> Settle(List<Rect> want, double width, double height, double gap = 16)
    {
        var done = new List<Rect>();
        foreach (var w0 in want)
        {
            var r = w0;
            r.Width = Math.Min(r.Width, width); r.Height = Math.Min(r.Height, height);
            r.X = Math.Clamp(r.X, 0, Math.Max(0, width - r.Width));
            r.Y = Math.Clamp(r.Y, 0, Math.Max(0, height - r.Height));
            for (var tries = 0; tries < 50; tries++)
            {
                var hit = done.FindIndex(d => Overlaps(d, r, gap));
                if (hit < 0) break;
                r.Y = done[hit].Bottom + gap;
            }
            done.Add(r);
        }
        return done;
    }

    static bool Overlaps(Rect a, Rect b, double gap) =>
        a.Left < b.Right + gap && b.Left < a.Right + gap && a.Top < b.Bottom + gap && b.Top < a.Bottom + gap;
}
