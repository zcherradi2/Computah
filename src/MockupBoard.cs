using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WF = System.Windows.Forms;

namespace Assist;

/// One mockup as the session keeps it (SessionRecord.Mockups, saved with the session).
public sealed class MockupState
{
    public string Id { get; set; } = "";
    public string? Label { get; set; }
    /// What it is: null for HTML (a UI mockup), "3d" for a 3D object (Html then holds its Sculta script).
    public string? Kind { get; set; }
    public string Html { get; set; } = "";
    /// 3D: how the person last left it in live mode (its pictures are drawn from here; null: the usual angle).
    public View3D? View { get; set; }
    /// Live mode the agent turned on (live="true"): a 3D one turns on the screen until the person stops it.
    public bool Live { get; set; }
    /// Why its latest 3D script didn't draw (the agent hears it in the next message), or null.
    public string? Error { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public bool MovedByUser { get; set; }
    public bool ResizedByUser { get; set; }
    /// Its own chat (settings.imaginationOwnHistory: the mini chat's messages live here, not in the session).
    public List<ImaginationTurn> Chat { get; set; } = new();
    /// Every HTML it has had, oldest first (the first one is always kept).
    public List<ImaginationVersion> Versions { get; set; } = new();

    public Rectangle Rect => new(X, Y, W, H);
    [System.Text.Json.Serialization.JsonIgnore] public bool Is3D => Kind == "3d";
}

public sealed class ImaginationTurn
{
    public DateTime At { get; set; } = DateTime.Now;
    public bool User { get; set; }
    public string Text { get; set; } = "";
}

public sealed class ImaginationVersion
{
    /// Stays the same when older versions are dropped (the window's Restore buttons point at it, not at a position).
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTime At { get; set; } = DateTime.Now;
    public string Html { get; set; } = "";
    /// Its kind then (null: HTML, "3d").
    public string? Kind { get; set; }
    /// Who made it: the agent (session), its own chat, or a restore.
    public string By { get; set; } = "agent";
}

/// A session's imaginations (mockups): the list, and their windows on the screen. It belongs to the session, not to
/// its chat bubble: closing the chat leaves them up, and the next Esc hides them. Shown or hidden all together from
/// the bubble's header, the Sessions list or the small button beside the Computah icon.
public sealed class MockupBoard
{
    /// How many a session may have (settings.maxImaginations). Only those on screen cost memory: hiding closes their
    /// browser windows, showing rebuilds them from the saved list.
    public static int Max => Math.Clamp(Settings.Load().MaxImaginations, 1, Settings.MaxImaginationsLimit);
    static readonly Dictionary<string, MockupBoard> boards = new();

    /// Something about a session's imaginations changed (save the session, refresh what shows them).
    public static event Action<SessionRecord>? Changed;
    /// "Chat about this" on one of a session's imaginations: (session, imagination id).
    public static event Action<SessionRecord, string>? ChatRequested;
    /// The mini chat on an imagination: (session, imagination id, the person's text, where the agent's answer goes).
    public static event Action<SessionRecord, string, string, List<string>, Action<string>>? AskRequested;
    /// The history window for one imagination.
    public static event Action<SessionRecord, string>? HistoryRequested;
    const int MaxVersions = 30, MaxChat = 200;

    public static MockupBoard For(SessionRecord rec)
    {
        // bubbles on more than one thread (tests) may ask at once
        lock (boards) { if (!boards.TryGetValue(rec.Id, out var b)) boards[rec.Id] = b = new MockupBoard(rec); return b; }
    }

    /// The session is gone: its imaginations close.
    public static void Drop(string sessionId)
    {
        MockupBoard? b;
        lock (boards) boards.Remove(sessionId, out b);
        b?.CloseWindows();
    }

    readonly SessionRecord rec;
    readonly Dictionary<string, MockupWindow> windows = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> dirty = new(StringComparer.OrdinalIgnoreCase);
    bool removed, needHtml;
    int escGen;

    MockupBoard(SessionRecord rec) => this.rec = rec;

