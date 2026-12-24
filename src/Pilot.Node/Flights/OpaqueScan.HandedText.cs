using System.Text.RegularExpressions;
using Part = Pilot.Node.MergeGuard.ShellPart;
using Word = Pilot.Node.MergeGuard.ShellWord;

namespace Pilot.Node;

public static partial class OpaqueScan
{
    internal sealed partial class HandedFiles
    {
        private static readonly HashSet<string> ShellNames = new([.. MergeGuard.Shells, "ash", "ksh", "fish", "csh", "tcsh", "pwsh", "powershell"], StringComparer.OrdinalIgnoreCase);

        // Programs that only read, print or move the files they are given, and the words of control flow: a shell's name among their words is
        // only a word. Those that give a variable a value are none of them.
        private static readonly HashSet<string> Reading = new(
            Readers.Concat(Silent).Concat("cp mv copy move copy-item move-item egrep fgrep rg which diff".Split(' '))
                .Except("export local declare readonly typeset set for select function".Split(' ')),
            StringComparer.OrdinalIgnoreCase);

        // Those of git's and gh's commands that run nothing the script names.
        private static readonly string[] GitReading =
            "add am apply archive blame branch cat-file checkout cherry-pick clone commit describe diff fetch grep init log ls-files ls-tree merge mv pull push remote reset restore rev-parse revert rm show stash status switch tag worktree".Split(' ');

        private static readonly string[] GhReading = "api auth issue label pr release repo run search workflow".Split(' ');

        // Installers, for which a bare name is a package's.
        private static readonly string[] Installers = "apt apt-get dnf yum apk pacman brew choco winget pip pip3".Split(' ');

        // Programs that start what stands after them and their switches, beside those MergeGuard takes off.
        private static readonly string[] Launchers = "setsid coproc stdbuf ionice busybox flock watch strace".Split(' ');

        // Programs that run what they are given in a shell with none named.
        private static readonly string[] Hosts = "ssh su runuser at batch crontab wsl trap alias parallel sem".Split(' ');

        // Programs whose last word is the file or folder they write, and those that may name it anywhere.
        private static readonly string[] Movers = "cp mv ln install tee dd copy move copy-item move-item rename-item".Split(' ');
        private static readonly string[] Writers = "set-content add-content out-file sc ac".Split(' ');

        // Archives, whose last word is what goes into them.
        private static readonly string[] Packers = "tar bsdtar zip 7z gzip".Split(' ');

        // Programs that read their stdin when they are given no file, and those for which the first word is no file.
        private static readonly string[] Filters = "cat tac nl head tail rev sort uniq cut fold less more base64 gunzip zcat gzip xxd".Split(' ');
        private static readonly string[] PatternFilters = "sed grep egrep fgrep awk rg".Split(' ');

        // Once this many words were followed to say what programs variables name, any other may be a shell.
        private const int MaxFollowed = 5000;

        // What gives a bash variable a value without an =.
        private static readonly string[] Setters = "for select read mapfile readarray printf".Split(' ');

        // The end of a compound command, whose < is the stdin of what stands in it.
        private static readonly string[] Ends = ["}", "done", "fi", "esac"];

        /// <summary>One text, read command by command.</summary>
        private sealed partial class Text(HashSet<string> redefined, bool loose)
        {
            /// <summary>A command by its program: the words of the text it stands in, where in them the pipe into it starts, and its own words.</summary>
            /// <param name="End">Where the texts it reads as its stdin end, which stand after its words.</param>
            /// <param name="Outside">Whether the variables it sets have their value from outside the script: <c>read f</c> on the script's own stdin.</param>
            public sealed record Seen(string Program, List<string> All, int Flow, int From, int To, int End, bool Outside)
            {
                public IEnumerable<string> Words => All.Skip(From).Take(To - From);

                public IEnumerable<string> WithFlow => All.Skip(Flow).Take(End - Flow);
            }

            // The words of a stretch of commands so far, and where in them the pipe that flows into the next command starts.
            private sealed class Level(bool powershell, int depth)
            {
                private readonly Dictionary<List<string>, Passed> _passed = new(ReferenceEqualityComparer.Instance);

                public List<string> All { get; } = [];
                public int Start { get; set; }
                public bool PowerShell => powershell;
                public int Depth => depth;

                /// <summary>Whether the command read now is the first in a group or a compound command, which has its stdin: <c>cat x | (cd y; bash)</c>.</summary>
                public bool Opens { get; set; }

                /// <summary>The files an <c>exec</c> opened to write, any command after which may print into them, and the first that did.</summary>
                public List<string> Opened { get; } = [];
                public Seen? OpenedBy { get; set; }

                /// <summary>Which command <c>x=( ... )</c> gives its words to.</summary>
                public int Last { get; set; } = -1;

