using Assist;
using Xunit;

namespace Computah.Tests;

[Collection("settings file")]
public class ChosenAgentTests
{
    static AgentInfo A(string id) => Agents.All().First(a => a.Id == id);

    [Fact]
    public void One_shots_take_the_roles_model_with_each_harness_flag()
    {
        var claude = AgentCall.OneShotArgs(A("claude"), "sonnet");
        Assert.Equal("sonnet", claude[claude.IndexOf("--model") + 1]);
        Assert.Single(claude, a => a == "--model");                       // the title args' haiku is replaced
        var codex = AgentCall.OneShotArgs(A("codex"), "gpt-x");
        Assert.Equal(new[] { "exec", "-m", "gpt-x" }, codex.Take(3));
        Assert.DoesNotContain("--model", AgentCall.OneShotArgs(A("claude"), ""));   // empty: the harness's default
        Assert.DoesNotContain(AgentCall.OneShotArgs(A("qwen"), ""), a => a.Contains("title"));
    }

    [Fact]
    public void Roles_default_sensibly_and_keep_their_own_choice()
    {
        var s = new Settings();
        var ds = A("computah-deepseek");
        Assert.Equal("deepseek-chat", AgentCall.ModelFor(ds, Roles.Responsible, s));          // the tasks default
        Assert.Equal(ds.Provider.TitleModel, AgentCall.ModelFor(ds, Roles.Helpers, s));       // the small one
        s.SetRoleModel(ds.Id, Roles.Responsible, "deepseek-reasoner");
        Assert.Equal("deepseek-reasoner", AgentCall.ModelFor(ds, Roles.Responsible, s));
        Assert.Equal("deepseek-chat", AgentCall.ModelFor(ds, Roles.TellMe, s));
        s.SetRoleModel(ds.Id, Roles.Responsible, "");
        Assert.Equal("deepseek-chat", AgentCall.ModelFor(ds, Roles.Responsible, s));
        Assert.Equal("haiku", AgentCall.ModelFor(A("claude"), Roles.Helpers, s));
        s.SetRoleModel("claude", Roles.Tasks, "opus");
        Assert.Equal("opus", s.ModelFor("claude"));                                           // tasks = the agent's model
    }

    [Fact]
    public void Codex_models_come_from_its_own_cache_without_hidden_ones()
    {
        var f = System.IO.Path.GetTempFileName();
        System.IO.File.WriteAllText(f, """{"models":[{"slug":"gpt-a","display_name":"GPT A","visibility":"list"},{"slug":"gpt-hidden","visibility":"hide"}]}""");
        try
        {
            var list = ModelCatalog.Codex(f);
            Assert.Equal(new[] { "gpt-a" }, list.Select(c => c.Id));
            Assert.Equal("GPT A (gpt-a)", list[0].Label);
        }
        finally { System.IO.File.Delete(f); }
    }

    [Fact]
    public void Nothing_runs_without_a_chosen_agent()
    {
        var s = Settings.Load();
        var before = s.Agent;
        try { s.Agent = ""; s.Save(); Assert.Null(AgentCall.Chosen()); }
        finally { s.Agent = before; s.Save(); }
    }
}
