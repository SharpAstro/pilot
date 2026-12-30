using System.Text.RegularExpressions;

namespace Pilot.Node;

public static partial class OpaqueScan
{
    /// <summary>
    /// The files that a script and what it decodes may hand to a shell as its script (#2127), for the runs <see cref="Reader"/> does not see.
    /// Every file a command that names a shell names, or takes in, is handed to it, but for the places known to be harmless: what a program that
    /// only reads is given (<c>bash x.sh &amp;&amp; cat README.md</c>, <c>grep bash README.md</c>), and what a script is given beside its own
    /// file (<c>bash x.sh README.md</c>), unless a shell somewhere is given a file by a name from outside (<c>bash "$1"</c>).
    /// </summary>
    internal sealed partial class HandedFiles
    {
        // What a shell is given, for certain; and with it what may be, which holds a file up only when it was read: one that was not is refused.
        private readonly Mentions _handed = new();
        private readonly Mentions _doubted = new();

        // What a script, a function or an unknown program is given, which it may hand on.
        private readonly HashSet<string> _given = new(StringComparer.Ordinal);

        // Whether a shell is given a file by a name its script has from outside ($1, a variable it does not set), or its script on a stdin from there.
        private bool _outside;
        private bool _outsideDoubted;

        // The commands that write files, whose text is what they were given: a file they wrote is handed on as what they read.
        private readonly List<Copy> _copies = [];

        // The programs a text gives another meaning (cat() { bash "$@"; }), which are not known to only read.
        private readonly HashSet<string> _redefined = new(StringComparer.OrdinalIgnoreCase);

        private bool _settled = true;

        // The texts read since a file they were printed into is handed on.
        private readonly HashSet<(string Text, bool PowerShell)> _printed = [];

        // A command that writes the files <Into>. <Prints>: it only prints what it is given, so a text among that is a script of its own.
        private sealed record Copy(List<string> Into, Text By, Text.Seen Command, bool Prints, bool Sure, bool PowerShell)
        {
            /// <summary>Whether it was followed because one of its files may be handed on, which may turn out to be certain later.</summary>
            public bool Doubted { get; set; }
        }

        /// <summary>Whether one of the texts read so far may hand a shell a file of the name. <paramref name="read"/>: whether its text is known, so that it is only looked at.</summary>
        public bool Holds(string name, bool read)
        {
            Settle();
            return _handed.HoldsFile(name) || read && _doubted.HoldsFile(name);
        }

        /// <summary>Reads a script of the shell.</summary>
        public void Read(string script, string shell) =>
            Add(script.Replace("\r\n", "\n", StringComparison.Ordinal), shell.StartsWith("pwsh", StringComparison.OrdinalIgnoreCase), loose: false);

        /// <summary>
        /// Reads a file that is no shell script. A line of a document or of data that names a shell is read as a command. A program of another
        /// language or a build file (<paramref name="program"/>) that names a shell may hand it any file it names or is given.
        /// </summary>
        public void ReadOther(string text, bool program)
        {
            foreach (Match given in Given().Matches(text))
            {
                _handed.Add(Reader.FileName(given.Groups["name"].Value));
            }
            foreach (Match quoted in Quoted().Matches(text))
            {
                // A shell's name alone is a word of a command the program starts, and no script.
                if (NamesAShell().IsMatch(quoted.Value) && !ShellNames.Contains(MergeGuard.Name(quoted.Value[1..^1])))
                {
                    Add(quoted.Value[1..^1], powershell: false, loose: !program);
                }
            }
            if (!AShell().IsMatch(text))
            {
                return;
            }
            if (program)
            {
                _doubted.Add(text);
                _outsideDoubted = true;
                _settled = false;
                return;
            }
            foreach (var line in text.Split('\n').Where(l => AShell().IsMatch(l)))
            {
                Add(line.TrimEnd('\r'), powershell: false, loose: true);
            }
        }

        // <loose>: the text is no script itself, and may be prose.
        private void Add(string script, bool powershell, bool loose)
        {
            var text = new Text(_redefined, loose);
            text.Read(MergeGuard.Trace(script, powershell, n => n), powershell, depth: 0);
            text.Finish(powershell);

            _outside |= Into(_handed, text, text.Handed, powershell) && !loose;
            _outsideDoubted |= Into(_doubted, text, text.Doubted, powershell) && !loose;
            if (!loose)
            {
                _outside |= text.Outside;
                _outsideDoubted |= text.OutsideDoubted;
                _given.UnionWith(text.Resolved(text.Given, powershell, out _).Select(Reader.FileName));
                _copies.AddRange(text.Copies);
            }
            _settled = false;
        }

        // Adds the words and what their variables hold, and says whether one has its value from outside.
        private static bool Into(Mentions mentions, Text text, IEnumerable<string> words, bool powershell)
        {
            var made = text.Resolved(words, powershell, out var outside);
            mentions.AddRange(made.Select(Reader.FileName));
            return outside;
        }