    public IReadOnlyList<MockupState> Items => rec.Mockups;
    public int Count => rec.Mockups.Count;
    /// On screen now (they start hidden after a restart).
    public bool Shown { get; private set; }

    MockupState? Find(string id) => rec.Mockups.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    /// From the agent: a new mockup, or new content for one it made before. A place or size the person chose stays.
    /// Shows every imagination (the agent is working on them). False: the board is full.
    /// kind: "3d" for a 3D object, "html" for a UI mockup, null to keep what it is (HTML when new).
    public bool Upsert(string id, string html, string? label, Rectangle? rect, Func<Rectangle> fallback, string by = "agent", string? kind = null)
    {
        var s = Find(id);
        var k = kind == "3d" ? "3d" : null;
        if (s == null)
        {
            if (Count >= Max) return false;
            var r = rect ?? fallback();
            s = new MockupState { Id = id, Label = label, Kind = k, Html = html, X = r.X, Y = r.Y, W = r.Width, H = r.Height };
            if (html.Trim().Length > 0) s.Versions.Add(new ImaginationVersion { Html = html, Kind = k, By = by });
            rec.Mockups.Add(s);
        }
        else
        {
            if (kind != null && k != s.Kind)
            {
                // another kind of imagination under the same id: its window is made again
                s.Kind = k;
                s.Error = null;
                if (windows.Remove(id, out var old)) try { old.Close(); } catch { }
            }
            if (html != s.Html && html.Trim().Length > 0)
            {
                if (s.Versions.Count == 0 && s.Html.Trim().Length > 0) s.Versions.Add(new ImaginationVersion { Html = s.Html, Kind = s.Kind, By = "earlier" });
                s.Versions.Add(new ImaginationVersion { Html = html, Kind = s.Kind, By = by });
                while (s.Versions.Count > MaxVersions) s.Versions.RemoveAt(1);   // the first one stays
            }
            s.Html = html;
            s.Label = label ?? s.Label;
            if (rect is { } r)
            {
                if (!s.MovedByUser) { s.X = r.X; s.Y = r.Y; }
                if (!s.ResizedByUser) { s.W = r.Width; s.H = r.Height; }
            }
            if (windows.TryGetValue(id, out var w) && w.IsLoadedOrPending) w.Update(s.Html, s.Label, s.Rect);
        }
        dirty.Add(id);
        ShowAll();
        return true;
    }

    /// The agent's live="true" / "false".
    public void SetLive(string id, bool on)
    {
        var s = Find(id);
        if (s == null) return;
        if (!s.Is3D)
        {
            // an HTML one: its live page, as a double-click would (it closes when the person clicks away)
            if (on) Front(id);
            if (windows.TryGetValue(id, out var hw) && hw.IsLoadedOrPending) hw.SetLive(on);
            return;
        }
        if (s.Live == on) return;
        s.Live = on;
        if (on) ShowAll();
        if (windows.TryGetValue(id, out var w) && w.IsLoadedOrPending) w.SetLive(on);
        dirty.Add(id);
        Notify();
    }

    public void Remove(string id)
    {
        var s = Find(id);
        if (s == null) return;
        rec.Mockups.Remove(s);
        if (windows.Remove(id, out var w)) try { w.Close(); } catch { }
        dirty.Remove(id);
        removed = true;
        if (Count == 0) Shown = false;
        Notify();
    }

    public void RemoveAll()
    {
        foreach (var id in rec.Mockups.Select(m => m.Id).ToList()) Remove(id);
    }

    public void ShowAll()
    {
        if (Count == 0) { Shown = false; Notify(); return; }
        Shown = true;
        foreach (var s in rec.Mockups)
        {
            if (!windows.TryGetValue(s.Id, out var w) || !w.IsLoadedOrPending) windows[s.Id] = w = Make(s);
            if (!w.IsVisible && !w.IsLive) w.Show();   // in live mode the real page stands in for it
        }
        DisarmEsc();
        Notify();
    }

