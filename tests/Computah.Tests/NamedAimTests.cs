using System.Collections.Generic;
using System.Drawing;
using Assist;
using Xunit;

namespace Computah.Tests;

/// name="…" on a click, type or scroll: the control is looked up in the window when the step runs, so a batch goes on
/// past a click that opens a page or dialog (the agent sent one click and a forced screenshot per call before).
public class NamedAimTests
{
    static HintTag Tag(params (string K, string V)[] at)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in at) t.Attr[k] = v;
        return t;
    }

    static UiElement El(int id, string type, string name, int x, int y, int w = 80, int h = 24, bool enabled = true, string? value = null) =>
        new(id, type, name, value, new Rectangle(x, y, w, h), enabled);

    [Fact]
    public void A_step_with_a_name_and_no_other_aim_is_named()
    {
        Assert.Equal("Save", ActionRunner.Named(Tag(("type", "click"), ("name", " Save "))));
        Assert.Equal("Customer", ActionRunner.Named(Tag(("type", "type"), ("name", "Customer"), ("text", "Dupont"))));
        // element or x/y win; checks and keys aren't aimed
        Assert.Null(ActionRunner.Named(Tag(("type", "click"), ("name", "Save"), ("element", "4"))));
        Assert.Null(ActionRunner.Named(Tag(("type", "click"), ("name", "Save"), ("x", "10"), ("y", "10"))));
        Assert.Null(ActionRunner.Named(Tag(("type", "key"), ("name", "Save"), ("keys", "enter"))));
        Assert.Null(ActionRunner.Named(Tag(("type", "click"), ("name", "  "))));
        // once found it carries a stand-in element and the x/y it resolved to, and is still described by its name
        var found = Tag(("type", "click"), ("name", "Save"), ("element", "900001"), ("x", "5"), ("y", "5"), (ActionRunner.NamedMark, "1"));
        Assert.Equal("Save", ActionRunner.Named(found));
        Assert.Equal("Click \"Save\"", ActionRunner.Describe(found));
    }

    [Fact]
    public void The_exact_name_wins_then_the_start_then_a_part()
    {
        var items = new List<UiElement>
        {
            El(1, "button", "Save as…", 10, 10),
            El(2, "button", "Save", 100, 10),
            El(3, "link", "Autosave settings", 200, 10),
        };
        Assert.Equal(2, ActionRunner.PickNamed(items, "save", null, 0, out _)!.Id);
        Assert.Equal(1, ActionRunner.PickNamed(items, "Save as", null, 0, out _)!.Id);
        Assert.Equal(3, ActionRunner.PickNamed(items, "settings", null, 0, out _)!.Id);
        Assert.Null(ActionRunner.PickNamed(items, "Delete", null, 0, out var why));
        Assert.Contains("no control named \"Delete\"", why);
    }

    [Fact]
    public void Text_and_nested_copies_of_one_control_count_once()
    {
        // a list item and the text inside it, a button inside a same-named group: one spot, not "2 match"
        var items = new List<UiElement>
        {
            El(1, "list item", "Fournisseurs", 0, 100, 200, 30),
            El(2, "text", "Fournisseurs", 20, 105, 90, 20),
            El(3, "list item", "Clients", 0, 130, 200, 30),
        };
        var el = ActionRunner.PickNamed(items, "Fournisseurs", null, 0, out var why);
        Assert.NotNull(el);
        Assert.Equal(1, el!.Id);
        var nested = new List<UiElement> { El(1, "button", "Nouveau", 0, 0, 200, 60), El(2, "button", "Nouveau", 10, 10, 80, 24) };
        Assert.Equal(2, ActionRunner.PickNamed(nested, "Nouveau", null, 0, out _)!.Id);
    }

    [Fact]
    public void Several_matches_need_a_role_or_nth_instead_of_a_guess()
    {
        var items = new List<UiElement>
        {
            El(1, "button", "Supprimer", 500, 300),
            El(2, "button", "Supprimer", 500, 100),
            El(3, "link", "Supprimer", 500, 500),
        };
        Assert.Null(ActionRunner.PickNamed(items, "Supprimer", null, 0, out var why));
        Assert.Contains("3 controls match", why);
        Assert.Contains("nth", why);
        Assert.Equal(3, ActionRunner.PickNamed(items, "Supprimer", "link", 0, out _)!.Id);
        // nth counts in reading order (top to bottom), not list order
        Assert.Equal(2, ActionRunner.PickNamed(items, "Supprimer", "button", 1, out _)!.Id);
        Assert.Equal(1, ActionRunner.PickNamed(items, "Supprimer", "button", 2, out _)!.Id);
        Assert.Null(ActionRunner.PickNamed(items, "Supprimer", "button", 3, out why));
        Assert.Contains("only 2", why);
    }

    [Fact]
    public void A_disabled_twin_gives_way_to_the_enabled_one()
    {
        var items = new List<UiElement> { El(1, "button", "Valider", 0, 0, enabled: false), El(2, "button", "Valider", 0, 50) };
        Assert.Equal(2, ActionRunner.PickNamed(items, "Valider", null, 0, out _)!.Id);
    }

    [Fact]
    public void The_chat_shows_a_named_step_by_its_name()
    {
        var said = BuiltinSession.ControlSummary("<action type=\"click\" name=\"New invoice\"/><action type=\"type\" name=\"Customer\" text=\"Dupont\"/>");
        Assert.Contains("Click \"New invoice\"", said);
        Assert.Contains("in \"Customer\"", said);
    }

    [Fact]
    public void Claude_Codes_own_compaction_is_only_a_safety_net_past_the_branch_merge()
    {
        // twice the size (+ the ~12k it keeps short of its window): the branch merges first (MidTurnMerge cuts at +40k)
        Assert.Equal("252000", Agents.CompactWindow(120_000));
        Assert.True(int.Parse(Agents.CompactWindow(120_000)!) - 12_000 > 120_000 + BubbleWindow.MergeCutAfter);
        Assert.Equal("132000", Agents.CompactWindow(20_000));
        Assert.Null(Agents.CompactWindow(0));
        var env = new Dictionary<string, string?>();
        Agents.ClaudeEnv(env);
        Assert.Equal(Agents.CompactWindow(Settings.Load().AutoCompactTokens), env.TryGetValue("CLAUDE_CODE_AUTO_COMPACT_WINDOW", out var w) ? w : null);
    }

    [Fact]
    public void The_wrap_up_asks_for_a_hand_over_and_the_carry_on_points_at_it()
    {
        Assert.Contains("merges into the session", BubbleWindow.WrapUpNote);
        Assert.Contains("hand-over", BubbleWindow.WrapUpNote);
        Assert.Contains("Don't start anything new", BubbleWindow.WrapUpNote);
        Assert.Contains("summary and its last messages", BubbleWindow.CarryOnNote);
    }
}
