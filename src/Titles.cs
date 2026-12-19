using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Assist;

/// Names a session from its first exchange, using a quick one-shot run of the same agent.
static class Titles
{
    public static async Task<string?> GenerateAsync(AgentInfo agent, string userText, string answer)
    {
        if (agent.Path == null && !agent.BuiltIn) return null;
        var prompt =
            "Write a short title (3 to 6 words) for the conversation below, in the language the user wrote in. " +
            "It should say what the user wanted help with. Reply with only the title: no quotes, no trailing period.\n\n" +
            $"User: {Clip(userText, 800)}\n\nAssistant: {Clip(answer, 1500)}";

        var text = await AgentCall.AskAsync(agent, prompt, Roles.Helpers, 2000, "title");
        return text == null ? null : Clean(text);
    }

    static string? Clean(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line == null) return null;
        line = line.Trim('"', '\'', '*', '#', '`', ' ', '“', '”').TrimEnd('.');
        if (line.StartsWith("Title:", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
        if (line.Length == 0) return null;
        return line.Length > 60 ? line[..60].TrimEnd() + "…" : line;
    }

    static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