    /// Off the screen. Their windows close (each is a small browser: hidden ones would still hold its memory); the
    /// list keeps everything (HTML, place, size), and ShowAll builds them again.
    public void HideAll()
    {
        Shown = false;
        foreach (var w in windows.Values.ToList()) try { w.Close(); } catch { }
        windows.Clear();
        DisarmEsc();
        Notify();
    }

    public void Toggle() { if (Shown && Count > 0) HideAll(); else ShowAll(); }

    /// Shows them all and brings this one to the front.
    public void Front(string id)
    {
        ShowAll();
        if (windows.TryGetValue(id, out var w)) { w.Topmost = false; w.Topmost = true; }
    }

    MockupWindow Make(MockupState s)
    {
        var w = new MockupWindow(s.Id, s.Html, s.Label, s.Rect, s.Kind, s.View);
        w.ViewChanged += m => { if (Find(m.Id) is { } st) { st.View = m.View; Notify(); } };
        w.LiveEnded += m =>
        {
            if (Find(m.Id) is { } st && st.Live) { st.Live = false; dirty.Add(m.Id); Notify(); }
        };
        if (s.Live) w.Loaded += (_, _) => w.SetLive(true);
        w.Drawn += (m, error) =>
        {
            // a 3D script that didn't draw: the agent hears why in the next message (once per change)
            var st = Find(m.Id);
            if (st == null || st.Error == error) return;
            st.Error = error;
            dirty.Add(m.Id);
            Notify();
        };
        w.Changed += m =>
        {
            var st = Find(m.Id);
            if (st == null) return;
            var r = m.PxRect;
            st.X = r.X; st.Y = r.Y; st.W = r.Width; st.H = r.Height;
            st.MovedByUser |= m.MovedByUser;
            st.ResizedByUser |= m.ResizedByUser;
            dirty.Add(m.Id);
            Notify();
        };
        w.RemoveRequested += m => Remove(m.Id);
        w.RemoveAllRequested += RemoveAll;
        w.HideAllRequested += HideAll;
        w.HistoryRequested += m => HistoryRequested?.Invoke(rec, m.Id);
        w.ChatRequested += m => ChatRequested?.Invoke(rec, m.Id);
        w.MiniChatRequested += m =>
        {
            var st = Find(m.Id);
            var chat = new CanvasChat("Imagination", "imagination " + (st?.Label ?? m.Id));
            var id = m.Id;
            chat.Send += (text, images) =>
            {
                void Reply(string r) => chat.Dispatcher.BeginInvoke(() => chat.ShowReply(r));
                // its own history: a small separate call about this imagination only, kept out of the session
                if (Settings.Load().ImaginationOwnHistory) _ = AskOwn(id, text, images, Reply);
                else AskRequested?.Invoke(rec, id, text, images, Reply);
            };
            chat.Show();
        };
        w.Closed += (_, _) => { if (windows.TryGetValue(s.Id, out var cur) && cur == w) windows.Remove(s.Id); };
        return w;
    }

    void CloseWindows()
    {
        DisarmEsc();
        foreach (var w in windows.Values.ToList()) try { w.Close(); } catch { }
        windows.Clear();
        Shown = false;
    }

    void Notify() => Changed?.Invoke(rec);

    // ---------- its own history ----------

    /// Back to one of its earlier versions (1 = the first).
    public void Restore(string id, int version)
    {
        var s = Find(id);
        if (s == null || version < 1 || version > s.Versions.Count) return;
        var v = s.Versions[version - 1];
        Upsert(id, v.Html, null, null, () => s.Rect, $"restored v{version}", v.Kind ?? "html");
    }

    /// Back to the version with this id (the history window's Restore).
    public void RestoreVersion(string id, string versionId)
    {
        var s = Find(id);
        int i = s?.Versions.FindIndex(v => v.Id == versionId) ?? -1;
        if (i >= 0) Restore(id, i + 1);
    }

