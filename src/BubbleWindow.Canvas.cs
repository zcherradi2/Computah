using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Assist;

/// Canvases (CanvasBoard / CanvasWindow): the agent's canvas tags land in the session's canvases; a message typed in
/// a canvas comes here to be sent to the agent: text only, no screenshot (cheap), with the canvas's short outline.
public partial class BubbleWindow
{
    Action<string>? canvasReply;   // the mini chat waiting for the answer of the turn running now
    bool replyCarried;             // that turn led to more (on-screen actions, a history look-up): the answer comes later
    System.Windows.Threading.DispatcherTimer? replyWatch;

    // Mini-chat callbacks stay here; a message's blocks carry only a plain data marker { type = "computah-reply", id }
    // (it goes through the queue, stop and interrupt like any block), taken out before the agent gets the blocks.
    readonly Dictionary<string, Action<string>> replies = new();
    const string ReplyType = "computah-reply";

    static string? ReplyId(object block)
    {
        var t = block.GetType();
        return t.GetProperty("type")?.GetValue(block) as string == ReplyType ? t.GetProperty("id")?.GetValue(block) as string : null;
    }

    string? runningReplyId;
    bool fromQueue;           // Dispatch was called by SendQueued (a message that waited, not a loop's own follow-up)   // the marker id of the message whose turn runs now (to give it back for a retry)

    /// The message is retried later (the agent couldn't be reached): its mini chat goes back with it.
    List<object> KeepReplyForRetry(List<object> stripped)
    {
        if (canvasReply == null || runningReplyId == null) return stripped;
        replies[runningReplyId] = canvasReply;
        canvasReply = null;
        replyCarried = false;
        var l = new List<object> { new { type = ReplyType, id = runningReplyId } };
        l.AddRange(stripped);
        return l;
    }

    static List<object> WithoutReply(List<object> blocks) => blocks.Where(b => ReplyId(b) == null).ToList();

    /// The mini chat a message was sent from (null for others); it is taken out of the waiting ones.
    Action<string>? TakeReply(List<object> blocks)
    {
        foreach (var b in blocks)
            if (ReplyId(b) is { } id && replies.Remove(id, out var r)) { runningReplyId = id; return r; }
        return null;
    }

    /// Answers the mini chats of messages that will never get a turn (stopped, refused, cleared from the queue).
    void DropReplies(IEnumerable<List<object>> blocksList, string why)
    {
        foreach (var blocks in blocksList) TakeReply(blocks)?.Invoke(why);
    }

    /// The mini chat of the turn running now gets this, at once (stop, interrupt, a hook said no…).
    void ResolveReply(string text)
    {
        replyCarried = false;
        replyWatch?.Stop(); replyWatch = null;
        var r = canvasReply;
        canvasReply = null;
        r?.Invoke(text);
    }

    // what this turn's canvas and mockup tags did, in a few words: said for a reply that has no words of its own
    // (a bake is "send ONE canvas-edit, nothing else"), so the person doesn't see an empty answer and ask again
    readonly List<string> turnDid = new();

    internal static string? DidText(HintTag t) => t.Name switch
    {
        "canvas-open" => $"opened canvas \"{t.Get("title") ?? t.Get("id")}\"",
        "canvas-add" => $"added \"{t.Get("id")}\"",
        "canvas-edit" => $"changed \"{t.Get("id")}\"",
        "canvas-remove" => $"removed \"{t.Get("id")}\"",
        "canvas-icon" => "changed the canvas icon",
        "canvas-style" => "updated the shared styles",
        "mockup" when t.Get("remove") is "true" or "yes" or "1" => t.Get("id") == "all" ? "removed every imagination" : $"removed imagination \"{t.Get("id")}\"",
        "mockup" => $"imagined \"{t.Get("label") ?? t.Get("id") ?? "a mockup"}\"",
        _ => null,
    };

    void NoteDid(IEnumerable<HintTag> tags)
    {
        foreach (var t in tags)
            if (DidText(t) is { } d && !turnDid.Contains(d)) turnDid.Add(d);
    }

    void ApplyCanvasTags(List<HintTag> tags)
    {
        if (closed || Record is not { } rec) return;
        NoteDid(tags);
        foreach (var c in CanvasBoard.For(rec).Apply(tags)) AddCanvasChip(c);
    }