        // Follows what is handed to a shell to where it comes from, until nothing more is.
        private void Settle()
        {
            while (!_settled)
            {
                _settled = true;
                if (_outside)
                {
                    _handed.AddRange(_given);
                }
                if (_outside || _outsideDoubted)
                {
                    _doubted.AddRange(_given);
                }
                // What the copies of one text were made of, looked up together: one variable may be in all of them.
                var made = new Dictionary<(Text By, bool PowerShell, bool Sure), List<string>>();
                var scripts = new List<(string Text, bool PowerShell)>();
                for (var i = _copies.Count - 1; i >= 0; i--)
                {
                    var copy = _copies[i];
                    var given = copy.Into.Exists(_handed.HoldsMade);
                    var sure = copy.Sure && given;
                    if (!sure && (copy.Doubted || !given && !copy.Into.Exists(_doubted.HoldsMade)))
                    {
                        continue;
                    }
                    if (sure)
                    {
                        _copies.RemoveAt(i);
                    }
                    copy.Doubted = true;
                    if (!made.TryGetValue((copy.By, copy.PowerShell, sure), out var words))
                    {
                        made[(copy.By, copy.PowerShell, sure)] = words = [];
                    }
                    foreach (var word in copy.Command.WithFlow)
                    {
                        if (copy.Prints && copy.By.Printed(word))
                        {
                            scripts.Add((word, copy.PowerShell));
                        }
                        else
                        {
                            words.Add(word);
                        }
                    }
                }
                foreach (var ((by, powershell, sure), words) in made)
                {
                    var outside = Into(sure ? _handed : _doubted, by, words, powershell);
                    _outside |= sure && outside;
                    _outsideDoubted |= outside;
                    _settled = false;
                }
                foreach (var script in scripts.Where(_printed.Add))
                {
                    Add(script.Text, script.PowerShell, loose: false);
                }
            }
        }

        // A shell, its switches and the file it is given, which quotes and commas may stand between: ["bash", "x.sh"] is a command too.
        [GeneratedRegex(@"(?:(?<![\w.-])(?:bash|sh|zsh|dash|ksh|pwsh|powershell)(?:\.exe)?|(?<=[""'`;&|(]\s*)(?:source|\.)(?=\s))(?:[ \t""',]+-[\w-]+)*[ \t""',]+(?<name>[^\s""'`,;|&()\[\]<>]+)", RegexOptions.IgnoreCase)]
        private static partial Regex Given();

        [GeneratedRegex(@"""[^""\n]*""|'[^'\n]*'|`[^`\n]*`")]
        private static partial Regex Quoted();

        [GeneratedRegex(@"(?<![\w.-])(?:bash|sh|zsh|dash|ash|ksh|pwsh|powershell)(?:\.exe)?(?![\w-])", RegexOptions.IgnoreCase)]
        private static partial Regex AShell();

        // A shell's name, a word that sources or evaluates, or the variable that names what a bash runs first.
        [GeneratedRegex(@"(?<![\w.-])(?:bash|sh|zsh|dash|ash|ksh|fish|csh|tcsh|pwsh|powershell|source|eval|iex|invoke-expression|scriptblock|bash_env)(?![\w-])|(?:addscript|invokescript)\b|(?:^|[\s;&|(])\.\s", RegexOptions.IgnoreCase)]
        private static partial Regex NamesAShell();

        /// <summary>Words that may name files, looked up by a file's name as <see cref="Names(string, string)"/> does, in one step for most.</summary>
        private sealed partial class Mentions
        {
            // Once this many names were held against patterns, any other fits one.
            private const long MaxCompared = 2_000_000;

            private readonly HashSet<string> _words = new(StringComparer.Ordinal);
            private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _patterns = new(StringComparer.OrdinalIgnoreCase);
            private long _compared;

            public void AddRange(IEnumerable<string> words)
            {
                foreach (var word in words)
                {
                    Add(word);
                }
            }

            public void Add(string word)
            {
                if (!_words.Add(word))
                {
                    return;
                }
                if (LastName(word) is { Length: > 0 } last)
                {
                    _names.Add(last);
                }
                foreach (Match name in Name().Matches(word))
                {
                    // A sentence may end with the name.
                    _names.Add(name.Value);
                    _names.Add(name.Value.TrimEnd('.'));
                }
                if (word.Length <= MaxPattern && word.AsSpan().IndexOfAny("*?[{") >= 0)
                {
                    _patterns.UnionWith(Listed(word).Select(LastName));
                }
            }

            public bool Holds(string word) =>
                word.Length > 0 && (_words.Contains(word) || LastName(word) is { Length: > 0 } name && (_names.Contains(name) || Fit(_patterns.Count, () => _patterns.Any(p => Matches(p, name)))));

            private bool Fit(long compared, Func<bool> any)
            {
                _compared += compared;
                return _compared > MaxCompared || any();
            }

            // Whether a file a command writes is one of them, or its name is a pattern or a list one of them fits.
            public bool HoldsMade(string file)
            {
                if (Holds(file))
                {
                    return true;
                }
                if (file.Length > MaxPattern || file.AsSpan().IndexOfAny("*?[{") < 0)
                {
                    return false;
                }
                var made = Listed(file).Select(LastName).Where(n => n.Any(char.IsAsciiLetterOrDigit)).ToList();
                return Fit((long)made.Count * _names.Count, () => made.Exists(m => _names.Any(n => Matches(m, n))));
            }

            // A name with a blank or the like in it is no name a word was taken apart into.
            public bool HoldsFile(string name) => Holds(name) || Name().Match(name).Length != name.Length && _words.Any(w => Names(w, name));

            [GeneratedRegex(@"[A-Za-z0-9_.-]+")]
            private static partial Regex Name();
        }
    }
}