                /// <summary>
                /// Gives <paramref name="into"/> what flows into the command that began at <paramref name="began"/>, and returns what it had not yet.
                /// <paramref name="scripts"/>: the texts that are read as scripts instead.
                /// </summary>
                public List<string> Flow(List<string> into, int began, Func<string, bool>? scripts = null)
                {
                    if (!_passed.TryGetValue(into, out var passed))
                    {
                        _passed[into] = passed = new Passed();
                    }
                    var made = passed.New(All, Start, began);
                    into.AddRange(scripts is null ? made : made.Where(w => !scripts(w)));
                    return made;
                }
            }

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

            public List<string> Handed { get; } = [];
            public List<string> Doubted { get; } = [];
            public List<string> Given { get; } = [];
            public List<Copy> Copies { get; } = [];

            /// <summary>Whether a shell reads its script from the stdin this text has, and whether a command may be all this text is given.</summary>
            public bool Outside { get; private set; }
            public bool OutsideDoubted { get; private set; }

            // Where what a shell is given goes: prose only looks like a command.
            private List<string> Certain => loose ? Doubted : Handed;

            private readonly List<Seen> _commands = [];

            // The commands whose program a variable names, which another command may set later.
            private readonly List<(Seen Command, string Program)> _unknown = [];

            // PowerShell's parameters, and whether a text was given to -c, whose $0 is the first word after it.
            private readonly HashSet<string> _parameters = new(StringComparer.OrdinalIgnoreCase);
            private bool _operands;

            // The texts a program only prints: echo 'bash x', a heredoc given to cat.
            private readonly HashSet<string> _printed = new(StringComparer.Ordinal);

            // How deep each text read as a script already stood: a word may flow into many shells.
            private readonly Dictionary<(string Text, bool PowerShell), int> _read = [];

            private (int Commands, bool PowerShell, Dictionary<string, List<Seen>> Sets)? _settings;

            /// <summary>Whether the word is a text a program only prints, which is a script where a shell takes it.</summary>
            public bool Printed(string word) => _printed.Contains(word);

            public void Read(List<Part> parts, bool powershell, int depth)
            {
                var level = new Level(powershell, depth);
                // Where each ( ... ), PowerShell { ... } and bash compound command began: all of it flows into a pipe after it.
                var scopes = new Dictionary<int, int>();
                var blocks = new Stack<int>();
                IReadOnlyList<int> around = [];
                for (var i = 0; i < parts.Count; i++)
                {
                    var part = parts[i];
                    if (!Reader.TakesOutput(part))
                    {
                        level.Start = level.All.Count;
                    }
                    else if (around.Count > part.Scopes.Count)
                    {
                        level.Start = Math.Min(level.Start, scopes.GetValueOrDefault(around[part.Scopes.Count]));
                    }
                    level.Opens = part.Scopes.Count > around.Count;
                    around = part.Scopes;
                    foreach (var scope in around)
                    {
                        scopes.TryAdd(scope, level.Start);
                    }
                    if (!powershell)
                    {
                        level.Opens |= Opens(part, level.Start, blocks);
                    }
                    if (!powershell && part.Words is [{ Code: "}" or "done" or "fi" or "esac" }, ..])
                    {
                        // What all of it prints goes where the end's redirection says, or into the pipe after it.
                        level.Start = blocks.TryPop(out var began) ? began : 0;
                    }
                    var writes = Command(part, level, out var printed);
                    // What a program only prints is no command, unless a file or a pipe takes it.
                    if (writes || i + 1 < parts.Count && Reader.TakesOutput(parts[i + 1]))
                    {
                        Inner(printed, powershell, depth);
                    }
                }
                if (level.OpenedBy is { } opened)
                {
                    Copies.Add(new Copy(level.Opened, this, opened with { End = level.All.Count }, Prints: true, Sure: false, powershell));
                }
            }

            private static bool Opens(Part part, int start, Stack<int> blocks)
            {
                var before = blocks.Count;
                foreach (var word in part.Words)
                {
                    if (word.Code is "{" or "if" or "while" or "until" or "for" or "select" or "case")
                    {
                        blocks.Push(start);
                    }
                    if (word.Code is not ("{" or "if" or "while" or "until" or "then" or "else" or "elif" or "do" or "!" or "time"))
                    {
                        break;
                    }
                }
                return blocks.Count > before;
            }

