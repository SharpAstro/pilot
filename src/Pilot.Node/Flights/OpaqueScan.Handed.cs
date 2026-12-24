using System.Text.RegularExpressions;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

public static partial class OpaqueScan
{
    /// <summary>
    /// The files that texts hand to a shell as its script (#2127): as the file it is given, on its stdin, through <c>xargs</c> or
    /// <c>find -exec</c>, sourced, or started by path, behind any program that starts another. A name that only stands on such a line (<c>bash x.sh
    /// &amp;&amp; cat README.md</c>, <c>grep bash README.md</c>) is handed to nothing. It is for the runs <see cref="Reader"/> does not see.
    /// </summary>
    internal sealed partial class HandedFiles
    {
        private static readonly HashSet<string> ShellNames = new([.. MergeGuard.Shells, "ksh", "pwsh", "powershell"], StringComparer.OrdinalIgnoreCase);

        // Programs whose words are never a command: a shell's name among them is only a word.
        private static readonly HashSet<string> Plain = new(
            Readers.Concat(Silent).Concat("cp mv copy move copy-item move-item git gh egrep fgrep rg which man diff apt apt-get dnf yum apk pacman brew choco winget pip".Split(' ')).Except(["function"]),
            StringComparer.OrdinalIgnoreCase);

        // Programs that start what stands after them and their switches, beside those MergeGuard takes off.
        private static readonly string[] Launchers = ["setsid", "coproc", "stdbuf", "ionice", "busybox", "flock", "watch", "parallel", "strace"];

        // What gives a bash variable a value without an =.
        private static readonly string[] Setters = ["for", "select", "read", "mapfile", "readarray", "printf"];

        // What is handed to a shell, and what a script or a function is given, which it may hand on.
        private readonly HashSet<string> _handed = new(StringComparer.Ordinal);
        private readonly HashSet<string> _given = new(StringComparer.Ordinal);

        // Whether a shell is given a file by a name its script has from outside: $1, $@ or a variable it does not set.
        private bool _fromOutside;

        /// <summary>Whether one of the texts read so far hands a shell a file of the name.</summary>
        public bool Holds(string name) => _handed.Any(w => Names(w, name)) || _fromOutside && _given.Any(w => Names(w, name));

        /// <summary>Reads a script of the shell.</summary>
        public void Read(string script, string shell) =>
            Add(new Text(), script.Replace("\r\n", "\n", StringComparison.Ordinal), shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase));

        /// <summary>Reads a file that is no shell script: a program of another language, a build file or a document may hold a command.</summary>
        public void ReadOther(string text)
        {
            _handed.UnionWith(Handing().Matches(text).Select(m => Reader.FileName(m.Groups["name"].Value)));
            foreach (Match quoted in Quoted().Matches(text))
            {
                if (NamesAShell().IsMatch(quoted.Value))
                {
                    Add(new Text(), quoted.Value[1..^1], powershell: false);
                }
            }
        }

        private void Add(Text text, string script, bool powershell)
        {
            text.Read(MergeGuard.Trace(script, powershell, n => n), powershell, depth: 0);
            foreach (var (words, all) in ((List<string>, HashSet<string>)[])[(text.Handed, _handed), (text.Given, _given)])
            {
                all.UnionWith(text.Resolved(words, powershell, out var outside).Select(Reader.FileName));
                _fromOutside |= outside && ReferenceEquals(all, _handed);
            }
        }

        // A shell, its switches and the file it is given, which quotes and commas may stand between: ["bash", "x.sh"] is a command too.
        [GeneratedRegex(@"(?:(?<![\w.-])(?:bash|sh|zsh|dash|ksh|pwsh|powershell)(?:\.exe)?|(?<=[""'`;&|(]\s*)(?:source|\.)(?=\s))(?:[ \t""',]+-[\w-]+)*[ \t""',]+(?<name>[^\s""'`,;|&()\[\]<>]+)", RegexOptions.IgnoreCase)]
        private static partial Regex Handing();

