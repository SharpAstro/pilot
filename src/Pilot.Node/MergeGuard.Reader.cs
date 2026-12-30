using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Node;

public static partial class MergeGuard
{
    /// <summary>How deep a shell in a shell (<c>bash -c</c>, <c>eval</c>), and an alias in an alias, is followed.</summary>
    private const int Deepest = 3;

    /// <summary>The largest file that is read for what a command takes from it.</summary>
    private const int LargestFile = 1 << 20;

    /// <summary>
    /// How long git's answers to one line may take together before it is asked nothing more. With the call then under way (2 s at most, <see cref="RunGit"/>) that stays under the hook's own 5 s
    /// (<see cref="Handler"/>), after which a deny is lost.
    /// </summary>
    private static readonly TimeSpan GitPatience = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Why the line <paramref name="command"/>, run in <paramref name="folder"/>, is refused to a node session, or null when it is not: what <see cref="Decide"/> asks about a shell call, once it knows whose it is.
    /// </summary>
    private static string? Reason(string command, string folder, bool powershell, GitQuery? git, Func<string, string?>? ghAlias, string? machine, string? jobFolder = null, bool merges = true, SearchPlaces? places = null) =>
        new Reader(git ?? RunGit, ghAlias ?? GhAliases(), new Lazy<string>(() => machine ?? Machine()), jobFolder, merges, places).Read(command, folder, powershell);

    /// <summary>
    /// <see cref="Decide"/> for a line that a session hands the node to run (<c>pilot run</c>, a bench, a leg's check), which runs in the shell that <see cref="Flights.ShellScript"/> picks for it and in
    /// <paramref name="folder"/>. Whose line it is the node knows itself, so it says which rules read it: <paramref name="merges"/> for a node session's, <paramref name="places"/> (the search rule's)
    /// for any session's. Null lets it go on, as does an error of the guard's own.
    /// </summary>
    /// <param name="windows">Whether the machine that runs it is a Windows one; null for this machine.</param>
    internal static string? DecideJob(string line, string folder, GitQuery? git = null, string? machine = null, bool? windows = null, Func<string, string?>? ghAlias = null, bool merges = true, SearchPlaces? places = null)
    {
        try
        {
            // Nothing is started here, so the Git Bash it names need not be there: a line headed bash is read as bash all the same.
            return Flights.ShellScript.Reviewed(line, windows ?? OperatingSystem.IsWindows(), gitBash: "bash") is var (script, shell)
                ? Reason(script, folder, shell == Flights.ShellScript.ShellName(null), git, ghAlias, machine, merges: merges, places: places)
                : null;
        }
        catch (Exception)
        {
            // Fail-open, as the hook is.
            return null;
        }
    }

    /// <summary>
    /// One line, read command by command as its shell runs them: where each one runs (<c>cd</c>, <c>pushd</c>, a subshell), what the line itself sets and writes before a command uses it, and what a command
    /// runs in a shell of its own. Made for one line and used once.
    /// </summary>
    private sealed partial class Reader(GitQuery git, Func<string, string?> ghAlias, Lazy<string> machine, string? jobFolder, bool merges, SearchPlaces? places)
    {
        /// <summary>A word as its program gets it, with the variables that this line sets put in; what a substitution in it prints is left out of <paramref name="Text"/>.</summary>
        private sealed record Arg(string Text, ShellWord Word)
        {
            /// <summary>A word that was made here, not written in the line.</summary>
            public static Arg Of(string text) => new(text, new ShellWord { Text = text });
        }

        /// <summary>One command: its words without the redirections, and <paramref name="Run"/>, those of them from the program on (assignments, keywords and wrappers stand before it).</summary>
        private sealed record Command(ShellPart Part, List<Arg> Words, List<string> Run, Command? Before, string Folder, bool PowerShell)
        {
            /// <summary>Whether a <c>cd</c> before it went where the line does not say, so the search rule does not read a relative path against <see cref="Folder"/>.</summary>
            public bool Lost { get; init; }