            // Reads one command, and says whether what it prints goes into a file; <printed> is then what may be a script.
            private bool Command(Part part, Level level, out List<string> printed)
            {
                var began = level.All.Count;
                level.All.AddRange(Said(part));
                var ended = level.All.Count;
                var (words, reads, writes) = Redirected(part);
                var bodies = part.Heredocs.Select(h => h.Body.Text).ToList();
                level.All.AddRange(bodies);
                printed = [.. words.Select(w => Assigned().Replace(w.Text, "")), .. bodies];

                var from = Math.Max(0, words.Count - MergeGuard.Strip([.. words.Select(w => w.Text)], level.PowerShell).Count);
                while (from < words.Count && Launchers.Contains(Program(words[from], level)))
                {
                    from += 1 + words.Skip(from + 1).TakeWhile(w => w.Text.StartsWith('-')).Count();
                }
                var program = from < words.Count ? Program(words[from], level) : "";
                var alone = level.Start == began && reads.Count == 0 && bodies.Count == 0;
                var seen = new Seen(program, level.All, level.Start, began, ended, level.All.Count,
                    program is "read" or "mapfile" or "readarray" && alone || program is "for" or "select" && !words.Exists(w => w.Text == "in"));
                if (part.Element && level.Last >= 0)
                {
                    // The words of x=( ... ) are what x holds, and may be a command it holds.
                    _commands[level.Last] = _commands[level.Last] with { To = ended, End = level.All.Count };
                }
                else
                {
                    level.Last = _commands.Count;
                    _commands.Add(seen);
                }
                foreach (var sub in part.Words.SelectMany(w => w.Subs))
                {
                    Read(sub, level.PowerShell, level.Depth);
                }
                // A heredoc with no quoted delimiter runs the substitutions in it, whatever it is given to.
                Inner(part.Heredocs.Where(h => !h.Quoted).Select(h => h.Body.Text).Where(t => t.Contains("$(", StringComparison.Ordinal) || t.Contains('`')), level.PowerShell, level.Depth);

                Defined(part, words, program, level.PowerShell);
                // What a shell or a program is told to run by a variable set for it (GIT_SSH_COMMAND='bash x'), and what a shell runs before its script.
                Inner(words.Take(from).Select(w => Assigned().Replace(w.Text, "")), level.PowerShell, level.Depth);
                Handed.AddRange(words.Where(w => RunsFirst().IsMatch(w.Text)).SelectMany(Deep));
                if (part.Pattern && words is not [{ Text: "esac" }, ..])
                {
                    return false;
                }

                var own = words[Math.Min(from, words.Count)..];
                var named = Hosts.Contains(program) || program == "." || own.Exists(NamesOne) || bodies.Exists(b => NamesAShell().IsMatch(b))
                    || own is [var first, ..] && !level.PowerShell && ShellNames.Any(s => Fits(first.Text, s));
                if (Puts(words, from, program, level))
                {
                    // A name put in the place of the program is run: find -exec {}, xargs -I F ./F, xargs nohup.
                    Certain.AddRange(Said(words).Concat(Said(reads)));
                    level.Flow(Certain, began);
                }
                if (own.Count == 0 || part.Element && !named || program is "export" or "local" or "declare" or "readonly" or "typeset")
                {
                    // It gives variables a value, or a group its stdin and the file it prints into.
                    Given.AddRange(Said(words).Concat(Said(reads)).Concat(writes));
                    if (writes.Count > 0 && words.Exists(w => w.Text == "exec"))
                    {
                        level.Opened.AddRange(writes);
                        level.OpenedBy ??= seen;
                    }
                    else if (writes.Count > 0)
                    {
                        Copies.Add(new Copy(writes, this, seen, Prints: true, Sure: true, level.PowerShell));
                    }
                    Inner(printed, level.PowerShell, level.Depth);
                    return false;
                }
                if (OnlyReads(program, own))
                {
                    if (program is "echo" or "printf" or "write-output" or "write")
                    {
                        _printed.UnionWith(own.Skip(1).Select(w => w.Text).Where(t => t.Any(char.IsWhiteSpace)));
                    }
                    _printed.UnionWith(bodies);
                    if (writes.Count > 0 || Movers.Contains(program))
                    {
                        Copies.Add(new Copy([.. writes, .. Movers.Contains(program) ? Into(program, own) : []], this, seen, Prints: true, Sure: true, level.PowerShell));
                    }
                    if (level.Opens && part.Piped)
                    {
                        // Another command of the group may read it.
                        level.Flow(Given, began);
                    }
                    if (Ends.Contains(program))
                    {
                        Given.AddRange(Said(reads));
                    }
                    return writes.Count > 0;
                }

                if (writes.Count > 0)
                {
                    Copies.Add(new Copy(writes, this, seen, Prints: program == "tee", Sure: true, level.PowerShell));
                }
                // What a shell writes, one of the words after its script may name.
                var into = Into(program, named ? Hands(part, level, words, from, began, reads, bodies, printed) : own);
                if (into.Count > 0 && !Setters.Contains(program) && !Silent.Contains(program))
                {
                    Copies.Add(new Copy(into, this, seen, Prints: program == "tee", Movers.Contains(program) || Writers.Contains(program), level.PowerShell));
                }
                if (named)
                {
                    return false;
                }
                // A script, a function or a program that starts one may hand on what it is given.
                Given.AddRange(Said(words).Concat(Said(reads)).Concat(bodies));
                level.Flow(Given, began);
                if (own[0].Text.Contains('$') && (part.Called || !level.PowerShell))
                {
                    _unknown.Add((seen, own[0].Text));
                }
                else if (!level.PowerShell || Path.GetExtension(own[0].Text).ToLowerInvariant() is ".ps1" or ".psm1")
                {
                    // bash runs a file with no shebang itself, and PowerShell only one of its own.
                    Certain.AddRange(Deep(own[0]));
                }
                return false;
            }

