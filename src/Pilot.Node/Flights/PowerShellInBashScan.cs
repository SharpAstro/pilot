using System.Text.RegularExpressions;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node.Flights;

/// <summary>A line of a bash or sh script that only PowerShell can run.</summary>
/// <param name="Line">1-based, in the text handed to <see cref="PowerShellInBashScan.Scan"/>.</param>
/// <param name="Reason">Why, and the bash word where there is one.</param>
public sealed record PowerShellInBashFinding(int Line, string Text, string Reason);

/// <summary>
/// The PowerShell in a script bash or sh runs (#2074): a cmdlet as a command, or a pwsh-only variable bash would expand. <c>bash -n</c>
/// accepts both, so the job took its slot and failed with exit 127. It reads the script with <see cref="MergeGuard.Trace"/> and goes into
/// substitutions and the text of <c>bash -c</c> and <c>eval</c>. A heredoc's body is not read, and the text of <c>pwsh -c</c> is PowerShell.
/// </summary>
public static partial class PowerShellInBashScan
{
    public static IReadOnlyList<PowerShellInBashFinding> Scan(string script, string shell)
    {
        if (shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase) || shell == ScriptFile.PythonShell)
        {
            return [];
        }
        var text = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        var reader = new Reader();
        reader.Read(MergeGuard.Trace(text, powershell: false, n => n), depth: 0);
        var lines = text.Split('\n');
        var found = new SortedDictionary<int, PowerShellInBashFinding>();
        foreach (var (line, what) in reader.Findings())
        {
            if (line >= 1 && line <= lines.Length)
            {
                found.TryAdd(line, new PowerShellInBashFinding(line, lines[line - 1].Trim(), Reason(shell, what)));
            }
        }
        return [.. found.Values];
    }

    private static string Reason(string shell, string what) =>
        shell == ShellScript.UnixShell
            ? $"this line runs in {ShellScript.UnixShell} (this node runs every job line in {ShellScript.UnixShell}): {what}"
            : $"this line runs in bash (the line's head is bash, so all of it is bash text): {what}";

    /// <summary>pwsh's approved verbs (<c>Get-Verb</c>), and <c>Tee</c>, <c>Where</c>, <c>ForEach</c> and <c>Sort</c>, which it ships but does not list.</summary>
    private static readonly HashSet<string> Verbs = new(
        ("Add Clear Close Copy Enter Exit Find Format Get Hide Join Lock Move New Open Optimize Push Pop Redo Remove Rename Reset Resize Search Select Set Show Skip Split Step Switch Undo Unlock Watch "
        + "Connect Disconnect Read Receive Send Write Backup Checkpoint Compare Compress Convert ConvertFrom ConvertTo Dismount Edit Expand Export Group Import Initialize Limit Merge Mount Out Publish Restore Save Sync Unpublish Update "
        + "Debug Measure Ping Repair Resolve Test Trace Approve Assert Build Complete Confirm Deny Deploy Disable Enable Install Invoke Register Request Restart Resume Start Stop Submit Suspend Uninstall Unregister Wait Use "
        + "Block Grant Protect Revoke Unblock Unprotect Tee Where ForEach Sort").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// pwsh's own cmdlets (<c>Get-Command -Module Microsoft.PowerShell.*</c>, pwsh 7 and Windows PowerShell's). Unix programs have the
    /// Verb-Noun shape in lower case (<c>update-alternatives</c>, <c>add-shell</c>), and so do scripts' own tools (<c>build-html</c>,
    /// <c>format-json</c>), so a word all in lower case is a cmdlet only when pwsh ships one of that name.
    /// </summary>
    private static readonly HashSet<string> Shipped = new(
        ("Add-Computer Add-Content Add-History Add-LocalGroupMember Add-Member Add-Type Checkpoint-Computer Clear-Content Clear-EventLog Clear-History "
        + "Clear-Item Clear-ItemProperty Clear-RecycleBin Clear-Variable Compare-Object Complete-Transaction Connect-PSSession Convert-Path ConvertFrom-CliXml "
        + "ConvertFrom-Csv ConvertFrom-Json ConvertFrom-Markdown ConvertFrom-SddlString ConvertFrom-SecureString ConvertFrom-StringData ConvertTo-CliXml "
        + "ConvertTo-Csv ConvertTo-Html ConvertTo-Json ConvertTo-SecureString ConvertTo-Xml Copy-Item Copy-ItemProperty Debug-Job Debug-Process Debug-Runspace "
        + "Disable-ComputerRestore Disable-ExperimentalFeature Disable-LocalUser Disable-PSBreakpoint Disable-PSRemoting Disable-PSSessionConfiguration "
        + "Disable-RunspaceDebug Disconnect-PSSession Enable-ComputerRestore Enable-ExperimentalFeature Enable-LocalUser Enable-PSBreakpoint Enable-PSRemoting "
        + "Enable-PSSessionConfiguration Enable-RunspaceDebug Enter-PSHostProcess Enter-PSSession Exit-PSHostProcess Exit-PSSession Export-Alias Export-Clixml "
        + "Export-Counter Export-Csv Export-FormatData Export-ModuleMember Export-ODataEndpointProxy Export-PSSession ForEach-Object Format-Custom Format-Hex "
        + "Format-List Format-Table Format-Wide Get-Acl Get-Alias Get-AuthenticodeSignature Get-ChildItem Get-Clipboard Get-CmsMessage Get-Command "
        + "Get-ComputerInfo Get-ComputerRestorePoint Get-Content Get-ControlPanelItem Get-Counter Get-Credential Get-Culture Get-Date Get-Error Get-Event "
        + "Get-EventLog Get-EventSubscriber Get-ExecutionPolicy Get-ExperimentalFeature Get-FileHash Get-FormatData Get-Help Get-History Get-Host Get-HotFix "
        + "Get-Item Get-ItemProperty Get-ItemPropertyValue Get-Job Get-LocalGroup Get-LocalGroupMember Get-LocalUser Get-Location Get-MarkdownOption Get-Member "
        + "Get-Module Get-OperationValidation Get-PfxCertificate Get-Process Get-PSBreakpoint Get-PSCallStack Get-PSDrive Get-PSHostProcessInfo Get-PSProvider "
        + "Get-PSSession Get-PSSessionCapability Get-PSSessionConfiguration Get-PSSubsystem Get-Random Get-Runspace Get-RunspaceDebug Get-SecureRandom "
        + "Get-Service Get-TimeZone Get-TraceSource Get-Transaction Get-TypeData Get-UICulture Get-Unique Get-Uptime Get-Variable Get-Verb Get-WinEvent "
        + "Get-WmiObject Group-Object Import-Alias Import-Clixml Import-Counter Import-Csv Import-LocalizedData Import-Module Import-PowerShellDataFile "
        + "Import-PSSession Invoke-Command Invoke-Expression Invoke-History Invoke-Item Invoke-OperationValidation Invoke-RestMethod Invoke-WebRequest "
        + "Invoke-WmiMethod Join-Path Join-String Limit-EventLog Measure-Command Measure-Object Move-Item Move-ItemProperty New-Alias New-Event New-EventLog "
        + "New-FileCatalog New-Guid New-Item New-ItemProperty New-LocalGroup New-LocalUser New-Module New-ModuleManifest New-Object New-PSDrive "
        + "New-PSRoleCapabilityFile New-PSSession New-PSSessionConfigurationFile New-PSSessionOption New-PSTransportOption New-Service New-TemporaryFile "
        + "New-TimeSpan New-Variable New-WebServiceProxy New-WinEvent Out-Default Out-File Out-GridView Out-Host Out-Null Out-Printer Out-String Pop-Location "
        + "Protect-CmsMessage Push-Location Read-Host Receive-Job Receive-PSSession Register-ArgumentCompleter Register-EngineEvent Register-ObjectEvent "
        + "Register-PSSessionConfiguration Register-WmiEvent Remove-Alias Remove-Computer Remove-Event Remove-EventLog Remove-Item Remove-ItemProperty Remove-Job "
        + "Remove-LocalGroup Remove-LocalGroupMember Remove-LocalUser Remove-Module Remove-PSBreakpoint Remove-PSDrive Remove-PSSession Remove-Service "
        + "Remove-TypeData Remove-Variable Remove-WmiObject Rename-Computer Rename-Item Rename-ItemProperty Rename-LocalGroup Rename-LocalUser "
        + "Reset-ComputerMachinePassword Resolve-Path Restart-Computer Restart-Service Restore-Computer Resume-Service Save-Help Select-Object Select-String "
        + "Select-Xml Send-MailMessage Set-Acl Set-Alias Set-AuthenticodeSignature Set-Clipboard Set-Content Set-Date Set-ExecutionPolicy Set-Item "
        + "Set-ItemProperty Set-LocalGroup Set-LocalUser Set-Location Set-MarkdownOption Set-PSBreakpoint Set-PSDebug Set-PSSessionConfiguration Set-Service "
        + "Set-StrictMode Set-TimeZone Set-TraceSource Set-Variable Set-WmiInstance Show-Command Show-ControlPanelItem Show-EventLog Show-Markdown Sort-Object "
        + "Split-Path Start-Job Start-Process Start-Service Start-Sleep Start-Transaction Start-Transcript Stop-Computer Stop-Job Stop-Process Stop-Service "
        + "Stop-Transcript Suspend-Service Tee-Object Test-ComputerSecureChannel Test-Connection Test-FileCatalog Test-Json Test-ModuleManifest Test-Path "
        + "Test-PSSessionConfigurationFile Trace-Command Unblock-File Undo-Transaction Unprotect-CmsMessage Unregister-Event Unregister-PSSessionConfiguration "
        + "Update-FormatData Update-Help Update-List Update-TypeData Use-Transaction Wait-Debugger Wait-Event Wait-Job Wait-Process Where-Object Write-Debug "
        + "Write-Error Write-EventLog Write-Host Write-Information Write-Output Write-Progress Write-Verbose Write-Warning").Split(' '),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The bash word for a common cmdlet.</summary>
    private static readonly Dictionary<string, string> BashWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tee-Object"] = "tee",
        ["Write-Host"] = "echo",
        ["Write-Output"] = "echo",
        ["Remove-Item"] = "rm",
        ["Copy-Item"] = "cp",
        ["Move-Item"] = "mv",
        ["Get-Content"] = "cat",
        ["Get-ChildItem"] = "ls",
        ["Set-Location"] = "cd",
        ["Select-String"] = "grep",
        ["New-Item"] = "mkdir -p or touch",
        ["Test-Path"] = "[ -e ... ]",
        ["Start-Sleep"] = "sleep",
        ["Sort-Object"] = "sort",
        ["Invoke-WebRequest"] = "curl",
        ["Out-Null"] = "> /dev/null (in place of the pipe)",
        ["Out-File"] = "> file (in place of the pipe)",
    };

    // $$ is bash's own and is matched first, so its second $ starts nothing.
    [GeneratedRegex(@"\$\$|\$env:(?<env>[A-Za-z_]\w*)|\$(?<name>LASTEXITCODE|null|true|false)(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)]
    private static partial Regex PowerShellVariable();

    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_]\w*):?=")]
    private static partial Regex DefaultAssignment();

    [GeneratedRegex(@"^(?<name>[A-Za-z_]\w*)\+?=")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"^[A-Za-z_]\w*$")]
    private static partial Regex Identifier();

    private static bool IsCmdlet(string word) =>
        word.Split('-') is [var verb, var noun] && Verbs.Contains(verb) && noun.Length > 0 && noun.All(char.IsAsciiLetterOrDigit)
        && (word != word.ToLowerInvariant() || Shipped.Contains(word));

    /// <summary>One command: its words with the redirections' operators taken out, and where the program stands among them.</summary>
    private sealed record Command(Part Part, List<Word> Words, int Head);

    private sealed class Reader
    {
        private readonly List<Command> _commands = [];

        // What the script defines and sets, wherever in it: such a name is the script's own.
        private readonly HashSet<string> _functions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _variables = new(StringComparer.Ordinal);

        public void Read(List<Part> parts, int depth)
        {
            foreach (var part in parts)
            {
                foreach (var sub in part.Words.SelectMany(w => w.Subs))
                {
                    Read(sub, depth);
                }
                // A redirection's target is no word of the command, so 2>/dev/null Get-Content f runs Get-Content.
                var words = part.Words.Where((w, i) => w.Operator is null && (i == 0 || part.Words[i - 1].Operator is null)).ToList();
                var texts = words.Select(w => w.Text).ToList();
                var from = words.Count - MergeGuard.Strip(texts).Count;
                Sets(texts, from);
                Assigns(part);
                Defines(part, texts);
                var command = new Command(part, words, from);
                _commands.Add(command);
                if (from >= words.Count || depth >= OpaqueScan.Depth)
                {
                    continue;
                }
                var program = MergeGuard.Name(words[from].Text);
                var args = words.Skip(from + 1).ToList();
                if (program == "eval" && args.Count > 0)
                {
                    Inner(args, depth);
                }
                else if (MergeGuard.Shells.Contains(program) && OpaqueScan.ShellOptions(args) is (true, _, var at) && at < args.Count)
                {
                    Inner([args[at]], depth);
                }
            }
        }

        private void Inner(List<Word> words, int depth)
        {
            var (text, line) = OpaqueScan.InnerText(words);
            Read(MergeGuard.Trace(text, powershell: false, line), depth + 1);
        }

        private void Defines(Part part, List<string> texts)
        {
            if (texts is ["function", var named, ..])
            {
                _functions.Add(named);
            }
            else if (part.Defines && texts is [.., var name])
            {
                _functions.Add(name);
            }
        }

        // ${name:=value} sets the name where bash expands it.
        private void Assigns(Part part)
        {
            foreach (var word in part.Words.Concat(part.Heredocs.Select(h => h.Body)))
            {
                foreach (Match match in DefaultAssignment().Matches(word.Text))
                {
                    if (!word.Literals.Contains(match.Index))
                    {
                        _variables.Add(match.Groups["name"].Value);
                    }
                }
            }
        }

        // Assignments, export and its like, for, read, printf -v, getopts: <from> is where the program stands, past any assignments and keywords.
        private void Sets(List<string> texts, int from)
        {
            foreach (var word in texts.Take(from))
            {
                if (Assignment().Match(word) is { Success: true } assigned)
                {
                    _variables.Add(assigned.Groups["name"].Value);
                }
            }
            if (from >= texts.Count)
            {
                return;
            }
            var rest = texts.Skip(from + 1).ToList();
            if (texts[from] is "for" or "select" && rest is [var loop, ..])
            {
                _variables.Add(loop);
            }
            else if (texts[from] == "printf" && rest is ["-v", var printed, ..])
            {
                _variables.Add(printed);
            }
            else if (texts[from] == "getopts" && rest is [_, var option, ..])
            {
                _variables.Add(option);
            }
            else if (texts[from] is "export" or "local" or "declare" or "readonly" or "typeset" or "read" or "mapfile" or "readarray")
            {
                foreach (var word in rest)
                {
                    var name = Assignment().Match(word) is { Success: true } assigned ? assigned.Groups["name"].Value : word;
                    if (Identifier().IsMatch(name))
                    {
                        _variables.Add(name);
                    }
                }
            }
        }

        public IEnumerable<(int Line, string What)> Findings()
        {
            foreach (var command in _commands)
            {
                if (Cmdlet(command) is { } cmdlet)
                {
                    yield return cmdlet;
                }
                var toPwsh = command.Head < command.Words.Count && MergeGuard.Name(command.Words[command.Head].Text).ToLowerInvariant() is "pwsh" or "powershell";
                foreach (var found in command.Part.Words.SelectMany(w => Variables(w, toPwsh)))
                {
                    yield return found;
                }
            }
        }

        private (int Line, string What)? Cmdlet(Command command)
        {
            var (part, words, from) = command;
            // A function's name before (), an array's elements and the words of a case pattern or [[ ]] are no command.
            if (part.Defines || part.Element || part.Pattern || from >= words.Count)
            {
                return null;
            }
            // command -v X only looks X up.
            var looksUp = words.Take(from).SkipWhile(w => w.Text != "command").Skip(1).Any(w => w.Text.StartsWith('-') && w.Text.Contains('v', StringComparison.OrdinalIgnoreCase));
            var head = words[from];
            if (looksUp || head.Code != head.Text || !IsCmdlet(head.Text) || _functions.Contains(head.Text))
            {
                return null;
            }
            var use = BashWords.TryGetValue(head.Text, out var bash) ? $"; use {bash}" : "";
            return (head.Line, $"{head.Text} is a PowerShell cmdlet{use}");
        }

        private IEnumerable<(int Line, string What)> Variables(Word word, bool toPwsh)
        {
            foreach (Match match in PowerShellVariable().Matches(word.Text))
            {
                if (match.Value == "$$" || word.Literals.Contains(match.Index))
                {
                    continue;
                }
                var env = match.Groups["env"];
                if (_variables.Contains(env.Success ? match.Value[1..4] : match.Groups["name"].Value))
                {
                    continue;
                }
                var line = word.Lines.Count == 0 ? 1 : word.Lines[Math.Min(word.Text.AsSpan(0, match.Index).Count('\n'), word.Lines.Count - 1)];
                if (toPwsh)
                {
                    yield return (line, $"{match.Value} is a PowerShell variable, and bash expands it before pwsh sees it; put the pwsh text in single quotes");
                    continue;
                }
                var use = env.Success ? $"${env.Value}" : match.Groups["name"].Value.ToLowerInvariant() switch
                {
                    "lastexitcode" => "$?",
                    "null" => "/dev/null (for a redirection)",
                    var constant => constant,
                };
                yield return (line, $"{match.Value} is a PowerShell variable; use {use}");
            }
        }
    }
}
