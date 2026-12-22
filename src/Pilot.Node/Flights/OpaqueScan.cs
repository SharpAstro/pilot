using System.Text;
using System.Text.RegularExpressions;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

/// <summary>A line that runs something the script decoded.</summary>
/// <param name="Line">1-based, in the text handed to <see cref="OpaqueScan.Scan"/>.</param>
/// <param name="Reason">Why, in words.</param>
public sealed record OpaqueFinding(int Line, string Text, string Reason);

/// <summary>
/// The node's own reading of what a script runs that nobody can read (#2073): a line that decodes something (<c>base64 -d</c>,
/// <c>openssl ... -d</c>, <c>xxd -r</c>, <c>FromBase64String</c>, <c>pwsh -EncodedCommand</c>) and runs it, directly or through a variable
/// or a file. It reads the script as a whole, in order, and goes into the text of <c>bash -c</c>, <c>pwsh -c</c>, <c>eval</c> and
/// <c>iex</c>. Decoded data that is never run is not its business.
/// </summary>
public static partial class OpaqueScan
{
    public static IReadOnlyList<OpaqueFinding> Scan(string script, string shell)
    {
        var text = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        var reader = new Reader(text.Split('\n'));
        var powershell = shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase);
        reader.Script(MergeGuard.Trace(text, powershell, n => n), powershell, depth: 0);
        return [.. reader.Found.Values];
    }

    /// <summary>How deep a script in a script is read, as <see cref="MergeGuard"/> does.</summary>
    private const int Depth = 3;

    private static readonly string[] Interpreters = ["python", "python3", "perl", "node"];

    [GeneratedRegex(@"\$\{?([A-Za-z_][\w:]*)\}?")]
    private static partial Regex Variable();

    [GeneratedRegex(@"^([A-Za-z_]\w*)(\+?)=(.*)$", RegexOptions.Singleline)]
    private static partial Regex Assignment();

    // $s, $s=..., [byte[]]$b, $h['a'] +=...: the casts, the variable, a member or index, then the operator and value when they are in the same word.
    [GeneratedRegex(@"^(?:\[(?:[^\[\]]|\[[^\[\]]*\])*\])*\$\{?(?<name>[A-Za-z_][\w:]*)\}?(?<member>(?:\.\w+|\[[^\]]*\])*)(?:(?<op>[+\-*/%]?=)(?<rest>.*))?$", RegexOptions.Singleline)]
    private static partial Regex PowerShellTarget();

    [GeneratedRegex(@"^(?<op>[+\-*/%]?=)(?<rest>.*)$", RegexOptions.Singleline)]
    private static partial Regex PowerShellOperator();

    // A word that is a variable and nothing else.
    [GeneratedRegex(@"^\$\{?[A-Za-z_][\w:]*\}?$")]
    private static partial Regex WholeVariable();

    [GeneratedRegex(@"^[ugoa]*\+[rwXst]*x")]
    private static partial Regex ExecutableMode();

    [GeneratedRegex(@"^(?:/([A-Za-z])(?=/)|([A-Za-z]):)")]
    private static partial Regex Drive();

    /// <summary>Commands whose output is a count or a digest of their input, not the input.</summary>
    private static readonly string[] Reducers = ["wc", "md5sum", "sha1sum", "sha256sum", "sha512sum", "cksum", "measure-object", "get-filehash"];

    /// <summary>Git Bash's <c>/d/x</c> and Windows' <c>D:/x</c> are one file.</summary>
    private sealed class SamePath : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => string.Equals(Key(x ?? ""), Key(y ?? ""), StringComparison.Ordinal);

        public int GetHashCode(string path) => Key(path).GetHashCode(StringComparison.Ordinal);

        private static string Key(string path) =>
            Drive().Match(path) is { Success: true } drive
                ? $"{drive.Groups[1].Value}{drive.Groups[2].Value}:{path[drive.Length..]}".ToLowerInvariant()
                : path;
    }

    private sealed class Reader(string[] lines)
    {
        public SortedDictionary<int, OpaqueFinding> Found { get; } = [];

        // By Key: PowerShell's variables are matched without regard to case, bash's by it.
        private readonly HashSet<string> _decodedVariables = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private bool _powershell;

        // The files something decoded was written to, and whether a line that runs one has been named.
        private readonly Dictionary<string, bool> _decodedFiles = new(new SamePath());

        private string Key(string name) => _powershell ? name.ToLowerInvariant() : name;

        public void Script(List<Part> parts, bool powershell, int depth)
        {
            var outer = _powershell;
            _powershell = powershell;
            // Whether what flows down the current pipe is decoded.
            var flow = false;
            // The { ...; } groups open here: what each takes in, and whether a command in it gave out something decoded.
            var groups = new Stack<(bool Input, bool Output)>();
            foreach (var part in parts)
            {
                foreach (var sub in part.Words.SelectMany(w => w.Subs))
                {
                    Script(sub, powershell, depth);
                }
                // A part that is only a redirection follows a ( ... ), whose output it takes.
                var input = (part.Piped || part.Words is [{ Operator: not null }, ..]) && flow || groups.TryPeek(out var around) && around.Input;
                var command = part;
                if (!powershell)
                {
                    if (part.Words is [{ Code: "}" }, ..] && groups.TryPop(out var closed))
                    {
                        // The } gives out what its group did, to its own redirections or the pipe after it.
                        command = Rest(part, 1);
                        input = closed.Output;
                    }
                    for (var opens = part.Words.Count(w => w.Code == "{"); opens > 0; opens--)
                    {
                        groups.Push((input, false));
                    }
                }
                flow = Command(command, input, powershell, depth);
                if (flow && groups.TryPop(out var top))
                {
                    groups.Push((top.Input, true));
                }
            }
            _powershell = outer;
        }

        private static Part Rest(Part part, int skip)
        {
            var rest = new Part { Piped = part.Piped, Called = part.Called };
            rest.Words.AddRange(part.Words.Skip(skip));
            rest.Heredocs.AddRange(part.Heredocs);
            return rest;
        }

        private void Mark(IEnumerable<string> files)
        {
            foreach (var file in files.Where(f => f is not ("" or "/dev/null" or "$null" or "nul")))
            {
                _decodedFiles.TryAdd(file, false);
            }
        }

        // Reads one command and says whether its output is decoded.
        private bool Command(Part part, bool input, bool powershell, int depth)
        {
            var words = new List<Word>();
            var writes = new List<string>();
            var reads = new List<Word>();
            var fed = new List<Word>();
            for (var i = 0; i < part.Words.Count; i++)
            {
                var word = part.Words[i];
                if (word.Operator is not { } op)
                {
                    words.Add(word);
                }
                else if (i + 1 < part.Words.Count && part.Words[i + 1].Operator is null)
                {
                    var target = part.Words[++i];
                    if (op is ">" or ">>")
                    {
                        writes.Add(Path(target));
                    }
                    else if (op != "2>")
                    {
                        (op == "<" ? reads : fed).Add(target);
                    }
                }
            }
            WriteMethods(words);
            if (Assign(part, words, powershell, out var assigned))
            {
                // In PowerShell $x = $s | iex still pipes what the first command holds.
                return powershell && assigned;
            }

            var texts = words.Select(w => w.Text).ToList();
            var stripped = MergeGuard.Strip(texts, powershell);
            var from = Math.Max(0, words.Count - stripped.Count);
            if (from >= words.Count)
            {
                if (words.Count == 0 && input)
                {
                    Mark(writes);
                    return writes.Count == 0;
                }
                return false;
            }
            var head = words[from];
            var args = words.Skip(from + 1).ToList();
            var name = MergeGuard.Name(head.Text);
            var program = powershell ? name.ToLowerInvariant() : name;
            input |= reads.Any(r => IsDecoded(r) || _decodedFiles.ContainsKey(Path(r))) || fed.Any(IsDecoded);

            var output = input;
            if (Decoder(program, args) is { } outFile)
            {
                output = true;
                if (outFile.Length > 0)
                {
                    writes.Add(outFile);
                }
            }
            else if (program is "echo" or "printf" or "write-output" or "write")
            {
                output |= args.Any(IsDecoded);
            }
            else if (program is "cat" or "zcat" or "gunzip" or "gzip" or "get-content" or "gc" or "type")
            {
                output |= args.Any(a => IsDecoded(a) || _decodedFiles.ContainsKey(Path(a)));
                if (program is "gunzip" or "gzip")
                {
                    // gunzip x.gz leaves x.
                    Mark(args.Select(Path).Where(p => p.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && _decodedFiles.ContainsKey(p)).Select(p => p[..^3]).ToList());
                }
            }
            else if (program is "cp" or "mv" or "copy" or "move" or "ren" or "copy-item" or "move-item" or "rename-item" or "cpi" or "mi" or "rni")
            {
                Copy(args, program is "ren" or "rename-item" or "rni");
            }
            else if (program is "read" or "mapfile" or "readarray")
            {
                foreach (var arg in args.Where(a => !a.Text.StartsWith('-')))
                {
                    Set(arg.Text, input, null);
                }
            }
            else if (program == "tee")
            {
                if (input)
                {
                    writes.AddRange(args.Where(a => !a.Text.StartsWith('-')).Select(Path));
                }
            }
            else if (program is "set-content" or "add-content" or "out-file" or "sc")
            {
                WriteCommand(args, input);
            }
            else if (powershell && words.Any(IsDecoded))
            {
                output = true;
            }

            Run(part, head, args, program, input, reads, fed, powershell, depth);

            if (output)
            {
                Mark(writes);
            }
            // What went into a file does not go down the pipe.
            return output && (writes.Count == 0 || program == "tee");
        }

        private void Run(Part part, Word head, List<Word> args, string program, bool input, List<Word> reads, List<Word> fed, bool powershell, int depth)
        {
            if (head.Code.Contains("scriptblock]::Create", StringComparison.OrdinalIgnoreCase) && (IsDecoded(head) || args.Any(IsDecoded))
                || args.Any(a => a.Code.Contains("scriptblock]::Create", StringComparison.OrdinalIgnoreCase) && IsDecoded(a)))
            {
                Add(head.Line, "makes a script block out of decoded text");
                return;
            }
            if ((head.Text.Length == 0 && head.Subs.Count > 0 || WholeVariable().IsMatch(head.Text)) && (!powershell || part.Called) && IsDecoded(head))
            {
                Add(head.Line, "runs decoded text as a command");
                return;
            }
            var evaluates = powershell ? program is "iex" or "invoke-expression" : program == "eval";
            if (evaluates)
            {
                if (input || IsDecoded(head) || args.Any(IsDecoded))
                {
                    Add(head.Line, $"runs decoded text with {program}");
                }
                else if (args.Count > 0)
                {
                    Inner(args, powershell, depth);
                }
            }
            else if (MergeGuard.Shells.Contains(program))
            {
                Shell(part, head, args, program, input, reads, fed, depth);
            }
            else if (program is "pwsh" or "powershell")
            {
                PowerShell(head, args, input, depth);
            }
            else if (program is "source" or ".")
            {
                if (args.Count > 0 && (args[0].Text is "/dev/stdin" or "-" && input || IsProcessOfDecoded(args[0])))
                {
                    Add(head.Line, "sources decoded text into the shell");
                }
                else if (args.Count > 0)
                {
                    RunFile(head, args[0]);
                }
            }
            else if (Interpreters.Contains(program))
            {
                Interpreter(part, head, args, program, input, reads, fed);
            }
            else if (program == "chmod")
            {
                if (args.Any(a => ExecutableMode().IsMatch(a.Text) || a.Text.Length >= 3 && a.Text.All(c => c is >= '0' and <= '7') && a.Text[^3] is '1' or '3' or '5' or '7'))
                {
                    foreach (var arg in args)
                    {
                        RunFile(head, arg);
                    }
                }
            }
            else if (program is "start-process" or "saps" or "start")
            {
                StartProcess(head, args, depth);
            }
            else if (program == "cmd")
            {
                var at = args.FindIndex(a => a.Text.TrimStart('/').ToLowerInvariant() is "c" or "k" && a.Text.StartsWith('/'));
                if (at >= 0 && at + 1 < args.Count)
                {
                    // cmd /c f.bat runs the file by its bare name.
                    RunFile(head, args[at + 1]);
                    Inner(args[(at + 1)..], powershell: false, depth);
                }
            }
            else if (program == "wsl")
            {
                var at = 0;
                while (at < args.Count && args[at].Text.StartsWith('-'))
                {
                    at += args[at].Text is "-d" or "-u" or "--distribution" or "--user" or "--cd" ? 2 : 1;
                }
                if (at < args.Count && depth < Depth)
                {
                    // The words as they stand, so their quoting stays.
                    var run = new Part();
                    run.Words.AddRange(args.Skip(at));
                    run.Heredocs.AddRange(part.Heredocs);
                    Command(run, input, powershell: false, depth + 1);
                }
            }
            else if (powershell ? part.Called || head.Text.Contains('/') || head.Text.Contains('\\') || head.Text.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) : head.Text.Contains('/') || head.Text.Contains('$') || head.Subs.Count > 0)
            {
                RunFile(head, head);
            }
        }

        private void Shell(Part part, Word head, List<Word> args, string program, bool input, List<Word> reads, List<Word> fed, int depth)
        {
            var command = false;
            var stdin = false;
            var at = 0;
            for (; at < args.Count && args[at].Text is { Length: > 1 } option && option[0] is '-' or '+'; at++)
            {
                if (option == "--")
                {
                    at++;
                    break;
                }
                if (option is "--rcfile" or "--init-file")
                {
                    at++;
                }
                else if (!option.StartsWith("--", StringComparison.Ordinal))
                {
                    command |= option.Contains('c');
                    stdin |= option.Contains('s');
                    // -o pipefail, also at the end of a cluster such as -euo: the next word is the option's.
                    if (option.Contains('o') || option.Contains('O'))
                    {
                        at++;
                    }
                }
            }
            var script = at < args.Count ? args[at] : null;
            if (command)
            {
                if (script is null)
                {
                    return;
                }
                if (IsDecoded(script))
                {
                    Add(head.Line, $"runs decoded text with {program} -c");
                }
                else
                {
                    Inner([script], powershell: false, depth);
                }
                return;
            }
            if (script is null || script.Text is "-" or "/dev/stdin" || stdin)
            {
                // A heredoc is the shell's stdin in place of the pipe.
                if (input && part.Heredocs.Count == 0)
                {
                    Add(head.Line, $"pipes decoded text into {program}");
                }
                foreach (var file in reads)
                {
                    RunFile(head, file);
                }
                if (depth < Depth)
                {
                    foreach (var heredoc in part.Heredocs.Where(h => h.Lines.Count > 0))
                    {
                        Script(MergeGuard.Trace(heredoc.Body, false, n => heredoc.Lines[Math.Min(n, heredoc.Lines.Count) - 1]), false, depth + 1);
                    }
                }
            }
            else if (IsProcessOfDecoded(script))
            {
                Add(head.Line, $"runs decoded text with {program}");
            }
            else
            {
                RunFile(head, script);
            }
        }

        private void PowerShell(Word head, List<Word> args, bool input, int depth)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                // pwsh takes two dashes for any switch.
                var switched = text.StartsWith("--", StringComparison.Ordinal) ? text[2..] : text.Length > 1 && text[0] is '-' or '/' ? text[1..] : "";
                if (switched.Length > 0 && switched.All(char.IsAsciiLetter))
                {
                    var flag = switched.ToLowerInvariant();
                    if (flag == "ec" || "encodedcommand".StartsWith(flag, StringComparison.Ordinal))
                    {
                        Add(head.Line, $"runs an encoded command ({text})");
                        return;
                    }
                    if ("file".StartsWith(flag, StringComparison.Ordinal))
                    {
                        if (i + 1 < args.Count)
                        {
                            if (args[i + 1].Text == "-" && input)
                            {
                                Add(head.Line, "pipes decoded text into pwsh");
                            }
                            RunFile(head, args[i + 1]);
                        }
                        // What follows -File is the script's own.
                        return;
                    }
                    if ("command".StartsWith(flag, StringComparison.Ordinal))
                    {
                        PowerShellCommand(head, args[(i + 1)..], input, depth);
                        return;
                    }
                    if (flag is "ep" or "ex" or "wd" || flag.Length > 2 && new[] { "executionpolicy", "windowstyle", "workingdirectory", "inputformat", "outputformat", "version", "configurationname", "settingsfile", "custompipename" }.Any(v => v.StartsWith(flag, StringComparison.Ordinal)))
                    {
                        i++;
                    }
                }
                else if (text == "-")
                {
                    break;
                }
                else
                {
                    // A positional word is a script file to pwsh and a command to Windows PowerShell.
                    RunFile(head, args[i]);
                    PowerShellCommand(head, args[i..], input, depth);
                    return;
                }
            }
            if (input)
            {
                Add(head.Line, "pipes decoded text into pwsh");
            }
        }

        private void PowerShellCommand(Word head, List<Word> rest, bool input, int depth)
        {
            if (rest is [{ Text: "-" }] && input)
            {
                Add(head.Line, "pipes decoded text into pwsh");
            }
            else if (rest.Any(IsDecoded))
            {
                Add(head.Line, "runs decoded text as a pwsh command");
            }
            else if (rest.Count > 0)
            {
                Inner(rest, powershell: true, depth);
            }
        }

        // Start-Process pwsh -ArgumentList '-enc', $e: the command it starts, read as one.
        private void StartProcess(Word head, List<Word> args, int depth)
        {
            var words = args.SelectMany(a => a.Text == "@" && a.Subs is [var list] ? list.SelectMany(p => p.Words) : [a])
                .Where(a => a.Text.ToLowerInvariant() is not ("-argumentlist" or "-args" or "-filepath"))
                .Select(a =>
                {
                    var word = new Word { Text = a.Text.Trim(','), Code = a.Code };
                    var cut = a.Text.Length - a.Text.TrimStart(',').Length;
                    word.Literals.UnionWith(a.Literals.Select(l => l - cut));
                    word.Lines.AddRange(a.Lines);
                    word.Subs.AddRange(a.Subs);
                    return word;
                })
                .ToList();
            foreach (var word in words)
            {
                RunFile(head, word);
            }
            var at = words.FindIndex(w => MergeGuard.Name(w.Text).ToLowerInvariant() is var name && (name is "pwsh" or "powershell" or "cmd" or "wsl" || MergeGuard.Shells.Contains(name)));
            if (at >= 0)
            {
                Inner(words[at..], powershell: true, depth);
            }
        }

        // cp, mv and Rename-Item carry the mark to the new name.
        private void Copy(List<Word> args, bool rename)
        {
            var files = args.Where(a => !a.Text.StartsWith('-')).Select(Path).ToList();
            if (files.Count < 2 || files[..^1].FirstOrDefault(_decodedFiles.ContainsKey) is not { } source)
            {
                return;
            }
            var to = files[^1];
            var name = source[(source.LastIndexOf('/') + 1)..];
            // The last word may be a folder the file lands in; a new name stands in the old one's folder.
            Mark(rename ? [to, source[..^name.Length] + to] : [to, to.TrimEnd('/') + "/" + name]);
        }

        private void Interpreter(Part part, Word head, List<Word> args, string program, bool input, List<Word> reads, List<Word> fed)
        {
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (text is "-c" && program.StartsWith("python", StringComparison.Ordinal) || text is "-e" or "-E" && program is "perl" or "node" || text is "-p" or "--eval" && program == "node")
                {
                    if (i + 1 < args.Count && IsDecoded(args[i + 1]))
                    {
                        Add(head.Line, $"runs decoded text with {program}");
                    }
                    return;
                }
                if (text == "-m")
                {
                    return;
                }
                if (text != "-" && text.StartsWith('-'))
                {
                    continue;
                }
                if (text is not ("-" or "/dev/stdin"))
                {
                    if (IsProcessOfDecoded(args[i]))
                    {
                        Add(head.Line, $"runs decoded text with {program}");
                    }
                    RunFile(head, args[i]);
                    return;
                }
                break;
            }
            // A heredoc is the program in place of the pipe.
            if (input && part.Heredocs.Count == 0 || fed.Any(IsDecoded))
            {
                Add(head.Line, $"pipes decoded text into {program}");
            }
            foreach (var file in reads)
            {
                RunFile(head, file);
            }
        }

        // The text of bash -c, eval, pwsh -Command or iex, read as a script of its own on the lines it stands on.
        private void Inner(List<Word> words, bool powershell, int depth)
        {
            if (depth >= Depth)
            {
                return;
            }
            var text = new StringBuilder();
            var map = new List<int>();
            foreach (var word in words)
            {
                int LineOf(int index) => word.Lines.Count == 0 ? 1 : word.Lines[Math.Min(word.Text.AsSpan(0, index).Count('\n'), word.Lines.Count - 1)];
                void Append(string piece, int index, bool moves)
                {
                    for (var i = 0; i < piece.Length; i++)
                    {
                        text.Append(piece[i]);
                        if (piece[i] == '\n')
                        {
                            // A line of a variable's value stands on the line the variable does.
                            map.Add(LineOf(moves ? index + i + 1 : index));
                        }
                    }
                }
                if (map.Count == 0)
                {
                    map.Add(LineOf(0));
                }
                else
                {
                    text.Append(' ');
                }
                // The shell being read expands its variables, by its own names, before the inner one sees the text. One it does not
                // know, and one it leaves alone ('$x'), stays for the inner shell.
                var at = 0;
                foreach (Match variable in Variable().Matches(word.Text))
                {
                    if (!word.Literals.Contains(variable.Index) && _values.TryGetValue(Key(variable.Groups[1].Value), out var value))
                    {
                        Append(word.Text[at..variable.Index], at, moves: true);
                        Append(value, variable.Index, moves: false);
                        at = variable.Index + variable.Length;
                    }
                }
                Append(word.Text[at..], at, moves: true);
            }
            Script(MergeGuard.Trace(text.ToString(), powershell, n => map[Math.Min(n, map.Count) - 1]), powershell, depth + 1);
        }

        // Takes the assignments a command starts with; true when the command is nothing else.
        private bool Assign(Part part, List<Word> words, bool powershell, out bool decoded)
        {
            decoded = false;
            if (powershell)
            {
                // [string] $s is [string]$s: what stands before the variable is read with it, and only a cast matches there.
                var variable = words.FindIndex(w => w.Code.Contains('$'));
                if (variable < 0 || PowerShellTarget().Match(string.Concat(words.Take(variable + 1).Select(w => w.Text))) is not { Success: true } target)
                {
                    return false;
                }
                var assignment = target;
                var holder = words[variable];
                var after = variable + 1;
                if (!target.Groups["op"].Success)
                {
                    if (words.Count <= after || PowerShellOperator().Match(words[after].Text) is not { Success: true } apart)
                    {
                        return false;
                    }
                    (assignment, holder, after) = (apart, words[after], after + 1);
                }
                var rest = new Word { Text = assignment.Groups["rest"].Value, Code = holder.Code[(holder.Code.IndexOf('=') + 1)..] };
                rest.Lines.AddRange(holder.Lines);
                rest.Subs.AddRange(holder.Subs);
                List<Word> values = [.. rest.Text.Length > 0 || rest.Subs.Count > 0 ? [rest] : Array.Empty<Word>(), .. words.Skip(after)];
                decoded = values.Any(IsDecoded);
                // +=, a member and an index add to what the variable holds; they do not replace it.
                var append = assignment.Groups["op"].Value != "=" || target.Groups["member"].Length > 0;
                Set(target.Groups["name"].Value, decoded, values is [{ Subs.Count: 0 } only] ? only.Text : null, append);
                // $x = iex $y, $x = & $f and $x = [scriptblock]::Create($s) still run: leave what follows the = to be read.
                if (values.Count > 0 && (part.Called
                    || MergeGuard.Name(values[0].Text).ToLowerInvariant() is "iex" or "invoke-expression" or "pwsh" or "powershell"
                    || values[0].Code.Contains("scriptblock]::Create", StringComparison.OrdinalIgnoreCase)
                    || values[0].Code.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)))
                {
                    words.Clear();
                    words.AddRange(values);
                    return false;
                }
                return true;
            }
            var at = 0;
            if (words.Count > 0 && words[0].Text is "export" or "local" or "declare" or "readonly" or "typeset")
            {
                at = 1;
                // declare -r x=...
                while (at < words.Count && words[at].Text.StartsWith('-'))
                {
                    at++;
                }
            }
            while (at < words.Count && Assignment().Match(words[at].Text) is { Success: true } match)
            {
                var word = words[at];
                // WS=$(cygpath -w "$S") names the file $S does.
                var value = word.Subs.Count == 0 ? match.Groups[3].Value
                    : match.Groups[3].Length == 0 && word.Subs is [[{ Words: [var program, .., var last] }]] && MergeGuard.Name(program.Text) == "cygpath" ? Path(last)
                    : null;
                Set(match.Groups[1].Value, IsDecoded(word), value, match.Groups[2].Length > 0);
                at++;
            }
            words.RemoveRange(0, at);
            // No words and no assignment is a bare redirection or a group's }: Command passes the flow on.
            return at > 0 && words.Count == 0;
        }

        private void Set(string variable, bool decoded, string? value, bool append = false)
        {
            var name = Key(variable);
            if (append)
            {
                decoded |= _decodedVariables.Contains(name);
                value = null;
            }
            if (decoded)
            {
                _decodedVariables.Add(name);
            }
            else
            {
                _decodedVariables.Remove(name);
            }
            // A value not known stands as the name it was given, so PowerShell's $P and $p are still one file.
            _values[name] = value is null ? "$" + variable : Expand(value);
        }

        private string Expand(string text) => Variable().Replace(text, m => _values.TryGetValue(Key(m.Groups[1].Value), out var value) ? value : "$" + m.Groups[1].Value);

        private string Path(Word word)
        {
            // "$(cygpath -w $S)" names the file its substitution names.
            if (word.Text.Length == 0 && word.Subs is [[.., { Words: [.., var last] }]])
            {
                return Path(last);
            }
            var path = Expand(word.Text).Replace('\\', '/').TrimEnd(',');
            return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        }

        // Whether the word's value is decoded: a variable or substitution that holds decoded text, or an expression that decodes.
        private bool IsDecoded(Word word) =>
            word.Code.Contains("::FromBase64String", StringComparison.OrdinalIgnoreCase)
            || Variable().Matches(word.Text).Any(m => _decodedVariables.Contains(Key(m.Groups[1].Value)))
            || word.Subs.Any(sub => sub.Any(Yields) && !Reduces(sub[^1]));

        private static bool Reduces(Part part) =>
            MergeGuard.Strip(part.Words.Where(w => w.Operator is null).Select(w => w.Text).ToList()) is [var program, ..]
            && Reducers.Contains(MergeGuard.Name(program).ToLowerInvariant());

        // Whether a command of a substitution gives out something decoded.
        private bool Yields(Part part)
        {
            var words = part.Words.Where(w => w.Operator is null).ToList();
            if (words.Count == 0)
            {
                return false;
            }
            var stripped = MergeGuard.Strip(words.Select(w => w.Text).ToList());
            var from = Math.Max(0, words.Count - stripped.Count);
            var program = from < words.Count ? MergeGuard.Name(words[from].Text).ToLowerInvariant() : "";
            return words.Any(IsDecoded)
                || Decoder(program, words.Skip(from + 1).ToList()) is not null
                || program is "cat" or "zcat" or "gunzip" or "get-content" or "gc" && words.Skip(from + 1).Any(w => _decodedFiles.ContainsKey(Path(w)));
        }

        // <( ... ) of something decoded.
        private bool IsProcessOfDecoded(Word word) => word.Code.StartsWith('<') && IsDecoded(word);

        // Null when the command decodes nothing; else the file it writes to by its own argument, empty when it writes to stdout.
        private string? Decoder(string program, List<Word> args)
        {
            var flags = args.Select(a => a.Text).ToList();
            string After(string flag) => flags.IndexOf(flag) is var at and >= 0 && at + 1 < args.Count ? Path(args[at + 1]) : "";
            switch (program)
            {
                case "base64" or "gbase64":
                    return flags.Any(f => f == "--decode" || f.Length > 1 && f[0] == '-' && f[1..].All(char.IsAsciiLetter) && (f.Contains('d') || f.Contains('D'))) ? After("-o") : null;
                case "openssl":
                    return flags.Contains("-d") && (flags.FirstOrDefault() == "base64" || flags.FirstOrDefault() == "enc" && (flags.Contains("-base64") || flags.Contains("-a")))
                        ? After("-out")
                        : null;
                case "xxd":
                    if (!flags.Any(f => f is "-revert" || f.Length > 1 && f[0] == '-' && f[1] == 'r'))
                    {
                        return null;
                    }
                    var files = args.Where(a => !a.Text.StartsWith('-')).ToList();
                    return files.Count > 1 ? Path(files[1]) : "";
                default:
                    return null;
            }
        }

        // Set-Content and Out-File: the file is -Path, -FilePath or the first positional word; what goes in is the pipe's, -Value or the second.
        private void WriteCommand(List<Word> args, bool input)
        {
            Word? path = null;
            var values = new List<Word>();
            for (var i = 0; i < args.Count; i++)
            {
                var flag = args[i].Text.ToLowerInvariant();
                if (flag is "-path" or "-filepath" or "-literalpath" && i + 1 < args.Count)
                {
                    path = args[++i];
                }
                else if (flag is "-value" or "-inputobject" && i + 1 < args.Count)
                {
                    values.Add(args[++i]);
                }
                else if (flag == "-encoding")
                {
                    i++;
                }
                else if (!flag.StartsWith('-'))
                {
                    if (path is null)
                    {
                        path = args[i];
                    }
                    else
                    {
                        values.Add(args[i]);
                    }
                }
            }
            if (path is not null && (input || values.Any(IsDecoded)))
            {
                _decodedFiles.TryAdd(Path(path), false);
            }
        }

        // [IO.File]::WriteAllBytes($path, <decoded>) and WriteAllText.
        private void WriteMethods(List<Word> words)
        {
            foreach (var word in words)
            {
                if ((word.Code.Contains("::WriteAllBytes", StringComparison.OrdinalIgnoreCase) || word.Code.Contains("::WriteAllText", StringComparison.OrdinalIgnoreCase))
                    && word.Subs is [[{ Words: [var first, ..] } call, ..]]
                    && (call.Words.Any(IsDecoded) || first.Text.Contains(',') && IsDecoded(first)))
                {
                    var comma = first.Text.IndexOf(',');
                    _decodedFiles.TryAdd(Path(new Word { Text = comma < 0 ? first.Text : first.Text[..comma] }), false);
                }
            }
        }

        // Names the line once for each decoded file: the first that runs it.
        private void RunFile(Word head, Word file)
        {
            var path = Path(file);
            if (_decodedFiles.TryGetValue(path, out var named) && !named)
            {
                _decodedFiles[path] = true;
                Add(head.Line, $"runs {path}, which this script decoded");
            }
        }

        private void Add(int line, string what)
        {
            if (line >= 1 && line <= lines.Length)
            {
                Found.TryAdd(line, new OpaqueFinding(line, lines[line - 1].Trim(), $"It {what}, so what runs cannot be read from the script."));
            }
        }
    }
}
