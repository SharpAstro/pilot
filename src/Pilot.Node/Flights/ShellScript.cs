using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// A command line run by the node's shell: on Windows pwsh, from a script file the line is written into as it is (a bash or sh headed
/// line goes to a .sh beside it, run by Git Bash, see <see cref="Windows(string, string)"/>), and
/// <c>/bin/sh -c</c> elsewhere. Never cmd.exe: cmd's own quoting (the quotes <c>/s</c> strips, <c>^</c>, <c>%</c>) took a
/// quoted <c>|</c> in a test filter for a pipe until each caller escaped it its own way (PIL170, TIA1778), and a file
/// takes the line with no escaping at all, so what a planner or a worker wrote is what runs.
/// </summary>
public sealed partial class ShellScript : IDisposable
{
    private ShellScript(ProcessStartInfo start, string? script, string? shFile = null)
    {
        Start = start;
        Script = script;
        _shFile = shFile;
    }

    private readonly string? _shFile;

    /// <summary>What to start: redirect and window settings are the caller's.</summary>
    public ProcessStartInfo Start { get; }

    /// <summary>The script file on Windows, deleted on <see cref="Dispose"/>; null elsewhere.</summary>
    public string? Script { get; }

    /// <summary>
    /// The shell to run <paramref name="command"/> in. On Windows the line goes through <see cref="Unwrap"/> first, so every
    /// caller, the node's jobs (<c>JobRunner</c>) as much as a leg's check, gets a <c>pwsh -Command "…"</c> wrapper read once.
    /// </summary>
    public static ShellScript For(string command, string cwd)
    {
        if (!OperatingSystem.IsWindows())
        {
            var unixStart = new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command }, WorkingDirectory = cwd };
            return new ShellScript(BuildEnvironment.Apply(unixStart), null);
        }
        var script = Path.Combine(Path.GetTempPath(), $"pilot-{Guid.NewGuid():N}.ps1");
        var windows = Windows(command, script);
        File.WriteAllText(script, Body(windows.Line), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var shFile = WriteSh(script, windows.ShText);
        var start = new ProcessStartInfo("pwsh") { WorkingDirectory = cwd };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
        {
            start.ArgumentList.Add(arg);
        }
        return new ShellScript(BuildEnvironment.Apply(start), script, shFile);
    }

    /// <summary>
    /// The script: the line, then its exit code as a shell gives one. pwsh's own for a script that ends without
    /// <c>exit</c> is 0 or 1 whatever a program returned, so a failed last statement exits with the program's code
    /// (<c>$LASTEXITCODE</c>), else 1. A line that says <c>exit n</c> itself ends there with n.
    /// </summary>
    public static string Body(string command) =>
        $"{command}\nif ($?) {{ exit 0 }}\nif ($LASTEXITCODE) {{ exit $LASTEXITCODE }}\nexit 1\n";

    /// <summary>
    /// A line that runs pwsh again around its own command (<c>pwsh -NoProfile -Command "…"</c>) as that command alone, which the
    /// script runs in pwsh anyway. Written into the script whole, the outer pwsh read the double-quoted command first and
    /// expanded its <c>$LASTEXITCODE</c> to nothing, so the inner pwsh got <c>if ()</c> and every run of TIA1827's check
    /// failed, its worker unable to change it (SE1, 2026-10-25). A single-quoted command is taken as it is, with <c>''</c>
    /// for a quote; a double-quoted one with <c>""</c> and the backtick escapes pwsh reads (<c>`$</c>, <c>``</c>, <c>`"</c>, <c>`n</c>…),
    /// each undone in one pass. The body is that one quoted string and nothing after
    /// it: <c>pwsh -c "a" &amp;&amp; echo "b"</c> or two chained <c>pwsh -c</c> lines are left as written, as is anything else.
    /// A switch may take a bare-word value before the command (<c>-ExecutionPolicy Bypass</c>).
    /// <para>
    /// Unwrap runs in <see cref="For"/> and in <see cref="DetachedShell.For"/>, so it also rewrites the jobs <c>JobRunner</c> starts (DetachedShell.cs, <c>ShellScript.Windows(command, ...)</c>, which calls Unwrap).
    /// That is intended: they had the same quoting bug, a double-quoted <c>$LASTEXITCODE</c> expanded by the outer pwsh.
    /// </para>
    /// </summary>
    public static string Unwrap(string command)
    {
        if (PwshCommand().Match(command) is not { Success: true } match)
        {
            return command;
        }
        return match.Groups["sbody"].Success
            ? match.Groups["sbody"].Value.Replace("''", "'", StringComparison.Ordinal)
            : UnquoteDouble(match.Groups["dbody"].Value);
    }

    /// <summary>
    /// What a Windows script holds for a line (<see cref="Windows(string, string)"/>): the <c>.ps1</c> line, the <c>.sh</c> text beside it
    /// (null for a pwsh line) and the shell name a job's row and log header give (<see cref="ShellName"/>).
    /// </summary>
    public readonly record struct WindowsLine(string Line, string? ShText, string Shell);

    /// <summary>
    /// The one place that decides what a Windows script holds. The line is <see cref="Unwrap"/>ped; a pwsh line stays the <c>.ps1</c> line.
    /// A <c>bash</c> or <c>sh</c> headed line is written verbatim to a <c>.sh</c> file beside <paramref name="ps1"/> (the text as it is,
    /// CRLF as LF, a trailing newline), and the <c>.ps1</c> only runs Git Bash on that file, so pwsh never parses the bash text and Git Bash
    /// never gets it on a Windows command line (#2064: bash's own <c>'\''</c> quoting broke there, and MSYS cut an argument over 8,186
    /// characters and still exited 0). The resolved bash's own folder goes first on PATH, so the line's own <c>bash</c> or <c>sh</c> finds
    /// Git Bash's, never System32's WSL launcher (a <c>usr\bin\bash.exe</c> run with Git's folders off PATH found neither <c>sh</c> nor <c>uname</c>).
    /// Throws <see cref="InvalidOperationException"/> with <see cref="GitBash.NotFound"/> when the line needs Git Bash and there is none.
    /// </summary>
    public static WindowsLine Windows(string command, string ps1) => Windows(command, ps1, null, resolve: true);

    /// <summary><see cref="Windows(string, string)"/> with the Git Bash a test names; null means none was found.</summary>
    internal static WindowsLine Windows(string command, string ps1, string? gitBash) => Windows(command, ps1, gitBash, resolve: false);

    private static WindowsLine Windows(string command, string ps1, string? gitBash, bool resolve)
    {
        var line = Unwrap(command);
        if (!GitBash.NeedsGitBash(line))
        {
            return new WindowsLine(line, null, ShellName(null));
        }
        var path = (resolve ? GitBash.Resolve() : gitBash) ?? throw new InvalidOperationException(GitBash.NotFound);
        // Cut at the last \ or / on any host: Path.GetDirectoryName splits only on / on Linux, where a test hands a Windows path.
        var cut = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
        var folder = cut > 0 ? path[..cut] : null;
        var pathLine = folder is null ? "" : $"$env:PATH = {PwshQuote(folder)} + [System.IO.Path]::PathSeparator + $env:PATH\n";
        var ps = $"{pathLine}& {PwshQuote(path)} {PwshQuote(Path.ChangeExtension(ps1, ".sh"))}";
        return new WindowsLine(ps, ShText(line), ShellName(path));
    }

    private static string PwshQuote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>The <c>.sh</c> text for a bash line: as written, CRLF as LF, ending in a newline.</summary>
    private static string ShText(string line)
    {
        var text = line.Replace("\r\n", "\n", StringComparison.Ordinal);
        return text.EndsWith('\n') ? text : text + "\n";
    }

    /// <summary>Writes <paramref name="text"/> as the <c>.sh</c> beside <paramref name="ps1"/>, UTF-8 without BOM; returns its path, or null for a null text.</summary>
    internal static string? WriteSh(string ps1, string? text)
    {
        if (text is null)
        {
            return null;
        }
        var sh = Path.ChangeExtension(ps1, ".sh");
        File.WriteAllText(sh, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return sh;
    }

    /// <summary>The <c>.sh</c> a script's line may have, beside its <paramref name="ps1"/>.</summary>
    internal static string ShOf(string ps1) => Path.ChangeExtension(ps1, ".sh");

    /// <summary>The shell name a script review gives a line read as POSIX sh, off Windows (<see cref="For"/> runs it by <c>/bin/sh -c</c>).</summary>
    public const string UnixShell = "/bin/sh";

    /// <summary>
    /// The text the script review reads for <paramref name="command"/> and the language it is written in (#224), on this machine: off Windows the line
    /// as written, in <see cref="UnixShell"/>; on Windows the line the script file holds, in <c>pwsh</c>, or for a <c>bash</c> or <c>sh</c> head
    /// the <c>.sh</c> text in <c>git-bash &lt;path&gt;</c> (what Git Bash runs, so its own syntax check and the destructive scan read bash).
    /// Null on Windows for a line that needs Git Bash where none is found: nothing is reviewed, and the line is refused by
    /// <see cref="GitBash.Refusal(string)"/> where it would run. Never throws.
    /// </summary>
    public static (string Script, string Shell)? Reviewed(string command) =>
        Reviewed(command, OperatingSystem.IsWindows(), OperatingSystem.IsWindows() && GitBash.NeedsGitBash(Unwrap(command)) ? GitBash.Resolve() : null);

    /// <summary><see cref="Reviewed(string)"/> with the machine as parameters, so a test names a Linux node or a Windows one with or without Git Bash.</summary>
    internal static (string Script, string Shell)? Reviewed(string command, bool windows, string? gitBash)
    {
        if (!windows)
        {
            return (command, UnixShell);
        }
        var line = Unwrap(command);
        if (!GitBash.NeedsGitBash(line))
        {
            return (line, ShellName(null));
        }
        return gitBash is null ? null : (ShText(line), ShellName(gitBash));
    }

    /// <summary>What a job's row and log header say ran it on Windows: <c>pwsh</c>, or <c>git-bash &lt;path&gt;</c>.</summary>
    public static string ShellName(string? gitBash) => gitBash is null ? "pwsh" : $"git-bash {gitBash}";

    /// <summary>The first line of a job's log: <c>shell: pwsh</c>, <c>shell: git-bash C:\Program Files\Git\bin\bash.exe</c>, <c>shell: /bin/bash</c>.</summary>
    public static string LogHeader(string shell) => $"shell: {shell}";

    /// <summary>
    /// A double-quoted pwsh string's text as the outer pwsh reads it, in one left-to-right pass: <c>""</c> is a quote, a
    /// backtick before <c>n</c>, <c>t</c>, <c>r</c>, <c>0</c>, <c>a</c>, <c>b</c>, <c>f</c>, <c>v</c> is that control character, and a backtick before any
    /// other character is that character (<c>`$</c> is <c>$</c>, <c>``</c> is a backtick, <c>`"</c> is a quote). Variables stay
    /// unexpanded: the script runs the text, which expands them itself.
    /// </summary>
    private static string UnquoteDouble(string body)
    {
        var text = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '"' && i + 1 < body.Length && body[i + 1] == '"')
            {
                text.Append('"');
                i++;
            }
            else if (c == '`' && i + 1 < body.Length)
            {
                i++;
                text.Append(body[i] switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    '0' => '\0',
                    'a' => '\a',
                    'b' => '\b',
                    'f' => '\f',
                    'v' => '\v',
                    var other => other,
                });
            }
            else
            {
                text.Append(c);
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// The shell a command line starts only to run its own command in (<c>pwsh -Command</c>, <c>powershell -c</c>,
    /// <c>bash -c</c>, <c>sh -c</c>, <c>cmd /c</c>), or null when it does not: a leg's check is refused so when it is
    /// planned, as the node already runs it in a shell of its own.
    /// </summary>
    public static string? WrappingShell(string command) =>
        WrappedCommand().Match(command) is { Success: true } match ? match.Groups["shell"].Value : null;

    [GeneratedRegex(@"^\s*(?:pwsh|powershell)(?:\.exe)?(?:\s+[-/](?!c(?:ommand)?\b)\w+(?:\s+[^-/\s'""]\S*)?)*\s+[-/](?:c|command)\s+(?:""(?<dbody>(?:[^""`]|""""|`.)*)""|'(?<sbody>(?:[^']|'')*)')\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PwshCommand();

    [GeneratedRegex(@"^\s*(?<shell>pwsh|powershell|bash|sh|cmd)(?:\.exe)?(?:\s+[-/](?!c(?:ommand)?\b)\w+(?:\s+[^-/\s'""]\S*)?)*\s+[-/](?:c|command)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WrappedCommand();

    public void Dispose()
    {
        Delete(Script);
        Delete(_shFile);
    }

    /// <summary>Deletes a script file; a path of null, or one already gone, is nothing.</summary>
    public static void Delete(string? script)
    {
        if (script is null)
        {
            return;
        }
        try
        {
            File.Delete(script);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp file left behind: the OS's temp cleanup takes it.
        }
    }

    /// <summary>
    /// Where a check pipes on a bare <c>|</c>, outside any quotes, or null when it does not. A test filter's
    /// <c>A|B</c> left bare is the usual one: every shell then pipes the test run into a program named <c>B</c> and the
    /// check fails for a reason that is not the leg's (TIA1818, 2026-10-25). <c>||</c> is left alone.
    /// </summary>
    public static int? BarePipe(string command)
    {
        char? quote = null;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote is { } open)
            {
                if (c == open)
                {
                    quote = null;
                }
                continue;
            }
            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '|' when i + 1 < command.Length && command[i + 1] == '|':
                    i++;
                    break;
                case '|':
                    return i;
            }
        }
        return null;
    }
}