            // The words of a command that are no redirection, what it reads by a <, and the files it writes by a >.
            private static (List<Word> Words, List<Word> Reads, List<string> Writes) Redirected(Part part)
            {
                var (words, reads, writes) = (new List<Word>(), new List<Word>(), new List<string>());
                for (var i = 0; i < part.Words.Count; i++)
                {
                    if (part.Words[i].Operator is not { } op)
                    {
                        words.Add(part.Words[i]);
                        continue;
                    }
                    if (words is [.., var descriptor] && NamedDescriptor().IsMatch(descriptor.Text))
                    {
                        words.RemoveAt(words.Count - 1);
                    }
                    if (op == "<" && part.Words.Skip(i + 1).Take(2).ToList() is [{ Operator: ">" }, { Operator: null } both])
                    {
                        // <> opens the file to read and to write.
                        reads.Add(both);
                    }
                    else if (i + 1 < part.Words.Count && part.Words[i + 1].Operator is null)
                    {
                        i++;
                        if (op is "<" or "<<<")
                        {
                            reads.Add(part.Words[i]);
                        }
                        else if (op is ">" or ">>" && !part.Words[i].Text.StartsWith("/dev/", StringComparison.Ordinal))
                        {
                            writes.Add(part.Words[i].Text);
                        }
                    }
                }
                return (words, reads, writes);
            }

            // Whether find or xargs puts a name it is given in the place of the program.
            private static bool Puts(List<Word> words, int from, string program, Level level)
            {
                if (program == "find")
                {
                    return words.Skip(from).Zip(words.Skip(from + 1)).Any(w => w.First.Text is "-exec" or "-execdir" or "-ok" or "-okdir" && w.Second.Text.Contains("{}", StringComparison.Ordinal));
                }
                var xargs = words.FindIndex(0, Math.Min(from, words.Count), w => Program(w, level) == "xargs");
                return xargs >= 0 && (from < words.Count
                    ? Placeholders(words[..from]).Any(p => words[from].Text.Contains(p, StringComparison.Ordinal))
                    : words.Skip(xargs + 1).Any(w => MergeGuard.Wrappers.Contains(Program(w, level)) || Launchers.Contains(Program(w, level))));
            }

            // $x=bash y is one word to pwsh, and $x='bash y' a text that may run later.
            private static string Program(Word word, Level level) => MergeGuard.Name(level.PowerShell ? Assigned().Replace(word.Text, "") : word.Text).ToLowerInvariant();

            // Whether the word holds a shell's name, or a substitution that prints one: $(which bash).
            private static bool NamesOne(Word word) =>
                NamesAShell().IsMatch(word.Text) || word.Subs.Exists(s => s.Exists(p => p.Words is [.., var last] && ShellNames.Contains(MergeGuard.Name(last.Text))));

            // Notes the functions, aliases and parameters a command makes.
            private void Defined(Part part, List<Word> words, string program, bool powershell)
            {
                if (part.Defines && words is [.., var name])
                {
                    redefined.Add(name.Text);
                }
                if (words is [{ Text: "function" or "filter" }, var function, ..])
                {
                    redefined.Add(function.Text);
                }
                if (program is "alias" or "set-alias" or "new-alias" or "sal")
                {
                    redefined.UnionWith(words.Select(w => w.Text.Split('=')[0]));
                }
                if (powershell && (program == "param" || words is [{ Text: "function" or "filter" }, ..]))
                {
                    _parameters.UnionWith(words.SelectMany(Deep).SelectMany(w => PowerShellVariable().Matches(w)).Select(m => m.Groups["name"].Value));
                }
            }

            // Whether the program, the first of the words, is known to run none of the others.
            private bool OnlyReads(string program, List<Word> own)
            {
                if (redefined.Contains(program))
                {
                    return false;
                }
                var args = own.Skip(1).Select(w => w.Text).ToList();
                if (program == "find")
                {
                    return args.Select((a, i) => (a, i)).Where(a => a.a is "-exec" or "-execdir" or "-ok" or "-okdir")
                        .All(a => a.i + 1 < args.Count && Readers.Contains(MergeGuard.Name(args[a.i + 1])));
                }
                if (program == "git")
                {
                    var command = args.SkipWhile((a, i) => a.StartsWith('-') || i > 0 && args[i - 1] == "-C").FirstOrDefault() ?? "";
                    return GitReading.Contains(command) && !args.Exists(a => a.Contains("-pack", StringComparison.Ordinal)) && !args.TakeWhile(a => a != command).Contains("-c");
                }
                return program == "gh" ? args is [var gh, ..] && GhReading.Contains(gh)
                    : Installers.Contains(program) ? args.TrueForAll(a => ShellNames.Contains(a) || !NamesAShell().IsMatch(a))
                    : Reading.Contains(program) && !(program == "rg" && args.Exists(a => a.StartsWith("--pre", StringComparison.Ordinal)));
            }

