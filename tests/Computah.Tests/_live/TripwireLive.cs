using System.Diagnostics;
using System.Windows.Automation;
using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("live calculator")]
public class TripwireLive
{
    [Fact]
    public async Task Fires_when_the_calculator_display_changes_and_not_before()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1") return;
        Process.Start(new ProcessStartInfo("calc.exe") { UseShellExecute = true });
        AutomationElement? win = null;
        for (int i = 0; i < 40 && win == null; i++) { await Task.Delay(250); win = AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.NameProperty, "Calculator")); }
        AutomationElement? Find(string id) => win!.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        for (int i = 0; i < 40 && Find("CalculatorResults") == null; i++) await Task.Delay(250);
        await Task.Delay(800);
        var r = Find("CalculatorResults")!.Current.BoundingRectangle;
        var hwnd = new IntPtr(win!.Current.NativeWindowHandle);
        string? fired = null;
        var (wire, error) = await Tripwires.ArmAsync(hwnd, new System.Drawing.Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height), "the result changed", "test", (_, t) => fired = t);
        Assert.True(wire != null, error);
        await Task.Delay(7000);
        Assert.Null(fired);                                                     // nothing changed: silent
        ((InvokePattern)Find("num7Button")!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        for (int i = 0; i < 30 && fired == null; i++) await Task.Delay(500);
        foreach (var p in Process.GetProcessesByName("CalculatorApp")) try { p.Kill(); } catch { }
        Assert.NotNull(fired);
        Assert.Contains("fired", fired);
    }
}
