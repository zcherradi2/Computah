using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Assist;

/// One-shot calls for Computah's own helpers (Responsible, the profile learner, the notes check, /tellme, titles),
/// always on the agent the person chose and nothing else: the built-in agent through its API (its small model for
/// small jobs, the chosen model otherwise), Claude Code / Codex / Qwen through their own command line, exactly as
/// they run for the person. No agent chosen (or not usable): the helper doesn't run.
static class AgentCall
{
    /// The agent the person chose (settings.agent), if it can run.
    public static AgentInfo? Chosen() => Agents.Resolve(Settings.Load());

    /// The model a role uses on this agent: the one chosen for it (tray → Models…), else its default — the agent's
    /// small model for helpers, the tasks model for the rest. "" = the harness's own default (no flag).
    public static string ModelFor(AgentInfo agent, string role, Settings s)
    {
        if (s.RoleModel(agent.Id, role) is { Length: > 0 } chosen) return chosen;
        if (role == Roles.Helpers)
            return agent.BuiltIn ? agent.Provider.TitleModel : agent.Id == "claude" ? "haiku" : "";
        if (s.ModelFor(agent.Id) is { Length: > 0 } tasks) return tasks;
        return agent.BuiltIn ? agent.Provider.DefaultModel : "";
    }

    /// A one-shot call with pasted images (JPEG base64): the built-in agent gets them as image blocks, Codex as image
    /// files (-i); other agents can't take images in a one-shot run and are told so.
    public static async Task<string?> AskWithImagesAsync(AgentInfo agent, string prompt, List<string> images, string role, int maxTokens, string what)
    {
        if (images.Count == 0) return await AskAsync(agent, prompt, role, maxTokens, what);
        if (agent.BuiltIn)
        {
            try
            {
                if (agent.Provider.OpenAi)
                    return await OpenAiChat.OnceAsync(agent.Provider, ModelFor(agent, role, Settings.Load()), prompt, images, maxTokens);
                var blocks = new List<Anthropic.Models.Messages.ContentBlockParam>();
                foreach (var img in images)
                    blocks.Add(new Anthropic.Models.Messages.ImageBlockParam
                    {
                        Source = new Anthropic.Models.Messages.Base64ImageSource { Data = img, MediaType = Anthropic.Models.Messages.MediaType.ImageJpeg },
                    });
                blocks.Add(new Anthropic.Models.Messages.TextBlockParam { Text = prompt });
                var msg = await BuiltinProviders.Client(agent.Provider).Messages.Create(new Anthropic.Models.Messages.MessageCreateParams
                {
                    Model = ModelFor(agent, role, Settings.Load()), MaxTokens = maxTokens,
                    Messages = [new Anthropic.Models.Messages.UserMessageParam { Content = blocks }],
                });
                return string.Concat(msg.Content.Select(b => b.Value).OfType<Anthropic.Models.Messages.TextBlock>().Select(t => t.Text));
            }
            catch (Exception ex) { Paths.Log($"{what} ({agent.Name}): {ex.Message.Split('\n')[0]}"); return null; }
        }
        if (agent.Id == "codex")
        {
            var files = new List<string>();
            try
            {
                foreach (var img in images)
                {
                    var f = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"computah-oneshot-{Guid.NewGuid():N}.jpg");
                    System.IO.File.WriteAllBytes(f, Convert.FromBase64String(img));
                    files.Add(f);
                }
                return await AskAsync(agent, prompt, role, maxTokens, what, files.SelectMany(f => new[] { "-i", f }).ToList());
            }
            finally { foreach (var f in files) try { System.IO.File.Delete(f); } catch { } }
        }
        return await AskAsync(agent, prompt + $"\n\n(The user also pasted {images.Count} image(s), which can't be shown to you here: ask them to describe it if it matters.)", role, maxTokens, what);
    }

    /// role: which of Computah's jobs this is (Roles): its model comes from ModelFor. extra: arguments before the
    /// prompt (Codex: images).
    public static async Task<string?> AskAsync(AgentInfo agent, string prompt, string role, int maxTokens, string what, List<string>? extra = null)
    {
        bool small = role == Roles.Helpers;
        if (agent.BuiltIn)
        {
            try
            {
                var s = Settings.Load();
                var model = ModelFor(agent, role, s);
                if (agent.Provider.OpenAi) return await OpenAiChat.OnceAsync(agent.Provider, model, prompt, null, maxTokens);
                var msg = await BuiltinProviders.Client(agent.Provider).Messages.Create(new Anthropic.Models.Messages.MessageCreateParams
                {
                    Model = model, MaxTokens = maxTokens,
                    Messages = [new Anthropic.Models.Messages.UserMessageParam { Content = prompt }],
                });
                return string.Concat(msg.Content.Select(b => b.Value).OfType<Anthropic.Models.Messages.TextBlock>().Select(t => t.Text));
            }
            catch (Exception ex) { Paths.Log($"{what} ({agent.Name}): {ex.Message.Split('\n')[0]}"); return null; }
        }
        if (agent.Path == null) return null;
        try
        {
            var (launchFile, launchPrefix) = Agents.Launcher(agent.Path);
            var psi = new ProcessStartInfo(launchFile)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Paths.Workspace,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            };
            var oneShot = OneShotArgs(agent, ModelFor(agent, role, Settings.Load()));
            if (extra is { Count: > 0 }) oneShot.InsertRange(oneShot.Count > 0 && oneShot[^1] == "-" ? oneShot.Count - 1 : oneShot.Count, extra);
            foreach (var a in launchPrefix.Concat(oneShot)) psi.ArgumentList.Add(a);   // node + script first for npm shims
            psi.Environment.Remove("CLAUDECODE");
            psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
            Agents.HideComputahKeys(psi.Environment);
            using var p = Process.Start(psi)!;
            await p.StandardInput.WriteAsync(prompt);
            p.StandardInput.Close();
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (await Task.WhenAny(read, Task.Delay(small ? 60000 : 180000)) != read)
            {
                try { p.Kill(true); } catch { }
                Paths.Log($"{what} ({agent.Name}): timed out");
                return null;
            }
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) { Paths.Log($"{what} ({agent.Name}): exit code {p.ExitCode}"); return null; }
            return await read;
        }
        catch (Exception ex) { Paths.Log($"{what} ({agent.Name}): {ex.Message}"); return null; }
    }

    /// The command line for a one-shot run (prompt on standard input, no tools, nothing saved), with `model` (or the
    /// harness's default when empty).
    internal static List<string> OneShotArgs(AgentInfo agent, string model)
    {
        var args = agent.Id == "qwen"
            ? new List<string> { "-p", "Follow the instructions given on standard input and reply with only what they ask for." }
            : agent.TitleArgs();
        int at = args.IndexOf("--model");
        if (at >= 0) args.RemoveRange(at, 2);   // the title args pin haiku: the role decides
        if (model.Length > 0)
        {
            var flag = agent.Id == "codex" ? "-m" : "--model";
            if (agent.Id == "codex") args.InsertRange(1, new[] { flag, model });   // after "exec"
            else { args.Add(flag); args.Add(model); }
        }
        return args;
    }
}