            // The files a command may write by one of the words, the first of which is its program or what it runs.
            private List<string> Into(string program, List<Word> own)
            {
                if (Writers.Contains(program) || own is [var first, ..] && first.Text.Contains("::", StringComparison.Ordinal))
                {
                    return [.. Said(own)];
                }
                var made = new List<string>();
                for (var i = 1; i < own.Count; i++)
                {
                    var text = own[i].Text;
                    var equals = text.IndexOf('=');
                    if (equals < 0 && i + 1 < own.Count && WritesTo().IsMatch(text))
                    {
                        made.Add(own[i + 1].Text);
                    }
                    else if (equals > 0 && WritesTo().IsMatch(text[..equals]))
                    {
                        made.Add(text[(equals + 1)..]);
                    }
                }
                if (!Packers.Contains(program) && own.Skip(1).LastOrDefault(w => !w.Text.StartsWith('-')) is { } last)
                {
                    made.Add(last.Text);
                }
                return made;
            }

            // A command that names a shell hands it every file it names or takes in, but for what the shell's own script is given: that file, and
            // the words after it, are returned.
            private List<Word> Hands(Part part, Level level, List<Word> words, int from, int began, List<Word> reads, List<string> bodies, List<string> printed)
            {
                var program = Program(words[from], level);
                var evaluates = program is "eval" or "iex" or "invoke-expression";
                var sources = program is "source" or ".";
                var at = evaluates || sources ? from
                    : program is "parallel" or "sem" ? -1
                    : words.FindIndex(from, w => ShellNames.Contains(Program(w, level)));
                if (at < 0)
                {
                    // Which of its words the shell is given is not known. What a host runs is a shell's text.
                    var host = Hosts.Contains(program);
                    var to = host ? Certain : Doubted;
                    var texts = words.Where(w => host && w.Text.Any(char.IsWhiteSpace)).ToList();
                    to.AddRange(Said(words.Except(texts)).Concat(Said(reads)).Concat(host ? [] : bodies));
                    var taken = level.Flow(to, began, host ? Printed : null);
                    Inner(host ? printed.Concat(taken.Where(Printed)) : printed, level.PowerShell, level.Depth, always: host);
                    foreach (var word in texts)
                    {
                        Evaluated([word], level, level.PowerShell);
                    }
                    return [];
                }

                var shell = Program(words[at], level);
                var (before, args) = (words[..at], words[(at + 1)..]);
                var pwsh = shell is "pwsh" or "powershell" || !ShellNames.Contains(shell) && level.PowerShell;
                var (file, text, rest) = evaluates ? ((int?)null, args.Count > 0 ? 0 : (int?)null, args.Count)
                    : sources ? (args.Count > 0 ? 0 : null, null, Math.Min(1, args.Count))
                    : pwsh ? PowerShellScript(args, shell == "powershell")
                    : ShellScript(args);
                if (file is { } stdin && Descriptor().IsMatch(args[stdin].Text))
                {
                    file = null;
                }
                var known = at == from || program == "find";
                var after = args[rest..];
                Certain.AddRange(Said(args[..Math.Min(rest, text ?? rest)]));
                if (file is null && text is null || evaluates)
                {
                    // Its stdin is a script, or, behind xargs, the names of some.
                    var alone = level.Start == began && !Reader.TakesOutput(part) && reads.Count == 0 && bodies.Count == 0;
                    var read = Said(reads).ToList();
                    Certain.AddRange(read);
                    List<string> taken = [.. level.Flow(Certain, began, Printed), .. read];
                    Inner([.. taken, .. bodies], pwsh, level.Depth, always: true);
                    Outside |= alone && at == from && !evaluates && !sources && !words.Exists(w => w.Text is "-v" or "-V" or "--version" or "-version" or "--help");
                }
                if (text is { } begins)
                {
                    Evaluated(args[begins..rest], level, pwsh);
                    _operands |= !evaluates;
                }

                // find -exec bash {} and xargs -I F bash F: any word before it, or flowing in, may be what is put there.
                var script = args[(file ?? text ?? rest)..rest];
                var puts = known && program != "find" && !before.Exists(w => Program(w, level) == "xargs") ? [] : Placeholders(before).ToList();
                var filled = script.Exists(w => puts.Exists(p => w.Text.Contains(p, StringComparison.Ordinal)));
                var others = Said(before).Concat(Said(after)).Concat(Said(reads)).ToList();
                if (filled || after.Exists(NamesOne))
                {
                    var to = filled && (file is not null || script.Exists(w => NamesOne(w) || puts.Contains(w.Text))) ? Certain : Doubted;
                    to.AddRange(others);
                    if (program == "find" && NamesNone(words[from..]))
                    {
                        to.Add("*");
                    }
                    level.Flow(to, began);
                }
                else if (!known)
                {
                    Doubted.AddRange(Said(before).Concat(Said(reads)));
                    level.Flow(Doubted, began);
                }
                Given.AddRange(others.Concat(bodies));
                level.Flow(Given, began);
                Inner(before.Concat(after).Select(w => Assigned().Replace(w.Text, "")).Concat(known ? [] : bodies), level.PowerShell, level.Depth);
                return args[Math.Max(0, rest - 1)..];
            }

