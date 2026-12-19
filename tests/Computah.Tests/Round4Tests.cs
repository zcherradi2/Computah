using System.Windows.Controls;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Findings of the fourth review.
public class Round4Tests
{
    /// Runs WPF code on its own STA thread (cards are WPF elements).
    static void Sta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new Exception("on the STA thread: " + error.Message, error);
    }

    [Fact]
    public void A_scrollable_approval_card_can_be_resolved() => Sta(() =>
    {
        var card = BubbleWindow.Card("Run this command?", "Get-ChildItem");
        BubbleWindow.Scrollable(card);
        BubbleWindow.Resolve(card, "Allowed.");
        var sp = (StackPanel)card.Child;
        Assert.IsType<ScrollViewer>(sp.Children[1]);
        Assert.Equal("Allowed.", ((TextBlock)sp.Children[^1]).Text);
    });

    [Fact]
    public void A_plain_card_can_be_resolved() => Sta(() =>
    {
        var card = BubbleWindow.Card("Let it control?", "body");
        BubbleWindow.Resolve(card, "Control allowed.");
        Assert.Equal("Control allowed.", ((TextBlock)((StackPanel)card.Child).Children[^1]).Text);
    });

    [Theory]
    [InlineData(@"C:\repo\.git::$INDEX_ALLOCATION\config", true)]
    [InlineData(@"C:\Computah\settings.json::$DATA", true)]
    [InlineData(@"C:\repo\a.txt:hidden", true)]
    [InlineData(@"\\?\C:\repo\.git\config", true)]
    [InlineData(@"\\.\C:\x", true)]
    [InlineData(@"C:\repo\src\app.js", false)]
    public void Stream_and_device_paths_are_refused(string path, bool bad) => Assert.Equal(bad, BuiltinSession.BadPathForm(path));

    static HintTag A(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static ScreenMap Map() =>
        new(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(new UiMap()) });

    [Theory]
    [InlineData("alt+s")]
    [InlineData("alt+y")]
    [InlineData("Alt+D")]
    public void Alt_letter_shortcuts_need_confirmation(string keys) =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", keys)) }, Map(), IntPtr.Zero));

    [Fact]
    public void Alt_tab_runs() => Assert.Empty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", "alt+tab")) }, Map(), IntPtr.Zero));

    [Fact]
    public void Tab_is_remembered_across_batches_of_one_loop()
    {
        bool tab = false;
        Assert.Empty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", "tab")), A(("type", "look")) }, Map(), IntPtr.Zero, ref tab));
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", "space")) }, Map(), IntPtr.Zero, ref tab));
    }

    [Theory]
    [InlineData("Download")]
    [InlineData("Télécharger")]
    [InlineData("Upload file")]
    public void Download_and_upload_buttons_need_confirmation(string name)
    {
        var map = new UiMap { Items = { new UiElement(5, "button", name, null, new System.Drawing.Rectangle(100, 100, 80, 30), true) } };
        var sm = new ScreenMap(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(map) });
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "click"), ("element", "5")) }, sm, IntPtr.Zero));
    }

    [Fact]
    public void El_works_like_element_for_actions()
    {
        var found = new List<HintTag>();
        new HintFilter().Feed("<action type=\"click\" el=\"12\"/>", found);
        Assert.Equal("12", found[0].Get("element"));
    }

    [Fact]
    public void Editors_with_terminals_are_known() => Assert.Contains("Code", ContextCapture.Editors);
}
