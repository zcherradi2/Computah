using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// Which action batches need the user's confirmation even when control is "on".
public class ActionSafetyTests
{
    static HintTag A(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    // a "monitor" far off every real screen: nothing on the tester's desktop (a terminal under the point) can change the result
    const int O = -30000;

    static ScreenMap Map()
    {
        var map = new UiMap
        {
            Items =
            {
                new UiElement(5, "button", "Send", null, new Rectangle(O + 100, O + 100, 80, 30), true),
                new UiElement(6, "button", "Bold", null, new Rectangle(O + 300, O + 100, 30, 30), true),
            },
        };
        return new ScreenMap(new CapturedContext
        {
            Monitor = new Rectangle(O, O, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(map),
        });
    }

    static List<string> Why(params HintTag[] acts) => ActionSafety.Reasons(acts.ToList(), Map(), IntPtr.Zero);

    [Fact] public void Enter_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "key"), ("keys", "Enter"))));
    [Fact] public void Ctrl_enter_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "key"), ("keys", "ctrl + enter"))));
    [Fact] public void Typed_line_break_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "type"), ("text", "hi\nthere"))));
    [Fact] public void Clicking_send_by_element_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "click"), ("element", "5"))));
    [Fact] public void Clicking_send_by_position_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "click"), ("x", "140"), ("y", "115"))));
    [Fact] public void Alt_f4_needs_confirmation() => Assert.NotEmpty(Why(A(("type", "key"), ("keys", "alt+f4"))));

    [Fact]
    public void Ordinary_actions_run() =>
        Assert.Empty(Why(A(("type", "click"), ("element", "6")), A(("type", "type"), ("text", "hello")),
                         A(("type", "key"), ("keys", "ctrl+s")), A(("type", "look"))));
}

public class ActionSafetyMoreTests
{
    static HintTag A(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static ScreenMap Map(string name)
    {
        var map = new UiMap { Items = { new UiElement(5, "button", name, null, new System.Drawing.Rectangle(100, 100, 80, 30), true) } };
        return new ScreenMap(new CapturedContext { Monitor = new System.Drawing.Rectangle(0, 0, 1920, 1080), FullW = 1920, FullH = 1080, ElementsTask = Task.FromResult<UiMap?>(map) });
    }

    [Theory]
    [InlineData("Envoyer")]
    [InlineData("Supprimer")]
    [InlineData("Valider la commande")]
    [InlineData("Confirmer")]
    [InlineData("Enviar")]
    [InlineData("Löschen")]
    [InlineData("إرسال")]
    public void Outward_buttons_in_other_languages_need_confirmation(string name) =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "click"), ("element", "5")) }, Map(name), IntPtr.Zero));

    [Fact]
    public void Carriage_return_needs_confirmation() =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "type"), ("text", "hi\r")) }, Map("Bold"), IntPtr.Zero));

    [Fact]
    public void Tab_then_space_needs_confirmation() =>
        Assert.NotEmpty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", "tab")), A(("type", "key"), ("keys", "space")) }, Map("Bold"), IntPtr.Zero));

    [Fact]
    public void Space_alone_runs() =>
        Assert.Empty(ActionSafety.Reasons(new() { A(("type", "key"), ("keys", "space")) }, Map("Bold"), IntPtr.Zero));
}

public class AccessTests
{
    [Theory]
    [InlineData(@"C:\proj\a.txt", @"C:\proj", true)]
    [InlineData(@"C:\proj", @"C:\proj\", true)]
    [InlineData(@"C:\project2\a.txt", @"C:\proj", false)]
    [InlineData(@"D:\x", @"C:\", false)]
    [InlineData(@"C:\x", @"C:", true)]
    public void Folder_checks_respect_the_separator(string path, string root, bool under) =>
        Assert.Equal(under, SharedAccess.IsUnder(path, root));

    [Theory]
    [InlineData("xterm-helper-textarea", "Terminal 1, bash", true)]
    [InlineData("TermControl", "", true)]
    [InlineData("Chrome_RenderWidgetHostHWND", "Editor", false)]
    public void Embedded_terminals_are_recognised(string cls, string name, bool terminal) =>
        Assert.Equal(terminal, ContextCapture.LooksLikeTerminal(cls, name));
}
