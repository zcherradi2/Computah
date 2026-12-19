using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Assist;

/// A message typed into a cold session (nothing for an hour: the agent would read the whole conversation again at full
/// price) is checked first: on an unrelated topic, the bubble suggests a new session instead. One short call on the
/// chosen agent's helpers model; any failure or a slow answer just sends the message here.
public partial class BubbleWindow
{
    /// The last exchange in this conversation (the session's last update when it was opened).
    DateTime lastExchange = DateTime.Now;
    /// The last model call of this conversation (the prompt cache's hour runs from it). Unlike lastExchange, the cold
    /// check's "asked once" doesn't move it: the cache is just as cold after the check.
    DateTime lastCall = DateTime.Now;
    bool coldChecking;
    /// The prompt cache lives an hour from the last call: past this, resuming writes the whole conversation again.
    internal static readonly TimeSpan CacheCold = TimeSpan.FromMinutes(55);

    /// Any message (the person's, a shift's, Telegram's…) to a big conversation whose cache has expired merges the
    /// branch first: its summary is written from the text copy (MergeChat's cold path: no resume), and the message
    /// starts a new branch with the summary and the last messages. Without it, the first call after a pause writes the
    /// whole conversation to the cache again at twice the input price (a test session: 628k after 4.5 hours, 812k
    /// after a night, each about 16 normal calls).
    internal static string Ago(TimeSpan t) => t.TotalHours >= 1.5 ? $"{(int)Math.Round(t.TotalHours)} hours" : $"{(int)t.TotalMinutes} min";

    internal static bool ColdMergeDue(long contextTokens, TimeSpan idle, bool hasConversation, bool busy, string agentId) =>
        !busy && hasConversation && agentId != "codex" && contextTokens >= CanvasColdTokens && idle >= CacheCold;
    static readonly TimeSpan ColdAfter = TimeSpan.FromMinutes(60);

    /// A canvas's message to a big conversation whose cache is gone (nothing for an hour): the agent would write the
    /// whole conversation to the cache again (twice the input price; 300k tokens is over a dollar) for a change whose
    /// state is in the files and in the canvas's own message. It starts over from a text copy first, whatever the
    /// automatic compaction setting (that one is about the person's own chat).
    internal const long CanvasColdTokens = 60_000;
    internal static bool CanvasColdRestart(long contextTokens, TimeSpan idle, bool hasConversation, bool busy, string agentId) =>
        !busy && hasConversation && agentId != "codex" && contextTokens >= CanvasColdTokens && idle >= ColdAfter;

    /// Opens a new session with this message (and the capture that came with it, if any) instead of this one.
    public event Action<string, CapturedContext?, int>? MoveToNewSession;

    /// True when it took the message (checking, then sending or offering a new session); false: send it as usual.
    bool ColdCheckFirst(string text)
    {
        if (coldChecking) return true;
        if (!HasConversation || OnShift || RemoteDriven || startingShift || MoveToNewSession == null) return false;
        if (DateTime.Now - lastExchange < ColdAfter || text.Trim().Length < 12) return false;
        // pasted images and dropped files belong to this bubble: only a hotkey capture can move along
        if (attachments.Any(a => a.Kind is not ("screen" or "selection" or "clipboard"))) return false;
        lastExchange = DateTime.Now;   // asked once per cold start: a "keep it here" isn't asked again
        _ = ColdCheck(text.Trim());
        return true;
    }

