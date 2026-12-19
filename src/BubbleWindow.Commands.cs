using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Assist;

/// The commands the agent runs, in the chat: one line each (monospace, cut to the bubble's width), above the reply
/// they're part of. A dot pulses while the agent is still working; hover shows the whole command, a click copies it.
public partial class BubbleWindow
{
    static readonly Brush CmdBg = Frozen(Color.FromRgb(0x1E, 0x1F, 0x23));
    static readonly Brush CmdDot = Frozen(Color.FromRgb(0x4F, 0xD1, 0xE8));
    static readonly FontFamily CmdFont = new("Cascadia Mono, Consolas");
    readonly List<UIElement> runningDots = new();

    internal static bool IsShellTool(string tool) => tool is "Bash" or "PowerShell" or "powershell" or "BashOutput" or "shell";

    /// A command as one line: its lines joined, the spaces folded.
    internal static string CommandLine(string detail) =>
        System.Text.RegularExpressions.Regex.Replace(string.Join(" ⏎ ", detail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0)), @"[ \t]+", " ");

    /// The reply's pieces before the one being written (a command came between them); the reply is all of them.
    readonly List<TextBox> earlierPieces = new();

    /// The whole reply of the turn: its pieces, in order.
    internal string ReplyText =>
        string.Join("\n\n", earlierPieces.Select(t => t.Text.Trim()).Append((current?.Text ?? "").Trim()).Where(t => t.Length > 0));

    void AddCommandLine(string tool, string detail)
    {
        // anything new from the agent (another tool call) means the command before it has finished
        CommandsSettled();
        if (!IsShellTool(tool) || detail.Trim().Length == 0 || detail.TrimStart().StartsWith('{')) return;
        Expand();
        var block = CommandBlock(detail, out var dot);
        runningDots.Add(dot);
        // in the order it happened: the text that came before it first (still waiting to be typed out: all of it now)
        bool atBottom = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 40;
        if (current != null)
            lock (gate) { if (pending.Length > 0) { current.AppendText(pending.ToString()); pending.Clear(); } }
        if (current != null && current.Text.Trim().Length > 0 && Messages.Children.IndexOf(current) is var i && i >= 0)
        {
            // after the words so far; the words that follow go on in a new piece below it
            Messages.Children.Insert(i + 1, block);
            earlierPieces.Add(current);
            var next = MakeText("", Fg);
            next.Margin = current.Margin;
            Messages.Children.Insert(i + 2, next);
            current = next;
        }
        else
        {
            // no words yet: above the (empty) piece the words will stream into
            var at = current != null ? Messages.Children.IndexOf(current) : -1;
            if (at >= 0) Messages.Children.Insert(at, block); else Messages.Children.Add(block);
        }
        if (atBottom) Scroller.ScrollToEnd();
    }

    /// A new reply (or one shown whole): no pieces from the last one.
    void NewReplyPieces() => earlierPieces.Clear();

    /// The reply's empty last piece (it ended on a command) left out of the chat.
    void DropEmptyLastPiece()
    {
        if (current != null && earlierPieces.Count > 0 && current.Text.Trim().Length == 0)
        {
            Messages.Children.Remove(current);
            current = earlierPieces[^1];
            earlierPieces.RemoveAt(earlierPieces.Count - 1);
        }
    }

    internal static Border CommandBlock(string detail, out UIElement pulse)
    {
        var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = CmdDot, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(600)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        pulse = dot;
        var text = new TextBlock
        {
            Text = CommandLine(detail), FontFamily = CmdFont, FontSize = 11.5, Foreground = Muted,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        row.Children.Add(text);
        var full = detail.Length > 4000 ? detail[..4000] + "…" : detail;
        var block = new Border
        {
            Child = row, Background = CmdBg, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 5),
            Margin = new Thickness(0, 2, 0, 2), Cursor = Cursors.Hand,
            ToolTip = new TextBlock { Text = full + "\n\nClick to copy", FontFamily = CmdFont, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 560 },
        };
        block.MouseLeftButtonUp += (_, _) => { try { Clipboard.SetText(detail); } catch { } };
        return block;
    }

    /// The commands so far have finished (the agent went on, or the turn is over): they stop pulsing.
    void CommandsSettled()
    {
        foreach (var d in runningDots) { d.BeginAnimation(OpacityProperty, null); d.Opacity = 0.35; }
        runningDots.Clear();
    }
}
