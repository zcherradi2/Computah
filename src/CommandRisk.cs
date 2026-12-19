using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.RegularExpressions;

namespace Assist;

/// Auto mode for the built-in agent's shell: commands run without asking unless one of these checks says the
/// command may do something hard to undo, reach outside this PC, touch secrets or Computah's own files, or hide what
/// it does. This is a deny-list, so it's best effort: "ask" mode (read-only allow-list, everything else asks) is the
/// strict option. An empty list means "run it".
static class CommandRisk
{
    static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly (Regex Re, string Why)[] Rules =
    {
        // hiding what runs: the other checks can only see plain text
        (R(@"\b(iex|icm|Invoke-Expression|Invoke-Command|Add-Type|Set-Alias|New-Alias|sal|nal)\b|ScriptBlock|ExecutionContext|FromBase64|\[Reflection\.|\.Invoke\(|InvokeScript|\s-e(nc\w*|c)?\s+[A-Za-z0-9+/=]{16,}"),
            "builds or hides the command it runs, so it can't be checked"),
        (R(@"&\s*(\(|\$|\{|['""][^'""]*\$)|(^|[;|]\s*)\.\s+(\(|\$|\{)"), "runs a command assembled at run time"),
        (R(@"\|\s*(sudo\s+)?(bash|sh|zsh|dash|ksh|pwsh|powershell|python3?|py|node|perl|ruby|php)(\.exe)?(\s+-[a-zA-Z]+)*\s*($|[;|&)])|\beval\s|\bsource\s+(?!\S*activate\b)\S|(^|[;&|]\s*)\.\s+(?!\S*activate\b)\S+\.(sh|bash)\b|(^|[;&|]\s*)\$\(|(^|[;&|]\s*)`|\bxargs\b[^;|]*\b(rm|rmdir|del|mv|cp|chmod|chown|sh|bash|dd)\b|\bawk\b[^;|]*\bsystem\s*\("),
            "runs a command assembled at run time"),
        // outward
        (R(@"\bgit\s+([^;|&\s]+\s+)*?((?<!\bstash\s+)push|send-email|request-pull)\b|\b(npm|pnpm|yarn)\s+publish\b|\bnuget\s+push\b|\btwine\s+upload\b|\bdocker\s+push\b|\bcargo\s+publish\b"),
            "publishes or pushes to another computer"),
        (R(@"\bgh\s+(pr|issue|release|repo|gist|secret|variable|workflow|run|label|api)\s+(?!(view|list|status|diff|checks|ls)\b)"), "changes things on GitHub"),
        (R(@"\b(Invoke-WebRequest|Invoke-RestMethod|iwr|irm|curl|curl\.exe|wget)\b.*(-Me\w*[:\s]+['""]?(Post|Put|Patch|Delete)|-Bo\w*\b|-InF\w*\b|-Fo\w*\b|--data|--form|--upload|--request|--json|--post-(file|data)|--body-(file|data)|--method)"),
            "sends data to a website"),
        // curl: -d / -F / -T / -K / -X in a cluster of short flags, glued to their value or not (-sd @x, -dtoken=1, -Tx)
        (R(@"\bcurl(\.exe)?\b[^;|]*((?-i:\s-[a-zA-Z]{0,5}[dFTK]|\s-X\s*[A-Z]+\b)|\s--config\b)"),
            "sends data to a website"),
        (R(@"\b(Invoke-WebRequest|Invoke-RestMethod|iwr|irm|curl|wget|Resolve-DnsName|nslookup|ping|Test-NetConnection)\b[^;]*\$\("),
            "sends data to a website"),
        (R(@"https?://[^\s'""`]*\$(?!env:)[\w{(]|https?://[^'""]*['""]\s*\+\s*\$|-Headers?\s*@\{[^}]*\$(?!env:)\w|\b(nslookup|Resolve-DnsName|ping|Test-NetConnection|tnc|Test-Connection)\b[^;|]*\$(?!env:)[\w{(]|\[(System\.)?Net\.Dns\]"),
            "sends data to a website"),
        (R(@"\b(Invoke-WebRequest|Invoke-RestMethod|iwr|irm)\b[^;]*\s@\w+|@\{[^}]*\bMethod\s*=\s*['""]?(Post|Put|Patch|Delete)|\bStart-BitsTransfer\b[^;]*\bUpload\b|\bbitsadmin\b[^;]*/upload"),
            "sends data to a website"),
        (R(@"\bNet\.WebClient\b|\.Upload(String|File|Data|Values)\w*\s*\(|\bHttpClient\b|\bSystem\.Net\.Http\b"), "sends data to a website"),
        (R(@"\b(Send-MailMessage|scp|sftp|ftp|ssh|rsync|net\s+use|New-PSSession|Enter-PSSession|nc|ncat|netcat|socat|telnet|openssl\s+s_client)\b"), "connects to or sends to another computer"),
        (R(@"\b(az|aws|gcloud|kubectl|terraform|pulumi|heroku|vercel|netlify|firebase|flyctl)\b"), "uses a cloud account"),
        // hard to undo in a repository
        (R(@"\bgit\s+([^;|&\s]+\s+)*?(reset\b[^;|&]*\s--hard|clean\b|checkout\s+((-q|--quiet)\s+)*(-f\b|--force\b|--\s|\.|[^;|&\s->]\S*\s+--\s|[^;|&\s->]\S*\s+(?!\d?>)[^;|&\s->])|switch\s+([^;|&]*\s)?(-f\b|--force\b|--discard-changes\b)|restore\b|stash\s+(drop|clear)|branch\s+([^;|&]*\s)?(-D\b|--delete\s+--force|--force\s+--delete|-d\s+-f\b|-df\b)|rebase\b|filter-branch|filter-repo|reflog\s+expire|gc\b|prune\b|update-ref|worktree\s+remove|push\s+.*--force|rm\b)"),
            "can throw away git history or uncommitted work"),
        // this PC
        (R(@"\b(shutdown|logoff|Restart-Computer|Stop-Computer|bcdedit|Format-Volume|format\.com|diskpart|Clear-Disk|Initialize-Disk|Remove-Partition|Resize-Partition|cipher\s+/w|vssadmin|wevtutil|Clear-EventLog|Clear-RecycleBin)\b"),
            "changes the computer or its disks"),
        (R(@"\b(Stop-Service|Restart-Service|Set-Service|New-Service|Remove-Service|sc(\.exe)?\s+(stop|delete|config|create)|schtasks|Register-ScheduledTask|Unregister-ScheduledTask|New-ScheduledTask|netsh|New-NetFirewallRule|Set-NetFirewall\w*|Set-MpPreference|Add-MpPreference|Set-ExecutionPolicy|Enable-WindowsOptionalFeature|Disable-WindowsOptionalFeature|Add-WindowsCapability|Remove-AppxPackage|Remove-WindowsPackage|net\s+(user|localgroup|stop|start)|New-LocalUser|Add-LocalGroupMember|icacls|takeown|Set-Acl|setx|SetEnvironmentVariable|wsl\s+--unregister)\b"),
            "changes Windows settings, services, users or permissions"),
        // owner's choice: installs for the whole user or PC (outside the shared folders) ask
        (R(@"\bnpm\s+(i|install|add|uninstall|un|rm|remove|update|link)\b[^;|]*\s(-g|--global)\b|\b(pnpm|yarn)\s+(global\s+(add|remove)|(add|remove)\s+[^;|]*(-g|--global)\b)|\bpip3?\s+install\b[^;|]*\s--user\b|\bdotnet\s+tool\s+(install|uninstall|update)\b[^;|]*\s(-g|--global)\b|\b(cargo|go|gem|pipx)\s+install\b"),
            "installs software for your whole user account (outside the shared folders)"),
        (R(@"\b(winget|choco|scoop)\s+(install|uninstall|upgrade|remove)\b|\bmsiexec\b|\b(Install|Uninstall)-(Module|Package|Script)\b"), "installs or removes software on this PC"),
        (R(@"-Verb\s+['""]?RunAs|\brunas\b|\bgsudo\b|\bsudo\b"), "asks for administrator rights"),
        (R(@"\b(HK(LM|CU|CR|U|CC)|HKEY_\w+)\b|Registry::|Microsoft\.Win32\.Registry|\bRegWrite\b|\bRegistryKey\b|-PSProvider\s+['""]?Registry|\breg(\.exe)?\s+(add|delete|import|copy|restore|load|query|export|save)\b"), "reads or changes the registry"),
        // what starts programs by itself: a shortcut (in Startup), a scheduled task through COM
        (R(@"\bCreateShortcut\b|Schedule\.Service|RegisterTaskDefinition"), "can make Windows start a program by itself"),
        // links: a junction or symlink inside a shared folder can point anywhere
        (R(@"-ItemType\s+['""]?(Junction|SymbolicLink|HardLink)\b|CreateSymbolicLink|CreateHardLink|\bmklink\b"), "makes a file system link (it could point anywhere)"),
        // other shells and script hosts under other names
        (R(@"\$\{?env:ComSpec\}?|\bforfiles\b[^;|]*\s/c\b|\bmshta\b|\b(wscript|cscript)\b|\brundll32\b|\bregsvr32\b"),
            "runs another shell inside the command, whose commands can't be checked"),
        // secrets
        (R(@"(^|[\\/""'\s])\.(ssh|aws|azure|kube|docker|gnupg)([\\/""'\s]|$)|\.git-credentials|\.netrc|\.npmrc|\.pypirc|\bid_(rsa|ed25519|ecdsa)\b|\bcmdkey\b|\bvaultcmd\b|Get-Credential|ConvertFrom-SecureString|Login Data|\bCookies\b|GetEnvironmentVariable|\bkeychain\b|credential\s+(fill|approve)"),
            "can read passwords, keys or tokens"),
        (R(@"\.config[\\/]gh([\\/""'\s]|$)|\bgh\s+auth\s+(token|status\s+[^;|]*--show-token)|\b(Get-ChildItem|gci|dir|ls|Get-Item|gi)\s+env:|\$\{?env:\w*(KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL)\w*\}?"),
            "can read passwords, keys or tokens"),
        // stopping programs through WMI / CIM (another way than Stop-Process)
        (R(@"\bInvoke-CimMethod\b[^;]*\bTerminate\b|\.Terminate\(\)|\.CloseMainWindow\(\)|\.Kill\(|\bStop-Process\b[^;]*-Id\s*\(|\btaskkill\b[^;]*/PID\s*\(|\bRemove-CimInstance\b|\bRemove-WmiObject\b|\bwmic\b[^;]*\bprocess\b[^;]*\b(delete|terminate)\b"),
            "stops programs on this PC"),
        // git's internals: a hand-written .git can make later git commands run programs
        (R(@"(?<![\w/:.-])\.git([\\/""'\s]|$)|(?<!--get[\w-]*\s+)core\.(hooksPath|fsmonitor|sshCommand|pager|editor)\b"),
            "changes git's internals or configuration"),
        (R(@"\bgit\s+(-[\w-]+(\s+(?!-)[^-\s]\S*)?\s+)*?-c\s*['""]?(?!(user\.(name|email)|color\.[\w.]+|core\.(autocrlf|quotepath|longpaths|safecrlf)|advice\.[\w.]+|init\.defaultBranch)\b)[\w.]"),
            "changes git's internals or configuration"),
        (R(@"\bgit\s+config\s+(?!([^;|]*\s)?(--get[\w-]*|--list|-l|--unset[\w-]*|--show-origin)(\s|$))((--global|--local|--system|--worktree|--file\s+\S+|--bool|--int|--path|--type[=\s]\S+|--add|--replace-all)\s+)*(?!(user\.(name|email|signingkey)|init\.defaultBranch|pull\.(rebase|ff)|push\.(default|autoSetupRemote)|fetch\.prune|color\.[\w.]+|core\.(autocrlf|ignorecase|eol|quotepath|longpaths)|merge\.conflictstyle|rerere\.enabled|branch\.[\w./-]+\.(remote|merge|rebase))\s)(?!-)[\w.:/-]+\s+[^;|\s]"),
            "changes git's internals or configuration"),
    };