    async Task ColdCheck(string text)
    {
        coldChecking = true;
        Input.Clear();
        var was = StatusText.Text;
        StatusText.Text = "Checking whether this belongs here…";
        bool unrelated = false;
        try
        {
            if (AgentCall.Chosen() is { } chosen)
            {
                var recent = History.Where(t => t.Text.Trim().Length > 0).TakeLast(6)
                                    .Select(t => (t.User ? "USER: " : "ASSISTANT: ") + (t.Text.Length > 400 ? t.Text[..400] + " […]" : t.Text));
                var prompt =
                    "A person is about to send a new message into an old conversation with their assistant. Decide whether it " +
                    "continues that conversation (it refers to it, follows up on it, or is about the same task or project) or " +
                    "starts an unrelated topic.\n\n" +
                    $"Conversation title: {Record?.Title ?? "(none)"}\nLast messages:\n{string.Join("\n", recent)}\n\n" +
                    $"New message: {text}\n\nAnswer with exactly one word: SAME or NEW. When unsure, answer SAME.";
                var ask = AgentCall.AskAsync(chosen, prompt, Roles.Helpers, 16, "cold-session check");
                if (await Task.WhenAny(ask, Task.Delay(8000)) == ask && await ask is { } answer)
                    unrelated = answer.Trim().TrimStart('*', '"').StartsWith("NEW", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) { Paths.Log("cold-session check: " + ex.Message); }
        finally
        {
            coldChecking = false;
            if (StatusText.Text == "Checking whether this belongs here…") StatusText.Text = was;
        }
        if (closed) return;
        Paths.Log($"cold-session check: {(unrelated ? "new topic, offered a new session" : "same topic")}");
        if (!unrelated) { Send(text); return; }
        OfferNewSession(text);
    }

    void OfferNewSession(string text)
    {
        Expand();
        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x1F, 0x5C, 0xE1, 0xFF)), CornerRadius = new CornerRadius(10),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 8, 11, 9), Margin = new Thickness(0, 6, 0, 8),
        };
        var sp = new StackPanel();
        var age = DateTime.Now - (Record?.Updated ?? DateTime.Now);
        var ago = age.TotalHours >= 24 ? $"{(int)age.TotalDays} day{((int)age.TotalDays == 1 ? "" : "s")}" : $"{Math.Max(1, (int)age.TotalHours)} h";
        sp.Children.Add(new TextBlock
        {
            Text = "This looks like a new topic. Start a new session for it?", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Fg,
            TextWrapping = TextWrapping.Wrap,
        });
        sp.Children.Add(new TextBlock
        {
            Text = $"This conversation was last used {ago} ago: here, the agent reads all of it again first. A new session is cheaper and faster, and keeps this one on its topic.",
            FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 8),
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Button Btn(string label, bool primary)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Fg },
                Background = primary ? new SolidColorBrush(Color.FromArgb(0x55, 0x5C, 0xE1, 0xFF)) : ChipBg,
                BorderThickness = new Thickness(0), Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(0, 0, 8, 0),
                Cursor = System.Windows.Input.Cursors.Hand, Focusable = false,
            };
            buttons.Children.Add(b);
            return b;
        }
        var go = Btn("New session", true);
        var stay = Btn("Keep it here", false);
        sp.Children.Add(buttons);
        card.Child = sp;
        Messages.Children.Add(card);
        Scroller.ScrollToEnd();

        go.Click += (_, _) =>
        {
            Messages.Children.Remove(card);
            var ctx = pendingCtx;
            int hk = pendingHotkey;
            pendingCtx = null;               // it moves to the new session (not discarded with this one)
            attachments.Clear();
            Attachments.Children.Clear();
            Attachments.Visibility = Visibility.Collapsed;
            UpdatePlaceholder();
            MoveToNewSession?.Invoke(text, ctx, hk);
        };
        stay.Click += (_, _) =>
        {
            Messages.Children.Remove(card);
            Send(text);
        };
    }

    /// The other side of MoveToNewSession: this (new) session sends the moved message, with its capture if it had one.
    public void SendMoved(string text, CapturedContext? ctx, int hotkey)
    {
        LocalInput();
        Input.Text = text;
        if (ctx != null)
        {
            AttachContext(ctx, hotkey);
            if (!IsVisible) Show();
            SendAsIs();            // waits until the capture is ready
            ContextReady(ctx);
        }
        else
        {
            Native.GetCursorPos(out var p);
            ShowFocused(p.X, p.Y);
            Input.Clear();
            Send(text);
        }
    }
}
