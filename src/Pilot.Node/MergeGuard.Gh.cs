using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Node.Updates;

namespace Pilot.Node;

public static partial class MergeGuard
{
    /// <summary>What one of gh's own aliases stands for, by its name, read from gh's settings file once and only when it is asked; null for a name that is none.</summary>
    internal static Func<string, string?> GhAliases()
    {
        var read = new Lazy<Dictionary<string, string>>(() =>
        {
            try
            {
                return File.Exists(GhConfigFile()) ? GhAliasesIn(File.ReadAllText(GhConfigFile())) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        });
        return name => read.Value.GetValueOrDefault(name);
    }

    // Where gh keeps its settings (gh help environment, GH_CONFIG_DIR).
    private static string GhConfigFile()
    {
        static string? Variable(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        return Path.Combine(Variable("GH_CONFIG_DIR")
            ?? (Variable("XDG_CONFIG_HOME") is { } config ? Path.Combine(config, "gh")
                : OperatingSystem.IsWindows() && Variable("APPDATA") is { } roaming ? Path.Combine(roaming, "GitHub CLI")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "gh")), "config.yml");
    }

    [GeneratedRegex(@"^(?<indent>[ \t]+)(?:""(?<name>[^""]+)""|'(?<name>[^']+)'|(?<name>[^\s#'""][^:]*?))[ \t]*:(?:[ \t]+(?<value>.*))?$")]
    private static partial Regex AliasLine();

    /// <summary>The aliases in the text of gh's <c>config.yml</c>: the lines set in under <c>aliases:</c>, each a name and what it stands for, plain, quoted or as a block (<c>|-</c>) of the lines after it.</summary>
    internal static Dictionary<string, string> GhAliasesIn(string yaml)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = yaml.ReplaceLineEndings("\n").Split('\n');
        var i = Array.FindIndex(lines, l => l.TrimEnd() == "aliases:") + 1;
        for (; i > 0 && i < lines.Length && lines[i] is "" or [' ' or '\t' or '#', ..]; i++)
        {
            if (AliasLine().Match(lines[i]) is not { Success: true } line)
            {
                continue;
            }
            var value = line.Groups["value"].Value.Trim();
            if (value is ['|' or '>', ..])
            {
                var block = new List<string>();
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || lines[i + 1].Length - lines[i + 1].TrimStart().Length > line.Groups["indent"].Length))
                {
                    block.Add(lines[++i].Trim());
                }
                value = string.Join('\n', block).Trim();
            }
            else if (value is ['\'', .. var single, '\''])
            {
                value = single.Replace("''", "'");
            }
            else if (value is ['"', .. var quoted, '"'])
            {
                value = quoted.Replace("\\\"", "\"").Replace("\\\\", "\\");
            }
            aliases[line.Groups["name"].Value] = value;
        }
        return aliases;
    }

    private static string Writes(string what) =>
        $"A write to the default branch goes through a PR, not around it ({what}). Push a flight branch and merge it through the node: `{Instead}`. {NothingRan}";

    private static string Releases(string what) =>
        $"{what} changes a release of {NodeUpdater.Repo}, which nodes update from. Its workflow makes those, from what is on main; a session leaves them as they are. {NothingRan}";

    // The GraphQL mutations that merge, and those that write a branch.
    [GeneratedRegex(@"\b(?:(?<merges>mergePullRequest|enqueuePullRequest|enablePullRequestAutoMerge|mergeBranch)|(?<writes>createCommitOnBranch|updateRefs?|createRef|deleteRef))\b", RegexOptions.IgnoreCase)]
    private static partial Regex Mutation();

    // What is asked of a repository, by the part of its address that follows the repository.
    private const string RepositoryParts = "pulls|merges|merge-upstream|contents|git|branches|releases";

    // A repository's address in GitHub's REST API, which tells cases apart, and what is asked of it. The repository is owner/name, or one word of a script's ("repos/$REPO/merges", or nothing where a substitution stood)
    // when one of those parts follows right behind it.
    [GeneratedRegex(@"^(?:repos/(?<repo>(?:[^/]*[$%][^/]*)?(?=/(?:" + RepositoryParts + @")(?:/|$))|[^/]*/[^/]*|[^/]*)|repositories/[^/]*)(?:/(?<rest>(?:" + RepositoryParts + @")(?:/.*)?))?$")]
    private static partial Regex RepositoryPath();

    [GeneratedRegex("^(?:" + RepositoryParts + ")$")]
    private static partial Regex RepositoryPart();

    [GeneratedRegex(@"^(?:[a-z][a-z0-9+.-]*://)?[^/]*\.[^/]*/+(?:api/(?:v3/)?)?", RegexOptions.IgnoreCase)]
    private static partial Regex ApiHost();

    // github.com's API and where it takes uploads, or the API of a GitHub of one's own.
    [GeneratedRegex(@"^(?:https?://)?(?:(?:api|uploads)\.github\.com|[^/]+/api/(?:v3|graphql))(?:[/?]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubApi();

    private sealed partial class Reader
    {
        private string? GhReason(Command command, List<Arg> args, int depth)
        {
            var words = args.ConvertAll(a => a.Text);
            var at = Group(words, out var group);
            var verb = group is null ? null : Subcommand(words, at + 1);
            switch (group, verb)
            {
                case ("pr", "merge"):
                    return Merge("`gh pr merge`");
                case ("api", _):
                    return ApiReason(command, ApiCall.OfGh(args[(at + 1)..], file => Taken(file, command)));
                case ("release", "create" or "new" or "upload" or "edit" or "delete" or "delete-asset"):
                    return IsUpdateRepo(RepoFlag(words), command) ? Releases($"`gh release {verb}`") : null;
                case ("repo", "edit") when words.Any(w => w.StartsWith("--default-branch", StringComparison.Ordinal)):
                    return Writes("`gh repo edit --default-branch` makes another branch the default one");
                // gh alias set <name> <what it stands for>: read as the command it will be.
                case ("alias", "set") when Operands(words[(at + 1)..]) is [_, _, var meant, ..]:
                    return depth < Deepest ? MeantReason(words.Any(w => w is "-s" or "--shell") && !meant.StartsWith('!') ? "!" + meant : meant, [], command, depth) : null;
            }
            // A name can be several words ("pr land"), and the longest one is the alias that gh takes.
            for (var n = Math.Min(3, args.TakeWhile(a => !a.Text.StartsWith('-')).Count()); n > 0 && depth < Deepest; n--)
            {
                if (ghAlias(string.Join(' ', words.Take(n))) is { Length: > 0 } meant)
                {
                    return MeantReason(meant, args[n..], command, depth);
                }
            }
            return null;
        }

        // What an alias stands for, given the words after it: they go where its $1, $2 ... stand, else behind it; one that starts with ! is a shell's line.
        private string? MeantReason(string meant, List<Arg> rest, Command command, int depth)
        {
            var filled = Placeholder().Replace(meant, m => int.Parse(m.Groups[1].Value) is var n && n >= 1 && n <= rest.Count ? rest[n - 1].Text : m.Value);
            return meant.StartsWith('!')
                ? Read(filled[1..], command.Folder, powershell: false, depth + 1)
                : GhReason(command, [.. Split(filled).SelectMany(part => part).Select(Arg.Of), .. Placeholder().IsMatch(meant) ? [] : rest], depth + 1);
        }

        [GeneratedRegex(@"\$(\d)")]
        private static partial Regex Placeholder();

        // The repository that -R or --repo names; null when neither is given.
        private static string? RepoFlag(List<string> words)
        {
            for (var i = 0; i < words.Count; i++)
            {
                if (words[i] is "-R" or "--repo")
                {
                    return i + 1 < words.Count ? words[i + 1] : null;
                }
                if (words[i].StartsWith("--repo=", StringComparison.Ordinal))
                {
                    return words[i]["--repo=".Length..];
                }
                if (words[i].StartsWith("-R", StringComparison.Ordinal))
                {
                    return words[i][2..].TrimStart('=');
                }
            }
            return null;
        }

        /// <summary>
        /// Whether <paramref name="named"/> is the repository that nodes update from (<see cref="NodeUpdater.Repo"/>). With none named, or gh's own placeholder, it is the one that <c>GH_REPO</c> names, else the
        /// one the folder's remotes are of.
        /// </summary>
        private bool IsUpdateRepo(string? named, Command command)
        {
            if (named is null or "{owner}/{repo}" or ":owner/:repo")
            {
                named = command.Given("GH_REPO") ?? _values.GetValueOrDefault("GH_REPO");
            }
            return named is { Length: > 0 } ? Updates(named)
                : (Ask(command.Folder, AskConfig) ?? "").Split('\0').Select(entry => entry.Split('\n', 2))
                    .Any(e => e is [var key, var url] && key.StartsWith("remote.", StringComparison.Ordinal) && key.EndsWith(".url", StringComparison.Ordinal) && Updates(url));

            // owner/name, with a host before it or as any address git takes for a remote.
            static bool Updates(string repo) =>
                repo.TrimEnd('/') is var path && (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path).Split('/', ':') is [.., var owner, var name]
                && $"{owner}/{name}".Equals(NodeUpdater.Repo, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// One request to GitHub's API: where it goes, its method, and what it sends, a field at a time or as one body, whose text is null where it cannot be read here; <paramref name="By"/> is the program it is made with.
        /// </summary>
        private sealed record ApiCall(string By, string Path, string Method, List<(Arg Field, bool Typed)> Fields, Func<string?>? Body)
        {
            /// <summary><c>gh api</c>, which sends a POST as soon as there is something to send, unless it is told another method.</summary>
            public static ApiCall OfGh(List<Arg> args, Func<Arg, string?> taken)
            {
                Arg? endpoint = null, method = null, body = null;
                var fields = new List<(Arg, bool)>();
                foreach (var (flag, value) in Flags(args, "FHXfpqt", "--cache", "--field", "--header", "--hostname", "--input", "--jq", "--method", "--preview", "--raw-field", "--template"))
                {
                    switch (flag)
                    {
                        case "":
                            endpoint ??= value;
                            break;
                        case "-X" or "--method":
                            method = value;
                            break;
                        case "--input":
                            body = value;
                            break;
                        case "-f" or "--raw-field" or "-F" or "--field" when value is not null:
                            fields.Add((value, flag is "-F" or "--field"));
                            break;
                    }
                }
                return new ApiCall("gh api", endpoint?.Text ?? "", method?.Text.ToUpperInvariant() ?? (fields.Count > 0 || body is not null ? "POST" : "GET"), fields, body is null ? null : () => taken(body));
            }

            /// <summary>The same request by <c>curl</c> or PowerShell's <c>Invoke-RestMethod</c>; one to any other address than GitHub's API has no path here.</summary>
            public static ApiCall OfWeb(string by, List<Arg> args, Func<Arg, string?> known, Func<Arg, string?> taken)
            {
                Arg? method = null;
                Func<string?>? body = null;
                var sends = "GET";
                foreach (var (flag, value) in Flags(args, "XdHuoFTAebcKmwxCErYyzQtPUD", "--request", "--data", "--data-raw", "--data-binary", "--data-ascii", "--data-urlencode", "--json", "--upload-file", "-Method", "-Body", "-InFile"))
                {
                    switch (flag)
                    {
                        case "-X" or "--request" or "-Method":
                            method = value;
                            break;
                        case "-d" or "--data" or "--data-binary" or "--data-ascii" or "--data-urlencode" or "--json" or "--data-raw" or "-Body" when value is not null:
                            (sends, body) = ("POST", value.Text is ['@', .. var file] && flag is not ("--data-raw" or "-Body") ? () => taken(value with { Text = file }) : () => known(value));
                            break;
                        case "-T" or "--upload-file" or "-InFile" when value is not null:
                            (sends, body) = (flag == "-InFile" ? "POST" : "PUT", () => taken(value));
                            break;
                    }
                }
                var address = args.Find(a => GitHubApi().IsMatch(a.Text));
                return new ApiCall(by, address?.Text ?? "", method?.Text.ToUpperInvariant() ?? sends, [], body);
            }

            // The words of a call as its program takes them: a flag with its value, or "" with a word that is none. <letters> and <names> are the flags that take one.
            private static IEnumerable<(string Flag, Arg? Value)> Flags(List<Arg> args, string letters, params string[] names)
            {
                for (var i = 0; i < args.Count; i++)
                {
                    var (flag, value) = (args[i].Text, (Arg?)null);
                    if (flag is not ['-', _, ..])
                    {
                        yield return ("", args[i]);
                        continue;
                    }
                    // PowerShell's -Method:Put, a name and its value in one word.
                    if (flag.IndexOf(':') is > 2 and var colon && colon + 1 < flag.Length && names.Any(n => n[1] != '-' && n.StartsWith(flag[..colon], StringComparison.OrdinalIgnoreCase)))
                    {
                        (flag, value) = (flag[..colon], args[i] with { Text = flag[(colon + 1)..] });
                    }
                    // PowerShell takes any case of a parameter's name, and any start of it that is no other's.
                    var named = names.FirstOrDefault(n => n == flag) ?? names.FirstOrDefault(n => n[1] != '-' && flag.Length > 2 && n.StartsWith(flag.TrimEnd(':'), StringComparison.OrdinalIgnoreCase));
                    if (named is null && flag.StartsWith("--", StringComparison.Ordinal))
                    {
                        if (flag.IndexOf('=') is > 0 and var eq)
                        {
                            (flag, value) = (flag[..eq], args[i] with { Text = flag[(eq + 1)..] });
                        }
                    }
                    else if (named is null && flag.IndexOfAny(letters.ToCharArray(), 1) is > 0 and var letter)
                    {
                        // Short flags can share a word, and the one that takes a value has the rest of it: -iXPUT, -X=PUT.
                        (flag, value) = ("-" + flag[letter], letter + 1 < flag.Length ? args[i] with { Text = flag[(letter + 1)..].TrimStart('=') } : null);
                    }
                    if (value is null && i + 1 < args.Count && (named is not null || flag is ['-', var only] && letters.Contains(only)))
                    {
                        value = args[++i];
                    }
                    yield return (named ?? flag, value);
                }
            }
        }

        private string? ApiReason(Command command, ApiCall call)
        {
            // A GET, which gh sends when it is told nothing else, and a HEAD only read.
            if (call.Method is "GET" or "HEAD")
            {
                return null;
            }
            var address = ApiHost().Replace(call.Path, "").TrimStart('/').Split('?', 2);
            var path = Rooted(Uri.UnescapeDataString(address[0]).TrimEnd('/'));
            if (path.Equals("graphql", StringComparison.OrdinalIgnoreCase))
            {
                return GraphQlReason(command, call);
            }
            if (RepositoryPath().Match(path) is not { Success: true } match)
            {
                return null;
            }
            var repository = new Repository(command.Folder, [], []);
            path = Placed(path, repository);
            var said = $"`{call.By} -X {call.Method} {path}`";
            switch (RepositoryPath().Match(path).Groups["rest"].Value.Split('/'))
            {
                case ["pulls", _, "merge"]:
                    return Merge($"`{call.By} -X PUT .../pulls/N/merge`");
                case ["merges"]:
                    return Branched("base", null) is { } into ? Merge($"{said}, which {into},") : null;
                case ["merge-upstream"]:
                    return Branched("branch", null) is { } synced ? Writes($"{said} {synced}") : null;
                case ["contents", ..]:
                    return Branched("branch", "writes to the default branch, as it names no other") is { } written ? Writes($"{said} {written}") : null;
                case ["git", "refs"]:
                    return Branched("ref", null) is { } made ? Writes($"{said} {made}") : null;
                case ["git", "refs" or "ref", "heads", .. var branch] when Protected("refs/heads/" + string.Join('/', branch), repository) is { } name:
                    return Writes($"{said} writes to `{name}`");
                case ["branches", .. var from, "rename"]:
                    return Protected(string.Join('/', from), repository) is { } renamed ? Writes($"{said} renames `{renamed}`") : Branched("new_name", null) is { } taken ? Writes($"{said} {taken}") : null;
                case ["releases", .. var release] when release is not ["generate-notes"] && IsUpdateRepo(match.Groups["repo"].Value, command):
                    return Releases(said);
                case [""] when Sent("default_branch", call, command) is (_, not null):
                    return Writes($"{said} makes another branch the default one");
                default:
                    return null;
            }

            // What a request does to the branch that its field <field> names, when that is a default one or cannot be read; <unnamed> is what one without the field does.
            string? Branched(string field, string? unnamed) => Sent(field, call, command) switch
            {
                (false, _) => unnamed,
                (_, null) => $"writes to the branch that its `{field}` names, which cannot be read before it runs",
                (_, { } value) => Protected(Placed(value, repository), repository) is { } name ? $"writes to `{name}`" : null,
            };
        }

        /// <summary>
        /// An address from where it says something. One that begins with a variable that is not known here, or with a substitution, which leaves nothing ("$API/pulls/5/merge"), is a repository's where a part of such
        /// an address follows.
        /// </summary>
        private static string Rooted(string path)
        {
            var parts = path.Split('/');
            bool Unknown(int until) => parts[..until].Any(part => part.Contains('$') || part.Contains('%'));
            if (Array.FindIndex(parts, part => part is "repos" or "repositories" or "graphql") is >= 0 and var known)
            {
                return known > 0 && Unknown(known) ? string.Join('/', parts[known..]) : path;
            }
            return Array.FindIndex(parts, RepositoryPart().IsMatch) is >= 0 and var at && (at == 0 || Unknown(at)) ? $"repos/$/{string.Join('/', parts[at..])}" : path;
        }

        // gh's own words for the branch the folder is on.
        private string Placed(string text, Repository repository)
        {
            foreach (var word in new[] { "{branch}", ":branch" })
            {
                text = text.Contains(word, StringComparison.Ordinal) && Branch(repository) is { Length: > 0 } now ? text.Replace(word, now) : text;
            }
            return text;
        }

        /// <summary>
        /// The field <paramref name="name"/> of what <paramref name="call"/> sends: whether it is given, and its value, null for one that cannot be read here (a file that is not there, a program's output). With a
        /// whole body gh puts its fields in the address, and there the body counts first.
        /// </summary>
        private (bool Given, string? Value) Sent(string name, ApiCall call, Command command)
        {
            if (call.Body is { } body)
            {
                if (body() is not { } text)
                {
                    return (true, null);
                }
                try
                {
                    using var json = JsonDocument.Parse(text);
                    if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(name, out var member))
                    {
                        return (true, Said(member.ValueKind == JsonValueKind.String ? member.GetString() : member.GetRawText()));
                    }
                }
                catch (JsonException)
                {
                    return (true, name == "query" ? Said(text) : null);
                }
            }
            foreach (var (field, typed) in Enumerable.Reverse(call.Fields))
            {
                if (field.Text.StartsWith(name + "=", StringComparison.Ordinal))
                {
                    var value = field with { Text = field.Text[(name.Length + 1)..] };
                    // -F reads a value that starts with @ from that file, or from stdin.
                    return (true, typed && value.Text is ['@', .. var file] ? Said(Taken(value with { Text = file }, command)) : Known(value, command));
                }
            }
            var query = call.Path.Split('?', 2) is [_, var parameters] ? parameters.Split('&').Select(p => p.Split('=', 2)).LastOrDefault(p => p is [var key, _] && key == name) : null;
            return query is [_, var last] ? (true, Uri.UnescapeDataString(last)) : (false, null);
        }

        private string? GraphQlReason(Command command, ApiCall call)
        {
            switch (Sent("query", call, command))
            {
                case (false, _):
                    return null;
                case (_, { } query):
                    return Mutation().Match(query) is not { Success: true } found ? null
                        : found.Groups["merges"].Success ? Merge($"A GraphQL `{found.Value}`")
                        : Writes($"a GraphQL `{found.Value}` writes a branch, whichever it is given");
                default:
                    return "The query of this GraphQL call comes from a file, a program or a variable that cannot be read before it runs, so whether it merges or writes a branch is not known. "
                        + $"Write it in the command itself (gh api graphql -f query='...'), or in a file that is there before it, and run it again. A merge goes through the node: `{Instead}`. {NothingRan}";
            }
        }
    }
}