    /// Inline programs (python -c, node -e, here-strings fed to them) run without asking like any script, unless their
    /// code deletes files, sends data, or starts other programs: those specific calls only, so ordinary scraping and
    /// Playwright one-liners (page.goto('https://…'), list.remove(x)) still run.
    internal static readonly Regex InlineRisk = R(@"rmtree|os\.(remove|unlink|rmdir|removedirs|system|popen|exec\w*|spawn\w*)\b|\.unlink\(|\bfs\.(rm|unlink|rmdir)\w*|\.(rm|rmSync|unlink\w*|rmdir\w*)\(|\bhttps?\.request\b|require\(['""]https?['""]\)\.request|subprocess|child_process|requests\.(post|put|delete|patch)\b|urlopen\(|urllib\.request|socket\.|http\.client|\bfetch\(|winreg|__import__\(|importlib|getattr\(\s*os\b|\bexec\(|\beval\(|\bcompile\(|fromhex|b64decode|base64|Buffer\.from|shutil\.|import\s+\w+\s+as\s+\w+|\brename(Sync)?\(|copyfile|\bos\.replace\b");
    static readonly Regex InlineFlag = new(@"\b(python3?|py|pythonw|node|deno|bun|perl|ruby|php)(\.exe)?['""]?\s+(-\w+\s+)*(-c|-e|-E|-r|--eval|-p|--print|eval)\s+(?<q>['""])(?<code>.*?)\k<q>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// The code inside here-strings and inline -c / -e arguments, to check with InlineRisk.
    internal static IEnumerable<string> InlineCode(string command)
    {
        foreach (Match m in HereString.Matches(command)) yield return m.Value;
        foreach (Match m in InlineFlag.Matches(command)) yield return m.Groups["code"].Value;
        // code piped in: "…" | python -   (or node / ruby / perl reading standard input)
        if (Regex.IsMatch(command, @"\|\s*(python3?|py|node|ruby|perl)(\.exe)?(\s+-)?\s*($|[;|&\r\n])", RegexOptions.IgnoreCase)) yield return command;
    }

    static readonly HashSet<string> OnBare = new()
    {
        "publishes or pushes to another computer", "changes things on GitHub", "connects to or sends to another computer",
        "uses a cloud account", "changes the computer or its disks", "installs or removes software on this PC",
        "can throw away git history or uncommitted work",
    };

    static readonly Regex DeleteVerb = R(@"(^|[;|&({\r\n=,!]\s*)(Remove-Item|rm|del|erase|rd|rmdir|ri|Clear-Content|clc|Clear-Item|cli)\b|\[(System\.)?IO\.(File|Directory|FileInfo|DirectoryInfo)\]::(Delete|Move)|\.Delete\(");
    static readonly Regex WriteVerb = R(@"\[(System\.)?IO\.(File|Directory)\]::\w+|(^|[;|&({\r\n=,!]\s*)(Set-Content|sc|Add-Content|ac|Out-File|Tee-Object|tee|Copy-Item|copy|cp|cpi|Move-Item|move|mv|mi|Rename-Item|ren|rni|New-Item|ni|mkdir|md|Set-Item|si|Expand-Archive|Compress-Archive|robocopy|xcopy)\b|\d?>>?(?!&|\s*\$null\b)|-OutFile\b|-DestinationPath\b");
    static readonly Regex ChangesFolder = R(@"(^|[;|&({\r\n=,!]\s*)(cd|chdir|sl|Set-Location|Push-Location|pushd)\b");
    static readonly Regex Recurse = R(@"\s(-r\w*|/s)\b");

    /// Why this command needs the user's OK in auto mode (empty: run it). shellDir: where it runs; editable: the
    /// folders the agent may change; protectedPaths: Computah's own files and folders.
    public static List<string> Reasons(string command, string shellDir, IReadOnlyList<string> editable, IEnumerable<string> protectedPaths,
                                       IReadOnlyList<string>? readable = null, int depth = 0)
    {
        var why = new List<string>();
        // an inline program that deletes, sends data or starts programs asks first (InlineRisk)
        if (InlineCode(command).Any(code => InlineRisk.IsMatch(code)))
            why.Add(InlineWhy);
        // here-strings (inline Python, JS...) are a program's input, like a script file: not what the shell runs
        var withHereStrings = command;
        command = HereString.Replace(command, "\"\"");
        // "Microsoft.PowerShell.Management\Remove-Item" is Remove-Item: drop module prefixes where a command starts
        command = ModulePrefix.Replace(command, "$1");
        // bare: the command with the text inside quotes blanked out (same length, so positions match). Verbs,
        // redirections and backtick tricks are looked for there; "a > b" or "`r`n" inside a string are just data.
        // "FileSystem::C:\x", "Microsoft.PowerShell.Core\FileSystem::C:\x": the same as "C:\x"
        command = Regex.Replace(command, @"(Microsoft\.PowerShell\.Core\\)?FileSystem::", "", RegexOptions.IgnoreCase);
        var bare = Quoted.Replace(command, m => m.Value[0] + new string('_', m.Length - 2) + m.Value[^1]);
        // rules about WHAT a command does look at it with quoted text blanked ("git commit -m 'fix git push'" is a commit);
        // the ones about hiding, secrets, git internals and request flags read the whole text
        foreach (var (re, text) in Rules)
            if (re.IsMatch(OnBare.Contains(text) ? bare : command) && !why.Contains(text)) why.Add(text);
        if (Regex.IsMatch(bare, @"\w`\w")) why.Add("builds or hides the command it runs, so it can't be checked");
        // another shell inside the command (its own commands can't be checked here): by name outside quoted text, or a
        // quoted path to one ("C:\…\cmd.exe"), or Start-Process of one
        if (ShellBare.IsMatch(bare) || QuotedShellPath.IsMatch(command) || StartShell.IsMatch(command))
            why.Add("runs another shell inside the command, whose commands can't be checked");

        var expanded = ExpandEnv(command);
        var ownFiles = protectedPaths.ToList();
        if (protectedPaths.Any(p => p.Length > 3 && expanded.Contains(p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            why.Add("touches Computah's own settings or data");

        if (Kills(bare, command) is { } killWhy) why.Add(killWhy);

        bool deletes = DeleteVerb.IsMatch(bare), writes = deletes || WriteVerb.IsMatch(bare);
        // where it works: every place it names (whatever the tool) must be known and inside the shared or temp folders
        if (PlaceProblem(command, shellDir, editable.Concat(readable ?? Array.Empty<string>()).ToList(), writes, ownFiles) is { } place && !why.Contains(place))
            why.Add(place);
        // a script it writes and then runs: what's written into it is checked like a command
        if (depth < 2)
            // a statement that writes it (Set-Content run.ps1 '…', … | Out-File run.ps1, … > run.ps1, WriteAllText…),
            // when the same script is named again later (run): its text, wherever it is, is checked
            foreach (Match wr in Regex.Matches(command, @"[^;\r\n]*(\b(Set-Content|sc|Add-Content|ac|Out-File|New-Item|ni|Tee-Object|tee|WriteAllText|WriteAllLines|WriteAllBytes|AppendAllText|Copy-Item|cp|copy|Move-Item|mv|move|Rename-Item|ren)\b|>>?)[^;\r\n]*", RegexOptions.IgnoreCase))
            {
                var script = Regex.Match(wr.Value, @"[\w.-]+\.(ps1|psm1|bat|cmd|vbs|js|mjs|py|wsf|hta)\b", RegexOptions.IgnoreCase);
                if (!script.Success) continue;
                if (!Regex.IsMatch(command[(wr.Index + wr.Length)..], Regex.Escape(script.Value), RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(Quoted.Replace(wr.Value, "''"), @"\$(?!env:|_\b|PSItem\b|true\b|false\b|null\b)[\w{(]", RegexOptions.IgnoreCase))
                { if (!why.Contains(ScriptBuilt)) why.Add(ScriptBuilt); break; }
                var texts = Quoted.Matches(command).Select(q => q.Value[1..^1])
                                  .Concat(HereString.Matches(withHereStrings).Select(h => h.Value[2..^2])).Where(t => t.Trim().Length > 3).ToList();
                foreach (var t in texts)
                {
                    if (InlineRisk.IsMatch(t) && !why.Contains(InlineWhy)) why.Add(InlineWhy);
                    foreach (var r in Reasons(t, shellDir, editable, protectedPaths, readable, depth + 1))
                        if (!why.Contains(r)) why.Add(r);
                }
                break;
            }
        // .git reached through a wildcard (.gi?\config, .gi[t]\config): its config can make git run programs
        foreach (var tok in PathTokens(command))
            if (tok.Replace('/', '\\').Split('\\').Any(seg => seg.IndexOfAny(new[] { '*', '?', '[' }) >= 0 &&
                    (seg.StartsWith('.') || seg.IndexOfAny(new[] { 'g', 'G', 'i', 'I', 't', 'T' }) >= 0) && WildcardMatches(seg, ".git")))
            { if (!why.Contains("changes git's internals or configuration")) why.Add("changes git's internals or configuration"); break; }
        // where this command writes (plain destinations); a destination it can't work out is judged below
        var destinations = new List<string>();
        bool runtimeTarget = writes && !deletes && WritesToRuntimeTarget(command, bare, destinations);
        var readOnlyOk = (readable ?? Array.Empty<string>()).Select(BuiltinSession.Full).Concat(SafeRoots()).ToList();
        // where writing is fine: the editable folders and the temp folder (scratch files, downloads, caches)
        var writable = editable.Select(BuiltinSession.Full).Append(BuiltinSession.Full(Path.GetTempPath())).ToList();
        if (writes)
        {
            // where it writes: relative paths start in the shell's folder, or where a single leading cd moves to
            var baseDir = shellDir;
            bool unknownBase = false;
            var cds = ChangesFolder.Matches(bare);
            if (cds.Count == 1)
            {
                var targetText = CdTarget(command[(cds[0].Index + cds[0].Length)..]);
                if (targetText == null) { }   // "cd" alone: stays
                else if (targetText.StartsWith('(')) unknownBase = true;
                else if (Resolve(targetText.Trim('"', '\''), shellDir) is { } t && !t.EndsWith('*')) baseDir = t;
                else unknownBase = true;
            }
            else if (cds.Count > 1) unknownBase = true;

            bool recursive = Recurse.IsMatch(command);
            // $PWD is where the shell is by then (its folder, or where the cd went)
            var pwd = unknownBase ? "$PWD" : baseDir;
            var withPwd = Regex.Replace(command, @"\$\{?PWD\}?(?=[\\/""'\s]|$)", _ => pwd, RegexOptions.IgnoreCase);
            var paths = PathTokens(withPwd).Where(p => cds.Count == 0 || Resolve(p, shellDir) != baseDir).ToList();
            bool outside = unknownBase && paths.Any(p => !Path.IsPathRooted(ExpandEnv(p)));
            foreach (var raw in paths)
            {
                if (outside) break;
                var full = Resolve(raw, baseDir);
                if (full == null) { outside = true; break; }
                if (BuiltinSession.Protected(full.TrimEnd('*').TrimEnd('\\')) || ownFiles.Any(o => BuiltinSession.Under(full, new[] { BuiltinSession.Full(o) })))
                { why.Add("touches Computah's own settings or data"); continue; }
                // a file it only reads (not where it writes), in a shared or temp folder: fine
                bool written = deletes || destinations.Count == 0 ||
                               destinations.Any(d => Resolve(d.Trim('"', '\''), baseDir) is { } dfull && Same(dfull, full));
                if (!written && BuiltinSession.Under(full, readOnlyOk) && OnlyRead(withPwd, raw)) continue;
                if (!BuiltinSession.Under(full, writable))
                {
                    // one named file in a temp or app-data folder (an app's log, a cache file) is a routine delete
                    if (deletes && !recursive && !full.EndsWith('*') && !Directory.Exists(full) && Disposable(full)) continue;
                    outside = true; break;
                }
                // wiping a whole shared folder (or everything in it) is not a routine edit
                // ("*.log", or "." with -Include / a Where-Object filter, picks some files: that's routine)
                bool filtered = Regex.IsMatch(bare, @"-(Include|Filter)\b|\b(Where-Object|where)\b|\|\s*\?\s*\{", RegexOptions.IgnoreCase);
                bool everything = Regex.IsMatch(Path.GetFileName(raw.Replace('/', '\\').TrimEnd('\\')), @"^\*(\.\*)?$");
                if (deletes && ((editable.Any(e => Same(full, e)) && !filtered) ||
                                (full.EndsWith('*') && everything && editable.Any(e => Same(Path.GetDirectoryName(full) ?? "", e)) && recursive)))
                    why.Add("deletes a whole shared folder's contents");
            }
            // bare names (out.txt) land in the base folder, which may be a read-only share
            if (!BuiltinSession.Under(BuiltinSession.Full(baseDir), writable) && (paths.Count == 0 || paths.Any(p => !Path.IsPathRooted(ExpandEnv(p)))))
                outside = true;
            if (outside) why.Add(deletes ? "deletes files outside the folders you shared" : "writes files outside the folders you shared");
            // "Get-ChildItem | Remove-Item" with no path or filter: everything in the folder
            if (deletes && Regex.IsMatch(bare, @"\b(Get-ChildItem|gci|ls|dir)(\s+-(Recurse|Force|File|Directory|r|Depth\s+\d+))*\s*\|(?![^;]*\b(Where-Object|where)\b|[^;]*\|\s*\?\s*\{)[^;]*\b(Remove-Item|rm|del|erase|ri|rd|rmdir)\b", RegexOptions.IgnoreCase))
                why.Add("deletes everything in a folder");
            // a variable in a delete's own arguments ($env:X is expanded; $_ fed by a pipeline is fine, its source is checked)
            foreach (Match d in DeleteVerb.Matches(bare))
            {
                var args = Regex.Match(command[(d.Index + d.Length)..], @"^[^;|}]*").Value;
                if (Regex.IsMatch(args, @"^\s*\(|\s\(|\[[\w.]+\]::") && !why.Contains("deletes files it picks at run time"))
                    why.Add("deletes files it picks at run time");
                if (Regex.IsMatch(Regex.Replace(args, @"\$\{?env:\w+\}?", "", RegexOptions.IgnoreCase), @"\$(?!(null|true|false|_)\b)\w"))
                { why.Add("deletes files it picks at run time"); break; }
            }
            // a write whose DESTINATION is only known when it runs ($PROFILE, a (…) result, [Environment]::GetFolderPath…):
            // the folder checks above can't see where it lands (the content written may be a variable: that's fine)
            if (runtimeTarget) why.Add("writes files it picks at run time");
        }
        return why.Distinct().ToList();
    }

    // Allow-list: a write may go only to a destination written out as a plain path ('a.txt', "C:\x\y", $env:TEMP\z,
    // $PWD\out). A variable, a (…) result, a [Class]::Call, a destination bound from the pipeline, or none found at
    // all: the folder checks can't see where it lands, so it asks.
    static readonly HashSet<string> ValueParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "filepath", "literalpath", "pspath", "lp", "destination", "outfile", "destinationpath", "fullname",
        "value", "encoding", "filter", "include", "exclude", "name", "itemtype", "type", "stream", "width", "inputobject",
        "variable", "credential", "delimiter", "erroraction", "ea", "warningaction", "wa", "informationaction",
        "outvariable", "ov", "errorvariable", "ev", "newname", "target", "itemname", "depth", "property",
    };
    static readonly HashSet<string> PathParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "filepath", "literalpath", "pspath", "lp", "destination", "outfile", "destinationpath", "fullname",
    };
    static readonly Regex CopyMoveVerb = R(@"\b(Copy-Item|copy|cp|cpi|Move-Item|move|mv|mi|robocopy|xcopy)\b");
    static readonly Regex Token = R(@"""(?:[^""`]|`.)*""|'[^']*'|\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)|\{[^{}]*\}|[^\s]+");

    /// A destination written out as a plain path (quotes are fine; $env:X and $PWD are fine; nothing else that runs).
    internal static bool PlainDestination(string token)
    {
        var t = token.Trim();
        if (t.Length == 0) return false;
        if (t.StartsWith('\'') && t.EndsWith('\'') && t.Length >= 2) return true;   // single quotes: taken literally
        if (t.StartsWith('"') && t.EndsWith('"') && t.Length >= 2) t = t[1..^1];
        t = Regex.Replace(t, @"\$\{?env:\w+\}?|\$PWD\b|\$HOME\b", "x", RegexOptions.IgnoreCase);
        return !Regex.IsMatch(t, @"[$(`]|\[[\w.]+\]::");
    }

    /// Where a write goes, unless it is a plain path (see PlainDestination).
    internal static bool WritesToRuntimeTarget(string command, string bare, ICollection<string>? destinations = null)
    {
        var dests = destinations ?? new List<string>();
        foreach (Match m in WriteVerb.Matches(bare))
        {
            var rest = Regex.Match(command[(m.Index + m.Length)..], @"^[^;|}\r\n]*").Value;
            if (m.Value.Contains("::"))   // [IO.File]::WriteAllText(<path>, …): its first argument
            {
                var first = Regex.Match(rest, @"^\s*\(\s*(?<a>""(?:[^""`]|`.)*""|'[^']*'|[^,)]+)");
                if (!first.Success || !PlainDestination(first.Groups["a"].Value)) return true;
                dests.Add(first.Groups["a"].Value);
                continue;
            }
            if (Regex.IsMatch(m.Value, @">\s*$"))   // > target
            {
                var target = Token.Match(rest.TrimStart());
                if (!target.Success || !PlainDestination(target.Value)) return true;
                dests.Add(target.Value);
                continue;
            }
            if (Regex.IsMatch(m.Value, @"^-(OutFile|DestinationPath)$", RegexOptions.IgnoreCase))   // Invoke-WebRequest -OutFile x
            {
                var target = Token.Match(rest.TrimStart());
                if (!target.Success || !PlainDestination(target.Value)) return true;
                dests.Add(target.Value);
                continue;
            }
            // the verb's parameters: switches take no value, other named ones take the next token
            var tokens = Token.Matches(rest).Select(x => x.Value).ToList();
            var named = new List<string>();
            bool toVariable = false;
            var positional = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                var tk = tokens[i];
                var p = Regex.Match(tk, @"^-(?<n>[A-Za-z]\w*)(?::(?<v>.+))?$");
                if (!p.Success) { positional.Add(tk); continue; }
                var name = p.Groups["n"].Value;
                string? value = p.Groups["v"].Success ? p.Groups["v"].Value : null;
                if (value == null && ValueParams.Contains(name) && i + 1 < tokens.Count) value = tokens[++i];
                if (value != null && PathParams.Contains(name)) named.Add(value);
                if (name.Equals("Variable", StringComparison.OrdinalIgnoreCase)) toVariable = true;
            }
            if (toVariable && named.Count == 0) continue;   // Tee-Object -Variable x: into a variable, no file
            bool copyMove = CopyMoveVerb.IsMatch(m.Value);
            var dest = named.LastOrDefault() ?? (copyMove ? positional.Skip(1).FirstOrDefault() : positional.FirstOrDefault());
            if (dest == null)
            {
                // no destination written: it comes from the pipeline (Get-Item $PROFILE | Set-Content -Value x)
                if (Regex.IsMatch(m.Value, @"\b(mkdir|md|New-Item|ni)\b", RegexOptions.IgnoreCase) && positional.Count == 0 && named.Count == 0) continue;
                return true;
            }
            if (PlainDestination(dest)) { dests.Add(dest); continue; }
            // $_ from a listing of plain paths (Get-ChildItem *.txt | % { Set-Content $_.FullName … }) stays in that listing
            if (Regex.IsMatch(dest, @"^""?\$(_|PSItem)\b") && ListedFromPlainPaths(command, m.Index)) continue;
            return true;
        }
        return false;
    }

    /// The pipeline feeding this point starts with a listing (Get-ChildItem / Get-Item / dir / ls) of plain paths.
    static bool ListedFromPlainPaths(string command, int at)
    {
        var before = command[..at];
        int start = Math.Max(before.LastIndexOf(';'), Math.Max(before.LastIndexOf('\n'), -1)) + 1;
        var head = before[start..].TrimStart();
        var lister = Regex.Match(head, @"^(Get-ChildItem|gci|ls|dir|Get-Item|gi)\b(?<args>[^|]*)\|", RegexOptions.IgnoreCase);
        if (!lister.Success) return false;
        return Token.Matches(lister.Groups["args"].Value).Select(x => x.Value)
                    .Where(a => !a.StartsWith('-')).All(PlainDestination);
    }

    static readonly Regex KillVerb = R(@"\b(Stop-Process|spps|kill|taskkill|pskill)\b");
    /// Stopping the agent's own dev servers and test runs is routine; stopping the user's apps (a browser, an editor,
    /// Explorer) may lose their work. By -Id is fine (the agent looked the process up); by name only for dev tools.
    static readonly HashSet<string> DevProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "python", "pythonw", "py", "node", "npm", "npx", "pnpm", "yarn", "deno", "bun", "dotnet", "java", "javaw",
        "ruby", "go", "cargo", "rustc", "php", "uvicorn", "gunicorn", "flask", "electron", "vite", "webpack", "tsc",
        "jest", "pytest", "chromedriver", "geckodriver", "msedgedriver", "conhost", "testhost", "vstest.console",
    };

    /// bare: the command with quoted text blanked (is there a kill at all?); command: as written (which names; they may
    /// be quoted: Stop-Process -Name 'node', taskkill /IM "node.exe").
    static string? Kills(string bare, string command)
    {
        if (!KillVerb.IsMatch(bare)) return null;
        var names = new List<string>();
        bool filtered = false;
        foreach (Match m in Regex.Matches(command, @"\b(Get-Process|gps|ps|Stop-Process|spps|kill)\b\s+(-Name\s+|-ProcessName\s+)?['""]?(?<n>[\w.\-]+(['""]?\s*,\s*['""]?[\w.\-]+)*)", RegexOptions.IgnoreCase))
            // Get-Process chrome | Where-Object { <title, path...> } | Stop-Process: the agent picked particular ones
            if (!Regex.IsMatch(command[(m.Index + m.Length)..], @"^[^;]*?\|\s*(Where-Object|where|\?)\s*\{[^}]*\$(_|PSItem)\.(MainWindowTitle|Path|CommandLine|StartTime|MainModule|Id\s+-eq\s+\d+)(?!\s+-(i|c)?(like|match)\s+['""]?(\*|\.\*)?['""]?\s*\})[^;]*\|\s*(Stop-Process|spps|kill)\b", RegexOptions.IgnoreCase))
                names.AddRange(m.Groups["n"].Value.Split(',').Select(n => n.Trim().Trim('"', '\'')).Where(n => !n.StartsWith('-')));
            else filtered = true;
        foreach (Match m in Regex.Matches(command, @"/im\s+""?(?<n>[\w.\-]+)", RegexOptions.IgnoreCase))
            names.Add(m.Groups["n"].Value);
        names = names.Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
                     .Where(n => !Regex.IsMatch(n, @"^(Id|ErrorAction|Force|SilentlyContinue|\d+)$", RegexOptions.IgnoreCase)).ToList();
        var others = names.Where(n => !DevProcesses.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (others.Count > 0) return "stops " + string.Join(", ", others) + " (unsaved work may be lost)";
        // a dev tool by name stops every copy of it, the person's own servers and other projects' too (owner's choice:
        // ask); stopping the one it started goes by its id (Stop-Process -Id 1234) or a filter, which runs
        var dev = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (dev.Count > 0) return "stops every " + string.Join(", ", dev) + " process, not just the one it started";
        bool byId = Regex.IsMatch(command, @"-Id\b|/pid\b|\b(kill|Stop-Process|spps)\s+\d+", RegexOptions.IgnoreCase);
        // "Get-Process | Stop-Process" or a bare taskkill with no name: can't tell what it stops
        if (names.Count == 0 && !byId && !filtered) return "stops running programs (unsaved work may be lost)";
        return null;
    }

    /// Temp and per-app data folders, where deleting one named file (a log, a cache) is routine.
    static bool Disposable(string full)
    {
        var roots = new[] { Path.GetTempPath(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) }
            .Where(r => r.Length > 0).Select(BuiltinSession.Full);
        return BuiltinSession.Under(full, roots);
    }

    static string ExpandEnv(string s) =>
        Regex.Replace(Regex.Replace(s, @"\$\{?env:(\w+)\}?", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value, RegexOptions.IgnoreCase),
                      @"\$\{?HOME\}?(?=[\\/""'\s]|$)", _ => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), RegexOptions.IgnoreCase);

    static readonly Regex ShellBare = new(@"(^|[\s;|&(\\/])(cmd|powershell|pwsh|bash|sh|zsh|wsl)(\.exe)?\s+(?![\w.\\/-]+\.(sh|bash)(\s|$))\S", RegexOptions.IgnoreCase);
    static readonly Regex QuotedShellPath = new(@"[""'][^""'\r\n]*[\\/](cmd|powershell|pwsh|bash|sh|wsl)(\.exe)?[""']\s+\S", RegexOptions.IgnoreCase);
    static readonly Regex StartShell = new(@"\b(Start-Process|saps|start)\b[^\r\n;|]*\b(cmd|powershell|pwsh|bash|wsl)\b|&\s*[""'](cmd|powershell|pwsh|bash|sh|wsl)(\.exe)?[""']", RegexOptions.IgnoreCase);
    static readonly Regex ModulePrefix = new(@"(^|[;|&({\r\n=,!]\s*)[A-Za-z][\w.]*\\(?=[A-Za-z]+-[A-Za-z]+\b)");
    static readonly Regex HereString = new(@"@""\r?\n.*?\r?\n""@|@'\r?\n.*?\r?\n'@", RegexOptions.Singleline);
    static readonly Regex Quoted = new(@"""(`.|[^""`])*""|'[^']*'", RegexOptions.Singleline);

    /// The location allow-list: a path the command names must be inside the editable folders, a temp folder, or a system
    /// or program folder (writing there needs admin rights). Tools write wherever they're told (curl -o, tar -C,
    /// git clone …, Export-Csv): no list of write verbs is ever complete, so the place is what's checked. The program
    /// being run (the first word of each command) doesn't count.
    internal static bool OutsideAllowedPlaces(string command, string shellDir, IReadOnlyList<string> allowedFolders) =>
        PlaceProblem(command, shellDir, allowedFolders) != null;

    const string Outside = "uses files outside the folders you shared", Computed = "uses a place it works out at run time";
    internal const string OwnText = "touches Computah's own settings or data";
    const string InlineWhy = "runs a program that deletes files, sends data or starts other programs";
    const string ScriptBuilt = "writes a script from text it builds at run time, then runs it";

    // a place worked out when it runs: a folder lookup, a path built from parts, a profile or a home made by PowerShell
    static readonly Regex ComputedPlace = R(@"GetFolderPath|SpecialFolder|Join-Path|Resolve-Path|Convert-Path|ExpandEnvironmentVariables|\[(System\.)?IO\.Path\]::(Combine|Join|GetFullPath|GetTempPath|GetDirectoryName)|GetTempPath|GetFullPath|\$\{?(PROFILE|PSHOME)\}?\b");
    // a literal path inside inline code: 'C:/Users/…', "~/…"
    static readonly Regex CodePath = new(@"['""](?<p>[A-Za-z]:[\\/][^'""\r\n]*|~[\\/][^'""\r\n]*|\.\.[\\/][^'""\r\n]*)['""]");

    /// A cd / Set-Location / Push-Location's target (after -Path / -LiteralPath), or null when it has none.
    static string? CdTarget(string after)
    {
        var m = Regex.Match(after, @"^\s+(-(Path|LiteralPath|PSPath|LP)\s*:?\s*)?(?<t>""[^""]*""|'[^']*'|\((?:[^()]|\([^()]*\))*\)|[^\s;|&]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["t"].Value : null;
    }

    /// Why the places this command names aren't all known and allowed (null: they are). Fails closed: a place it can't
    /// work out asks, just like one outside.
    internal static string? PlaceProblem(string command, string shellDir, IReadOnlyList<string> allowedFolders, bool writes = false,
                                         IEnumerable<string>? ownFiles = null)
    {
        var allowed = allowedFolders.Select(BuiltinSession.Full).Concat(SafeRoots()).ToList();
        var own = (ownFiles ?? Array.Empty<string>()).Where(o => o.Length > 3).Select(BuiltinSession.Full).ToList();
        bool Inside(string full) => BuiltinSession.Under(full.TrimEnd('*').TrimEnd('\\'), allowed);
        bool Own(string full) => BuiltinSession.Under(full.TrimEnd('*').TrimEnd('\\'), own);

        // computed places, and variables this command sets to something other than a plain value and then uses
        // (alone, "Join-Path $PWD src" or "Resolve-Path ..\x" just prints; inside an argument, assigned or piped on, it's a place)
        foreach (Match cp in ComputedPlace.Matches(command))
        {
            if (Regex.IsMatch(cp.Value, @"PROFILE|PSHOME", RegexOptions.IgnoreCase)) return Computed;
            int start = Math.Max(command.LastIndexOfAny(new[] { ';', '\n' }, Math.Max(cp.Index - 1, 0)) + 1, 0);
            if (cp.Index == 0) start = 0;
            var before = command[start..cp.Index];
            int endIdx = command.IndexOfAny(new[] { ';', '\n' }, cp.Index);
            var after = command[cp.Index..(endIdx < 0 ? command.Length : endIdx)];
            // shown or tested, not used: Test-Path (Join-Path $PWD x), Write-Host (Resolve-Path .)
            if (Regex.IsMatch(before, @"^\s*(Test-Path|Write-Host|Write-Output|echo|Write-Verbose)\b", RegexOptions.IgnoreCase) && !after.Contains('|')) continue;
            if (before.Count(c => c == '(') > before.Count(c => c == ')') || Regex.IsMatch(before, @"=\s*$|=\s*\S") || after.Contains('|') ||
                Regex.IsMatch(before, @"\S\s+\S"))   // an argument of another command
                return Computed;
        }
        foreach (Match asg in Regex.Matches(command, @"(?<![\w:])\$(?<n>[A-Za-z_]\w*)\s*=\s*(?<v>[^;\r\n]+)"))
        {
            var v = asg.Groups["v"].Value.Trim();
            bool plain = Regex.IsMatch(v, @"^(""[^""$`]*""|'[^']*'|-?\d+(\.\d+)?|\$(true|false|null))$", RegexOptions.IgnoreCase) && PlainDestination(v);
            if (!plain && UsedAsPlace(command[(asg.Index + asg.Length)..], asg.Groups["n"].Value)) return Computed;
        }
        foreach (Match loop in Regex.Matches(command, @"\bforeach\s*\(\s*\$(?<n>\w+)\s+in\b", RegexOptions.IgnoreCase))
            if (UsedAsPlace(command[(loop.Index + loop.Length)..], loop.Groups["n"].Value)) return Computed;
        // the pipeline's item as a place: "… | % { Copy-Item $_ D:\x }" is judged by its own words; "$_\x" can't be
        if (Regex.IsMatch(command, @"\$(_|PSItem)[\\/]", RegexOptions.IgnoreCase)) return Computed;
        var loopVars = Regex.Matches(command, @"\bforeach\s*\(\s*\$(?<n>\w+)\s+in\b", RegexOptions.IgnoreCase).Select(l => l.Groups["n"].Value)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codeOnly = Regex.Replace(command, @"'[^']*'|""(`.|[^""`])*""", q => q.Value[0] == '\''
            ? new string('_', q.Length)
            : Regex.Replace(q.Value, @"(?<!\$)\(", "_"));
        foreach (Match ex in Regex.Matches(codeOnly, @"\$?\(|\$(?<v>[A-Za-z_]\w*)\.[A-Za-z]"))
        {
            var v = ex.Groups["v"].Value;
            if (v.Length > 0 && (v is "_" or "PSItem" || v.Equals("env", StringComparison.OrdinalIgnoreCase) || loopVars.Contains(v))) continue;
            if (InPlaceSpot(codeOnly[..ex.Index])) return Computed;
        }

        // a cd / Set-Location / Push-Location: where it goes must be known and allowed; relative paths after it start there
        var baseDir = shellDir;
        foreach (Match cd in ChangesFolder.Matches(command))
        {
            var t = CdTarget(command[(cd.Index + cd.Length)..]);
            // "cd" alone, "cd -", "cd ~": home in bash (and PowerShell 7)
            if (t == null || t is "-" or "~") t = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (t.StartsWith('(')) return Computed;
            var full = Resolve(Regex.Replace(t.Trim('"', '\''), @"\$\{?PWD\}?(?=[\\/]|$)", _ => baseDir, RegexOptions.IgnoreCase), baseDir);
            if (full == null) return Computed;
            if (!Inside(full)) return Outside;
            baseDir = full;
        }
        var withPwd = Regex.Replace(command, @"\$\{?PWD\}?(?=[\\/""'\s]|$)", _ => baseDir, RegexOptions.IgnoreCase);
        var programs = Regex.Matches(withPwd, @"(^|[;|&{]\s*)(&\s*)?(?<p>""[^""]+""|'[^']+'|[^\s;|&]+)")
                            .Select(m => m.Groups["p"].Value.Trim('"', '\'')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // a program written as a path (C:\Users\Public\x.exe, & "…\Downloads\setup.exe") must be in an allowed place;
        // a bare name (git, npm) is found on PATH
        foreach (var prog in programs.ToList())
        {
            if (prog.StartsWith('[') || prog.Contains('(')) continue;   // [IO.File]::Exists('src\x'): a .NET call, its arguments are checked below
            if (!Regex.IsMatch(prog, @"[\\/]") || prog.StartsWith('$') && !Regex.IsMatch(prog, @"^\$\{?(env:\w+|HOME|PWD)\}?[\\/]", RegexOptions.IgnoreCase)) continue;
            var full = Resolve(prog, baseDir);
            if (full == null) return Computed;
            if (!Inside(full)) return Outside;
        }
        // search patterns: the value after -Pattern / -e / --grep …, and rg / grep / findstr's first plain argument
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match pm in Regex.Matches(withPwd, @"(?<=\s)(-Pattern|-e|--regexp|--grep|-g|--glob|-Filter|-Include|-Exclude|-SimpleMatch)\s+(?<v>""[^""]*""|'[^']*'|\S+)", RegexOptions.IgnoreCase))
            patterns.Add(pm.Groups["v"].Value);
        foreach (Match pm in Regex.Matches(withPwd, @"(^|[;|&]\s*)(rg|grep|egrep|findstr|ag|ack|sls|Select-String)(\.exe)?(\s+-(?!(Path|LiteralPath|files)\b)[-\w]+(=\S+)?)*\s+(?<v>""[^""]*""|'[^']*'|[^\s;|-]\S*)", RegexOptions.IgnoreCase))
            if (!Regex.IsMatch(pm.Groups["v"].Value.Trim('"', '\''), @"^([A-Za-z]:[\\/]|~|\.\.[\\/]|\$(env:|HOME|PWD))", RegexOptions.IgnoreCase))
                patterns.Add(pm.Groups["v"].Value);

        // literal paths inside inline code (python -c "open('C:/…','w')", node -e "fs.writeFileSync('C:/…')")
        foreach (var code in InlineCode(command))
            foreach (Match cp in CodePath.Matches(code))
            {
                var full = Resolve(cp.Groups["p"].Value, baseDir);
                if (full == null) return Computed;
                if (Own(full)) return OwnText;
                if (!Inside(full)) return Outside;
            }

        foreach (Match m in Regex.Matches(withPwd, @"""[^""]*""|'[^']*'|[^\s;|(),""']+"))
        {
            var raw = m.Value;
            if (patterns.Contains(raw)) continue;
            bool quoted = raw.StartsWith('"') || raw.StartsWith('\'');
            var w = raw.Trim('"', '\'');
            // a place glued to a flag: -p:OutDir=C:\x, --target=C:\x, --prefix=..\x, /p:OutDir=$d
            if (Regex.Match(w, @"^(--?|/)[\w.-]+(:[\w.-]+)?[=:](?<v>.+)$") is { Success: true } glued &&
                Regex.IsMatch(glued.Groups["v"].Value.Trim('"', '\''), @"^([A-Za-z]:[\\/]|\\\\|~[\\/]|\.\.([\\/]|$)|\$\{?(env:|HOME|PWD)|/\w)", RegexOptions.IgnoreCase))
                w = glued.Groups["v"].Value.Trim('"', '\'');
            else if (Regex.Match(w, @"^-\w+:(?<p>.+)$") is { Success: true } named) w = named.Groups["p"].Value.Trim('"', '\'');
            if (w.Length == 0 || w.StartsWith('-') || w.Contains("://") || programs.Contains(w)) continue;
            if (w.Contains("::") && !w.StartsWith('[')) w = w[..w.IndexOf("::", StringComparison.Ordinal)];   // tests/test_x.py::test_login
            if (w.Length == 0) continue;
            if (w.IndexOf(':') > 1 && !w.StartsWith('$') && !w.StartsWith('/') && !w.StartsWith('\\')) continue;   // HEAD:src/app.ts, host:path
            if (Regex.IsMatch(w, @"^([A-Za-z]:[\\/]|~|\.\.?[\\/]|\$\{?(env:|HOME))", RegexOptions.IgnoreCase) && Resolve(w, baseDir) is { } ownCheck && Own(ownCheck))
                return OwnText;
            if (writes && !w.StartsWith('/')) continue;   // a write command's own places are judged where it writes
            if (w.StartsWith('/'))
            {
                // "//?/C:/…", "//server/share": a place it can't check
                if (w.StartsWith("//")) return Computed;
                // "/Users/me/…", "/Windows/…": a place on this drive when its first folder exists there; "/nologo",
                // "/p:Version=1", "/api/users" (a pattern), "/app/" (a URL base) are switches and patterns
                var first = w.TrimStart('/').Split('/', '\\')[0];
                var drive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                bool climbs = Regex.IsMatch(w, @"(^|[\\/])\.\.([\\/]|$)");
                if (!climbs && (first.Length == 0 || first.Contains(':') || !Directory.Exists(Path.Combine(drive, first)))) continue;
                var onDrive = Resolve(drive + w.TrimStart('/'), baseDir);
                if (onDrive == null) return Computed;
                if (!Inside(onDrive)) return Outside;
                continue;
            }
            if (Regex.IsMatch(w, @"^\d?>>?$")) continue;
            // "\bTODO\b", "\d+\.\d+", "\s+$": regular expressions, not places ("\Windows\x" is a place on this drive)
            // ("\\", "\\s+" match a backslash; "\\server\share" and "\\?\C:\x" are places)
            if (w.StartsWith('\\') && !Regex.IsMatch(w, @"^\\\\[\w$.?-]+[\\/]"))
            {
                if (w.StartsWith(@"\\")) continue;
                var first = w.TrimStart('\\').Split('\\', '/')[0];
                var drive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                if (first is "" or "." or ".." || !Directory.Exists(Path.Combine(drive, first))) continue;
            }
            bool pathLike = Regex.IsMatch(w, @"^[A-Za-z]:[\\/]|^~|^\.{1,2}([\\/]|$)|^\\\\|^\$", RegexOptions.IgnoreCase) || w.Contains('\\') ||
                            (w.Contains('/') && !quoted);
            if (!pathLike) continue;
            if (w.StartsWith('$') && !Regex.IsMatch(w, @"^\$\{?(env:\w+|HOME|PWD)\}?([\\/]|$)", RegexOptions.IgnoreCase) && !w.Contains('\\') && !w.Contains('/'))
                continue;   // a bare variable ($x) is a value; ones this command computes were judged above
            var resolved = Resolve(w, baseDir);
            if (resolved == null) return Computed;   // a place it can't work out ($dir\x, \\server\share…): fail closed
            if (!Inside(resolved)) return Outside;
        }
        return null;
    }

    // commands whose arguments are places
    static readonly Regex PlaceVerb = R(@"^(git\s+clone|(python3?|py)\s+-m\s+venv|virtualenv|npx\s+degit|pip3?\s+download|msbuild|cd|sl|chdir|Set-Location|Push-Location|pushd|Copy-Item|cp|cpi|copy|Move-Item|mv|mi|move|Remove-Item|rm|ri|del|erase|rd|rmdir|New-Item|ni|mkdir|md|Set-Content|sc|Add-Content|ac|Out-File|Get-Content|gc|cat|type|Get-ChildItem|gci|ls|dir|Invoke-WebRequest|iwr|Invoke-RestMethod|irm|curl|curl\.exe|wget|tar|Expand-Archive|Compress-Archive|robocopy|xcopy|Start-Process|saps|start|Rename-Item|ren|rni|Export-Csv|Export-Clixml|Import-Csv|git\s+clone|Copy|Invoke-Item|ii|explorer)$");

    /// Whether $name is used where a place goes: a parameter's value (-Path $x, -o $x, > $x), an argument of a command
    /// that takes places (Copy-Item $x …, cd $x), the start of a path ($x\y), or a program to run (& $x).
    static bool UsedAsPlace(string rest, string name)
    {
        foreach (Match u in Regex.Matches(rest, @"\$\{?" + Regex.Escape(name) + @"\}?(?![\w.\[])", RegexOptions.IgnoreCase))
        {
            if (Regex.IsMatch(rest[(u.Index + u.Length)..], @"^[\\/]")) return true;
            var before = rest[..u.Index];
            var stmt = before[(Math.Max(before.LastIndexOfAny(new[] { ';', '|', '{', '\n', '(' }), -1) + 1)..];
            if (InPlaceSpot(before)) return true;
        }
        return false;
    }

    static readonly Regex PlaceParamEnd = R(@"(>>?|&|(^|\s)(-{1,2}|/)(p:)?(Path|LiteralPath|Destination|DestinationPath|OutFile|FilePath|Target|WorkingDirectory|InFile|o|O|C|d|output|out|outdir|out-dir|output-dir|OutputPath|OutDir|BaseOutputPath|prefix|cwd|target|dest|root|directory|dir|separate-git-dir|git-dir|work-tree)[:=]?)\s*$");

    /// Whether what follows this text stands where a place goes: a place parameter's value (-Path …, -o …, > …,
    /// -p:OutDir=…) or an argument of a command that takes places (Copy-Item …, cd …, tar …, python -m venv …).
    static bool InPlaceSpot(string before)
    {
        var stmt = before[(Math.Max(before.LastIndexOfAny(new[] { ';', '|', '{', '\n' }), -1) + 1)..];
        int open = -1, depth = 0;                                          // the innermost "(" still open here
        for (int i = stmt.Length - 1; i >= 0; i--)
        {
            if (stmt[i] == ')') depth++;
            else if (stmt[i] == '(') { if (depth == 0) { open = i; break; } depth--; }
        }
        var inner = stmt[(open + 1)..];   // inside an open ( … ): its own command
        foreach (var part in new[] { inner, stmt }.Distinct())
        {
            if (PlaceParamEnd.IsMatch(part)) return true;
            if (Regex.IsMatch(part, @"\s-[\w-]+[:=]?\s*$")) continue;   // the value of another parameter (-Value …, -Encoding …)
            var verb = Regex.Match(part, @"^\s*(&\s*)?(?<v>git\s+clone|(python3?|py)\s+-m\s+venv|npx\s+degit|pip3?\s+download|[\w.-]+)(?=\s)");
            if (verb.Success && PlaceVerb.IsMatch(verb.Groups["v"].Value)) return true;
        }
        return false;
    }

    /// In a command that writes, a path in a read-only (shared or program) folder is fine only as what's read: its
    /// statement doesn't write (Get-Content x | … | Out-File y), or it's the source of a copy. Never with splatting.
    static bool OnlyRead(string command, string token)
    {
        if (Regex.IsMatch(command, @"(^|\s)@[A-Za-z_]\w*")) return false;
        int at = command.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return false;
        int s = command.LastIndexOfAny(new[] { ';', '|', '\n' }, Math.Max(at - 1, 0)) + 1;
        int e = command.IndexOfAny(new[] { ';', '|', '\n' }, at);
        var stmt = command[s..(e < 0 ? command.Length : e)];
        var stmtBare = Quoted.Replace(stmt, m => m.Value[0] + new string('_', m.Length - 2) + m.Value[^1]);
        if (!WriteVerb.IsMatch(stmtBare) && !DeleteVerb.IsMatch(stmtBare)) return true;
        // the copy's source: right after Copy-Item / cp / copy / xcopy / robocopy, or after -Path / -LiteralPath
        var pre = command[s..at];
        return Regex.IsMatch(pre, @"^\s*(Copy-Item|cpi|cp|copy|xcopy|robocopy)\s+((-Path|-LiteralPath)[:\s]\s*)?['""]?$", RegexOptions.IgnoreCase);
    }

    /// A bash command's paths as Windows sees them: Git Bash's /c/Users/… is C:/Users/…, /tmp is the temp folder.
    internal static string BashToWindows(string command)
    {
        const string before = @"(?<=^|[\s""'=:(<>|;&,])";
        command = Regex.Replace(command, before + @"/(?<d>[a-zA-Z])(?=/|[\s""';|&)<>]|$)", m =>
        {
            var d = m.Groups["d"].Value.ToUpperInvariant();
            if (!Directory.Exists(d + @":\")) return m.Value;
            var next = m.Index + m.Length < command.Length ? command[m.Index + m.Length] : ' ';
            return d + (next == '/' ? ":" : ":/");
        });
        return Regex.Replace(command, before + @"/tmp(?=/|[\s""';|&)<>]|$)", _ => Path.GetTempPath().TrimEnd('\\').Replace('\\', '/'));
    }

    /// A PowerShell wildcard segment (*, ?, [..]) that would match this name.
    static bool WildcardMatches(string pattern, string name)
    {
        try
        {
            var rx = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".").Replace(@"\[", "[").Replace(@"\]", "]") + "$";
            return Regex.IsMatch(name, rx, RegexOptions.IgnoreCase);
        }
        catch { return true; }   // a pattern that can't be read: assume it could
    }

    static IEnumerable<string> SafeRoots() =>
        new[]
        {
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        }.Where(r => r.Length > 0).Select(r => BuiltinSession.Full(r));

    static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// Words that look like file paths: drive paths, ~, .\x, x\y, x/y, $env:…, $HOME.
    static IEnumerable<string> PathTokens(string command)
    {
        foreach (Match m in Regex.Matches(command, @"""[^""]*""|'[^']*'|[^\s;|(),""']+"))
        {
            var w = m.Value.Trim('"', '\'');
            if (Regex.Match(w, @"^-\w+:(?<p>.+)$") is { Success: true } named) w = named.Groups["p"].Value.Trim('"', '\'');   // -Path:C:\x
            if (w.Length == 0 || w.StartsWith('-') || w.Contains("://")) continue;
            // "/" or "/Users/me": a path on the current drive; "/s", "/IM", "/F": a switch
            if (w.StartsWith('/') && (w == "/" || w.IndexOf('/', 1) > 0 || !Regex.IsMatch(w, @"^/[A-Za-z?]{1,3}$"))) { yield return w; continue; }
            if (Regex.IsMatch(w, @"^\d?>>?$")) continue;
            if (Regex.IsMatch(w, @"^[A-Za-z]:[\\/]|^~|^\.{1,2}([\\/]|$)|^\\\\|^\$(env:|HOME\b|PSScriptRoot)", RegexOptions.IgnoreCase) ||
                w.Contains('\\') || (w.Contains('/') && !w.StartsWith('/')) || w.Contains('*'))
                yield return w;
        }
    }

    static string? Resolve(string raw, string shellDir)
    {
        try
        {
            var p = ExpandEnv(raw).Replace('/', '\\');
            if (p.StartsWith('$') || p.StartsWith(@"\\")) return null;          // variables, network shares: unknown
            if (p.StartsWith('~')) p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..];
            if (p.Contains(':') && !Regex.IsMatch(p, @"^[A-Za-z]:\\")) return null;
            if (p.Length > 2 && p.IndexOf(':', 2) >= 0) return null;                             // streams (x::$DATA)
            var full = BuiltinSession.Full((Path.IsPathRooted(p) ? p : Path.Combine(shellDir, p)).Replace('*', 'x').Replace('?', 'x'));
            return raw.Contains('*') || raw.Contains('?') ? Path.Combine(Path.GetDirectoryName(full) ?? full, "*") : full;
        }
        catch { return null; }
    }
}
