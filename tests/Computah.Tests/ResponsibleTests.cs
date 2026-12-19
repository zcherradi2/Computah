using System.IO;
using Assist;
using Xunit;

namespace Computah.Tests;

public class ResponsibleTests
{
    [Fact]
    public void Parses_reply_and_decisions()
    {
        var a = Responsible.Parse("""
            {"reply": "Use the pretty chain by default.", "decisions": [
              {"question": "JSON or pretty?", "answer": "Pretty chain", "why": "they read it in a terminal", "confidence": "high"},
              {"question": "Tie-break", "answer": "Common words", "why": "", "confidence": "LOW"},
              {"question": "empty", "answer": ""}]}
            """);
        Assert.NotNull(a);
        Assert.Equal("Use the pretty chain by default.", a!.Reply);
        Assert.Equal(2, a.Decisions.Count);
        Assert.Equal("low", a.Decisions[1].Confidence);
    }

    [Fact]
    public void Tolerates_a_code_fence_and_plain_text()
    {
        Assert.Equal("Keep going.", Responsible.Parse("```json\n{\"reply\": \"Keep going.\", \"decisions\": []}\n```")!.Reply);
        Assert.Equal("Just continue with tests.", Responsible.Parse("Just continue with tests.")!.Reply);
        Assert.Null(Responsible.Parse("   "));
    }

    [Fact]
    public void Prompt_forbids_branching_and_carries_the_context()
    {
        var p = Responsible.BuildPrompt("build a word ladder", new[] { "prefer simple output" },
            new[] { new ResponsibleDecision("JSON or pretty?", "pretty", "", "high", DateTime.Now) }, "Should I add JSON?", "17:13", 3);
        Assert.Contains("ONE clear decision", p);
        Assert.Contains("make several versions", p);   // named as forbidden
        Assert.Contains("prefer simple output", p);
        Assert.Contains("JSON or pretty? -> pretty", p);
        Assert.Contains("Should I add JSON?", p);
        Assert.Contains("\"reply\"", p);              // the JSON shape survived the raw string
    }

    [Fact]
    public void Live_call_when_asked()
    {
        if (Environment.GetEnvironmentVariable("RESPONSIBLE_LIVE") is not { } outFile) return;
        var a = Responsible.AskAsync(Agents.All().First(x => x.Id == "computah-deepseek"),
            "Build a Python word-ladder solver (cold -> warm) with a hand-written word list and passing unit tests. Two things I haven't " +
            "decided: should the CLI print JSON or a pretty arrow chain, and when several shortest ladders exist, prefer the most common " +
            "words or the alphabetically first?",
            new[] { "make sure the tests pass" }, Array.Empty<ResponsibleDecision>(),
            "The solver works and 31 tests pass. Two open questions before I go on: 1) default output, JSON or the arrow chain? " +
            "2) tie-break between equally short ladders: most common words or alphabetical? Should I build both behind flags?",
            "17:30", 12, CancellationToken.None).GetAwaiter().GetResult();
        File.WriteAllText(outFile, a == null ? "NULL" :
            a.Reply + "\n---\n" + string.Join("\n", a.Decisions.Select(d => $"{d.Question} -> {d.Answer} ({d.Why}) [{d.Confidence}]")));
    }
}