    /// What the mini chat with its own history sends: this imagination only (its content, size, last turns), what it may do.
    internal static string OwnPrompt(MockupState s, string text)
    {
        var id = s.Id;
        var recent = s.Chat.TakeLast(8).Select(t => (t.User ? "USER: " : "YOU: ") + Cut(t.Text, 600)).ToList();
        return s.Is3D
            ? $"You are refining ONE imagination: a 3D object shown on the user's screen in a {s.W}x{s.H} pixel box" +
              (s.Label != null ? $", called \"{s.Label}\"" : "") + ". It is a Sculta script (a small 3D modeling language; its reference is below), " +
              "drawn seen from above at an angle with every named part shown.\n" +
              $"Its script now (version {Math.Max(1, s.Versions.Count)}):\n{s.Html}\n\n" +
              (s.Error != null ? $"Its latest version didn't draw: {s.Error}\n\n" : "") +
              (recent.Count > 0 ? "Your conversation about it so far (oldest first" + (s.Chat.Count > recent.Count ? ", earlier turns left out" : "") + "):\n" + string.Join("\n", recent) + "\n\n" : "") +
              $"The user now says: {text}\n\n" +
              $"Answer in one or two short sentences. If it should change, add its complete new script as <mockup id=\"{id}\">SCRIPT</mockup>. " +
              "It shows as a still picture. Its live mode puts the model itself on the screen instead, turning slowly until the user stops it, " +
              $"and they can drag it round and zoom: <mockup id=\"{id}\" live=\"true\"/> (live=\"false\": a picture again). " +
              "If they only ask a question, just answer.\n\n" + OwnHandOver + "\n\n" + Prompts.ScultaLanguage
            : $"You are refining ONE imagination: a small UI mockup (self-contained HTML + CSS) shown on the user's screen in a {s.W}x{s.H} pixel box" +
            (s.Label != null ? $", called \"{s.Label}\"" : "") + ".\n" +
            $"Its HTML now (version {Math.Max(1, s.Versions.Count)}):\n{s.Html}\n\n" +
            (recent.Count > 0 ? "Your conversation about it so far (oldest first" + (s.Chat.Count > recent.Count ? ", earlier turns left out" : "") + "):\n" + string.Join("\n", recent) + "\n\n" : "") +
            $"The user now says: {text}\n\n" +
            $"Answer in one or two short sentences. If it should change, add its complete new HTML as <mockup id=\"{id}\">HTML</mockup> " +
            "(self-contained HTML and CSS, filling 100% of the box, page background transparent, no scripts). If they only ask a question, just answer.\n\n" + OwnHandOver;
    }

    /// The mini chat's way out: what it can't do itself goes to the session (canvases, files, the screen, anything else).
    const string OwnHandOver =
        "You can only change this imagination here. When the user asks for anything more (show it in a canvas or a page, " +
        "save or open files, use other apps, anything you can't do with the tags above), don't refuse and don't explain: " +
        "write <to-session/> and nothing else, and the session's main agent, which has all of Computah's tools, does it.";

    static string Cut(string t, int n) => t.Length <= n ? t : t[..n] + " […]";