        [GeneratedRegex(@"""[^""\n]*""|'[^'\n]*'|`[^`\n]*`")]
        private static partial Regex Quoted();

        [GeneratedRegex(@"^\$?[\w:{}]+\+?=")]
        private static partial Regex Assigned();

        // A text that holds a shell's name, or a word that sources or evaluates.
        [GeneratedRegex(@"(?<![\w.-])(?:bash|sh|zsh|dash|ksh|pwsh|powershell|source|eval|iex|invoke-expression)(?![\w-])|(?:^|[\s;&|(])\.\s", RegexOptions.IgnoreCase)]
        private static partial Regex NamesAShell();

        /// <summary>One text, read command by command.</summary>
        private sealed class Text
        {
            public List<string> Handed { get; } = [];
            public List<string> Given { get; } = [];

            // A command by its program: the words of the text it stands in, where in them the pipe into it starts, and its own words.
            private sealed record Seen(string Program, List<string> All, int Flow, int From, int To)
            {
                public IEnumerable<string> Words => All.Skip(From).Take(To - From);

                public IEnumerable<string> WithFlow => All.Skip(Flow).Take(To - Flow);
            }

            private readonly List<Seen> _commands = [];

            // How deep each text read as a script already stood: a word may flow into many shells.
            private readonly Dictionary<(string Text, bool PowerShell), int> _read = [];

            // A stretch of a text's words that was handed on whole. A pipe of many commands hands each word once.
            private sealed class Passed
            {
                private int _from;
                private int _to;

                public List<string> New(List<string> all, int from, int to)
                {
                    if (from >= to)
                    {
                        return [];
                    }
                    var apart = from > _to || to < _from;
                    var made = apart ? all[from..to] : [.. all[from..Math.Max(from, _from)], .. all[Math.Max(from, Math.Min(_to, to))..to]];
                    (_from, _to) = apart ? (from, to) : (Math.Min(from, _from), Math.Max(to, _to));
                    return made;
                }
            }

            public void Read(List<Part> parts, bool powershell, int depth)
            {
                // Every word so far, and where in it the pipe that flows into the next command starts.
                var all = new List<string>();
                var (toShell, given) = (new Passed(), new Passed());
                var start = 0;
                // Where each ( ... ), PowerShell { ... } and bash compound command began: all of it flows into a pipe after it.
                var scopes = new Dictionary<int, int>();
                var blocks = new Stack<int>();
                IReadOnlyList<int> around = [];
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    if (!Reader.TakesOutput(part))
                    {
                        start = all.Count;
                    }
                    else if (around.Count > part.Scopes.Count)
                    {
                        start = Math.Min(start, scopes.GetValueOrDefault(around[part.Scopes.Count]));
                    }
                    around = part.Scopes;
                    foreach (var scope in around)
                    {
                        scopes.TryAdd(scope, start);
                    }
                    if (!powershell)
                    {
                        Opens(part, start, blocks);
                    }
                    var writes = Command(part, all, start, toShell, given, powershell, depth, out var texts);
                    if (!powershell && part.Words is [{ Code: "}" or "done" or "fi" or "esac" }, ..])
                    {
                        start = blocks.TryPop(out var began) ? began : 0;
                    }
                    // What a program only prints is no command, unless a file or a pipe takes it.
                    if (writes || i + 1 < parts.Count && Reader.TakesOutput(parts[i + 1]))
                    {
                        Inner(texts, powershell, depth);
                    }
                }
            }

            private static void Opens(Part part, int start, Stack<int> blocks)
            {
                foreach (var word in part.Words)
                {
                    if (word.Code is "{" or "if" or "while" or "until" or "for" or "select" or "case")
                    {
                        blocks.Push(start);
                    }
                    if (word.Code is not ("{" or "if" or "while" or "until" or "then" or "else" or "elif" or "do" or "!" or "time"))
                    {
                        return;
                    }
                }
            }

            // Reads one command, and says whether what it prints goes into a file; <printed> is then what may be a script.
            private bool Command(Part part, List<string> all, int start, Passed toShell, Passed given, bool powershell, int depth, out List<string> printed)
            {
                var began = all.Count;
                all.AddRange(part.Words.SelectMany(Deep));
                var (words, reads, writes) = (new List<Word>(), new List<Word>(), false);
                for (var i = 0; i < part.Words.Count; i++)
                {
                    if (part.Words[i].Operator is not { } op)
                    {
                        words.Add(part.Words[i]);
                    }
                    else if (i + 1 < part.Words.Count && part.Words[i + 1].Operator is null)
                    {
                        i++;
                        writes |= op is ">" or ">>" && !part.Words[i].Text.StartsWith("/dev/", StringComparison.Ordinal);
                        if (op is "<" or "<<<")
                        {
                            reads.Add(part.Words[i]);
                        }
                    }
                }
                foreach (var sub in part.Words.SelectMany(w => w.Subs))
                {
                    Read(sub, powershell, depth);
                }

                var from = Math.Max(0, words.Count - MergeGuard.Strip([.. words.Select(w => w.Text)], powershell).Count);
                // $x=bash y is one word to pwsh, and $x='bash y' a text that may run later.
                string Program(Word word) => MergeGuard.Name(powershell ? Assigned().Replace(word.Text, "") : word.Text).ToLowerInvariant();
                while (from < words.Count && Launchers.Contains(Program(words[from])))
                {
                    from += 1 + words.Skip(from + 1).TakeWhile(w => w.Text.StartsWith('-')).Count();
                }
                var program = from < words.Count ? Program(words[from]) : "";
                if (part.Element && _commands is [.., var array])
                {
                    // The words of x=( ... ) are what x holds, and may be a command it holds.
                    _commands[^1] = array with { To = all.Count };
                }
                else
                {
                    _commands.Add(new Seen(program, all, start, began, all.Count));
                }
                printed = [.. words.Select(w => Assigned().Replace(w.Text, "")), .. part.Heredocs.Select(h => h.Body.Text)];
                if (Plain.Contains(program))
                {
                    return writes;
                }
                var evaluates = program is "eval" or "iex" or "invoke-expression";
                var sources = program is "source" or ".";
                var at = evaluates || sources ? from : words.FindIndex(from, w => ShellNames.Contains(Program(w)));
                if (at < 0)
                {
                    Inner(printed, powershell, depth);
                    if (from < words.Count && !powershell && words[from].Text.Contains('/'))
                    {
                        // bash runs a file with no shebang itself.
                        Handed.AddRange(Deep(words[from]));
                    }
                    // A script, a function or a program that starts one may hand on what it is given.
                    Given.AddRange(words.SelectMany(Deep));
                    return false;
                }
                var args = words[(at + 1)..];
                var shell = Program(words[at]);
                // What comes in is a script, or, behind xargs, the names of some.
                List<string> TakeIn()
                {
                    List<string> stdin = [.. toShell.New(all, start, began), .. reads.SelectMany(Deep)];
                    Handed.AddRange(stdin);
                    return stdin;
                }
                var pwsh = shell is "pwsh" or "powershell" || !ShellNames.Contains(shell) && powershell;
                if (program is "start-process" or "saps" or "start")
                {
                    // Its arguments are a list, whose words say which program is given which.
                    Handed.AddRange(args.SelectMany(Deep).SelectMany(w => w.Split(',')));
                }
                if (evaluates)
                {
                    Evaluated(args, pwsh, depth);
                    Inner(TakeIn(), pwsh, depth);
                    return false;
                }
                if ((sources ? args.Count > 0 ? 0 : -1 : pwsh ? PowerShellFile(args, depth) : ShellFile(args, depth)) is not { } file)
                {
                    // A shell started by the command it is given reads what comes in here.
                    if (args.Any(a => NamesAShell().IsMatch(a.Text)))
                    {
                        Inner(TakeIn(), pwsh, depth);
                    }
                    return false;
                }
                if (file < 0 || args[file].Text is "-" or "/dev/stdin")
                {
                    Inner([.. TakeIn(), .. part.Heredocs.Select(h => h.Body.Text)], pwsh, depth, always: true);
                    return false;
                }
                var script = args[file];
                Handed.AddRange(Deep(script));
                Given.AddRange(words[..from].Concat(args[(file + 1)..]).SelectMany(Deep).Concat(given.New(all, start, began)));
                // find -exec bash {} and xargs -I F bash F: any word before it may be what is put there.
                if (script.Text.Contains("{}", StringComparison.Ordinal) || words[..at].Any(w => w.Text.Length > 0 && (w.Text == script.Text || w.Text == "-I" + script.Text)))
                {
                    Handed.AddRange(words[..at].SelectMany(Deep));
                    TakeIn();
                }
                Inner(part.Words.Except([script]).Select(w => w.Text), powershell, depth);
                return false;
            }

            // The words are a command themselves, what their substitutions print included.
            private void Evaluated(List<Word> words, bool powershell, int depth)
            {
                Handed.AddRange(words.SelectMany(w => w.Subs).SelectMany(s => s).SelectMany(p => p.Words).SelectMany(Deep));
                // A variable alone, which may hold a file's text.
                Handed.AddRange(words.Select(w => w.Text).Where(t => t.StartsWith('$') && !t.Any(char.IsWhiteSpace)));
                Inner([string.Join(' ', words.Select(w => w.Text))], powershell, depth, always: true);
            }

            // Which word of a POSIX shell's is its script; -1 where it reads its stdin, null where it is given a command, which is read here.
            private int? ShellFile(List<Word> args, int depth)
            {
                // Start-Process bash -ArgumentList x.sh.
                var skip = args.TakeWhile(a => a.Text.ToLowerInvariant() is "-argumentlist" or "-args").Count();
                var (command, reads, at) = ShellOptions(args[skip..]);
                at += skip;
                if (command)
                {
                    Evaluated(args[Math.Min(at, args.Count)..Math.Min(at + 1, args.Count)], powershell: false, depth);
                    Given.AddRange(args.Skip(at + 1).SelectMany(Deep));
                    return null;
                }
                return reads || at >= args.Count ? -1 : at;
            }

            private int? PowerShellFile(List<Word> args, int depth)
            {
                for (var i = 0; i < args.Count; i++)
                {
                    var flag = args[i].Text.TrimStart('-').ToLowerInvariant();
                    if (!args[i].Text.StartsWith('-') || flag.Length == 0)
                    {
                        // A script to pwsh, a command to Windows PowerShell.
                        Evaluated(args[i..], powershell: true, depth);
                        return i;
                    }
                    if ("file".StartsWith(flag, StringComparison.Ordinal))
                    {
                        return i + 1 < args.Count ? i + 1 : -1;
                    }
                    if ("command".StartsWith(flag, StringComparison.Ordinal))
                    {
                        if (args[(i + 1)..] is not [{ Text: "-" }])
                        {
                            Evaluated(args[(i + 1)..], powershell: true, depth);
                            return null;
                        }
                        return -1;
                    }
                    i += Reader.TakesValue(flag) ? 1 : 0;
                }
                return -1;
            }

            // Texts that may be scripts of their own: trap 'bash x' EXIT, a heredoc. Without <always>, only one that names a shell among other words is read.
            private void Inner(IEnumerable<string> texts, bool powershell, int depth, bool always = false)
            {
                foreach (var text in texts.Where(t => depth < Depth && t.Length > 0 && (always || t.AsSpan().IndexOfAny(' ', '\t', '\n') > 0 && NamesAShell().IsMatch(t))))
                {
                    // One that stood deeper was read less far.
                    if (_read.TryGetValue((text, powershell), out var before) && before <= depth)
                    {
                        continue;
                    }
                    _read[(text, powershell)] = depth;
                    Read(MergeGuard.Trace(text, powershell, n => n), powershell, depth + 1);
                }
            }

            // The word, and those of every substitution in it.
            private static IEnumerable<string> Deep(Word word) =>
                word.Subs.SelectMany(s => s).SelectMany(p => p.Words.SelectMany(Deep)).Prepend(word.Text).Where(t => t.Length > 0);

            /// <summary>The words, and for each whose file a variable names, those of the commands that set it. <paramref name="outside"/>: none does for one.</summary>
            public HashSet<string> Resolved(List<string> words, bool powershell, out bool outside)
            {
                outside = false;
                var made = new HashSet<string>(words, StringComparer.Ordinal);
                var left = new Queue<string>(made);
                var known = new HashSet<string>(powershell ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var sets = Settings(powershell);
                while (left.TryDequeue(out var word))
                {
                    if (BaseName(word.Replace('\\', '/')).AsSpan().IndexOfAny('$', '}') < 0)
                    {
                        continue;
                    }
                    outside |= word.Contains("$@", StringComparison.Ordinal) || word.Contains("$*", StringComparison.Ordinal);
                    foreach (Match variable in (powershell ? PowerShellVariable() : ShellVariable()).Matches(word))
                    {
                        var name = variable.Groups["name"].Value;
                        if (!known.Add(name))
                        {
                            continue;
                        }
                        var setters = sets.GetValueOrDefault(name, []);
                        // $0 is the script itself.
                        outside |= setters.Count == 0 && name != "0";
                        foreach (var other in setters.SelectMany(c => c.WithFlow).Append(variable.Groups["other"].Value).Where(o => o.Length > 0 && made.Add(o)))
                        {
                            left.Enqueue(other);
                        }
                    }
                }
                return made;
            }

            // The commands that give each variable a value.
            private Dictionary<string, List<Seen>> Settings(bool powershell)
            {
                var made = new Dictionary<string, List<Seen>>(powershell ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var command in _commands)
                {
                    var names = powershell
                        ? command.Program is "%" or "foreach-object" or "where-object" or "?" ? ["_"] : PowerShellVariable().Matches(command.Words.FirstOrDefault() ?? "").Select(m => m.Groups["name"].Value)
                        : command.Words.SelectMany(w => Assignment().Match(w) is { Success: true } assigned ? [assigned.Groups[1].Value] : Setters.Contains(command.Program) ? [w] : Array.Empty<string>());
                    foreach (var name in names.Distinct(made.Comparer))
                    {
                        if (!made.TryGetValue(name, out var list))
                        {
                            made[name] = list = [];
                        }
                        list.Add(command);
                    }
                }
                return made;
            }
        }
    }
}