            /// <summary>In lower case: PowerShell tells no cases apart, nor does Windows in the name of a program.</summary>
            public string Program => Run.Count == 0 ? "" : Name(Run[0]).ToLowerInvariant();

            public List<Arg> Args => Run.Count == 0 ? [] : Words[^(Run.Count - 1)..];

            /// <summary>What an assignment before the program (<c>GH_REPO=o/r gh ...</c>) gives <paramref name="name"/> for this command alone; null when there is none.</summary>
            public string? Given(string name) =>
                Words.SkipLast(Run.Count).Select(w => w.Text).LastOrDefault(w => w.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
        }

        // What this line has set so far, by the name a shell knows it by (Key), and the text of the files it has written: null where that is not known here.
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        // What a variable holds for the search rule alone: a place with nothing else in it ($HOME, ~, /), which Said drops, and the words of a loop over them.
        private readonly Dictionary<string, List<string>> _held = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _files = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly Dictionary<string, string?> _answers = new(StringComparer.Ordinal);
        private readonly Stopwatch _asking = new();

        /// <summary>Why the first command of <paramref name="text"/> is refused, by the merge rule (where it is asked for) or the search rule (where there are places); null when none is.</summary>
        public string? Read(string text, string folder, bool powershell, int depth = 0) => Walk(Trace(text, powershell, n => n), folder, [], powershell, depth);

        private string? Walk(List<ShellPart> parts, string folder, List<string> pushed, bool powershell, int depth)
        {
            // pushd / Push-Location's stack, and the folder and stack that each open ( ... ) was entered with: a subshell's cd is gone when it ends.
            var dirs = new List<string>(pushed);
            var groups = new List<(int Id, string Folder, List<string> Dirs)>();
            Command? before = null;
            foreach (var part in parts)
            {
                if (!powershell)
                {
                    var open = 0;
                    while (open < groups.Count && open < part.Scopes.Count && part.Scopes[open] == groups[open].Id)
                    {
                        open++;
                    }
                    if (open < groups.Count)
                    {
                        (_, folder, dirs) = groups[open];
                        groups.RemoveRange(open, groups.Count - open);
                    }
                    foreach (var id in part.Scopes.Skip(open))
                    {
                        groups.Add((id, folder, [.. dirs]));
                    }
                }
                // What stands in a word, or in a heredoc that the shell fills in, runs before the command and in a shell of its own.
                foreach (var inner in part.Words.SelectMany(w => w.Subs.Concat(InBraces(w, powershell))).Concat(part.Heredocs.Where(h => !h.Quoted).SelectMany(Substitutions)))
                {
                    if (Walk(inner, folder, dirs, powershell, depth) is { } found)
                    {
                        return found;
                    }
                }
                var command = CommandOf(part, before, folder.TrimEnd(Unknown), powershell) with { Lost = folder.EndsWith(Unknown) };
                if (command.Run.Count > 0 && Judged(command, depth) is { } why)
                {
                    return why;
                }
                Move(command, dirs, ref folder);
                Keep(command);
                before = command;
            }
            return null;
        }

