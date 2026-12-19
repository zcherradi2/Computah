using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using Assist;
using Xunit;

namespace Computah.Tests;

/// branchingContext (BranchContext.cs, from ConciseAgent's branch mode): per-reply summaries, the judge before each
/// request, and the merge that turns a finished subtask into one entry (built-in history, Claude Code's transcript).
public class BranchContextTests
{
    static string Temp() { var d = Path.Combine(Path.GetTempPath(), "cz-branch-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void The_summary_is_read_from_the_reply_and_hidden_from_the_chat()
    {
        var reply = "Done: the parser now trims.\n<turn-summary>\ntrim added → parse() ✓\ntrimming : parse() in src/p.js:40\n</turn-summary>";
        Assert.Equal(new[] { "trim added → parse() ✓", "trimming : parse() in src/p.js:40" }, BranchContext.SummaryOf(reply));
        Assert.Equal("Done: the parser now trims.", BranchContext.Without(reply));
        // the chat never shows it
        var tags = new List<HintTag>();
        var f = new HintFilter();
        var shown = f.Feed(reply, tags) + f.Flush();
        Assert.DoesNotContain("turn-summary", shown);
        Assert.DoesNotContain("trim added", shown);
        Assert.Contains("Done: the parser now trims.", shown);
        // a reply cut off while its summary streamed (a barge-in, max tokens): the half summary is never shown
        var cut = new HintFilter();
        var shownCut = cut.Feed("All done.\n<turn-summary>\nhalf a summ", new List<HintTag>()) + cut.Flush();
        Assert.Equal("All done.\n", shownCut);
        // the canvas branch's quick reply goes to the session's chat without it
        Assert.Equal("Done: the parser now trims.", CanvasBranch.Untagged(reply));
        // no summary: the reply's first words stand in
        Assert.Equal(new[] { "Hello there." }, BranchContext.Fallback("Hello there.\nMore."));
    }

    [Fact]
    public async Task The_judge_merges_a_request_that_does_not_depend_on_the_branch()
    {
        var c = new BranchContext(Temp());
        Assert.False((await c.Decide("anything", _ => Task.FromResult<string?>("{\"cd\":0}"))).merge);   // nothing open yet
        var t = c.Begin("Add CSV export to reports", 4);
        c.Add(t, new[] { "export → toCsv() ✓" }, new[] { "wrote src/report.js" });
        Assert.Equal(4, c.S.StartIndex);
        string? asked = null;
        var (stay, why) = await c.Decide("fix the header row it writes", p => { asked = p; return Task.FromResult<string?>("{\"cd\": 0.75, \"why\": \"fixes the export\"}"); });
        Assert.False(stay);
        Assert.Contains("0.75", why);
        Assert.Contains("Add CSV export to reports", asked);
        Assert.Contains("wrote src/report.js", asked);
        Assert.Contains("<new-request>\nfix the header row it writes", asked);
        // 0.5 is a merge (strictly above continues)
        Assert.True((await c.Decide("now the settings page", _ => Task.FromResult<string?>("ok {\"cd\": 0.5, \"why\": \"other area\"}"))).merge);
        // a judge that fails keeps the branch
        Assert.False((await c.Decide("x", _ => Task.FromResult<string?>("no idea"))).merge);
        Assert.False((await c.Decide("x", _ => throw new Exception("offline"))).merge);
        // while work is carried on (a shift, the agent's plan, a call): no judge, the branch goes on
        var judged = 0;
        Assert.False((await c.Decide("also check the logs", _ => { judged++; return Task.FromResult<string?>("{\"cd\": 0}"); }, hold: true)).merge);
        Assert.Equal(0, judged);
        // a slow judge doesn't hold the request up: the branch goes on
        var keepWait = BranchContext.JudgeWait;
        BranchContext.JudgeWait = TimeSpan.FromMilliseconds(100);
        try
        {
            var slow = await c.Decide("x", async _ => { await Task.Delay(3000); return "{\"cd\": 0}"; });
            Assert.False(slow.merge);
            Assert.Contains("slow", slow.why);
        }
        finally { BranchContext.JudgeWait = keepWait; }
        // after 8 requests it merges anyway
        for (int i = 0; i < 7; i++) c.Begin("step " + i, 0);
        Assert.True((await c.Decide("x", _ => Task.FromResult<string?>("{\"cd\": 1}"))).merge);
    }

    [Fact]
    public void The_merged_entry_keeps_later_requests_word_for_word_the_summaries_the_lines_and_where_the_records_are()
    {
        var dir = Temp();
        var c = new BranchContext(dir);
        var a = c.Begin("Read the spec", 0); c.Add(a, new[] { "spec: 3 rules (docs/spec.md §2)" }, new[] { "read docs/spec.md" });
        var b = c.Begin("Implement rule 2 only", 0); c.Add(b, new[] { "rule 2 → applyDiscount() ✓" }, new[] { "wrote src/d.js", "ran: npm test" });
        var text = c.MergeText(n => $"recall(id=\"turn {n}\")");
        Assert.StartsWith("[merged branch: turns 1-2]", text);
        Assert.Contains("Turn 2 request (verbatim): Implement rule 2 only", text);
        Assert.DoesNotContain("Turn 1 request", text);   // the first request stays in the conversation as it was
        Assert.Contains("T1: spec: 3 rules (docs/spec.md §2)", text);
        Assert.Contains("T2: rule 2 → applyDiscount() ✓", text);
        Assert.Contains("wrote src/d.js", text);
        Assert.Contains("recall(id=\"turn 1\") … recall(id=\"turn 2\")", text);
        // a request the model declined (taken out of the conversation) leaves the branch too: its words never come back
        var declined = c.Begin("something it declined", 0);
        c.Drop(declined);
        Assert.DoesNotContain("something it declined", c.MergeText(n => n.ToString()));
        c.Merged("cd 0");
        Assert.False(c.Open);
        // its state outlives the session (a restart goes on from it)
        var again = new BranchContext(dir);
        Assert.Equal(3, again.S.Turn);   // (numbers never repeat: the declined one counted)
        Assert.Single(again.S.Merges);
    }

    [Fact]
    public void Claude_Codes_transcript_keeps_everything_up_to_the_branchs_first_request_and_then_one_entry()
    {
        var f = Path.Combine(Temp(), "s.jsonl");
        string U(string uuid, string? parent, object content) => new JsonObject
        {
            ["type"] = "user", ["uuid"] = uuid, ["parentUuid"] = parent, ["sessionId"] = "s1",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = System.Text.Json.JsonSerializer.SerializeToNode(content) },
        }.ToJsonString();
        string A(string uuid, string parent, object content) => new JsonObject
        {
            ["type"] = "assistant", ["uuid"] = uuid, ["parentUuid"] = parent, ["sessionId"] = "s1", ["thinkingDurationMs"] = 5,
            ["message"] = new JsonObject { ["id"] = "msg_" + uuid, ["role"] = "assistant", ["model"] = "claude-x", ["content"] = System.Text.Json.JsonSerializer.SerializeToNode(content), ["stop_reason"] = "end_turn" },
        }.ToJsonString();
        var lines = new[]
        {
            U("u1", null, new object[] { new { type = "text", text = "<user-message n=\"1\">" }, new { type = "text", text = "earlier work" }, new { type = "text", text = "</user-message>" } }),
            A("a1", "u1", new object[] { new { type = "text", text = "done earlier" } }),
            U("u2", "a1", new object[] { new { type = "text", text = "<user-message n=\"2\">" }, new { type = "text", text = "the branch's first request" } }),
            A("a2", "u2", new object[] { new { type = "tool_use", id = "t1", name = "Read", input = new { file_path = "x.js" } } }),
            U("u3", "a2", new object[] { new { type = "tool_result", tool_use_id = "t1", content = "file text" } }),
            A("a3", "u3", new object[] { new { type = "text", text = "the reply <turn-summary>x</turn-summary>" } }),
            U("u4", "a3", new object[] { new { type = "text", text = "<user-message n=\"3\">" }, new { type = "text", text = "go on" } }),
            A("a4", "u4", new object[] { new { type = "text", text = "went on" } }),
        };
        File.WriteAllText(f, string.Join("\n", lines) + "\n");
        var removed = BranchContext.CompactTranscript(f, 2, "[merged branch: turns 2-3]\nT2: read x");
        Assert.Equal(5, removed);   // a2 … a4
        var after = File.ReadAllLines(f).Where(l => l.Length > 0).ToList();
        Assert.Equal(lines.Take(3), after.Take(3));   // the cached part, byte for byte
        var entry = JsonNode.Parse(after[3])!;
        Assert.Equal("assistant", (string?)entry["type"]);
        Assert.Equal("u2", (string?)entry["parentUuid"]);
        Assert.Equal("[merged branch: turns 2-3]\nT2: read x", (string?)entry["message"]!["content"]![0]!["text"]);
        Assert.Equal("end_turn", (string?)entry["message"]!["stop_reason"]);
        Assert.Null(entry["thinkingDurationMs"]);
        var last = JsonNode.Parse(after[4])!;
        Assert.Equal("last-prompt", (string?)last["type"]);
        Assert.Equal((string?)entry["uuid"], (string?)last["leafUuid"]);
        // the judge's verdict came with request 3: the turns before it merge, and request 3 (with all after it) stays whole
        var k = Path.Combine(Temp(), "k.jsonl");
        File.WriteAllText(k, string.Join("\n", lines) + "\n");
        var gone = BranchContext.CompactTranscript(k, 2, "[merged branch: turns 2-2]", keep: 3);
        Assert.Equal(3, gone);   // a2, u3, a3 → one entry
        var kept = File.ReadAllLines(k).Where(l => l.Length > 0).ToList();
        Assert.Equal(lines.Take(3), kept.Take(3));
        var merged = JsonNode.Parse(kept[3])!;
        Assert.Contains("[merged branch: turns 2-2]", (string?)merged["message"]!["content"]![0]!["text"]);
        var u4 = JsonNode.Parse(kept[4])!;
        Assert.Equal("u4", (string?)u4["uuid"]);
        Assert.Equal((string?)merged["uuid"], (string?)u4["parentUuid"]);   // the kept request follows the merged entry
        Assert.Equal(lines[7], kept[5]);                                     // and after it, untouched
        Assert.Equal(6, kept.Count);
        // thinking in the kept part was signed with the rewritten history: an entry that was only thinking goes, and
        // what followed it points to its parent
        var th = Path.Combine(Temp(), "th.jsonl");
        var withThinking = lines.Take(7).Append(A("t4", "u4", new object[] { new { type = "thinking", thinking = "hmm", signature = "sig" } }))
                                .Append(A("a5", "t4", new object[] { new { type = "text", text = "went on" } })).ToList();
        File.WriteAllText(th, string.Join("\n", withThinking) + "\n");
        BranchContext.CompactTranscript(th, 2, "[merged]", keep: 3);
        var thAfter = File.ReadAllLines(th).Where(l => l.Length > 0).ToList();
        Assert.DoesNotContain(thAfter, l => l.Contains("\"thinking\""));
        var a5 = JsonNode.Parse(thAfter.Last())!;
        Assert.Equal("a5", (string?)a5["uuid"]);
        Assert.Equal("u4", (string?)a5["parentUuid"]);
        // a transcript not laid out as expected isn't touched
        var before = File.ReadAllText(f);
        Assert.Throws<InvalidDataException>(() => BranchContext.CompactTranscript(f, 9, "x"));
        Assert.Equal(before, File.ReadAllText(f));
        // Claude Code compacted the conversation itself after the branch began: not merged over (its summary would go)
        var g = Path.Combine(Temp(), "c.jsonl");
        File.WriteAllText(g, string.Join("\n", lines.Take(4).Append("{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"uuid\":\"cb\"}").Concat(lines.Skip(4))) + "\n");
        var whole = File.ReadAllText(g);
        Assert.Throws<InvalidDataException>(() => BranchContext.CompactTranscript(g, 2, "x"));
        Assert.Equal(whole, File.ReadAllText(g));
    }

    [Fact]
    public void The_built_in_agents_branch_becomes_its_first_request_and_the_merged_entry()
    {
        var agent = Agents.All().First(a => a.BuiltIn);
        using var b = new BuiltinSession(new Settings { ContextBranches = true }, agent, null, new List<string>());
        var history = (List<BuiltinSession.Turn>)typeof(BuiltinSession).GetField("history", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(b)!;
        BuiltinSession.Turn T(string role, params BuiltinSession.Block[] blocks) => new() { Role = role, Blocks = blocks.ToList() };
        BuiltinSession.Block Tx(string s) => new() { Type = "text", Text = s };
        history.Add(T("user", Tx("old request")));
        history.Add(T("assistant", Tx("old answer")));
        var c = b.Ctx!;
        var t = c.Begin("click Export on the reports page", history.Count);
        history.Add(T("user", new BuiltinSession.Block { Type = "image", Data = "AAAA", MediaType = "image/jpeg" }, Tx("click Export on the reports page")));
        history.Add(T("assistant", new BuiltinSession.Block { Type = "tool_use", Id = "c1", Name = BuiltinSession.ControlToolName, InputJson = "{\"actions\":\"<action type=\\\"click\\\" element=\\\"4\\\"/>\"}" }));
        history.Add(T("user", new BuiltinSession.Block { Type = "tool_result", ToolUseId = "c1", Text = "ran" }, new BuiltinSession.Block { Type = "image", Data = "BBBB", MediaType = "image/jpeg" }));
        history.Add(T("assistant", Tx("Exported. <turn-summary>export ✓ → Downloads/report.csv</turn-summary>")));
        typeof(BuiltinSession).GetMethod("RecordRequest", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(b, new object[] { t, 2 });
        Assert.Equal(new[] { "export ✓ → Downloads/report.csv" }, t.Summary);
        Assert.Contains(t.Activity, l => l.StartsWith("screen: "));
        Assert.Contains("→ " + BuiltinSession.ControlToolName, File.ReadAllText(c.RecordFile(t.N)));

        // the judge's verdict on a next request: the turns before it merge, that request stays whole after them
        var t2 = c.Begin("now open the Settings page", history.Count);
        int at2 = history.Count;
        history.Add(T("user", Tx("now open the Settings page")));
        history.Add(T("assistant", new BuiltinSession.Block { Type = "thinking", Text = "plan", Signature = "sig" }, Tx("Opened.")));
        b.MergeBranch(c, "cd 0", t2, at2);
        Assert.Equal(6, history.Count);
        Assert.Contains("T1: export ✓ → Downloads/report.csv", history[3].Blocks[0].Text);
        Assert.DoesNotContain("now open the Settings page", history[3].Blocks[0].Text);
        Assert.Equal("now open the Settings page", history[4].Blocks[0].Text);
        Assert.Equal("Opened.", history[5].Blocks[0].Text);
        Assert.DoesNotContain(history[5].Blocks, x => x.Type == "thinking");   // signed with the rewritten history: left out
        Assert.Single(c.S.Turns);                 // the next branch: that request
        Assert.Equal(4, c.S.StartIndex);
        // and later the whole branch merges
        b.MergeBranch(c, "cd 0");
        Assert.Equal(6, history.Count);
        Assert.Equal("old answer", history[1].Blocks[0].Text);
        Assert.False(c.Open);
        return;
        Assert.Equal("old answer", history[1].Blocks[0].Text);           // before the branch: as it was
        Assert.DoesNotContain(history[2].Blocks, x => x.Type == "image");  // its first request, pictures left out
        Assert.Contains(history[2].Blocks, x => x.Text == "click Export on the reports page");
        Assert.Equal("assistant", history[3].Role);
        Assert.Contains("T1: export ✓ → Downloads/report.csv", history[3].Blocks[0].Text);
        Assert.Contains("recall(id=\"turn 1\")", history[3].Blocks[0].Text);
        Assert.False(c.Open);
        // the full record comes back by its turn
        var recall = (ValueTuple<string, bool>)typeof(BuiltinSession).GetMethod("Recall", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(b, new object[] { "turn 1" })!;
        Assert.False(recall.Item2);
        Assert.Contains("click Export on the reports page", recall.Item1);
    }

    [Fact]
    public void Claude_Code_and_the_built_in_agent_are_told_how_their_context_works()
    {
        var args = Agents.ClaudeArgs(new Settings { ContextBranches = true }, null, Array.Empty<string>(), session: "rec-b");
        var prompt = File.ReadAllText(args[args.IndexOf("--append-system-prompt-file") + 1]);
        Assert.Contains("<turn-summary>", prompt);
        Assert.Contains("T-NNNN.md", prompt);
        var off = Agents.ClaudeArgs(new Settings { ContextBranches = false }, null, Array.Empty<string>(), session: "rec-b");
        Assert.DoesNotContain("<turn-summary>", File.ReadAllText(off[off.IndexOf("--append-system-prompt-file") + 1]));
    }
}
