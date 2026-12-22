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
        var powershell = shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase);
        var found = new SortedDictionary<int, OpaqueFinding>();
        // Two things only the run knows, so read the script once each way: whether ${s:-other} is s or the other, and whether a name the
        // script has not used yet came from outside it or is set by the inner shell's text that holds it.
        foreach (var (others, outside) in ((bool, bool)[])[(false, false), (true, false), (false, true), (true, true)])
        {
            var reader = new Reader(text.Split('\n'), others, outside);
            reader.Script(MergeGuard.Trace(text, powershell, n => n), powershell, depth: 0);
            foreach (var (line, finding) in reader.Found)
            {
                found.TryAdd(line, finding);
            }
        }
        return [.. found.Values];
    }

    /// <summary>How deep a script in a script is read, as <see cref="MergeGuard"/> does.</summary>
    internal const int Depth = 3;

    /// <summary>
    /// The text an inner shell is given by <paramref name="words"/> (those of <c>bash -c</c> or <c>eval</c>), joined by a space, and the outer
    /// script's line of each of its 1-based lines. <paramref name="expansions"/> gives what the outer shell puts in place of a stretch of a
    /// word before the inner one sees it, in order; none leaves the words as they are.
    /// </summary>
    internal static (string Text, Func<int, int> Line) InnerText(IEnumerable<Word> words, Func<Word, IEnumerable<(int Index, int Length, string Value)>>? expansions = null)
    {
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
            var at = 0;
            foreach (var (index, length, value) in expansions?.Invoke(word) ?? [])
            {
                Append(word.Text[at..index], at, moves: true);
                Append(value, index, moves: false);
                at = index + length;
            }
            Append(word.Text[at..], at, moves: true);
        }
        return (text.ToString(), n => map[Math.Min(n, map.Count) - 1]);
    }

    /// <summary>A POSIX shell's options at the start of <paramref name="args"/>: whether <c>-c</c> or <c>-s</c> is among them, and the index of the first word after them.</summary>
    internal static (bool Command, bool Stdin, int At) ShellOptions(IReadOnlyList<Word> args)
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
        return (command, stdin, at);
    }

    private static readonly string[] Interpreters = ["python", "python3", "perl", "node"];

    // $s, ${s} and $env:S.
    [GeneratedRegex(@"\$\{?(?<name>[A-Za-z_][\w:]*)\}?")]
    private static partial Regex PowerShellVariable();

    // $s, $1, ${s} and ${s:-other}, whose other may hold a ${...} too; of any other ${s...} the name, and what follows it stays text.
    [GeneratedRegex(@"\$(?:\{(?<name>[A-Za-z_]\w*|\d+)(?:(?<op>:?[-=?+])(?<other>(?>(?:[^{}]|(?<open>\{)|(?<-open>\}))*))(?(open)(?!)))?\}|\{?(?<name>[A-Za-z_]\w*)|(?<name>\d))")]
    private static partial Regex ShellVariable();

    // Every name in a word, those in the other of a ${s:-other} too.
    [GeneratedRegex(@"\$\{?(?<name>[A-Za-z_]\w*)")]
    private static partial Regex ShellName();

    [GeneratedRegex(@"^([A-Za-z_]\w*)(\+?)=(.*)$", RegexOptions.Singleline)]
    private static partial Regex Assignment();

    // $s, $s=..., [byte[]]$b, $h['a'] +=...: the casts, the variable, a member or index, then the operator and value when they are in the same word.
    [GeneratedRegex(@"^(?:\[(?:[^\[\]]|\[[^\[\]]*\])*\])*\$\{?(?<name>[A-Za-z_][\w:]*)\}?(?<member>(?:\.\w+|\[[^\]]*\])*)(?:(?<op>[+\-*/%]?=)(?<rest>.*))?$", RegexOptions.Singleline)]
    private static partial Regex PowerShellTarget();

    [GeneratedRegex(@"^(?<op>[+\-*/%]?=)(?<rest>.*)$", RegexOptions.Singleline)]
    private static partial Regex PowerShellOperator();

    // What stands in a text for a variable a shell expanded into it whose value is not known: a file's name, or decoded text. It holds
    // the variable's name between characters no script uses, so it is one thing in every shell and none looks the name up again.
    private const char UnknownMark = '\uFDD0';
    private const char DecodedMark = '\uFDD1';
    private const char MarkEnd = '\uFDD2';

    private static string Unknown(string name) => $"{UnknownMark}{name}{MarkEnd}";

    [GeneratedRegex("[\uFDD0\uFDD1]([^\uFDD2]*)\uFDD2")]
    private static partial Regex Marked();

    [GeneratedRegex("^\uFDD1[^\uFDD2]*\uFDD2$")]
    private static partial Regex WholeDecoded();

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

    /// <summary>What a shell's variable holds.</summary>
    /// <param name="Name">As first written: PowerShell's <c>$P</c> and <c>$p</c> are one variable.</param>
    private sealed record Held(string Name, string Value, bool Decoded);

    /// <param name="others">Whether <c>${s:-other}</c> is read as the other where s may be empty; else as s.</param>
    /// <param name="outside">Whether a name the script has not used yet is expanded before an inner shell sees the text; else it stays there.</param>
    private sealed class Reader(string[] lines, bool others, bool outside)
    {
        public SortedDictionary<int, OpaqueFinding> Found { get; } = [];

        // By Key: PowerShell's variables are matched without regard to case, bash's by it.
        private Dictionary<string, Held> _variables = new(StringComparer.Ordinal);
        private bool _powershell;

        // The files something decoded was written to, and whether a line that runs one has been named.
        private readonly Dictionary<string, bool> _decodedFiles = new(new SamePath());

        // The commands that printed something decoded, for the $( ... ) each stands in.
        private readonly HashSet<Part> _printed = [];

        // The variable of the PowerShell assignment being read, which takes what the end of its pipe gives out.
        private string? _taker;

        private string Key(string name) => _powershell ? name.ToLowerInvariant() : name;

        private Regex Variable() => _powershell ? PowerShellVariable() : ShellVariable();

        // The variables this shell expands in the word. One whose $ is only a character is passed over, and what stands in its braces read.
        private IEnumerable<Match> Expansions(Word word)
        {
            var pattern = Variable();
            for (var variable = pattern.Match(word.Text); variable.Success;)
            {
                var literal = word.Literals.Contains(variable.Index);
                if (!literal)
                {
                    yield return variable;
                }
                variable = pattern.Match(word.Text, variable.Index + (literal ? 1 : variable.Length));
            }
        }

        // A word that is a variable and nothing else.
        private bool IsVariable(string text) => Variable().Match(text) is { Success: true, Index: 0 } whole && whole.Length == text.Length;

        // Reads the commands in order and says whether the script prints something decoded.
        public bool Script(List<Part> parts, bool powershell, int depth)
        {
            var (outer, taker) = (_powershell, _taker);
            (_powershell, _taker) = (powershell, null);
            var prints = false;
            // Whether what flows down the current pipe is decoded.
            var flow = false;
            // The { ...; } groups open here: what each takes in, and whether a command in it gave out something decoded.
            var groups = new Stack<(bool Input, bool Output)>();
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                foreach (var sub in part.Words.SelectMany(w => w.Subs))
                {
                    Script(sub, powershell, depth);
                }
                var input = TakesOutput(part) && flow || groups.TryPeek(out var around) && around.Input;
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
                // $x = & f is two parts: the second is what the = takes.
                if (!TakesOutput(part) && !(part.Called && i > 0 && parts[i - 1].Words is [.., var before] && before.Text.EndsWith('=')))
                {
                    _taker = null;
                }
                flow = Command(command, input, powershell, depth, out var printed);
                if (printed)
                {
                    _printed.Add(part);
                    // What the next command takes is not the script's output, and a group's is given out by its }.
                    var last = !(i + 1 < parts.Count && TakesOutput(parts[i + 1]));
                    if (last && _taker is { } variable)
                    {
                        Set(variable, decoded: true, null);
                    }
                    else
                    {
                        prints |= groups.Count == 0 && last;
                    }
                }
                if (flow && groups.TryPop(out var top))
                {
                    groups.Push((top.Input, true));
                }
            }
            (_powershell, _taker) = (outer, taker);
            return prints;
        }

        // Whether it takes the output of the command before it: through a pipe, or as the redirection that follows a ( ... ).
        private static bool TakesOutput(Part part) => part.Piped || part.Words is [{ Operator: not null }, ..];

        // Reads a script that a child process runs and says whether it prints something decoded. What it sets changes nothing here.
        private bool Child(List<Word> words, List<Part> parts, bool powershell, int depth)
        {
            var (own, outer) = (_variables, _powershell);
            _variables = new(Environment(powershell), StringComparer.Ordinal);
            var prints = Script(parts, powershell, depth);
            // Read in order, a function's body prints a variable before it is set: a decoded one the text names anywhere counts as printed.
            _powershell = powershell;
            prints |= words.Any(IsDecoded);
            (_variables, _powershell) = (own, outer);
            return prints;
        }

        // The variables a child process starts with. A shell of the same kind is given them all, exported or not. Between bash and
        // PowerShell only the environment passes: bash's $S is $env:S there, and $env:S is bash's $S.
        private Dictionary<string, Held> Environment(bool powershell)
        {
            if (powershell == _powershell)
            {
                return _variables;
            }
            const string prefix = "env:";
            var given = new Dictionary<string, Held>(StringComparer.Ordinal);
            foreach (var held in _variables.Values)
            {
                if (powershell)
                {
                    // bash's $s and $S are both $env:s; the one that holds something decoded, or names a file that does, stands.
                    var key = (prefix + held.Name).ToLowerInvariant();
                    if (!given.ContainsKey(key) || held.Decoded || _decodedFiles.ContainsKey(FileName(held.Value)))
                    {
                        given[key] = held with { Name = prefix + held.Name };
                    }
                }
                else if (held.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    given[held.Name[prefix.Length..]] = held with { Name = held.Name[prefix.Length..] };
                }
            }
            return given;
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
            foreach (var file in files.Where(f => f is not ("" or "/dev/null" or "nul") && !f.Equals(Unknown("null"), StringComparison.OrdinalIgnoreCase)))
            {
                _decodedFiles.TryAdd(file, false);
            }
        }

        // Reads one command and says whether what it hands down a pipe is decoded. <prints> says it of what it prints where nothing takes it,
        // which a program given something decoded may do; a variable, a file or a count that takes it is no print.
        private bool Command(Part part, bool input, bool powershell, int depth, out bool prints)
        {
            prints = false;
            part.Words.ForEach(SetEmpty);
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
            var filed = WriteMethods(words);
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
                    return prints = writes.Count == 0;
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
                output = false;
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
                filed = true;
            }
            else if (powershell && words.Any(IsDecoded))
            {
                output = true;
            }

            output |= Run(part, head, args, program, input, reads, fed, powershell, depth);

            if (output)
            {
                Mark(writes);
            }
            // What went into a file does not go down the pipe.
            filed |= writes.Count > 0 && program != "tee";
            prints = !filed && !Reducers.Contains(program.ToLowerInvariant()) && (output || words.Any(IsDecoded));
            return output && !filed;
        }

        // Finds what the command runs, and says whether a script it was given as text prints something decoded.
        private bool Run(Part part, Word head, List<Word> args, string program, bool input, List<Word> reads, List<Word> fed, bool powershell, int depth)
        {
            if (head.Code.Contains("scriptblock]::Create", StringComparison.OrdinalIgnoreCase) && (IsDecoded(head) || args.Any(IsDecoded))
                || args.Any(a => a.Code.Contains("scriptblock]::Create", StringComparison.OrdinalIgnoreCase) && IsDecoded(a)))
            {
                Add(head.Line, "makes a script block out of decoded text");
                return false;
            }
            // Text an outer shell put here is the command itself; a variable of PowerShell's own is one only after an &.
            if (WholeDecoded().IsMatch(head.Text)
                || (head.Text.Length == 0 && head.Subs.Count > 0 || IsVariable(head.Text)) && (!powershell || part.Called) && IsDecoded(head))
            {
                Add(head.Line, "runs decoded text as a command");
                return false;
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
                    return Inner(args, powershell, depth, child: false);
                }
            }
            else if (MergeGuard.Shells.Contains(program))
            {
                return Shell(part, head, args, program, input, reads, fed, depth);
            }
            else if (program is "pwsh" or "powershell")
            {
                return PowerShell(part, head, args, input, reads, depth);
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
                if (at >= 0 && args.Skip(at + 1).Any(IsDecoded))
                {
                    Add(head.Line, $"runs decoded text with cmd {args[at].Text}");
                }
                else if (at >= 0 && at + 1 < args.Count)
                {
                    // cmd /c f.bat runs the file by its bare name.
                    RunFile(head, args[at + 1]);
                    return Inner(args[(at + 1)..], powershell: false, depth);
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
                    return Command(run, input, powershell: false, depth + 1, out _);
                }
            }
            else if (head.Text.Contains(UnknownMark) || (powershell ? part.Called || head.Text.Contains('/') || head.Text.Contains('\\') || head.Text.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) : head.Text.Contains('/') || head.Text.Contains('$') || head.Subs.Count > 0))
            {
                RunFile(head, head);
            }
            return false;
        }

        // A shell that reads its script from stdin: from a heredoc in place of the pipe, or from a file.
        private bool Stdin(Part part, Word head, string program, bool input, List<Word> reads, bool powershell, int depth)
        {
            if (input && part.Heredocs.Count == 0)
            {
                Add(head.Line, $"pipes decoded text into {program}");
            }
            foreach (var file in reads)
            {
                RunFile(head, file);
            }
            var prints = false;
            foreach (var heredoc in part.Heredocs.Where(h => h.Body.Lines.Count > 0))
            {
                prints |= Inner([heredoc.Body], powershell, depth);
            }
            return prints;
        }

        private bool Shell(Part part, Word head, List<Word> args, string program, bool input, List<Word> reads, List<Word> fed, int depth)
        {
            var (command, stdin, at) = ShellOptions(args);
            var script = at < args.Count ? args[at] : null;
            if (command)
            {
                if (script is not null && IsDecoded(script))
                {
                    Add(head.Line, $"runs decoded text with {program} -c");
                    return false;
                }
                return script is not null && Inner([script], powershell: false, depth);
            }
            if (script is null || script.Text is "-" or "/dev/stdin" || stdin)
            {
                return Stdin(part, head, program, input, reads, powershell: false, depth);
            }
            if (IsProcessOfDecoded(script))
            {
                Add(head.Line, $"runs decoded text with {program}");
            }
            else
            {
                RunFile(head, script);
            }
            return false;
        }

        private bool PowerShell(Part part, Word head, List<Word> args, bool input, List<Word> reads, int depth)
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
                        return false;
                    }
                    if ("file".StartsWith(flag, StringComparison.Ordinal))
                    {
                        // What follows -File is the script's own.
                        if (i + 1 < args.Count)
                        {
                            RunFile(head, args[i + 1]);
                        }
                        return i + 1 < args.Count && args[i + 1].Text == "-" && Stdin(part, head, "pwsh", input, reads, powershell: true, depth);
                    }
                    if ("command".StartsWith(flag, StringComparison.Ordinal))
                    {
                        return PowerShellCommand(part, head, args[(i + 1)..], input, reads, depth);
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
                    return PowerShellCommand(part, head, args[i..], input, reads, depth);
                }
            }
            return Stdin(part, head, "pwsh", input, reads, powershell: true, depth);
        }

        private bool PowerShellCommand(Part part, Word head, List<Word> rest, bool input, List<Word> reads, int depth)
        {
            if (rest is [{ Text: "-" }])
            {
                return Stdin(part, head, "pwsh", input, reads, powershell: true, depth);
            }
            if (rest.Any(IsDecoded))
            {
                Add(head.Line, "runs decoded text as a pwsh command");
                return false;
            }
            return rest.Count > 0 && Inner(rest, powershell: true, depth);
        }

        // Start-Process pwsh -ArgumentList '-enc', $e: the command it starts, read as one.
        private void StartProcess(Word head, List<Word> args, int depth)
        {
            var words = args.SelectMany(a => a.Text == "@" && a.Subs is [var list] ? list.SelectMany(p => p.Words) : [a])
                .Where(a => a.Text.ToLowerInvariant() is not ("-argumentlist" or "-args" or "-filepath"))
                .Select(a =>
                {
                    var word = Cut(a, a.Text.Length - a.Text.TrimStart(',').Length, a.Text.Trim(',').Length);
                    word.Code = a.Code;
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

        // The text of bash -c, eval, pwsh -Command or iex, read as a script of its own on the lines it stands on. <child> is false for
        // eval and iex, which run it in this shell. Says whether it prints something decoded.
        private bool Inner(List<Word> words, bool powershell, int depth, bool child = true)
        {
            if (depth >= Depth)
            {
                return false;
            }
            // The shell being read expands its variables, by its own names, before the inner one sees the text. One it leaves alone
            // ('$x') stays for the inner shell, and so does a name this script has not used yet unless it is read as set outside.
            IEnumerable<(int, int, string)> Expanded(Word word)
            {
                foreach (var variable in Expansions(word))
                {
                    if ((Value(word, variable, marks: true) ?? (outside ? Known(variable).Value : null)) is { } value)
                    {
                        yield return (variable.Index, variable.Length, value);
                    }
                }
            }
            var (text, line) = InnerText(words, Expanded);
            var script = MergeGuard.Trace(text, powershell, line);
            return child ? Child(words, script, powershell, depth + 1) : Script(script, powershell, depth + 1);
        }

        // A stretch of a word, with which of its $ are only characters.
        private static Word Cut(Word word, int from, int length)
        {
            from = Math.Clamp(from, 0, word.Text.Length);
            length = Math.Min(length, word.Text.Length - from);
            var cut = new Word { Text = word.Text.Substring(from, length) };
            cut.Literals.UnionWith(word.Literals.Where(l => l >= from && l < from + length).Select(l => l - from));
            return cut;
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
                var start = words.Take(variable).Sum(w => w.Text.Length);
                var after = variable + 1;
                if (!target.Groups["op"].Success)
                {
                    if (words.Count <= after || PowerShellOperator().Match(words[after].Text) is not { Success: true } apart)
                    {
                        return false;
                    }
                    (assignment, holder, start, after) = (apart, words[after], 0, after + 1);
                }
                var rest = Cut(holder, assignment.Groups["rest"].Index - start, assignment.Groups["rest"].Length);
                rest.Code = holder.Code[(holder.Code.IndexOf('=') + 1)..];
                rest.Lines.AddRange(holder.Lines);
                rest.Subs.AddRange(holder.Subs);
                List<Word> values = [.. rest.Text.Length > 0 || rest.Subs.Count > 0 ? [rest] : Array.Empty<Word>(), .. words.Skip(after)];
                decoded = values.Any(IsDecoded);
                // +=, a member and an index add to what the variable holds; they do not replace it.
                var append = assignment.Groups["op"].Value != "=" || target.Groups["member"].Length > 0;
                Set(target.Groups["name"].Value, decoded, values is [{ Subs.Count: 0 } only] ? Expand(only) : null, append);
                _taker = target.Groups["name"].Value;
                // $x = iex $y, $x = bash $f, $x = & $f, $x = base64 -d $f and $x = [scriptblock]::Create($s) still run: leave what follows the = to be read.
                if (values.Count > 0 && (part.Called
                    || MergeGuard.Name(values[0].Text).ToLowerInvariant() is var program && (program is "iex" or "invoke-expression" or "pwsh" or "powershell" or "cmd" or "wsl"
                        || MergeGuard.Shells.Contains(program) || Interpreters.Contains(program) || Decoder(program, values[1..]) is not null)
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
                var value = word.Subs.Count == 0 ? Expand(Cut(word, match.Groups[3].Index, match.Groups[3].Length))
                    : match.Groups[3].Length == 0 && word.Subs is [[{ Words: [var tool, .., var last] }]] && MergeGuard.Name(tool.Text) == "cygpath" ? Path(last)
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
            var before = _variables.GetValueOrDefault(Key(variable));
            var name = before?.Name ?? variable;
            // $null keeps nothing.
            decoded &= !(_powershell && Key(variable) == "null");
            _variables[Key(variable)] = new(name, append || value is null ? Unknown(name) : value, decoded || append && before is { Decoded: true });
        }

        // ${s:=other} gives s the other where s is empty.
        private void SetEmpty(Word word)
        {
            foreach (var variable in Expansions(word).Where(v => v.Groups["op"].Value.EndsWith('=')))
            {
                var held = Known(variable);
                if (MayBeEmpty(held))
                {
                    _variables[Key(held.Name)] = held with { Value = Value(word, variable, marks: false) ?? held.Value, Decoded = held.Decoded || IsDecoded(word) };
                }
            }
        }

        private static bool MayBeEmpty(Held held) => Marked().Replace(held.Value, "").Length == 0;

        // What is known of the variable; one the script has not used yet is from here on.
        private Held Known(Match variable)
        {
            var name = variable.Groups["name"].Value;
            if (!_variables.TryGetValue(Key(name), out var held))
            {
                _variables[Key(name)] = held = new(name, Unknown(name), Decoded: false);
            }
            return held;
        }

        // The word as this shell expands it. A $ that is only a character stays one, for the shell that reads the text next.
        private string Expand(Word word, bool marks = false)
        {
            var text = new StringBuilder();
            var at = 0;
            foreach (var variable in Expansions(word))
            {
                Known(variable);
                text.Append(word.Text, at, variable.Index - at).Append(Value(word, variable, marks));
                at = variable.Index + variable.Length;
            }
            return text.Append(word.Text, at, word.Text.Length - at).ToString();
        }

        // What a variable of the word expands to: what it holds, or the other of ${s:-other} and ${s:+other}. Null for one the script has not
        // used and that no other stands in for. With <marks>, decoded text is a mark, for the shell that reads the text next; of an other only
        // the part that is decoded, so in "${s:-date; $x}" that shell still sees the ; before it.
        private string? Value(Word word, Match variable, bool marks)
        {
            var name = variable.Groups["name"].Value;
            var held = _variables.GetValueOrDefault(Key(name));
            var other = Cut(word, variable.Groups["other"].Index, variable.Groups["other"].Length);
            var instead = variable.Groups["op"].Value switch
            {
                [.., '+'] => held is not null,
                [.., '-' or '='] => others && other.Text.Length > 0 && (held is null || MayBeEmpty(held)),
                _ => false,
            };
            return instead ? Expand(other, marks)
                : marks && held is { Decoded: true } ? $"{DecodedMark}{held.Name}{MarkEnd}"
                : held?.Value;
        }

        private string Path(Word word)
        {
            // "$(cygpath -w $S)" names the file its substitution names.
            if (word.Text.Length == 0 && word.Subs is [[.., { Words: [.., var last] }]])
            {
                return Path(last);
            }
            return FileName(Expand(word));
        }

        // One spelling of a file's name, the one _decodedFiles keeps.
        private static string FileName(string value)
        {
            var path = value.Replace('\\', '/').TrimEnd(',');
            return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        }

        // Whether the word's value is decoded: a variable or substitution that holds decoded text, or an expression that decodes.
        private bool IsDecoded(Word word) =>
            word.Code.Contains("::FromBase64String", StringComparison.OrdinalIgnoreCase)
            || Marked().Matches(word.Text).Any(m => m.Value[0] == DecodedMark)
            || (_powershell ? PowerShellVariable() : ShellName()).Matches(word.Text).Any(m => _variables.TryGetValue(Key(m.Groups["name"].Value), out var held) && held.Decoded)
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
            return _printed.Contains(part)
                || words.Any(IsDecoded)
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

        // [IO.File]::WriteAllBytes($path, <decoded>) and WriteAllText; true when there is one.
        private bool WriteMethods(List<Word> words)
        {
            var wrote = false;
            foreach (var word in words)
            {
                if ((word.Code.Contains("::WriteAllBytes", StringComparison.OrdinalIgnoreCase) || word.Code.Contains("::WriteAllText", StringComparison.OrdinalIgnoreCase))
                    && word.Subs is [[{ Words: [var first, ..] } call, ..]]
                    && (call.Words.Any(IsDecoded) || first.Text.Contains(',') && IsDecoded(first)))
                {
                    var comma = first.Text.IndexOf(',');
                    _decodedFiles.TryAdd(Path(comma < 0 ? first : Cut(first, 0, comma)), false);
                    wrote = true;
                }
            }
            return wrote;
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
                Found.TryAdd(line, new OpaqueFinding(line, lines[line - 1].Trim(), $"It {Marked().Replace(what, "$$$1")}, so what runs cannot be read from the script."));
            }
        }
    }
}