    /// A chip under the reply: click to open the canvas again.
    void AddCanvasChip(CanvasRef c)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 11, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(new TextBlock { Text = "Canvas: " + (c.Icon != null ? c.Icon + " " : "") + c.Title, FontSize = 12, Foreground = Fg, Margin = new Thickness(6, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center });
        var chip = new Border
        {
            Child = line, CornerRadius = new CornerRadius(8), Background = ChipBg, Padding = new Thickness(8, 3, 9, 4),
            Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand,
            ToolTip = c.Path + "\nClick to open it. In the canvas: Alt to ask, right-click an element for its options.",
        };
        var id = c.Id;
        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (Record is { } r && CanvasBoard.For(r).Items.FirstOrDefault(x => x.Id == id) is { } cr) CanvasBoard.For(r).Open(cr).Activate();
        };
        Messages.Children.Add(chip);
    }

    /// A message from one of this session's canvases. Busy: it waits its turn like any message.
    public void SendFromCanvas(string canvasTitle, string context, string text, List<string> images, Action<string> reply, string where = "the canvas")
    {
        if (closed) { reply("This session is closed."); return; }
        if (!IsVisible) RunInBackground();
        if (CanvasColdRestart(contextTokens, DateTime.Now - lastCall, HasConversation, streaming || acting || OnShift, agent.Id))
            Compact(auto: true, why: $"Back after {(int)(DateTime.Now - lastExchange).TotalMinutes} min to a {contextTokens / 1000}k-token conversation: " +
                                     "the canvas's request starts the agent over from a text copy (continuing would have written the whole conversation again).");
        var body = context + $"\n\nThe user, in {where}: " + text;
        Dispatch(WithImages(body, images, reply), text, (where == "the canvas" ? $"from canvas \"{canvasTitle}\"" : "from " + canvasTitle) + (images.Count > 0 ? $" · {images.Count} image(s)" : ""), text);
    }

    /// News for the agent (a branch merged): with its next message, whatever sends it.
    public void AddNews(string text) => AddReport("[Computah] " + text);

    /// The message's blocks: pasted images first (said so in the text), then the text.
    List<object> WithImages(string body, List<string> images, Action<string> reply)
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        replies[id] = reply;
        var blocks = new List<object> { new { type = ReplyType, id } };
        if (images.Count > 0)
        {
            blocks.AddRange(images.Select(Img.Block));
            body = $"[The user pasted {images.Count} image(s) with this message; they come just before it.]\n\n" + body;
        }
        blocks.Add(new { type = "text", text = body });
        return blocks;
    }

    /// The mini chat on an imagination: text only (its HTML is in the conversation; where it is goes along).
    public void SendAboutImagination(string id, string text, List<string> images, Action<string> reply)
    {
        if (closed) { reply("This session is closed."); return; }
        if (!IsVisible) RunInBackground();
        var note = ImaginationNote(new List<string> { id }) ?? $"[Computah] The user's message is about your imagination {id}.";
        Dispatch(WithImages(note + "\n\n" + text, images, reply), text, "about an imagination" + (images.Count > 0 ? $" · {images.Count} image(s)" : ""), text);
    }

    /// The turn ended: the mini chat gets the agent's words (its changes are already on screen). When the turn goes on
    /// by itself (on-screen actions, a history look-up), the answer waits for the last of those turns; a watch answers
    /// with the latest words once the session has really gone quiet, however the loop ended.
    void FinishCanvasReply(bool failed, string? error)
    {
        if (canvasReply == null) return;
        if (failed) { ResolveReply("Couldn't do it: " + (error ?? "the agent stopped.")); return; }
        if (historyAsks.Count > 0 || turnActions.Count > 0 || acting)
        {
            replyCarried = true;
            WatchReply();
            return;
        }
        ResolveReply(LastWords());
    }

    /// What the agent said in the turn that just ended: the reply being written now (with what is still waiting to
    /// be typed out), not History, which gets this turn only a moment later.
    string LastWords()
    {
        string now;
        lock (gate) now = HintFilter.WithoutNumerals(ReplyText + pending).Trim();
        // no words of its own: what its tags did (never an earlier turn's answer)
        return now.Length > 0 ? now : turnDid.Count > 0 ? "Done: " + string.Join(", ", turnDid) + "." : "Done.";
    }

    void WatchReply()
    {
        if (replyWatch != null) return;
        int quiet = 0;
        replyWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        replyWatch.Tick += (_, _) =>
        {
            if (canvasReply == null) { replyWatch?.Stop(); replyWatch = null; return; }
            quiet = streaming || acting || HasQueued || turnDonePending ? 0 : quiet + 1;
            if (quiet >= 2) ResolveReply(LastWords());
        };
        replyWatch.Start();
    }
}
