using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Assist;

/// A console agent Computah can drive. All supported agents speak the same
/// stream-json protocol (one long-lived process, JSON lines in and out).
public sealed class AgentInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Vendor { get; init; }
    public required string[] Executables { get; init; }       // file names searched on PATH
    public required string[] KnownPaths { get; init; }        // usual install locations
    public required string InstallHint { get; init; }
    public bool SupportsSystemPromptFlag { get; init; }       // else instructions go in the first message
    /// (settings, resume session id, shared files/folders) → command-line arguments.
    public required Func<Settings, string?, IReadOnlyList<string>, List<string>> Args { get; init; }
    /// Whether shared files/folders are granted real access (otherwise they are only mentioned).
    public bool SupportsSharedPaths { get; init; }
    /// One-shot, text-only, unsaved run used to name a session. The prompt is sent on stdin.
    public required Func<List<string>> TitleArgs { get; init; }

    /// Computah's own agent loop (Claude API with the user's key): nothing to install.
    public bool BuiltIn { get; init; }

    public string? Path { get; set; }
    public bool Installed => BuiltIn || Path != null;

    /// Built-in agents: which API provider they use (Claude API, DeepSeek...).
    public string? ProviderId { get; init; }
    public BuiltinProvider Provider => BuiltinProviders.ById(ProviderId);
    /// Built-in agent: whether a key for its provider is set up.
    public bool HasKey => BuiltIn && BuiltinProviders.HasKey(Provider);
}