        // An error of the guard's own lets this one command go on; the ones after it are still read.
        private string? Judged(Command command, int depth)
        {
            try
            {
                return Judge(command, depth);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private string? Judge(Command command, int depth)
        {
            var args = command.Args.ConvertAll(a => a.Text);
            if (places is not null && SearchReason(command, places) is { } wide)
            {
                return wide;
            }
            if (merges)
            {
                switch (command.Program)
                {
                    case "gh":
                        return GhReason(command, command.Args, depth);
                    case "git":
                        return GitReason(command.Given("GIT_DIR") is { } place ? ["--git-dir", place, .. args] : args, command.Folder, depth);
                    case "curl" or "invoke-restmethod" or "irm" or "invoke-webrequest" or "iwr":
                        return ApiReason(command, ApiCall.OfWeb(command.Program, command.Args, text => Known(text, command), file => Taken(file, command)));
                    case "claude":
                        return ClaudeReason(args, machine);
                    // git's own programs by their full names: git-push is git push.
                    case var program when program.StartsWith("git-", StringComparison.Ordinal):
                        return GitReason([program["git-".Length..], .. args], command.Folder, depth);
                }
                if (QueueScript(command, args) is ["enqueue" or "ready", ..] queued)
                {
                    return Merge($"`mq.sh {queued[0]}`");
                }
            }
            return depth < Deepest && ScriptOf(command, args) is var (script, powershell) ? Read(script, command.Lost ? command.Folder + Unknown : command.Folder, powershell, depth + 1) : null;
        }

        // The words given to the script of the merge-queue skill where it is installed (UserSkills), run by its path or by a shell; none for any other command.
        private static List<string> QueueScript(Command command, List<string> args)
        {
            var words = Shells.Contains(command.Program) ? args.SkipWhile(a => a.StartsWith('-')).ToList() : [command.Run[0], .. args];
            return words is [var script, .. var rest] && Name(script) == "mq.sh" && Resolve(command.Folder, script).Replace('\\', '/').EndsWith("/skills/merge-queue/mq.sh", StringComparison.OrdinalIgnoreCase) ? rest : [];
        }

        /// <summary>The text that <paramref name="command"/> has a shell run, and whether that shell is PowerShell; null when it runs none, or one that is not in the line.</summary>
        private (string Text, bool PowerShell)? ScriptOf(Command command, List<string> args)
        {
            switch (command.Program)
            {
                case var shell when Shells.Contains(shell):
                    // With no -c and no script named, a shell runs what comes on its stdin: bash <<'EOF', echo ... | sh, bash -s.
                    return ShellScript(args) is { } script ? (script, false)
                        : !args.Contains("-s") && args.Find(a => !a.StartsWith('-')) is { } file ? Made(file, command)
                        : Input(command) is { } fed ? (fed, false) : null;
                case "pwsh" or "powershell":
                    return (EncodedPowerShell(args) ?? NestedPowerShell(args)) is { } nested ? (nested == "-" ? Input(command) ?? "" : nested, true)
                        : args.Find(a => a.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) is { } named ? Made(named, command) : null;
                case "source" or "." when args.Count > 0:
                    return Made(args[0], command);
                case "iex" or "invoke-expression" when command.PowerShell:
                    return (args.Count > 0 ? string.Join(' ', args.SkipWhile(a => a.StartsWith('-'))) : Input(command)) is { } expression ? (expression, true) : null;
                case "eval" when !command.PowerShell && args.Count > 0:
                    return (string.Join(' ', args), false);
                // cmd's quotes are read as PowerShell reads them: a backslash is a path's there too. Git Bash writes the switch as //c.
                case "cmd" when args.FindIndex(a => a.ToLowerInvariant() is "/c" or "//c" or "/k" or "//k") is >= 0 and var at:
                    return (string.Join(' ', args.Skip(at + 1)), true);
                default:
                    return command.Run[0].AsSpan().ContainsAny('/', '\\') ? Made(command.Run[0], command) : null;
            }
        }

        // The text of a script that this very line wrote before it runs it. One that was there already is not read: what it does hangs on what it is told.
        private (string Text, bool PowerShell)? Made(string file, Command command) =>
            _files.Count > 0 && _files.GetValueOrDefault(PathOf(file, command)) is { } text ? (text, file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) : null;

        // pwsh -EncodedCommand's script, by any start of the flag's name: base64 of UTF-16 text.
        private static string? EncodedPowerShell(List<string> args)
        {
            var at = args.FindIndex(a => a.Length > 1 && a[0] == '-' && a[1..].ToLowerInvariant() is var flag && (flag == "ec" || "encodedcommand".StartsWith(flag, StringComparison.Ordinal)));
            if (at < 0 || at + 1 >= args.Count)
            {
                return null;
            }
            try
            {
                return Encoding.Unicode.GetString(Convert.FromBase64String(args[at + 1]));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        // At the end of a folder: the line went on from there to one it does not say.
        private const char Unknown = '\u0001';

        private void Move(Command command, List<string> dirs, ref string folder)
        {
            // cmd's cd /d takes its switch for no folder.
            var target = command.Args.FirstOrDefault(a => !a.Text.StartsWith('-') && !(command.PowerShell && a.Text.Equals("/d", StringComparison.OrdinalIgnoreCase)));
            var to = target is null ? null : places is null ? target.Text : Expanded(target.Text, command.PowerShell)[0];
            // cd - and cd "$(mktemp -d)".
            var unknown = target?.Word.Subs.Count > 0 || command.Args is [{ Text: "-" }];
            // bash's cd with nothing after it goes home.
            if (places is not null && !command.PowerShell && command is { Program: "cd", Args.Count: 0 })
            {
                to = places.Home;
            }
            string Go(string from, string path)
            {
                var lost = places is not null && (unknown || from.EndsWith(Unknown) && !places.Rooted(path));
                var there = places?.Resolve(from.TrimEnd(Unknown), path) ?? Resolve(from, path);
                return lost ? there + Unknown : there;
            }
            switch (command.Program)
            {
                case "popd" or "pop-location" when dirs.Count > 0:
                    folder = dirs[^1];
                    dirs.RemoveAt(dirs.Count - 1);
                    break;
                case "pushd" or "push-location" when to is not null:
                    dirs.Add(folder);
                    folder = Go(folder, to);
                    break;
                case "cd" or "chdir" or "set-location" or "sl" when to is not null:
                    folder = Go(folder, to);
                    break;
                case "cd" or "chdir" or "set-location" or "sl" when unknown && places is not null:
                    folder = folder.TrimEnd(Unknown) + Unknown;
                    break;
            }
        }

        private Command CommandOf(ShellPart part, Command? before, string folder, bool powershell)
        {
            // A redirection's file is no word of the command.
            var own = part.Words.Where((w, i) => w.Operator is null && (i == 0 || part.Words[i - 1].Operator is null)).ToList();
            var texts = own.ConvertAll(w => w.Text);
            // The variable that PowerShell's $x = ... sets is named there, not read.
            var words = own.SelectMany((w, i) => powershell && PowerShellAssignment(texts, i) is not null ? new[] { new Arg(w.Text, w) } : Args(w, powershell)).ToList();
            var run = Strip(words.ConvertAll(w => w.Text), powershell);
            // The head of PowerShell's foreach ($f in <command>): what stands after in is a command of its own.
            if (powershell && own is [{ Text: ['$', ..] }, { Text: var keyword }, _, ..] && keyword.Equals("in", StringComparison.OrdinalIgnoreCase))
            {
                run = Strip(words.Skip(2).Select(w => w.Text).ToList(), powershell);
            }
            while (run.Count > 1 && Runners.Contains(Name(run[0])))
            {
                run = Strip([.. run.Skip(1).SkipWhile(w => w.StartsWith('-'))], powershell);
            }
            var command = new Command(part, words, run, before, folder, powershell);
            // The program that $(which gh) finds, or PowerShell's & (Get-Command gh).Source.
            return run is ["" or ".Source" or ".Path", ..] && words[^run.Count].Word.Subs is [var named] && Printed(named, command) is { } program ? command with { Run = [program, .. run[1..]] } : command;
        }

        // Programs that only run another one, beside the wrappers that Strip takes off for every reader of a line.
        private static readonly string[] Runners = ["winpty", "stdbuf", "setsid", "unbuffer", "ionice", "doas", "busybox"];

        // One word is several where bash splits an unquoted variable: gh $ARGS.
        private IEnumerable<Arg> Args(ShellWord word, bool powershell)
        {
            var text = Filled(word, powershell);
            return !powershell && word.Code == word.Text && word.Text.StartsWith('$') && word.Subs.Count == 0
                ? text.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(t => new Arg(t, word))
                : [new Arg(text, word)];
        }

        // $NAME, ${NAME} and ${NAME:-word}; in PowerShell $name, ${name} and $env:NAME.
        [GeneratedRegex(@"\$(?:(?<name>(?:env:)?[A-Za-z_]\w*)|\{(?<name>(?:env:)?[A-Za-z_]\w*)(?::?[-=](?<or>[^{}]*))?\})", RegexOptions.IgnoreCase)]
        private static partial Regex Variable();

        // bash's names tell cases apart and are the environment's too; PowerShell's own do not, and stand beside it.
        private static string Key(string name, bool powershell) =>
            !powershell ? name : name.StartsWith("env:", StringComparison.OrdinalIgnoreCase) ? name["env:".Length..].ToUpperInvariant() : "$" + name.ToLowerInvariant();

        private string Filled(ShellWord word, bool powershell) =>
            Variable().Replace(word.Text, m => word.Literals.Contains(m.Index) ? m.Value
                : _values.TryGetValue(Key(m.Groups["name"].Value, powershell), out var value) ? value
                : m.Groups["or"].Success ? m.Groups["or"].Value
                : m.Value);

        /// <summary>
        /// The text of <paramref name="arg"/> with what its substitutions print, as far as it can be read here; null when nothing is left of it but variables this line does not set, or output it does not hold.
        /// </summary>
        private string? Known(Arg arg, Command command) => Said(arg.Text + string.Concat(arg.Word.Subs.Select(sub => Printed(sub, command))));

        // What a shell fills in by itself: a variable of any kind, with what is taken from it (${x#y}, $args[0], $q.Text), and what a function or a script was given ($1, $@).
        [GeneratedRegex(@"\$(?:\{[^{}]*\}|(?:env:)?\w+(?:\[[^\]]*\]|\.\w+)*|[@*#?$!-])", RegexOptions.IgnoreCase)]
        private static partial Regex FilledIn();

        // A text that says something beside what is filled in; null for one that does not.
        private static string? Said(string? text) => text is not null && FilledIn().Replace(text, "").Any(char.IsLetterOrDigit) ? text : null;

        // What the last command of a substitution prints.
        private string? Printed(List<ShellPart> parts, Command command)
        {
            Command? last = null;
            foreach (var part in parts)
            {
                last = CommandOf(part, last, command.Folder, command.PowerShell);
            }
            return last is null ? null : Output(last);
        }

        /// <summary>What <paramref name="command"/> prints, where its own words say it or a file that can be read here holds it; null when that cannot be told.</summary>
        private string? Output(Command command)
        {
            // A string, or a variable, on its own is a value in PowerShell, and $q = 'text' gives it to $q.
            if (command is { PowerShell: true, Run: [var value], Part.Called: false, Words: [.., var word] } && (word.Word.Code.Length == 0 || word.Word.Code[0] == '$'))
            {
                return Known(word with { Text = value }, command);
            }
            switch (command.Program)
            {
                case "which" or "where" or "get-command" or "gcm" when command.Args.FindLast(a => !a.Text.StartsWith('-')) is { } found:
                    return found.Text;
                // command -v gh, whose first words are a wrapper's.
                case not "" when command.Words is [{ Text: "command" }, { Text: "-v" or "-V" }, _]:
                    return command.Run[0];
                case "echo" or "printf" or "write-output" or "write":
                    var words = command.Args.SkipWhile(a => a.Text is "-n" or "-e" or "-E" or "--").ToList();
                    if (command.Program == "printf" && words is [{ Text: var format }, _, ..] && PlainFormat().IsMatch(format))
                    {
                        words.RemoveAt(0);
                    }
                    return Said(string.Join(' ', words.Select(w => Known(w, command) ?? w.Text)));
                // bash's $(< file), which has no program.
                case "" when command is { PowerShell: false, Words: [] }:
                    return Input(command);
                case "cat" or "type" or "get-content" or "gc":
                    var files = FileWords(command).ConvertAll(a => Taken(a, command));
                    return files.Count == 0 ? Input(command) : files.Contains(null) ? null : string.Concat(files);
                default:
                    return null;
            }
        }

        // printf's format when it only passes on what follows it.
        [GeneratedRegex(@"^(%s|%b|\\n|\s)+$")]
        private static partial Regex PlainFormat();

        // The words of a command that name its files: neither a switch nor the encoding that PowerShell's -Encoding takes.
        private static List<Arg> FileWords(Command command) =>
            command.Args.Where((a, i) => (a.Text == "-" || !a.Text.StartsWith('-')) && (i == 0 || !command.Args[i - 1].Text.StartsWith("-enc", StringComparison.OrdinalIgnoreCase))).ToList();

        /// <summary>What <paramref name="command"/> gets on its stdin, where a heredoc, a file or the command before it says so; null when that cannot be told.</summary>
        private string? Input(Command command)
        {
            if (command.Part.Heredocs is [.., var heredoc])
            {
                return Filled(heredoc.Body, powershell: false);
            }
            var words = command.Part.Words;
            for (var i = words.Count - 2; i >= 0; i--)
            {
                if (words[i].Operator is "<" or "<<<" && words[i + 1].Operator is null)
                {
                    var given = new Arg(Filled(words[i + 1], command.PowerShell), words[i + 1]);
                    return words[i].Operator == "<" ? TextOf(given, command) : Known(given, command);
                }
            }
            return command.Part.Piped && command.Before is { } source ? Output(source) : null;
        }

        // What a program takes from a file named on its line, where - is its stdin.
        private string? Taken(Arg file, Command command) => file.Text is "-" or "/dev/stdin" ? Input(command) : TextOf(file, command);

        /// <summary>The text of the file that <paramref name="file"/> names, as this line wrote it or as it stands; null when it cannot be read here.</summary>
        private string? TextOf(Arg file, Command command)
        {
            var path = PathOf(file.Text, command);
            if (file.Word.Subs.Count > 0 || _files.TryGetValue(path, out var written) && written is null)
            {
                return null;
            }
            // Reading a file that is online only downloads it, and the guard is not the one to do that.
            if (written is null && places?.UnderOneDrive(path) == true)
            {
                return null;
            }
            try
            {
                // Only a file with a text in it: a pipe or a device has no length, and waiting for one, or for another machine's share, would hold the answer up.
                return written ?? (!path.StartsWith(@"\\", StringComparison.Ordinal) && new FileInfo(path) is { Exists: true, Length: > 0 and <= LargestFile } ? File.ReadAllText(path) : null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        // The folders a script names by the environment, which are the same for every program of this user.
        private static readonly string[] FolderVariables = ["TEMP", "TMP", "TMPDIR", "USERPROFILE", "LOCALAPPDATA", "APPDATA"];

        // Git Bash's /tmp is the user's temp folder, which a path of Windows' own does not say.
        private string PathOf(string file, Command command)
        {
            file = Variable().Replace(file, m => Key(m.Groups["name"].Value, command.PowerShell) is var named && named == "CLAUDE_JOB_DIR" ? jobFolder ?? m.Value
                : FolderVariables.Contains(named) && Environment.GetEnvironmentVariable(named) is { Length: > 0 } folder ? folder : m.Value);
            return Resolve(command.Folder, OperatingSystem.IsWindows() && !command.PowerShell && file.StartsWith("/tmp/", StringComparison.Ordinal) ? Path.Combine(Path.GetTempPath(), file["/tmp/".Length..]) : file);
        }

        [GeneratedRegex(@"^(?<name>\$?\{?(?:env:)?[A-Za-z_]\w*)\}?(?<more>\+)?=(?<value>.*)$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
        private static partial Regex Assignment();

        // A value that is a place and nothing else, in every spelling: ~, /, $HOME, ${env:USERPROFILE}, $env:OneDrive, with slashes or a wildcard after it.
        [GeneratedRegex(@"^(?:~|[/\\]|\$\{?(?:env:)?(?:HOME|USERPROFILE|OneDrive(?:Consumer|Commercial)?)\}?)[/\\*.]*$", RegexOptions.IgnoreCase)]
        private static partial Regex PlaceAlone();

        // The most that a path with variables of several words is read as.
        private const int MostReadings = 64;

        /// <summary>The readings of <paramref name="path"/> with what <see cref="_held"/> knows of its variables put in: one, unless a loop gives a variable several words.</summary>
        private List<string> Expanded(string path, bool powershell)
        {
            List<string> all = [path];
            // From the right, so the places of the ones still to come stay where they are.
            foreach (var found in Variable().Matches(path).Reverse())
            {
                if (_held.TryGetValue(Key(found.Groups["name"].Value, powershell), out var values))
                {
                    all = values.SelectMany(v => all.Select(p => p[..found.Index] + v + p[(found.Index + found.Length)..])).Take(MostReadings).ToList();
                }
            }
            return all;
        }

        /// <summary>Gives the variable of a <c>for</c> or <c>foreach</c> the words that it goes over, for the search rule.</summary>
        private void KeepLoop(Command command)
        {
            string name;
            IEnumerable<Arg> items;
            if (command.PowerShell)
            {
                // foreach ($d in $HOME, 'src'). A command after in starts with a bare word, and is read as one (CommandOf).
                if (command.Words is not [{ Word.Text: ['$', .. var variable] }, { Text: var keyword }, var first, ..]
                    || !keyword.Equals("in", StringComparison.OrdinalIgnoreCase) || first.Word.Code is not ("" or ['$', ..]))
                {
                    return;
                }
                (name, items) = (Key(variable, powershell: true), command.Words.Skip(2));
            }
            else
            {
                var words = command.Words.SkipWhile(w => w.Text is "do" or "then" or "else" or "{" or "!").ToList();
                if (words is not [{ Text: "for" or "select" }, { Text: var variable }, { Text: "in" }, ..])
                {
                    return;
                }
                (name, items) = (variable, words.Skip(3));
            }
            var values = items.Where(a => a.Word.Subs.Count == 0)
                .SelectMany(a => command.PowerShell ? a.Text.Split(',', StringSplitOptions.RemoveEmptyEntries) : [a.Text])
                .SelectMany(text => Expanded(text, command.PowerShell)).Take(MostReadings).ToList();
            _values.Remove(name);
            _held.Remove(name);
            if (values.Count > 0)
            {
                _held[name] = values;
            }
        }

        /// <summary>Notes what <paramref name="command"/> leaves for the ones after it: the variables it sets, and the files it writes.</summary>
        private void Keep(Command command)
        {
            KeepLoop(command);
            if (command.PowerShell)
            {
                // $q = ..., whose words the variable and the = are, or $q=..., one word.
                if (command.Words is [{ Text: ['$', ..] } first, ..] and [_, .. var rest]
                    && Assignment().Match(first.Text + (rest is [{ Text: "=" or "+=" } sign, ..] ? sign.Text : "")) is { Success: true } given)
                {
                    Set(Key(given.Groups["name"].Value.TrimStart('$', '{'), powershell: true), command.Run.Count == 0 ? null : Output(command), given.Groups["more"].Success,
                        command.Run is [var alone] ? alone : null, powershell: true);
                }
            }
            else if (command.Program == "read" && command.Args is [.., { Text: var into }])
            {
                Set(into, Input(command)?.TrimEnd('\n'));
            }
            else
            {
                foreach (var arg in command.Run.Count == 0 || command.Run[0].Contains("+=") ? command.Words : command.Program is "export" or "declare" or "local" or "readonly" or "typeset" ? command.Args : [])
                {
                    if (Assignment().Match(arg.Text) is { Success: true } given)
                    {
                        Set(given.Groups["name"].Value, Known(arg with { Text = given.Groups["value"].Value }, command), given.Groups["more"].Success,
                            arg.Word.Subs.Count == 0 ? given.Groups["value"].Value : null);
                    }
                }
            }

            var words = command.Part.Words;
            for (var i = 0; i + 1 < words.Count; i++)
            {
                if (words[i].Operator is ">" or ">>" && words[i + 1].Operator is null)
                {
                    Write(new Arg(Filled(words[i + 1], command.PowerShell), words[i + 1]), Output(command), append: words[i].Operator == ">>", command);
                }
            }
            switch (command.Program)
            {
                case "tee" or "tee-object":
                    FileWords(command).ForEach(file => Write(file, Input(command), append: command.Args.Any(a => a.Text is "-a" or "--append" or "-Append"), command));
                    break;
                case "set-content" or "add-content" or "out-file" or "sc" when FileWords(command) is [var file, .. var rest]:
                    Write(file, rest is [var value, ..] ? Known(value, command) : Input(command), append: command.Program == "add-content" || command.Args.Any(a => a.Text == "-Append"), command);
                    break;
            }
        }

        // <raw> is the value as the line wrote it, for a place that <value> (which the merge rule reads) does not keep.
        private void Set(string name, string? value, bool more = false, string? raw = null, bool powershell = false)
        {
            var held = value is null && raw is not null ? Expanded(raw, powershell).Where(v => PlaceAlone().IsMatch(v)).ToList() : [];
            _held.Remove(name);
            if (held.Count > 0)
            {
                _held[name] = held;
            }
            if (value is null)
            {
                _values.Remove(name);
            }
            else
            {
                _values[name] = more ? _values.GetValueOrDefault(name) + value : value;
            }
        }

        private void Write(Arg file, string? text, bool append, Command command)
        {
            if (file.Word.Subs.Count == 0)
            {
                _files[PathOf(file.Text, command)] = !append || text is null ? text : $"{TextOf(file, command)}\n{text}";
            }
        }

        // bash's other substitution, ${ command; }, which the trace keeps as the word's own text.
        [GeneratedRegex(@"\$\{[\s|](?<run>[^}]*)\}")]
        private static partial Regex BraceSubstitution();

        private static IEnumerable<List<ShellPart>> InBraces(ShellWord word, bool powershell) =>
            powershell ? [] : BraceSubstitution().Matches(word.Text).Where(m => !word.Literals.Contains(m.Index)).Select(m => Trace(m.Groups["run"].Value, powershell, n => n));

        // The commands of each $( ... ) in the body of a heredoc that the shell fills in. Backticks are left out: the trace no longer says which of them were escaped, as a Markdown body's are.
        private static IEnumerable<List<ShellPart>> Substitutions(ShellHeredoc heredoc)
        {
            var body = heredoc.Body.Text;
            for (var at = body.IndexOf("$(", StringComparison.Ordinal); at >= 0; at = body.IndexOf("$(", at + 1, StringComparison.Ordinal))
            {
                if (!heredoc.Body.Literals.Contains(at) && SubstitutionEnd(body, at + 2, powershell: false) is >= 0 and var end)
                {
                    yield return Trace(body[(at + 2)..end], powershell: false, n => n);
                }
            }
        }

        // git's answer in <folder>, asked once for one line; null when it has none, or when its answers have taken their time already (GitPatience).
        private string? Ask(string folder, IReadOnlyList<string> args)
        {
            var key = $"{folder}\0{string.Join('\0', args)}";
            if (_answers.TryGetValue(key, out var answer) || _asking.Elapsed >= GitPatience)
            {
                return answer;
            }
            _asking.Start();
            try
            {
                return _answers[key] = git(folder, args);
            }
            finally
            {
                _asking.Stop();
            }
        }
    }
}
