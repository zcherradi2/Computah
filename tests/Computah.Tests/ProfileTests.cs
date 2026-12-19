using Assist;
using Xunit;

namespace Computah.Tests;

public class ProfileTests
{
    static Profile With(params (string id, string text, string source)[] facts)
    {
        var p = new Profile { Name = "Sam" };
        foreach (var (id, text, source) in facts) p.Facts.Add(new Profile.Fact { Id = id, Text = text, Source = source, Category = "work" });
        p.NextId = 100;
        return p;
    }

    [Fact]
    public void The_learner_never_touches_facts_the_user_wrote()
    {
        var p = With(("f1", "Prefers French replies", "user"), ("f2", "Uses VS Code", "learned"));
        p.Apply(new[] { new Profile.Op("update", "f1", "Prefers English", null), new Profile.Op("remove", "f1", null, null),
                        new Profile.Op("update", "f2", "Uses Rider", "tools") });
        Assert.Equal("Prefers French replies", p.Facts.Single(f => f.Id == "f1").Text);
        // a learned fact isn't rewritten either: the change waits for the user's OK
        Assert.Equal("Uses VS Code", p.Facts.Single(f => f.Id == "f2").Text);
        var sg = Assert.Single(p.Suggestions);
        Assert.Equal(("update", "f2", "Uses Rider"), (sg.Kind, sg.FactId, sg.Text));
        p.Accept(sg);
        Assert.Equal("Uses Rider", p.Facts.Single(f => f.Id == "f2").Text);
        Assert.Empty(p.Suggestions);
    }

    [Fact]
    public void A_removal_is_only_suggested_until_accepted()
    {
        var p = With(("f2", "Uses VS Code", "learned"));
        p.Apply(new[] { new Profile.Op("remove", "f2", null, null) });
        Assert.Single(p.Facts);
        p.Accept(p.Suggestions.Single());
        Assert.Empty(p.Facts);
    }

    [Fact]
    public void Duplicates_are_skipped_long_texts_cut_and_unknown_categories_become_other()
    {
        var p = With(("f1", "Works as a C# developer.", "learned"));
        p.Apply(new[] { new Profile.Op("add", null, "works as a C# developer", "work"),
                        new Profile.Op("add", null, new string('a', 500), "nonsense") });
        Assert.Equal(2, p.Facts.Count);
        Assert.True(p.Facts[1].Text.Length <= Profile.MaxFactLength + 1);
        Assert.Equal("other", p.Facts[1].Category);
    }

    [Fact]
    public void Past_the_limit_the_oldest_learned_fact_goes_never_the_users()
    {
        var p = With(("u", "Mine", "user"));
        p.Facts[0].Updated = DateTime.Now.AddYears(-5);
        for (int i = 0; i < Profile.MaxFacts; i++) p.Apply(new[] { new Profile.Op("add", null, "fact number " + i, "work") });
        Assert.Equal(Profile.MaxFacts, p.Facts.Count);
        Assert.Contains(p.Facts, f => f.Id == "u");
        Assert.DoesNotContain(p.Facts, f => f.Text == "fact number 0");
    }

    [Fact]
    public void Learning_waits_for_enough_new_conversation_but_not_when_told_to_remember()
    {
        var h = new List<Turn> { new(true, "open the report", null), new(false, "done", null) };
        Assert.False(Profile.Learner.Due(h, 0, closing: false));
        Assert.True(Profile.Learner.Due(h, 0, closing: true));
        Assert.False(Profile.Learner.Due(h, 2, closing: true));                       // already read
        h.Add(new(true, "remember that I deploy on Fridays", null));
        Assert.True(Profile.Learner.Due(h, 2, closing: false));
        var notes = new List<Turn> { new(true, "[Computah] Shift nudge", null), new(true, "[Computah] step-in", null),
                                     new(true, "[Computah] x", null), new(true, "[Computah] y", null) };
        Assert.False(Profile.Learner.Due(notes, 0, closing: false));                  // Computah's own notes don't count
    }

    [Fact]
    public void The_learners_reply_is_parsed_and_junk_is_ignored()
    {
        var ops = Profile.Learner.Parse("""Sure: {"changes": [{"op": "add", "text": "Lives in Rabat", "category": "context"}, {"op": "explode"}, {"op": "remove", "id": "f2"}]}""");
        Assert.NotNull(ops);
        Assert.Equal(new[] { "add", "remove" }, ops!.Select(o => o.Kind));
        Assert.Null(Profile.Learner.Parse("no json here"));
    }

    [Fact]
    public void The_prompt_section_lists_what_is_known_and_is_empty_without_a_profile()
    {
        Assert.Equal("", new Profile().ForPrompt());
        var text = With(("f1", "Builds Computah", "learned")).ForPrompt();
        Assert.Contains("Name: Sam", text);
        Assert.Contains("[work] Builds Computah", text);
    }

    [Fact]
    public void Responsible_sees_the_profile()
    {
        var prompt = Responsible.BuildPrompt("goal", new List<string>(), new List<ResponsibleDecision>(), "should I?", "08:00", 60, 0, "ABOUT THE USER\nName: Sam");
        Assert.Contains("Name: Sam", prompt);
        Assert.Contains("Decide as THIS person would", prompt);
    }
}