    /// The mini chat with its own history: one call to the chosen agent about this imagination only (its HTML, its size,
    /// its last turns), not the session. A new version comes back as a mockup tag.
    async System.Threading.Tasks.Task AskOwn(string id, string text, List<string> images, Action<string> reply)
    {
        var s = Find(id);
        if (s == null) { reply("That imagination is gone."); return; }
        if (AgentCall.Chosen() is not { } agent) { reply("No agent is chosen: pick one in the tray."); return; }
        var prompt = OwnPrompt(s, text);
        s.Chat.Add(new ImaginationTurn { User = true, Text = text + (images.Count > 0 ? $" [{images.Count} image(s)]" : "") });
        var answer = await AgentCall.AskWithImagesAsync(agent, prompt, images, Roles.Tasks, 8000, "imagination chat");
        if (answer == null) { s.Chat.Add(new ImaginationTurn { Text = "(no answer)" }); Notify(); reply("The agent didn't answer (the log has why)."); return; }
        var filter = new HintFilter();
        var tags = new List<HintTag>();
        var said = (filter.Feed(answer, tags) + filter.Flush()).Trim();
        if (tags.Any(t => t.Name == "to-session") && AskRequested != null)
        {
            // more than this small chat can do: the session's agent takes the request (with all its tools)
            s.Chat.Add(new ImaginationTurn { Text = "(passed to the session's agent)" });
            Notify();
            AskRequested.Invoke(rec, id, text, images, r =>
            {
                if (Find(id) is { } st) { st.Chat.Add(new ImaginationTurn { Text = r }); while (st.Chat.Count > MaxChat) st.Chat.RemoveAt(0); dirty.Add(id); Notify(); }
                reply(r);
            });
            return;
        }
        if (tags.FirstOrDefault(t => t.Name == "mockup" && t.Get("live") is { Length: > 0 }) is { } lv) SetLive(id, lv.Get("live") is "true" or "yes" or "1");
        var mock = tags.FirstOrDefault(t => t.Name == "mockup" && (t.Get("html") ?? "").Trim().Length > 0);
        if (mock != null && Find(id) != null) Upsert(id, mock.Get("html")!, mock.Get("label"), null, () => s.Rect, "own chat");
        s.Chat.Add(new ImaginationTurn { Text = said.Length > 0 ? said : mock != null ? "(changed it)" : "(no answer)" });
        while (s.Chat.Count > MaxChat) s.Chat.RemoveAt(0);
        dirty.Add(id);
        Notify();
        reply(said.Length > 0 ? said : mock != null ? "Done." : "No change.");
    }

    /// The agent's &lt;imagination-history id="…" show="…"/&gt;: count, recent:N, turns:A-B, versions, version:N.
    public string Lookup(string id, string? show)
    {
        var s = Find(id);
        if (s == null) return $"There is no imagination \"{id}\" (they are: {string.Join(", ", rec.Mockups.Select(m => m.Id))}).";
        show = (show ?? "count").Trim().ToLowerInvariant();
        var head = $"Imagination \"{id}\"{(s.Label != null ? $" ({s.Label})" : "")}";
        string Turn(int i) => $"{i + 1}. {s.Chat[i].At:MMM d HH:mm} {(s.Chat[i].User ? "USER" : "YOU")}: {Cut(s.Chat[i].Text, 1500)}";
        var m = System.Text.RegularExpressions.Regex.Match(show, @"^(?<k>count|recent|turns|versions|version)(?::(?<a>\d+)(?:-(?<b>\d+))?)?$");
        if (!m.Success) return head + ": show must be count, recent:N, turns:A-B, versions or version:N.";
        static int Num(System.Text.RegularExpressions.Group g, int fallback) =>
            !g.Success ? fallback : int.TryParse(g.Value, out var v) ? v : int.MaxValue;   // too big: as big as it gets
        int a = Num(m.Groups["a"], 0), b = Num(m.Groups["b"], a);
        switch (m.Groups["k"].Value)
        {
            case "count":
                return $"{head}: {s.Chat.Count} chat turns, {s.Versions.Count} versions" +
                       (s.Versions.Count > 0 ? $" (first {s.Versions[0].At:MMM d HH:mm}, latest {s.Versions[^1].At:MMM d HH:mm})" : "") + ".";
            case "recent":
                int n = Math.Clamp(a == 0 ? 6 : a, 1, 40);
                return $"{head}, its last {Math.Min(n, s.Chat.Count)} of {s.Chat.Count} chat turns:\n" +
                       string.Join("\n", Enumerable.Range(Math.Max(0, s.Chat.Count - n), Math.Min(n, s.Chat.Count)).Select(Turn));
            case "turns":
                if (a < 1 || a > s.Chat.Count) return $"{head} has {s.Chat.Count} chat turns.";
                b = Math.Clamp(b, a, Math.Min(s.Chat.Count, a + 39));
                return $"{head}, chat turns {a}-{b} of {s.Chat.Count}:\n" + string.Join("\n", Enumerable.Range(a - 1, b - a + 1).Select(Turn));
            case "versions":
                return $"{head}, {s.Versions.Count} versions (oldest first):\n" +
                       string.Join("\n", s.Versions.Select((v, i) => $"v{i + 1} {v.At:MMM d HH:mm} by {v.By}, {v.Html.Length} characters{(i == s.Versions.Count - 1 ? " (current)" : "")}"));
            default:
                if (a < 1 || a > s.Versions.Count) return $"{head} has {s.Versions.Count} versions.";
                var v = s.Versions[a - 1];
                return $"{head}, version {a} of {s.Versions.Count} ({v.At:MMM d HH:mm}, by {v.By}):\n{Cut(v.Html, 20000)}";
        }
    }

