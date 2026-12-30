using System.Text.RegularExpressions;

namespace Pilot.Node;

// The search rule (#2256), for shell lines here and for Grep, Glob and Read in MergeGuard.SearchTools.cs: a recursive search that starts too wide, and any search of contents or unfiltered recursive listing under OneDrive, where
// opening a file that is online only downloads it. It holds for every session on the machine, the person's own included.
public static partial class MergeGuard
{
    private const string AskFirst = "If you do not know the folder, ask the person; do not search wider. ";

    /// <summary>A recursive search that starts at <paramref name="place"/>, which <paramref name="kind"/> names (<see cref="SearchPlaces.Wide"/>).</summary>
    internal static string WideReason(string what, string place, string kind, bool contents, bool oneDrive, bool powershell) =>
        $"{what} starts at {kind} (`{place}`): a search that wide takes very long, and under OneDrive it downloads files that are online only. " +
        (oneDrive ? OneDriveWay(powershell) : $"Search the closest subfolder that can hold the thing and name the extension: `{Closer(contents, powershell)}`. ") + AskFirst + NothingRan;

    /// <summary>A search of contents under OneDrive.</summary>
    internal static string ContentsReason(string what, string place, bool powershell) =>
        $"{what} reads files under OneDrive (`{place}`), and reading any part of a file that is online only downloads it. " + OneDriveWay(powershell) + AskFirst + NothingRan;

    /// <summary>A recursive listing under OneDrive that names no file extension.</summary>
    internal static string ListingReason(string what, string place, bool powershell) =>
        $"{what} lists everything under a OneDrive folder (`{place}`) without naming a file extension. " + OneDriveWay(powershell) + AskFirst + NothingRan;

    private static string Closer(bool contents, bool powershell) =>
        contents
            ? powershell ? "Get-ChildItem -LiteralPath <subfolder> -Recurse -Filter *.<ext> -File | Select-String <pattern>" : "rg <pattern> <subfolder> -g '*.<ext>'"
            : powershell ? "Get-ChildItem -LiteralPath <subfolder> -Recurse -Filter *.<ext> -File" : "find <subfolder> -name '*.<ext>'";

    private static string OneDriveWay(bool powershell)
    {
        const string listing = "Get-ChildItem -LiteralPath <subfolder> -Filter *.<ext> -File | Where-Object { -not ([int]$_.Attributes -band 0x400000) }";
        var command = powershell ? listing : $"pwsh -NoProfile -Command '{listing}'";
        return $"List the names in the closest subfolder first, leaving out the files that are online only: `{command}`. Then open only the files you mean, one by one. ";
    }

    // What a command searches: <Paths> as written (none for a search of its stdin), whether it goes into subfolders, whether it opens files, whether it
    // names an extension, and whether it has another program open the files that it finds.
    private sealed record Scan(string What, IReadOnlyList<string> Paths, bool Recursive, bool Contents, bool Named = false, bool ReadsFound = false);

    // A word of a command: <Unknown> when a substitution makes it, so what it names is not known.
    private sealed record Word(string Text, bool Unknown);

    // The programs that open the files that a listing hands them (-exec, xargs, a PowerShell pipe). Any other is not seen.
    private static readonly string[] Readers =
    [
        "grep", "egrep", "fgrep", "rg", "findstr", "select-string", "sls", "cat", "head", "tail", "wc", "strings", "file", "md5sum", "sha1sum", "sha256sum",
        "7z", "7za", "unzip", "zipinfo", "tar", "exiftool", "get-content", "gc", "type", "get-filehash",
    ];

    private static bool Reads(string program) => Readers.Contains(Name(program).ToLowerInvariant());

    // The folder that a path with a wildcard starts at, and the rest of it: ~/a/*/b.cr3 starts at ~/a.
    private static (string Start, string Pattern) BeforeWildcard(string path)
    {
        var wild = path.IndexOfAny(['*', '?', '[']);
        if (wild < 0)
        {
            return (path, path);
        }
        var cut = path.LastIndexOfAny(['/', '\\'], wild);
        return (cut < 0 ? "." : path[..(cut + 1)], path[(cut + 1)..]);
    }