            // What xargs -I F, or find and the programs like it, put a name in the place of.
            private static IEnumerable<string> Placeholders(List<Word> before)
            {
                yield return "{}";
                for (var i = 0; i < before.Count; i++)
                {
                    if (before[i].Text.StartsWith("-I", StringComparison.Ordinal))
                    {
                        var put = before[i].Text.Length > 2 ? before[i].Text[2..] : i + 1 < before.Count ? before[i + 1].Text : "";
                        if (put.Length > 0)
                        {
                            yield return put;
                        }
                    }
                    else if (before[i].Text.StartsWith("--replace=", StringComparison.Ordinal) && before[i].Text.Length > 10)
                    {
                        yield return before[i].Text[10..];
                    }
                }
            }

            // The words are a command themselves, what their substitutions print and what the outer shell puts in for a variable included.
            private void Evaluated(List<Word> words, Level level, bool powershell)
            {
                Certain.AddRange(words.SelectMany(w => w.Subs).SelectMany(s => s).SelectMany(Said));
                foreach (var word in words)
                {
                    foreach (Match variable in (level.PowerShell ? PowerShellVariable() : ShellVariable()).Matches(word.Text))
                    {
                        if (!word.Literals.Contains(variable.Index))
                        {
                            Certain.Add(variable.Value);
                        }
                    }
                }
                Inner([string.Join(' ', words.Select(w => w.Text))], powershell, level.Depth, always: true);
            }

            // Which word of a POSIX shell's is its script's file, or the text it is given, and where the words for that script start. Neither: its stdin.
            private static (int? File, int? Text, int After) ShellScript(List<Word> args)
            {
                // Start-Process bash -ArgumentList x.sh.
                var skip = args.TakeWhile(a => a.Text.ToLowerInvariant() is "-argumentlist" or "-args").Count();
                var (command, reads, at) = ShellOptions(args[skip..]);
                at = Math.Min(at + skip, args.Count);
                return at == args.Count || reads && !command ? (null, null, at)
                    : command ? (null, at, at + 1)
                    : (at, null, at + 1);
            }

            private static (int? File, int? Text, int After) PowerShellScript(List<Word> args, bool windows)
            {
                for (var i = 0; i < args.Count; i++)
                {
                    var flag = args[i].Text.TrimStart('-').ToLowerInvariant();
                    if (!args[i].Text.StartsWith('-') || flag.Length == 0)
                    {
                        // A script to pwsh, a command to Windows PowerShell.
                        return flag.Length == 0 ? (null, null, i + 1) : windows ? (null, i, args.Count) : (i, i, i + 1);
                    }
                    if ("file".StartsWith(flag, StringComparison.Ordinal) && i + 1 < args.Count)
                    {
                        return (i + 1, null, i + 2);
                    }
                    if ("command".StartsWith(flag, StringComparison.Ordinal) && i + 1 < args.Count)
                    {
                        return args[(i + 1)..] is [{ Text: "-" }] ? (null, null, args.Count) : (null, i + 1, args.Count);
                    }
                    i += Reader.TakesValue(flag) ? 1 : 0;
                }
                return (null, null, args.Count);
            }

            // Texts that may be scripts of their own: trap 'bash x' EXIT, a heredoc. Without <always>, only one that names a shell is read.
            private void Inner(IEnumerable<string> texts, bool powershell, int depth, bool always = false)
            {
                foreach (var text in texts.Where(t => t.Length > 0 && (always || NamesAShell().IsMatch(t) && !ShellNames.Contains(MergeGuard.Name(t)))))
                {
                    if (depth >= Depth)
                    {
                        // Too deep to read: any file it names may be handed on.
                        Certain.Add(text);
                        continue;
                    }
                    // One that stood deeper was read less far.
                    if (_read.TryGetValue((text, powershell), out var before) && before <= depth)
                    {
                        continue;
                    }
                    _read[(text, powershell)] = depth;
                    Read(MergeGuard.Trace(text, powershell, n => n), powershell, depth + 1);
                }
            }