    // ---------- Esc after the chat closed ----------

    /// The chat went away while imaginations are up: the next Esc (anywhere) hides them.
    public void ArmEsc()
    {
        if (!Shown || Count == 0) return;
        int gen = ++escGen;
        _ = WatchEsc(gen);
    }

    public void DisarmEsc() => escGen++;

    async Task WatchEsc(int gen)
    {
        while (Native.IsDown(0x1B)) await Task.Delay(30);   // the Esc that closed the chat isn't the one
        await Task.Delay(150);
        using var esc = new EscWatch();
        while (gen == escGen && Shown)
        {
            if (esc.Pressed) { HideAll(); return; }
            await Task.Delay(60);
        }
    }

    // ---------- telling the agent ----------

    /// After a compact the agent no longer has the HTML it wrote: the next report carries it.
    public void NeedHtml() => needHtml = Count > 0;

    /// Where they are now, when something changed since the agent was last told (null otherwise).
    public string? Report()
    {
        bool withHtml = needHtml && Count > 0;
        if (dirty.Count == 0 && !removed && !withHtml) return null;
        dirty.Clear();
        removed = false;
        needHtml = false;
        if (Count == 0) return "[Computah] The user removed all your mockups.";
        var inv = CultureInfo.InvariantCulture;
        var lines = rec.Mockups.Select(m =>
        {
            var r = m.Rect;
            var mon = WF.Screen.AllScreens.ToList().FindIndex(s => s.Bounds.Contains(r.X + r.Width / 2, r.Y + r.Height / 2)) + 1;
            var under = Monitors.TitleAt(r.X + r.Width / 2, r.Y + r.Height / 2);
            var how = m.MovedByUser || m.ResizedByUser
                ? " (" + string.Join(" and ", new[] { m.MovedByUser ? "moved" : null, m.ResizedByUser ? "resized" : null }.Where(x => x != null)) + " by the user)"
                : "";
            var line = string.Format(inv, "- {0}{1}{9}: x={2} y={3} {4}x{5} screen pixels, monitor {6}{7}{8}",
                m.Id, m.Label != null ? $" \"{m.Label}\"" : "", r.X, r.Y, r.Width, r.Height, mon > 0 ? mon : 1,
                under != null ? $", over \"{under}\"" : "", how, m.Is3D ? (m.Live ? " (3D, live: turning)" : " (3D)") : m.Live ? " (live)" : "");
            if (m.Error != null) line += $"; its latest script didn't draw (the last one that did still shows): {m.Error}";
            if (m.Chat.Count > 0 || m.Versions.Count > 1)
                line += $"; its own history: {m.Chat.Count} chat turns, {m.Versions.Count} versions (look with <imagination-history id=\"{m.Id}\" show=\"…\"/>)";
            if (withHtml)
                line += "\n  its HTML (you wrote it before the conversation was compacted):\n" +
                        (m.Html.Length > 20_000 ? m.Html[..20_000] + "\n  [...cut]" : m.Html);
            return line;
        });
        return $"[Computah] Your mockups ({(Shown ? "on the screen now" : "hidden by the user right now")}; they show in screenshots " +
               "when shown, and the user arranges them):\n" + string.Join("\n", lines);
    }
}