    // Whether the pattern of a file name names an extension: *.cr3 does, * and *.* do not.
    private static bool NamesExtension(string? pattern)
    {
        if (pattern is null)
        {
            return false;
        }
        var leaf = pattern[(pattern.LastIndexOfAny(['/', '\\']) + 1)..];
        var dot = leaf.LastIndexOf('.');
        return dot >= 0 && !leaf[(dot + 1)..].Contains('*') && leaf[(dot + 1)..].Any(char.IsLetterOrDigit);
    }

    private sealed partial class Reader
    {
        // An error of the rule's own lets the command go on, and the other rules still judge it.
        private string? SearchReason(Command command, SearchPlaces places)
        {
            try
            {
                return Judged(command, places);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Each reading of <path> as a full path, from the folder of <command>, with what stands after a wildcard; none for a relative one where that folder is not known.
        private IEnumerable<(string Full, string Pattern)> At(Command command, string path, SearchPlaces places) =>
            Expanded(path, command.PowerShell)
                .Where(reading => !command.Lost || places.Rooted(reading))
                .Select(BeforeWildcard)
                .Select(cut => (places.Resolve(command.Folder, cut.Start), cut.Pattern));

        private string? Judged(Command command, SearchPlaces places)
        {
            var scan = ScanOf(command);
            var powershell = command.PowerShell;
            var xargs = command.Words.SkipLast(command.Run.Count).Any(w => Name(w.Text) == "xargs");
            if (scan is null)
            {
                // find ... | xargs 7z l, Get-ChildItem ... | Get-Content.
                return (xargs || powershell && command.Part.Piped) && Reads(command.Program) ? HandedOn(command, $"`{command.Program}`", places) : null;
            }

            foreach (var (full, rest) in scan.Paths.SelectMany(path => At(command, path, places)))
            {
                var under = places.UnderOneDrive(full);
                if (scan.Recursive && places.Wide(full) is { } kind)
                {
                    return WideReason(scan.What, full, kind, scan.Contents, under, powershell);
                }
                if (under && (scan.Contents || scan.ReadsFound))
                {
                    return ContentsReason(scan.What, full, powershell);
                }
                if (under && scan.Recursive && !scan.Named && !NamesExtension(rest))
                {
                    return ListingReason(scan.What, full, powershell);
                }
            }
            if (!scan.Contents)
            {
                return null;
            }
            // grep x < file
            var words = command.Part.Words;
            for (var i = 0; i + 1 < words.Count; i++)
            {
                if (words[i].Operator != "<")
                {
                    continue;
                }
                foreach (var (given, _) in At(command, words[i + 1].Text, places))
                {
                    if (places.UnderOneDrive(given))
                    {
                        return ContentsReason(scan.What, given, powershell);
                    }
                }
            }
            // The files that a listing hands on: find ... | xargs grep, Get-ChildItem ... | Select-String.
            return xargs || powershell && command.Program is "select-string" or "sls" ? HandedOn(command, scan.What, places) : null;
        }

        // Why <command> may not open what the listing before it hands on; null when no listing does, or none under OneDrive.
        private string? HandedOn(Command command, string what, SearchPlaces places)
        {
            if (Listing(command) is not var (listing, source))
            {
                return null;
            }
            foreach (var (full, _) in listing.Paths.SelectMany(path => At(source, path, places)))
            {
                if (places.UnderOneDrive(full))
                {
                    return ContentsReason(what, full, command.PowerShell);
                }
            }
            return null;
        }

        // The listing whose output reaches <command> through pipes, passing over what only filters it and the commands of its script blocks.
        private static (Scan Listing, Command Source)? Listing(Command command)
        {
            if (!command.Part.Piped)
            {
                return null;
            }
            for (var at = command.Before; at is not null; at = at.Before)
            {
                if (at.Part.Scopes.Count > command.Part.Scopes.Count)
                {
                    continue;
                }
                if (ScanOf(at) is { Contents: false } listing)
                {
                    return (listing, at);
                }
                if (!at.Part.Piped)
                {
                    break;
                }
            }
            return null;
        }

        private static Scan? ScanOf(Command command)
        {
            var words = command.Args.ConvertAll(a => WordOf(a, command.PowerShell));
            var piped = command.Part.Piped || command.Part.Heredocs.Count > 0 || command.Part.Words.Any(w => w.Operator is "<" or "<<<");
            var xargs = command.Words.SkipLast(command.Run.Count).Any(w => Name(w.Text) == "xargs");
            var powershell = command.PowerShell;
            return command.Program switch
            {
                "find" => FindScan(words, powershell),
                "get-childitem" or "gci" => ChildItemScan(words, piped),
                "ls" or "dir" when powershell => CmdSwitches(words).Contains("s") ? CmdDirScan(words) : ChildItemScan(words, piped),
                "ls" or "dir" => LsScan(words),
                "grep" or "egrep" or "fgrep" => GrepScan(command.Program, words, xargs),
                "rg" => RgScan(words, piped, xargs),
                "fd" or "fdfind" => FdScan(words),
                "select-string" or "sls" => SelectStringScan(words),
                "findstr" => FindstrScan(words, piped || xargs),
                _ => null,
            };
        }

        // PowerShell's "$($env:USERPROFILE)" and ($HOME), a variable alone in a substitution, are that variable.
        private static Word WordOf(Arg arg, bool powershell) =>
            powershell && arg is { Text: "", Word.Subs: [[{ Words: [{ Text: ['$', ..] variable }] }]] } ? new(variable, false) : new(arg.Text, arg.Word.Subs.Count > 0);

        private static List<string> Known(IEnumerable<Word> words) => words.Where(w => !w.Unknown).Select(w => w.Text).ToList();

        // The paths of a search that names none: the folder it runs in.
        private static List<string> OrHere(List<Word> given) => given.Count == 0 ? ["."] : Known(given);

        private static Scan? FindScan(List<Word> args, bool powershell)
        {
            if (args.Any(a => a.Text is "--version" or "--help" or "-version" or "-help"))
            {
                return null;
            }
            // Windows' own find.exe, whose switches these are, goes into no folder.
            if (powershell && args.Any(a => a.Text.ToLowerInvariant() is "/c" or "/i" or "/v" or "/n" or "/off" or "/offline"))
            {
                return null;
            }
            var i = 0;
            while (i < args.Count && (args[i].Text is "-H" or "-L" or "-P" or "-D" || args[i].Text.StartsWith("-O", StringComparison.Ordinal)))
            {
                i += args[i].Text == "-D" ? 2 : 1;
            }
            var starts = new List<Word>();
            for (; i < args.Count && !(args[i].Text.StartsWith('-') || args[i].Text is "(" or ")" or "!" or ","); i++)
            {
                starts.Add(args[i]);
            }
            var recursive = true;
            var named = false;
            var reads = false;
            for (; i < args.Count; i++)
            {
                var next = i + 1 < args.Count ? args[i + 1].Text : null;
                switch (args[i].Text)
                {
                    case "-maxdepth":
                        recursive = next is not ("0" or "1");
                        break;
                    case "-name" or "-iname" when !(i > 0 && args[i - 1].Text is "!" or "-not"):
                        named |= NamesExtension(next);
                        break;
                    case "-exec" or "-execdir" or "-ok" or "-okdir" when next is not null:
                        reads |= Reads(next);
                        break;
                }
            }
            return new Scan("`find`", OrHere(starts), recursive, Contents: false, named, reads);
        }

        // Get-ChildItem's parameters: the order is what a start that fits more than one is taken as (-r is -Recurse).
        private static readonly string[] ChildItemSwitches = ["recurse", "file", "force", "directory", "hidden", "name", "readonly", "system", "followsymlink", "verbose", "debug"];

        private static readonly string[] ChildItemValues =
            ["path", "literalpath", "filter", "include", "exclude", "depth", "attributes", "erroraction", "errorvariable", "outvariable", "outbuffer", "warningaction", "warningvariable", "informationaction", "informationvariable", "pipelinevariable", "progressaction"];

        private static readonly Dictionary<string, string> ParameterAliases = new(StringComparer.Ordinal)
        {
            ["s"] = "recurse", ["lp"] = "literalpath", ["pspath"] = "literalpath", ["ea"] = "erroraction", ["ev"] = "errorvariable",
            ["ov"] = "outvariable", ["ob"] = "outbuffer", ["wa"] = "warningaction", ["wv"] = "warningvariable",
        };

        // The parameters of a PowerShell command by their full names, each with what it is given (a comma list as one word), and the words that stand by position.
        private static (Dictionary<string, List<Word>> Named, List<List<Word>> Positional) Parameters(List<Word> args, string[] switches, string[] values, Dictionary<string, string> aliases)
        {
            var named = new Dictionary<string, List<Word>>(StringComparer.Ordinal);
            var positional = new List<List<Word>>();
            var lists = new List<Word>();
            foreach (var arg in args)
            {
                // a, b is one list.
                if (lists.Count > 0 && (lists[^1].Text.EndsWith(',') || arg.Text.StartsWith(',')))
                {
                    lists[^1] = new(lists[^1].Text + arg.Text, lists[^1].Unknown || arg.Unknown);
                }
                else
                {
                    lists.Add(arg);
                }
            }
            static List<Word> Items(Word word) => word.Text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => word with { Text = t }).DefaultIfEmpty(word).ToList();
            for (var i = 0; i < lists.Count; i++)
            {
                var text = lists[i].Text;
                if (text.Length < 2 || text[0] != '-' || !char.IsAsciiLetter(text[1]))
                {
                    positional.Add(Items(lists[i]));
                    continue;
                }
                var colon = text.IndexOf(':');
                var flag = (colon < 0 ? text[1..] : text[1..colon]).ToLowerInvariant();
                var name = aliases.GetValueOrDefault(flag) ?? switches.Concat(values).FirstOrDefault(p => p.StartsWith(flag, StringComparison.Ordinal)) ?? flag;
                var given = colon >= 0 ? lists[i] with { Text = text[(colon + 1)..] }
                    : values.Contains(name) && i + 1 < lists.Count ? lists[++i]
                    : null;
                named[name] = given is null ? [] : Items(given);
            }
            return (named, positional);
        }

        private static Scan ChildItemScan(List<Word> args, bool piped)
        {
            var (named, positional) = Parameters(args, ChildItemSwitches, ChildItemValues, ParameterAliases);
            var paths = new List<Word>();
            paths.AddRange(named.GetValueOrDefault("path") ?? []);
            paths.AddRange(named.GetValueOrDefault("literalpath") ?? []);
            var at = 0;
            if (paths.Count == 0 && positional.Count > 0)
            {
                paths.AddRange(positional[at++]);
            }
            var filters = new List<Word>();
            filters.AddRange(named.GetValueOrDefault("filter") ?? (at < positional.Count ? positional[at] : []));
            filters.AddRange(named.GetValueOrDefault("include") ?? []);
            var recursive = named.TryGetValue("recurse", out var recurse) && recurse is not [{ Text: "$false" }]
                || named.TryGetValue("depth", out var depth) && depth is not [{ Text: "0" }];
            // With no path of its own, what comes down the pipe says where.
            var starts = paths.Count == 0 && piped ? [] : OrHere(paths);
            return new Scan(recursive ? "`Get-ChildItem -Recurse`" : "`Get-ChildItem`", starts, recursive, Contents: false, filters.Any(f => NamesExtension(f.Text)));
        }

        // cmd's switches, /s and the like (//s from Git Bash), which a path that starts with / is not.
        [GeneratedRegex(@"^//?(?<name>[A-Za-z?]|off(line)?|[A-Za-z]+:.*)$")]
        private static partial Regex CmdSwitch();

        private static List<string> CmdSwitches(List<Word> args) =>
            args.Select(a => CmdSwitch().Match(a.Text)).Where(m => m.Success).Select(m => m.Groups["name"].Value.ToLowerInvariant()).ToList();

        private static Scan CmdDirScan(List<Word> args)
        {
            var paths = args.Where(a => !CmdSwitch().IsMatch(a.Text) && !a.Text.StartsWith('-')).ToList();
            return new Scan("`dir /s`", OrHere(paths), Recursive: true, Contents: false);
        }

        private static Scan LsScan(List<Word> args)
        {
            var recursive = args.Any(a => a.Text == "--recursive" || a.Text is ['-', not '-', ..] && a.Text.Contains('R'));
            var paths = args.Where(a => !a.Text.StartsWith('-')).ToList();
            return new Scan(recursive ? "`ls -R`" : "`ls`", OrHere(paths), recursive, Contents: false);
        }

        // The flags of a program that takes a value, and what is left of its words: flags by name with their values (null for a switch), and the rest in order.
        private static (List<(string Flag, string? Value)> Flags, List<Word> Operands) Options(List<Word> args, string shortValued, string[] longValued)
        {
            var flags = new List<(string, string?)>();
            var rest = new List<Word>();
            for (var i = 0; i < args.Count; i++)
            {
                var text = args[i].Text;
                if (text == "--")
                {
                    rest.AddRange(args.Skip(i + 1));
                    break;
                }
                if (text.StartsWith("--", StringComparison.Ordinal))
                {
                    var eq = text.IndexOf('=');
                    var name = eq < 0 ? text[2..] : text[2..eq];
                    flags.Add((name, eq >= 0 ? text[(eq + 1)..] : longValued.Contains(name) && i + 1 < args.Count ? args[++i].Text : null));
                }
                else if (text is ['-', _, ..])
                {
                    for (var j = 1; j < text.Length; j++)
                    {
                        if (shortValued.Contains(text[j]))
                        {
                            flags.Add((text[j].ToString(), j + 1 < text.Length ? text[(j + 1)..] : i + 1 < args.Count ? args[++i].Text : null));
                            break;
                        }
                        flags.Add((text[j].ToString(), null));
                    }
                }
                else
                {
                    rest.Add(args[i]);
                }
            }
            return (flags, rest);
        }

        private static readonly string[] GrepLong = ["regexp", "file", "max-count", "after-context", "before-context", "context", "directories", "devices", "include", "exclude", "exclude-dir", "exclude-from", "label", "binary-files"];

        private static Scan GrepScan(string program, List<Word> args, bool xargs)
        {
            var (flags, rest) = Options(args, "efmABCdD", GrepLong);
            var recursive = flags.Any(f => f.Flag is "r" or "R" or "recursive" or "dereference-recursive" || f.Flag is "d" or "directories" && f.Value == "recurse");
            var paths = rest.Skip(flags.Any(f => f.Flag is "e" or "f" or "regexp" or "file") ? 0 : 1).Where(w => w.Text != "{}").ToList();
            var starts = paths.Count == 0 ? (recursive && !xargs ? ["."] : new List<string>()) : Known(paths);
            return new Scan(recursive ? $"`{program} -r`" : $"`{program}`", starts, recursive, Contents: true);
        }

        private static readonly string[] RgLong =
        [
            "regexp", "file", "glob", "iglob", "type", "type-not", "type-add", "type-clear", "after-context", "before-context", "context", "max-count", "max-columns", "threads", "max-depth", "maxdepth",
            "encoding", "replace", "max-filesize", "sort", "sortr", "color", "colors", "context-separator", "field-context-separator", "field-match-separator", "path-separator", "pre", "pre-glob", "engine",
            "dfa-size-limit", "regex-size-limit", "ignore-file", "hostname-bin", "hyperlink-format",
        ];

        private static Scan? RgScan(List<Word> args, bool piped, bool xargs)
        {
            var (flags, rest) = Options(args, "efgtTABCmMjdEr", RgLong);
            if (flags.Any(f => f.Flag is "version" or "help" or "type-list" or "V" or "h"))
            {
                return null;
            }
            var files = flags.Any(f => f.Flag == "files");
            var paths = rest.Skip(files || flags.Any(f => f.Flag is "e" or "f" or "regexp" or "file") ? 0 : 1).Where(w => w.Text != "{}").ToList();
            var starts = paths.Count > 0 ? Known(paths) : xargs || piped && !files ? new List<string>() : ["."];
            var recursive = !flags.Any(f => f.Flag is "d" or "max-depth" or "maxdepth" && f.Value is "0" or "1");
            var named = flags.Any(f => f.Flag is "t" or "type" || f.Flag is "g" or "glob" or "iglob" && f.Value is { } glob && !glob.StartsWith('!') && NamesExtension(glob.TrimEnd('}')));
            return new Scan(files ? "`rg --files`" : "`rg`", starts, recursive, Contents: !files, named);
        }

        private static readonly string[] FdLong =
            ["extension", "type", "exclude", "max-depth", "maxdepth", "threads", "color", "size", "owner", "changed-within", "changed-before", "base-directory", "search-path", "min-depth", "exact-depth", "max-results"];

        private static Scan? FdScan(List<Word> args)
        {
            // -x and -X take the rest of the line as the command that opens what is found.
            var exec = args.FindIndex(a => a.Text is "-x" or "-X" or "--exec" or "--exec-batch");
            var reads = exec >= 0 && exec + 1 < args.Count && Reads(args[exec + 1].Text);
            var (flags, rest) = Options(exec < 0 ? args : args[..exec], "etEdjcSo", FdLong);
            if (flags.Any(f => f.Flag is "version" or "help" or "V" or "h"))
            {
                return null;
            }
            var paths = rest.Skip(1).ToList();
            paths.AddRange(flags.Where(f => f.Flag is "search-path" or "base-directory" && f.Value is not null).Select(f => new Word(f.Value ?? ".", false)));
            var recursive = !flags.Any(f => f.Flag is "d" or "max-depth" or "maxdepth" && f.Value is "0" or "1");
            var named = flags.Any(f => f.Flag is "e" or "extension") || flags.Any(f => f.Flag is "g" or "glob") && rest.Count > 0 && NamesExtension(rest[0].Text);
            return new Scan("`fd`", OrHere(paths), recursive, Contents: false, named, reads);
        }

        private static readonly string[] SelectStringSwitches = ["simplematch", "casesensitive", "quiet", "list", "notmatch", "allmatches", "raw", "noemphasis"];
        private static readonly string[] SelectStringValues = ["path", "literalpath", "pattern", "include", "exclude", "context", "encoding", "culture", "inputobject", "erroraction", "errorvariable", "outvariable"];

        private static Scan SelectStringScan(List<Word> args)
        {
            var (named, positional) = Parameters(args, SelectStringSwitches, SelectStringValues, ParameterAliases);
            var paths = new List<Word>();
            paths.AddRange(named.GetValueOrDefault("path") ?? []);
            paths.AddRange(named.GetValueOrDefault("literalpath") ?? []);
            if (paths.Count == 0 && positional.Count > (named.ContainsKey("pattern") ? 0 : 1))
            {
                paths.AddRange(positional[named.ContainsKey("pattern") ? 0 : 1]);
            }
            return new Scan("`Select-String`", Known(paths), Recursive: false, Contents: true);
        }

        private static Scan FindstrScan(List<Word> args, bool piped)
        {
            var switches = CmdSwitches(args);
            var rest = args.Where(a => !CmdSwitch().IsMatch(a.Text)).ToList();
            var paths = rest.Skip(switches.Any(s => s.StartsWith("c:", StringComparison.Ordinal) || s.StartsWith("g:", StringComparison.Ordinal)) ? 0 : 1).ToList();
            var recursive = switches.Contains("s");
            var starts = paths.Count == 0 ? (recursive && !piped ? ["."] : new List<string>()) : Known(paths);
            return new Scan(recursive ? "`findstr /s`" : "`findstr`", starts, recursive, Contents: true);
        }
    }
}
