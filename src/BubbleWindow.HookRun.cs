using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Assist;

/// The person's session_start and user_message hooks (Hooks.cs), run before a message goes to the agent, whatever
/// the agent: what they print rides with the message; exit code 2 on user_message stops it.
public partial class BubbleWindow
{
    /// Where hooks run: the session's first shared folder, else Computah's workspace.
    string HookDir() =>
        Access().Select(p => p.StartsWith("edit:") ? p[5..] : p).FirstOrDefault(System.IO.Directory.Exists) ?? Paths.Workspace;

    async Task SendAfterHooks(List<object> blocks, string userText, string? attachLine, bool first, IAgentSession s, string? request = null)
    {
        StatusText.Text = "Running your hooks…";
        var data = new Dictionary<string, string?> { ["session"] = Record?.Title, ["agent"] = agent.Name, ["text"] = userText };
        var extra = new List<string>();
        string? blocked = null;
        try
        {
            if (first && Hooks.Any(Hooks.SessionStart))
            {
                var r = await Hooks.RunAsync(Hooks.SessionStart, data, userText, HookDir());
                if (Hooks.Context(Hooks.SessionStart, r) is { } c) extra.Add(c);
            }
            if (Hooks.Any(Hooks.UserMessage))
            {
                var r = await Hooks.RunAsync(Hooks.UserMessage, data, userText, HookDir());
                blocked = Hooks.Blocked(r);
                if (Hooks.Context(Hooks.UserMessage, r) is { } c) extra.Add(c);
            }
        }
        catch (Exception ex) { Paths.Log("hooks: " + ex.Message); }
        if (closed || session != s || !streaming) return;   // stopped or replaced meanwhile
        if (blocked != null)
        {
            SetStreaming(false);
            if (current != null && current.Text.Length == 0) Messages.Children.Remove(current);   // the reply that never came
            AddError("Your user_message hook stopped this message: " + blocked);
            ResolveReply("Your user_message hook stopped this message: " + blocked);
            if (!RemoteDriven && userText.Trim().Length > 0 && Input.Text.Trim().Length == 0) { Input.Text = userText; Input.CaretIndex = userText.Length; }
            if (OnShift) ShiftNext(false);          // a shift's step a hook stopped: the shift goes on
            else Dispatcher.BeginInvoke(SendQueued);  // what was waiting behind it goes on
            return;
        }
        if (extra.Count > 0)
        {
            blocks = new List<object>(blocks);
            blocks.Insert(0, new { type = "text", text = string.Join("\n\n", extra) });
        }
        StatusText.Text = "Thinking… (Ctrl+Enter interrupts)";
        try { s.NextRequest = request; s.HoldBranch = HoldsBranch; s.Send(blocks); }
        catch (Exception ex)
        {
            SetStreaming(false);
            AddError($"Lost connection to {agent.Name}: " + ex.Message);
            session?.Dispose(); session = null;
            DispatchFailed(KeepReplyForRetry(blocks), userText, attachLine, request);
        }
    }
}
