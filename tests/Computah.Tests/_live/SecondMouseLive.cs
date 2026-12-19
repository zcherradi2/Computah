using System.Diagnostics;
using System.Windows.Automation;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("live calculator")]
public class SecondMouseLive
{
    static HintTag MakeTag() { var t = new HintTag { Name = "action" }; t.Attr["type"] = "click"; return t; }

    [Fact]
    public async Task Presses_calculator_buttons_in_the_background()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true });
        AutomationElement? win = null;
        for (int i = 0; i < 40 && win == null; i++)
        {
            await Task.Delay(250);
            win = AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, "Calculator"));
        }
        Assert.NotNull(win);
        var hwnd = win!.Current.NativeWindowHandle;
        Native.GetCursorPos(out var before);
        AutomationElement Btn(string name) => win.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button), new PropertyCondition(AutomationElement.NameProperty, name)));
        for (int i = 0; i < 40 && Btn("Seven") == null; i++) await Task.Delay(250);
        foreach (var name in new[] { "Seven", "Plus", "Five", "Equals" })
        {
            var r = Btn(name).Current.BoundingRectangle;
            var el = new UiElement(1, "button", name, null, new System.Drawing.Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height), true, hwnd);
            var why = await SecondMouse.TryAsync(el, "click", MakeTag());
            Assert.Equal(SecondMouse.Outcome.Done, why.Outcome);
        }
        await Task.Delay(300);
        var display = win.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "CalculatorResults")).Current.Name;
        Native.GetCursorPos(out var after);
        foreach (var p in Process.GetProcessesByName("CalculatorApp")) try { p.Kill(); } catch { }
        Assert.Contains("12", display);
        Assert.Equal((before.X, before.Y), (after.X, after.Y));   // the real pointer never moved
    }
}
