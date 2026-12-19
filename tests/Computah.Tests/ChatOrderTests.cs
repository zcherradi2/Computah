using System.Reflection;
using System.Threading;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The chat shows a turn in the order it happened: words, then the command they led to, then the words after it (not
/// every command on top of the reply); a command's dot pulses only until the agent goes on (the next command or its
/// next words). The reply kept and reported is all its words. The taskbar button of the app in front is recognised.
public class ChatOrderTests
{
    [Fact]
    public async Task Commands_sit_between_the_words_before_and_after_them_and_stop_pulsing_when_the_agent_goes_on()
    {
        var done = new TaskCompletionSource<string>();
        var t = new Thread(() =>
        {
            BubbleWindow? w = null;
            try
            {
                var st = Settings.Load();
                w = new BubbleWindow(st, Agents.ById("claude") ?? Agents.Resolve(st)!) { Left = -4000, Top = -4000, ShowActivated = false };
                w.Record = new SessionRecord { AgentId = "claude", Name = "Order test" };
                w.Show();
                var bt = typeof(BubbleWindow);
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
                var messages = (Panel)bt.GetField("Messages", F)!.GetValue(w)!;
                var pending = (System.Text.StringBuilder)bt.GetField("pending", F)!.GetValue(w)!;
                var dots = (System.Collections.IList)bt.GetField("runningDots", F)!.GetValue(w)!;
                TextBox Current() => (TextBox)bt.GetField("current", F)!.GetValue(w)!;
                void Command(string c) => bt.GetMethod("AddCommandLine", F)!.Invoke(w, new object[] { "Bash", c });
                var first = new TextBox();
                bt.GetField("current", F)!.SetValue(w, first);
                messages.Children.Add(first);
                int start = messages.Children.IndexOf(first);

                // no words yet: the command above the reply
                Command("git status");
                Assert.Equal(start + 1, messages.Children.IndexOf(first));
                Assert.Equal(1, dots.Count);
                // words (still waiting to be typed out), then a command: the words first, the command after them
                pending.Append("Let me build it.");
                Command("dotnet build");
                Assert.Equal("Let me build it.", first.Text);
                Assert.Same(first, messages.Children[start + 1]);
                Assert.IsType<System.Windows.Controls.Border>(messages.Children[start + 2]);
                Assert.Same(Current(), messages.Children[start + 3]);
                Assert.Equal(1, dots.Count);               // git status stopped pulsing when the agent went on
                // the words after it go below it
                Current().AppendText("It built.");
                Assert.Equal("Let me build it.\n\nIt built.", (string)bt.GetProperty("ReplyText", F)!.GetValue(w)!);
                // a reply that ends on a command: no empty piece left behind
                Command("dotnet test");
                bt.GetMethod("DropEmptyLastPiece", F)!.Invoke(w, null);
                Assert.Equal("It built.", Current().Text);
                done.SetResult("ok");
            }
            catch (Exception ex) { done.TrySetException(ex.InnerException ?? ex); }
            finally { w?.Close(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.Equal("ok", await done.Task);
    }

    [Theory]
    [InlineData("Notepad - 1 running window", true)]
    [InlineData("Untitled - Notepad", true)]
    [InlineData("Google Chrome - 1 running window", true)]
    [InlineData("Paint - 1 running window", false)]
    [InlineData("File Explorer - 2 running windows", false)]
    public void The_taskbar_button_of_the_app_in_front_is_recognised(string button, bool its)
    {
        var names = button.StartsWith("File Explorer") ? new[] { "Downloads", "explorer", "Windows Explorer" }
                  : button.Contains("Chrome") ? new[] { "News - Google Chrome", "chrome", "Google Chrome" }
                  : new[] { "Untitled - Notepad", "Notepad", "Notepad" };
        // (the count rule is TaskbarButtonIsFor's; the names here are its other half)
        var tail = button.Contains(" - ") ? button[(button.LastIndexOf(" - ") + 3)..] : "";
        var many = System.Text.RegularExpressions.Regex.Matches(tail, @"\d+").Any(m => int.Parse(m.Value) > 1);
        Assert.Equal(its, !many && ActionSafety.ButtonNameMatches(button, names));
    }
}