            // The words of a command, with $@ for the stdin its script is given when it reads that: cat | bash.
            private IEnumerable<string> Said(Part part)
            {
                var said = Said(part.Words);
                return ReadsStdin(part) ? said.Append("$@") : said;
            }

            private static bool ReadsStdin(Part part)
            {
                if (Reader.TakesOutput(part) || part.Heredocs.Count > 0 || part.Words.Exists(w => w.Operator is "<" or "<<<"))
                {
                    return false;
                }
                var words = MergeGuard.Strip([.. part.Words.TakeWhile(w => w.Operator is null).Select(w => w.Text)]);
                var program = words.Count > 0 ? MergeGuard.Name(words[0]) : "";
                var files = words.Skip(1).Count(w => w == "-" || !w.StartsWith('-') && !w.All(char.IsAsciiDigit));
                return program is "tr" or "tee" || Filters.Contains(program) && (files == 0 || words.Contains("-")) || PatternFilters.Contains(program) && files <= 1;
            }

            // The words, those of every substitution in them, and a pattern for the files a command there lists by no name.
            private IEnumerable<string> Said(IEnumerable<Word> words)
            {
                var all = words as List<Word> ?? [.. words];
                return NamesNone(all) ? all.SelectMany(Deep).Append("*") : all.SelectMany(Deep);
            }

            private IEnumerable<string> Deep(Word word)
            {
                // Where in a name what a substitution prints stands is not known: $(echo notes).txt. Prose puts a full stop there.
                var around = !loose && word.Subs.Count > 0 && BaseName(word.Text).Any(char.IsAsciiLetterOrDigit) && !word.Text.Any(char.IsWhiteSpace) ? $"*{word.Text}*" : "";
                return word.Subs.SelectMany(s => s).SelectMany(Said).Prepend(around).Prepend(word.Text).Where(t => t.Length > 0);
            }

            // Whether the command lists files without naming any: ls, ls -la out, find . -type f.
            private static bool NamesNone(List<Word> words)
            {
                var from = words.FindIndex(w => w.Operator is null && MergeGuard.Name(w.Text).ToLowerInvariant() is "ls" or "dir" or "find" or "gci" or "get-childitem");
                if (from < 0 || words.Take(from).Any(w => !w.Text.Contains('=')))
                {
                    return false;
                }
                var args = words.Skip(from + 1).Select(w => w.Text).ToList();
                return MergeGuard.Name(words[from].Text) == "find" ? !args.Exists(a => FindsByName().IsMatch(a)) : !args.Exists(a => a.AsSpan().TrimStart("./\\").IndexOfAny('.', '*', '?') >= 0);
            }

            /// <summary>Looks at the commands whose program a variable names, once every command that sets one is read.</summary>
            public void Finish(bool powershell)
            {
                var followed = 0;
                foreach (var (command, program) in _unknown)
                {
                    var outside = true;
                    var made = followed > MaxFollowed ? [] : Resolved([program], powershell, out outside);
                    followed += made.Count;
                    if (made.Any(w => NamesAShell().IsMatch(w)))
                    {
                        Certain.AddRange(command.WithFlow);
                    }
                    else if (outside)
                    {
                        Doubted.AddRange(command.WithFlow);
                        OutsideDoubted = true;
                    }
                    Certain.AddRange(Values(program, powershell));
                }
                foreach (var copy in Copies)
                {
                    List<string> into = [.. copy.Into, .. copy.Into.Where(i => BaseName(i).Contains('$')).SelectMany(i => Values(i, copy.PowerShell))];
                    copy.Into.Clear();
                    copy.Into.AddRange(into.Select(Reader.FileName));
                }
            }

            // What the variables in a word hold: a value, the first word of an array, or what a command prints.
            private IEnumerable<string> Values(string word, bool powershell) =>
                from Match variable in (powershell ? PowerShellVariable() : ShellVariable()).Matches(word)
                from command in Settings(powershell).GetValueOrDefault(variable.Groups["name"].Value, [])
                let words = command.Words.ToList()
                let at = words.FindIndex(w => Assigned().IsMatch(w))
                where at >= 0
                let value = Assigned().Replace(words[at], "")
                from held in value.Length > 0 ? [value] : word.Contains('[') ? words.Skip(at + 1).Take(1) : words.Skip(at + 1)
                select held;