static class Agents
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    /// Fresh, undetected definitions of every supported agent.
    public static List<AgentInfo> All()
    {
        var list = Fixed();
        // the APIs the person added: built-in agents too, after the built-in ones
        int at = list.FindLastIndex(a => a.BuiltIn) + 1;
        list.InsertRange(at, CustomApis.Providers().Select(p => new AgentInfo
        {
            Id = "computah-" + p.Id, Name = "Computah (built-in) · " + p.Name,
            Vendor = $"{p.Name} · {(p.OpenAi ? "OpenAI" : "Anthropic")}-compatible API · {p.DefaultModel}",
            Executables = Array.Empty<string>(), KnownPaths = Array.Empty<string>(),
            InstallHint = $"Needs a {p.Name} API key ({p.KeySite})",
            BuiltIn = true, ProviderId = p.Id, SupportsSystemPromptFlag = true, SupportsSharedPaths = true,
            Args = (_, _, _) => new List<string>(),
            TitleArgs = () => new List<string>(),
        }));
        return list;
    }

    static List<AgentInfo> Fixed() => new()
    {
        new AgentInfo
        {
            Id = "computah", Name = "Computah (built-in)", Vendor = "Claude API · your Anthropic API key",
            Executables = Array.Empty<string>(), KnownPaths = Array.Empty<string>(),
            InstallHint = "Needs an Anthropic API key: set ANTHROPIC_API_KEY (console.anthropic.com)",
            BuiltIn = true, ProviderId = "anthropic", SupportsSystemPromptFlag = true, SupportsSharedPaths = true,
            Args = (_, _, _) => new List<string>(),
            TitleArgs = () => new List<string>(),
        },
        new AgentInfo
        {
            Id = "computah-deepseek", Name = "Computah (built-in) · DeepSeek", Vendor = "DeepSeek API · your DeepSeek API key",
            Executables = Array.Empty<string>(), KnownPaths = Array.Empty<string>(),
            InstallHint = "Needs a DeepSeek API key: set DEEPSEEK_API_KEY (platform.deepseek.com)",
            BuiltIn = true, ProviderId = "deepseek", SupportsSystemPromptFlag = true, SupportsSharedPaths = true,
            Args = (_, _, _) => new List<string>(),
            TitleArgs = () => new List<string>(),
        },
        new AgentInfo
        {
            Id = "claude", Name = "Claude Code", Vendor = "Anthropic",
            Executables = new[] { "claude.exe", "claude.cmd" },
            KnownPaths = new[] { System.IO.Path.Combine(Home, ".local", "bin", "claude.exe"), System.IO.Path.Combine(Roaming, "npm", "claude.cmd") },
            InstallHint = "irm https://claude.ai/install.ps1 | iex",
            SupportsSystemPromptFlag = true,
            SupportsSharedPaths = true,
            Args = (s, resume, shared) => ClaudeArgs(s, resume, shared),
            TitleArgs = () => new List<string> { "-p", "--model", "haiku", "--no-session-persistence", "--tools", "", "--strict-mcp-config" },
        },
        new AgentInfo
        {
            Id = "codex", Name = "Codex", Vendor = "OpenAI · your ChatGPT sign-in",
            Executables = new[] { "codex.exe", "codex.cmd" },
            KnownPaths = CodexPaths(),
            InstallHint = "install the Codex app (Microsoft Store) or run: npm install -g @openai/codex, then sign in",
            SupportsSystemPromptFlag = false, SupportsSharedPaths = true,
            // codex exec --json [model] [sandbox] -C <workspace> [--add-dir …]; CodexSession adds "resume <id>", images and "-"
            Args = (s, resume, shared) =>
            {
                var a = new List<string> { "exec", "--json", "--skip-git-repo-check" };
                // Codex's own computer/browser control only works inside the Codex app ("browser access host is
                // unavailable" here): switched off, so it controls the screen through Computah's <action/> tags
                foreach (var f in new[] { "computer_use", "browser_use", "browser_use_external" }) { a.Add("--disable"); a.Add(f); }
                var model = s.ModelFor("codex");
                if (!string.IsNullOrWhiteSpace(model)) { a.Add("-m"); a.Add(model); }
                if (EffortLevels.For(s, "codex") is { } effort) { a.Add("-c"); a.Add("model_reasoning_effort=" + effort); }
                // UltraTrust: no sandbox, no approvals. Otherwise Codex may change the folders shared with edits (else its
                // Computah workspace); everything else is read-only to it.
                if (s.UltraTrust) a.Add("--dangerously-bypass-approvals-and-sandbox");
                else { a.Add("-s"); a.Add("workspace-write"); }
                var (_, edit) = SharedAccess.Split(shared);
                var writable = edit.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                a.Add("-C"); a.Add(writable.FirstOrDefault() ?? Paths.Workspace);
                foreach (var d in writable.Skip(1).Append(Paths.Workspace).Distinct(StringComparer.OrdinalIgnoreCase))
                    if (!string.Equals(d, writable.FirstOrDefault(), StringComparison.OrdinalIgnoreCase)) { a.Add("--add-dir"); a.Add(d); }
                return a;
            },
            // one-shot, plain output (its last message on stdout), not saved
            TitleArgs = () => new List<string> { "exec", "--skip-git-repo-check", "-s", "read-only", "--ephemeral", "-" },
        },
        new AgentInfo
        {
            Id = "qwen", Name = "Qwen Code", Vendor = "Alibaba Qwen",
            Executables = new[] { "qwen.exe", "qwen.cmd" },
            KnownPaths = new[] { System.IO.Path.Combine(Local, "qwen-code", "bin", "qwen.cmd"), System.IO.Path.Combine(Roaming, "npm", "qwen.cmd") },
            InstallHint = "npm install -g @qwen-code/qwen-code",
            SupportsSystemPromptFlag = false,
            Args = (s, resume, shared) =>
            {
                var a = new List<string> { "--input-format", "stream-json", "--output-format", "stream-json", "--include-partial-messages" };
                if (resume != null) { a.Add("--resume"); a.Add(resume); }
                var model = s.ModelFor("qwen");
                if (!string.IsNullOrWhiteSpace(model)) { a.Add("--model"); a.Add(model); }
                if (s.UltraTrust) a.Add("--yolo");
                return a;
            },
            TitleArgs = () => new List<string> { "-p", "Reply with only the title." },
        },
    };

    /// Where Codex usually is: npm's global folder, and the copy inside the Codex app from the Microsoft Store
    /// (found through the package registry: WindowsApps itself can't be listed).
    static string[] CodexPaths()
    {
        var list = new List<string> { System.IO.Path.Combine(Roaming, "npm", "codex.cmd") };
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (k != null)
                foreach (var name in k.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n))
                    if (k.OpenSubKey(name)?.GetValue("PackageRootFolder") is string root)
                        list.Add(System.IO.Path.Combine(root, "app", "resources", "codex.exe"));
        }
        catch { }
        return list.ToArray();
    }

    /// Keys Computah saved for itself (the built-in providers' API keys, the Telegram bot token) are not given to the
    /// console agents: Claude Code would otherwise bill that API key instead of the person's subscription, and their
    /// shells could read them. Other variables (GH_TOKEN…) are left alone.
    internal static void HideComputahKeys(System.Collections.Generic.IDictionary<string, string?> env)
    {
        foreach (var p in BuiltinProviders.All) env.Remove(p.KeyEnv);
        env.Remove(TelegramBridge.TokenEnv);
    }

    /// Claude Code's one command line: the session's chats, its trunk and every branch (develop.md "Branches"). A fork
    /// reuses its trunk's prompt cache only when what comes before the trunk's messages is the same, byte for byte:
    /// the tools (the permission prompt adds one: AskUserQuestion), the system prompt, and the environment note in the
    /// first message (it lists --add-dir folders). So nothing here depends on the conversation but the resume and its
    /// permission rules (rules aren't part of the prompt): shared folders are reached by rule, not --add-dir.
    /// `writable`: folders this conversation may also read and edit (a canvas branch's image, the session's folder).
    /// `session`: the Computah session it belongs to (its own folder is the only one of the sessions' it may read).
    static readonly object promptLock = new();

    /// Computah's instructions for Claude Code, in a file named by their content (the same text, the same file: every
    /// start with these instructions gives the same command line, and Claude Code the same system prompt).
    internal static string PromptFile(string prompt)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))[..16].ToLowerInvariant();
        var file = Path.Combine(Db.DataDir, "claude-prompts", hash + ".md");
        lock (promptLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            for (var i = 0; ; i++)
            {
                try
                {
                    if (!File.Exists(file) || File.ReadAllText(file, Encoding.UTF8) != prompt) File.WriteAllText(file, prompt, new UTF8Encoding(false));
                    return file;
                }
                catch (IOException) when (i < 5) { System.Threading.Thread.Sleep(50); }
            }
        }
    }

    /// Claude Code's instructions: Computah's, with the mouse and keyboard as its computah_control tool (Computah's MCP
    /// server, not tags run after the reply), and branchingContext's rules (its replies end with a turn summary; merged
    /// turns' records are in its session's folder).
    internal static string ClaudePrompt(Settings s) =>
        Prompts.WithControlTool(Prompts.WithCanvasTool(Prompts.WithoutBlocks(Prompts.Build(s)), "mcp__computah__" + BuiltinSession.CanvasToolName),
                                "mcp__computah__" + BuiltinSession.ControlToolName) +
        (s.ContextBranches ? "\n\n" + BranchContext.Rules("the full record of a merged turn N (your replies, tool calls and results) is the " +
            "T-NNNN.md file the merged entry names, in this session's folder: grep it rather than reading it whole.") : "");

    /// mcpKey: the address its computah_control calls carry (a chat's own Claude Code: its process key, so they reach
    /// that chat); default the session's id.
    internal static List<string> ClaudeArgs(Settings s, string? resume, IReadOnlyList<string> shared, IEnumerable<string>? writable = null, bool fork = false,
                                            string? session = null, string? mcpKey = null)
    {
        var a = new List<string> { "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages" };
        if (resume != null) { a.Add("--resume"); a.Add(resume); if (fork) a.Add("--fork-session"); }
        var model = s.ModelFor("claude");
        if (!string.IsNullOrWhiteSpace(model)) { a.Add("--model"); a.Add(model); }
        if (EffortLevels.For(s, "claude") is { } effort) { a.Add("--effort"); a.Add(effort); }
        // in a file: on the command line it took ~24k of Windows' 32,767 characters, and with a session's rules on top
        // the start failed ("The filename or extension is too long")
        // the mouse and keyboard are its computah_control tool (Computah's MCP server), not tags run after the reply
        a.Add("--append-system-prompt-file"); a.Add(PromptFile(ClaudePrompt(s)));
        if (s.UltraTrust) { a.Add("--permission-mode"); a.Add("bypassPermissions"); }
        // otherwise what its own rules don't allow comes to Computah to decide (cards, auto mode's checks; a branch
        // running on its own refuses it)
        else { a.Add("--permission-prompt-tool"); a.Add("stdio"); }

        var (read, edit) = SharedAccess.Split(shared);
        static string Glob(string p) => p.Replace('\\', '/').TrimEnd('/') + (Directory.Exists(p) ? "/**" : "");

        // Shared folders and files: read by rule (an --add-dir folder would be listed in the prompt's environment note,
        // which a fork must share with its trunk)
        var allow = read.Concat(edit).Distinct(StringComparer.OrdinalIgnoreCase).Select(p => $"Read({Glob(p)})").ToList();
        // Paths the user allowed edits on (Edit rules cover every file-editing tool).
        allow.AddRange(edit.Select(p => $"Edit({Glob(p)})"));
        foreach (var w in (writable ?? Enumerable.Empty<string>()).Where(w => w.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var g = w.Replace('\\', '/').TrimEnd('/') + "/**";
            allow.Add($"Read({g})"); allow.Add($"Edit({g})"); allow.Add($"Write({g})");
        }
        // rules are separated by spaces outside parentheses: "Read Bash(npm run test)" is two rules
        if (!string.IsNullOrWhiteSpace(s.AllowedTools))
            allow.AddRange(System.Text.RegularExpressions.Regex.Matches(s.AllowedTools, @"[^\s(]+(\([^)]*\))?").Select(m => m.Value));
        // Computah's own tools (its browser, the canvases' pages) through its MCP server, always allowed
        // (with the session: its computah_control calls reach that session's chat)
        try { a.Add("--mcp-config"); a.Add(McpServer.ConfigFile(mcpKey ?? session)); allow.Add("mcp__computah__" + BrowserTool.Name); allow.Add("mcp__computah__" + BuiltinSession.ControlToolName); allow.Add("mcp__computah__" + BuiltinSession.CanvasToolName); allow.Add("mcp__computah__" + ListenTool.Name); }
        catch (Exception ex) { a.RemoveAt(a.Count - 1); Paths.Log("mcp config: " + ex.Message); }
        if (allow.Count > 0) { a.Add("--allowedTools"); a.AddRange(allow); }
        if (!s.LoadMcpServers) a.Add("--strict-mcp-config");
        // Never let the agent open the saved screenshots on its own.
        a.Add("--disallowedTools"); a.Add($"Read({Paths.Screenshots.Replace('\\', '/')}/**)");
        // Everything else that was shared is read-only (a deny would override an edit allowed inside it, so skip those).
        foreach (var p in read.Where(p => !edit.Any(e => SharedAccess.IsUnder(e, p))))
            a.Add($"Edit({Glob(p)})");
        // Never: Computah's own settings and database (they decide what the agent may do), and git's internals.
        foreach (var f in new[] { Paths.SettingsFile, Paths.LogFile, Db.FilePath })
            a.Add($"Edit({f.Replace('\\', '/')})");
        a.Add("Edit(**/.git/**)");
        // sessions don't read each other's folders (nor Claude Code's transcripts of them), whatever the trust level
        try { var deny = SessionContext.DenyFile(session); a.Add("--settings"); a.Add(deny); }
        catch (Exception ex) { Paths.Log("deny rules: " + ex.Message); }
        return a;
    }

    /// Claude Code's environment, the same for every start (some of it changes its prompt: a fork must match its trunk).
    internal static void ClaudeEnv(System.Collections.Generic.IDictionary<string, string?> env)
    {
        // Don't let a parent Claude Code session's env leak in.
        env.Remove("CLAUDECODE");
        env.Remove("CLAUDE_CODE_ENTRYPOINT");
        HideComputahKeys(env);
        // each Bash call starts in the working folder: Computah judges commands from there (a cd doesn't carry over)
        env["CLAUDE_BASH_MAINTAIN_PROJECT_WORKING_DIR"] = "1";
        // computah_control may wait for the person's OK on a card: no MCP time limit cuts it short (24 h)
        env["MCP_TOOL_TIMEOUT"] = "86400000";
        // a safety net only: a long turn merges as a branch past autoCompactTokens (BubbleWindow.Model.cs, MidTurnMerge),
        // and Claude Code's own compaction would otherwise come only at the model's whole window (1M: a testing turn grew
        // to ~970k tokens, twice). At twice the size it never comes first; forks follow it too.
        if (CompactWindow(Settings.Load().AutoCompactTokens) is { } window) env["CLAUDE_CODE_AUTO_COMPACT_WINDOW"] = window;
        else env.Remove("CLAUDE_CODE_AUTO_COMPACT_WINDOW");
    }

    /// Where Claude Code compacts itself if the branch didn't merge first: twice autoCompactTokens (it compacts ~12k short
    /// of its window, measured with 2.1.351); null when compacting automatically is off.
    internal static string? CompactWindow(int limit) => limit > 0 ? (Math.Max(limit, 60_000) * 2 + 12_000).ToString() : null;

    /// How to start an agent executable. An npm shim (claude.cmd, codex.cmd, qwen.cmd) would run through cmd.exe, which
    /// re-parses the arguments (metacharacters, an 8191-character limit, nothing after a newline): those start node with
    /// the package's script directly. Anything else starts as is.
    internal static (string File, List<string> Prefix) Launcher(string path)
    {
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) return (path, new());
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path)!;
            var shim = File.ReadAllText(path);
            var m = System.Text.RegularExpressions.Regex.Match(shim, @"%(?:~)?dp0%\\?([^""%]+?\.(?:js|mjs|cjs))", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var script = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, m.Groups[1].Value));
                var node = System.IO.Path.Combine(dir, "node.exe");
                if (File.Exists(script)) return (File.Exists(node) ? node : "node", new List<string> { script });
            }
        }
        catch { }
        return (path, new());
    }

    /// All agents with Path filled in where found.
    public static List<AgentInfo> Detect()
    {
        var list = All();
        foreach (var a in list) a.Path = Locate(a);
        return list;
    }

    /// The agent chosen in settings, if it is still installed.
    public static AgentInfo? Resolve(Settings s)
    {
        var a = All().FirstOrDefault(x => x.Id == s.Agent);
        if (a == null) return null;
        if (a.BuiltIn && !a.HasKey) return null; // not usable yet: the picker asks for a key
        a.Path = Locate(a);
        return a.Installed ? a : null;
    }

    /// A specific agent by id, if installed.
    public static AgentInfo? ById(string id)
    {
        var a = All().FirstOrDefault(x => x.Id == id);
        if (a == null) return null;
        a.Path = Locate(a);
        return a.Installed ? a : null;
    }

    public static string NameOf(string id) => All().FirstOrDefault(x => x.Id == id)?.Name ?? id;

    static string? Locate(AgentInfo a)
    {
        if (a.BuiltIn) return null;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator)
            .Where(d => d.Length > 0).Select(d => d.Trim('"'));
        foreach (var dir in dirs)
            foreach (var exe in a.Executables)
            {
                try { var f = System.IO.Path.Combine(dir, exe); if (File.Exists(f)) return f; } catch { }
            }
        return a.KnownPaths.FirstOrDefault(File.Exists);
    }

    /// Makes sure an agent can actually answer before it is chosen. Null = works; otherwise what's wrong and how to fix it.
    /// Built-in: the API key is checked against Anthropic (listing models, no tokens used).
    /// Consoles: a tiny one-shot prompt has to come back (catches "not logged in", broken installs...).
    public static async Task<string?> CheckAsync(AgentInfo a, string? apiKey = null)
    {
        if (a.BuiltIn)
        {
            try
            {
                var prov = a.Provider;
                if (prov.OpenAi)
                {
                    var once = OpenAiChat.OnceAsync(prov, prov.DefaultModel, "Reply with just the word OK.", null, 64,
                                                    key: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim());
                    if (await Task.WhenAny(once, Task.Delay(60000)) != once) return $"{prov.Name} didn't answer in time. Check your internet connection.";
                    await once;
                    return null;
                }
                var client = BuiltinProviders.Client(prov, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim());
                // Anthropic: list models (no tokens used). Others: a one-token message (models listing may not exist there).
                Task work = prov.BaseUrl == null
                    ? client.Models.List()
                    : client.Messages.Create(new Anthropic.Models.Messages.MessageCreateParams
                      {
                          Model = prov.DefaultModel, MaxTokens = 5,
                          Messages = [new Anthropic.Models.Messages.UserMessageParam { Content = "Say OK" }],
                      });
                if (await Task.WhenAny(work, Task.Delay(30000)) != work) return $"{prov.Name} didn't answer in time. Check your internet connection.";
                await work;
                return null;
            }
            catch (Exception ex)
            {
                var m = ex.Message;
                if (m.Contains("401") || m.Contains("authentication", StringComparison.OrdinalIgnoreCase) || m.Contains("api-key") || m.Contains("api key", StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrWhiteSpace(apiKey)
                        ? $"No working {a.Provider.Name} API key. Paste one below (create it at {a.Provider.KeySite})."
                        : $"{a.Provider.Name} rejected that API key. Check it was copied completely.";
                if (m.Contains("No ") && m.Contains("API key")) return $"No {a.Provider.Name} API key yet. Paste one below (create it at {a.Provider.KeySite}).";
                return $"Couldn't reach {a.Provider.Name}: " + Short(m);
            }
        }

        if (a.Path == null) return $"{a.Name} is not installed. To install: {a.InstallHint}";
        try
        {
            var (launchFile, launchPrefix) = Agents.Launcher(a.Path);
            var psi = new ProcessStartInfo(launchFile)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Paths.Workspace,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (var x in launchPrefix.Concat(a.TitleArgs())) psi.ArgumentList.Add(x); // node + script first for npm shims
            psi.Environment.Remove("CLAUDECODE");
            Agents.HideComputahKeys(psi.Environment);
            psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
            using var p = Process.Start(psi)!;
            await p.StandardInput.WriteAsync("Reply with just the word OK.");
            p.StandardInput.Close();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            await Task.WhenAny(p.WaitForExitAsync(), Task.Delay(90000));
            if (!p.HasExited)
            {
                try { p.Kill(true); } catch { }
                return $"{a.Name} didn't answer within 90 seconds. Run it once in a terminal to check it works.";
            }
            var output = (await outTask).Trim();
            var error = (await errTask).Trim();
            if (p.ExitCode == 0 && output.Length > 0) return null;
            var why = (error.Length > 0 ? error : output);
            var login = why.Contains("login", StringComparison.OrdinalIgnoreCase) || why.Contains("auth", StringComparison.OrdinalIgnoreCase) || why.Contains("api key", StringComparison.OrdinalIgnoreCase);
            return $"{a.Name} isn't working{(login ? " (not signed in?)" : "")}: {Short(why.Length > 0 ? why : $"exit code {p.ExitCode}")}" +
                   $"\nOpen a terminal, run \"{System.IO.Path.GetFileNameWithoutExtension(a.Path)}\" and sign in, then try again.";
        }
        catch (Exception ex) { return $"Couldn't start {a.Name}: {Short(ex.Message)}"; }
    }

    static string Short(string s)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length > 220 ? s[..220] + "…" : s;
    }

    /// Saves an API key for the built-in agent: for this user (future runs) and for this running Computah.
    public static void SaveApiKey(AgentInfo a, string key) => BuiltinProviders.SaveKey(a.Provider, key);

    public static async Task<string?> VersionAsync(string path)
    {
        try
        {
            var psi = new ProcessStartInfo(path, "--version")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var read = p.StandardOutput.ReadToEndAsync();
            if (await Task.WhenAny(read, Task.Delay(15000)) != read) { try { p.Kill(true); } catch { } return null; }
            var line = (await read).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            return line;
        }
        catch { return null; }
    }
}
