using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>A command on <paramref name="Line"/> (1-based) that only removes a variable of the job's own process (#2124).</summary>
public sealed record EnvRemoval(int Line, string What);

// What the job's own process owns (#2124, #2147): its variables and the children the script itself started. Both are read for sure or not
// at all: anything this cannot follow stays a delete or a kill that needs evidence.
public static partial class DestructiveScan
{
    /// <summary>
    /// Each command that removes a variable of this process only: <c>Remove-Item Env:X</c> (and <c>ri</c>, <c>del</c>, <c>rd</c>), <c>unset X</c>
    /// and <c>env -u X</c>. It says nothing of the rest of its line.
    /// </summary>
    public static IReadOnlyList<EnvRemoval> EnvRemovals(string script, string shell)
    {
        var found = new List<EnvRemoval>();
        if (shell == ScriptFile.PythonShell)
        {
            return found;
        }
        var powershell = shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase);
        var lines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var words in MergeGuard.Split(lines[i], powershell))
            {
                var run = MergeGuard.Strip(words, powershell);
                var prefix = words.Take(words.Count - run.Count).ToList();
                var env = prefix.FindIndex(w => MergeGuard.Name(w) == "env");
                var program = run.Count > 0 ? MergeGuard.Name(run[0]).ToLowerInvariant() : "";
                if (env >= 0 && prefix.Skip(env + 1).Any(w => w is "-u" or "--unset" || w.StartsWith("--unset=", StringComparison.Ordinal)))
                {
                    found.Add(new EnvRemoval(i + 1, string.Join(' ', prefix.Skip(env))));
                }
                else if (!powershell && program == "unset" && run.Count > 1
                    || powershell && program is "remove-item" or "ri" or "del" or "rd" && OnlyEnvPaths(run.Skip(1), lines[i]))
                {
                    found.Add(new EnvRemoval(i + 1, string.Join(' ', run)));
                }
            }
        }
        return found;
    }

    /// <summary>
    /// Whether every path a <c>Remove-Item</c> with <paramref name="args"/> names is on the <c>Env:</c> drive, and it names one. A parameter it
    /// does not know, or a line that goes on to the next, is no.
    /// </summary>
    private static bool OnlyEnvPaths(IEnumerable<string> args, string line)
    {
        var words = args.ToList();
        if (Continues(line, powershell: true))
        {
            return false;
        }
        var paths = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (IsRedirection(word, out var takesNext))
            {
                i += takesNext ? 1 : 0;
                continue;
            }
            if (word.StartsWith('-'))
            {
                var colon = word.IndexOf(':');
                var name = (colon < 0 ? word[1..] : word[1..colon]).ToLowerInvariant();
                if (Abbreviates(name, "path") || Abbreviates(name, "literalpath"))
                {
                    if (colon < 0)
                    {
                        continue;
                    }
                    word = word[(colon + 1)..];
                }
                else if (Abbreviates(name, "recurse") || Abbreviates(name, "force") || Abbreviates(name, "whatif") || Abbreviates(name, "confirm")
                    || Abbreviates(name, "verbose"))
                {
                    continue;
                }
                else if (name is "ea" or "erroraction" or "ev" or "errorvariable" or "wa" or "warningaction")
                {
                    i += colon < 0 ? 1 : 0;
                    continue;
                }
                else
                {
                    return false;
                }
            }
            foreach (var path in word.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!path.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                paths++;
            }
        }
        // A trailing comma takes the next line's paths too.
        return paths > 0 && !words[^1].EndsWith(',');
    }

    private static bool Abbreviates(string name, string parameter) => name.Length > 0 && parameter.StartsWith(name, StringComparison.Ordinal);

    private static bool Continues(string line, bool powershell) => line.TrimEnd().EndsWith(powershell ? '`' : '\\');

    // 2>&1, 2>$null, >/dev/null; a bare > or 2> takes its file from the next word.
    private static bool IsRedirection(string word, out bool takesNext)
    {
        var match = Redirection().Match(word);
        takesNext = match.Success && match.Length == word.Length;
        return match.Success;
    }

    /// <summary>
    /// What says the kill in <paramref name="run"/> on line <paramref name="index"/> ends a child this script started; null when it is not certain.
    /// </summary>
    private static string? OwnChild(List<string> run, string[] lines, int index, bool powershell)
    {
        if (run.Count == 0 || Continues(lines[index], powershell))
        {
            return null;
        }
        var program = MergeGuard.Name(run[0]).ToLowerInvariant();
        var targets = program switch
        {
            "kill" when !powershell => KillTargets(run),
            "stop-process" when powershell => StopProcessTargets(run),
            "taskkill" when powershell => TaskkillTargets(run),
            _ => null,
        };
        if (targets is not { Count: > 0 })
        {
            return null;
        }
        var from = new List<string>();
        foreach (var target in targets)
        {
            if (!powershell && target is "$!" or "${!}")
            {
                from.Add("$!");
            }
            else if (!powershell && BashVariable().Match(target) is { Success: true } bash && SetOnlyByLastJob(bash.Groups["n"].Value, lines, index))
            {
                from.Add(target);
            }
            else if (powershell && ProcessId().Match(target) is { Success: true } process && SetOnlyByStartProcess(process.Groups["n"].Value, lines, index))
            {
                from.Add(target);
            }
            else
            {
                return null;
            }
        }
        return $"it ends a child this script started ({string.Join(", ", from)})";
    }

    // kill [-9 | -TERM | -s TERM | -n 9] [--] target...: only the first switch is a signal, a later -1 is every process.
    private static List<string>? KillTargets(List<string> run)
    {
        var at = 1;
        if (at < run.Count && run[at] is "-s" or "-n")
        {
            at += 2;
        }
        else if (at < run.Count && run[at].StartsWith('-') && run[at] != "--")
        {
            at++;
        }
        if (at < run.Count && run[at] == "--")
        {
            at++;
        }
        var targets = new List<string>();
        for (; at < run.Count; at++)
        {
            if (IsRedirection(run[at], out var takesNext))
            {
                at += takesNext ? 1 : 0;
            }
            else
            {
                targets.Add(run[at]);
            }
        }
        return targets;
    }

    private static List<string>? StopProcessTargets(List<string> run)
    {
        var targets = new List<string>();
        for (var i = 1; i < run.Count; i++)
        {
            var word = run[i];
            if (IsRedirection(word, out var takesNext))
            {
                i += takesNext ? 1 : 0;
                continue;
            }
            if (word.StartsWith('-'))
            {
                var colon = word.IndexOf(':');
                var name = (colon < 0 ? word[1..] : word[1..colon]).ToLowerInvariant();
                if (name == "id" && colon < 0 || name is "force" or "passthru" or "confirm" or "verbose")
                {
                    continue;
                }
                if (name is "ea" or "erroraction" or "wa" or "warningaction")
                {
                    i += colon < 0 ? 1 : 0;
                    continue;
                }
                return null;
            }
            targets.AddRange(word.Split(',', StringSplitOptions.RemoveEmptyEntries));
        }
        return run[^1].EndsWith(',') ? null : targets;
    }

    private static List<string>? TaskkillTargets(List<string> run)
    {
        var targets = new List<string>();
        for (var i = 1; i < run.Count; i++)
        {
            var word = run[i];
            if (IsRedirection(word, out var takesNext))
            {
                i += takesNext ? 1 : 0;
            }
            else if (word.Equals("/pid", StringComparison.OrdinalIgnoreCase) && i + 1 < run.Count)
            {
                targets.Add(run[++i]);
            }
            else if (!word.Equals("/f", StringComparison.OrdinalIgnoreCase) && !word.Equals("/t", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        return targets;
    }

    // Every mention of the name as a word of its own or before an operator may set it (read x, for x in, x=4, ((x++))), so only x=$! passes.
    private static bool SetOnlyByLastJob(string name, string[] lines, int index)
    {
        var own = name + "=$!";
        var code = string.Join('\n', lines.Select(CodeOf));
        // Also inside one quoted word or an arithmetic context (let "x = 4", $((x=4)), x[0]=4), and as an option's attached value (printf -vx).
        var bare = @"(?<![\w$-])(?<!\$\{)" + name;
        var bindings = new[]
        {
            bare + @"(?!\w)\s*(?:[-+*/%&|^]|<<|>>)?=(?!=|""?\$!""?(?=[\s;&|)]|$))",
            bare + @"(?!\w)\s*(?:\+\+|--|\[)",
            // Not an option: tail --pid=$pid.
            @"(?:\+\+|--)\s*" + name + @"(?![\w=])",
            @"(?<![\w-])-[va]\s*[""']?" + name + @"(?!\w)",
        };
        if (bindings.Any(pattern => Regex.IsMatch(code, pattern, RegexOptions.Multiline)))
        {
            return false;
        }
        var parts = MergeGuard.Split(string.Join('\n', lines));
        foreach (var words in parts)
        {
            if (MergeGuard.Strip(words) is [var program, ..] run && (program is "eval" or "source" or "." || program is "declare" or "local" or "typeset" && run.Contains("-n")))
            {
                return false;
            }
            foreach (var word in words)
            {
                if (word == name
                    || word != own && word.Length > name.Length && word.StartsWith(name, StringComparison.Ordinal) && "=+-*/%[<>&|^".Contains(word[name.Length])
                    || word.Contains("${" + name + "=", StringComparison.Ordinal) || word.Contains("${" + name + ":=", StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        // Set before the kill, or the value is whatever the environment held.
        return lines.Take(index + 1).Any(l => MergeGuard.Split(l).Any(words => words.Contains(own)));
    }

    // PowerShell's names ignore case, and it binds a variable in too many ways to list them (a function's parameter, `($x) = `, `[ref]$x`). So the
    // name may stand only where it is read (`$x.Member`, the test of an if or while) or in `$x = Start-Process ... -PassThru`.
    private static bool SetOnlyByStartProcess(string name, string[] lines, int index)
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Multiline;
        // PowerShell sets these itself.
        if (name.ToLowerInvariant() is "_" or "psitem" or "args" or "input" or "this" or "foreach" or "switch" or "matches")
        {
            return false;
        }
        var code = lines.Select(CodeOf).ToList();
        var script = string.Join('\n', code).Replace("${" + name + "}", "$" + name, StringComparison.OrdinalIgnoreCase);
        var variable = @"\$(?:(?:script|global|local|private|using|variable):)?" + name + @"(?![\w:])";
        // The ways that bind it without writing $x.
        var otherWays = new[]
        {
            @"\b(?:Invoke-Expression|iex|Set-Variable|sv|New-Variable|nv|Get-Variable|gv|PSVariable)\b|\bVariable:",
            @"(?:^|[;{(|])\s*\.\s+\S",
            @"-(?:ov|pv|ev|wv|iv|var\w*|(?:out|pipeline|error|warning|information)v\w*|\w*Variable)[\s:]+['""]?\+?" + name + @"\b",
            @"Variable['""]?\s*=\s*['""]\+?" + name + @"\b",
            @"\bdata\s+" + name + @"\b",
        };
        if (otherWays.Any(pattern => Regex.IsMatch(script, pattern, Options)))
        {
            return false;
        }
        var mentions = Regex.Matches(script, variable, Options).Count;
        var reads = Regex.Matches(script, variable + @"(?=\??\.\w)|(?<=(?<![\w.-])(?:if|elseif|while)\s*\(\s*(?:(?:!|-not)\s*)?)" + variable + @"(?=\s*(?:\)|-and\b|-or\b))", Options).Count;
        var assignments = Regex.Matches(script, variable + @"\s*(?:(?:\.\w+|\[[^\]\n]*\])\s*)*(?:(?:[-+*/%]|\?\?)?=|\+\+|--)", Options).Count;
        var started = new Regex(@"(?:^|[;{(])\s*\$" + name + @"\s*=\s*Start-Process\b(?=[^;|\n]*\s-PassThru\b(?!:))", Options);
        var starts = started.Matches(script).Count;
        return assignments > 0 && assignments == starts && mentions == reads + starts && code.Take(index + 1).Any(started.IsMatch);
    }

    [GeneratedRegex(@"^(?:\d+|&|\*)?(?:>>?|<)(?:&\d)?")]
    private static partial Regex Redirection();

    [GeneratedRegex(@"^\$(?:\{(?<n>[A-Za-z_]\w*)\}|(?<n>[A-Za-z_]\w*))$")]
    private static partial Regex BashVariable();

    [GeneratedRegex(@"^\$(?<n>[A-Za-z_]\w*)\.Id$", RegexOptions.IgnoreCase)]
    private static partial Regex ProcessId();
}