            /// <summary>The words, and for each whose file a variable names, those of the commands that set it. <paramref name="outside"/>: one has its value from outside this text.</summary>
            public HashSet<string> Resolved(IEnumerable<string> words, bool powershell, out bool outside)
            {
                outside = false;
                var made = new HashSet<string>(words, StringComparer.Ordinal);
                var left = new Queue<string>(made);
                var known = new HashSet<string>(powershell ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                var sets = Settings(powershell);
                while (left.TryDequeue(out var word))
                {
                    // Of a path only the file's name counts, of a text each word.
                    var named = word.Any(char.IsWhiteSpace) ? word : BaseName(word.Replace('\\', '/'));
                    if (named.AsSpan().IndexOfAny('$', '}', '@') < 0)
                    {
                        continue;
                    }
                    if (Filled(named, powershell, sets) is { } filled)
                    {
                        made.Add(filled);
                    }
                    outside |= (powershell ? Splatted() : AllGiven()).IsMatch(word);
                    foreach (Match variable in (powershell ? PowerShellVariable() : ShellVariable()).Matches(word))
                    {
                        var name = variable.Groups["name"].Value;
                        if (!known.Add(name))
                        {
                            continue;
                        }
                        // bash's $_ is the last word of the command before.
                        var setters = name == "_" && !powershell ? _commands : sets.GetValueOrDefault(name, []);
                        // $0 is the script itself, but in a text given to -c.
                        outside |= setters.Count == 0 && (name != "0" || _operands) || _parameters.Contains(name) || setters.Exists(s => s.Outside);
                        foreach (var other in setters.SelectMany(c => c.WithFlow).Append(variable.Groups["other"].Value).Where(o => o.Length > 0 && made.Add(o)))
                        {
                            left.Enqueue(other);
                        }
                    }
                }
                return made;
            }

            // The name with what each variable in it holds, a list of its values, or any text; null for one that is a variable alone.
            private static string? Filled(string name, bool powershell, Dictionary<string, List<Seen>> sets)
            {
                if (name.Any(char.IsWhiteSpace) || Expansion().Match(name) is not { Success: true } first || first.Length == name.Length && !first.Groups["other"].Success)
                {
                    return null;
                }
                var made = Expansion().Replace(name, variable =>
                {
                    var values = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var word in sets.GetValueOrDefault(variable.Groups["name"].Value, []).SelectMany(s => s.Words))
                    {
                        if (powershell || Assignment().Match(word) is not { Success: true } assigned || assigned.Groups[2].Length > 0 || assigned.Groups[3].Value is "" || assigned.Groups[3].Value.AsSpan().IndexOfAny(" \t\n$,{}") >= 0)
                        {
                            return "*";
                        }
                        if (assigned.Groups[1].Value == variable.Groups["name"].Value)
                        {
                            values.Add(assigned.Groups[3].Value);
                        }
                    }
                    return variable.Groups["other"].Success || values.Count is 0 or > MaxListed ? "*" : values.Count == 1 ? values.First() : $"{{{string.Join(',', values)}}}";
                });
                return made.Contains('$') ? "*" : made;
            }

            // The commands that give each variable a value.
            private Dictionary<string, List<Seen>> Settings(bool powershell)
            {
                if (_settings is { } kept && kept.Commands == _commands.Count && kept.PowerShell == powershell)
                {
                    return kept.Sets;
                }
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
                _settings = (_commands.Count, powershell, made);
                return made;
            }

            [GeneratedRegex(@"^\$?[\w:{}]+\+?=")]
            private static partial Regex Assigned();

            // The variables that name what a shell runs before its script.
            [GeneratedRegex(@"^(?:BASH_)?ENV=")]
            private static partial Regex RunsFirst();

            // $x and ${x}, and with <other> any that changes what it holds: ${x%.bak}, ${x[1]}.
            [GeneratedRegex(@"\$(?:\{(?:(?<name>[\w:]+)|(?<other>[^{}]*))\}|(?<name>[\w:]+))")]
            private static partial Regex Expansion();

            // The {fd} of exec {fd}< file.
            [GeneratedRegex(@"^\{\w+\}$")]
            private static partial Regex NamedDescriptor();

            // A shell's stdin, or another file it has open.
            [GeneratedRegex(@"^(?:-|/dev/stdin|/dev/fd/\d+|/proc/self/fd/\d+)$")]
            private static partial Regex Descriptor();

            // A switch that names the file or folder a program writes.
            [GeneratedRegex(@"^(?:of|-[oOt]|--out\S*|--target-directory|-(?:outfile|output\w*|filepath|destination|path|literalpath))$", RegexOptions.IgnoreCase)]
            private static partial Regex WritesTo();

            [GeneratedRegex(@"^-i?(?:name|wholename|path|regex)$")]
            private static partial Regex FindsByName();

            // $@, $*, ${@:2} and ${!i}, and @args.
            [GeneratedRegex(@"\$(?:[@*]|\{[@*!])")]
            private static partial Regex AllGiven();

            [GeneratedRegex(@"(?:^|[\s,])@\w")]
            private static partial Regex Splatted();
        }
    }
}
