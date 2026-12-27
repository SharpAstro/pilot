using System.Collections.Frozen;

namespace Pilot.Node;

public static partial class MergeGuard
{
    // What git says of a push that names no branch, and of an alias, in one question: its aliases, push.default, and what it knows of the remotes and branches.
    private static readonly string[] AskConfig = ["config", "-z", "--get-regexp", @"^(alias|push|remote|branch)\."];

    /// <summary>git's own options that take the next word, in front of the subcommand.</summary>
    private static readonly string[] GitValueOptions = ["-C", "-c", "--git-dir", "--work-tree", "--namespace", "--super-prefix", "--config-env", "--attr-source"];

    /// <summary>
    /// The git commands that come up all the time, for which its configuration is not asked: an alias cannot take the name of a command that git has. A command that is missing here costs one question.
    /// </summary>
    private static readonly FrozenSet<string> GitCommands = (
        "add am apply archive bisect blame branch bundle cat-file check-attr check-ignore checkout cherry cherry-pick clean clone commit commit-tree config count-objects describe diff diff-tree difftool fetch filter-branch "
        + "for-each-ref format-patch fsck gc grep hash-object help init lfs log ls-files ls-remote ls-tree maintenance merge merge-base merge-file merge-tree mergetool mv name-rev notes prune pull push range-diff read-tree "
        + "rebase reflog remote repack replace rerere reset restore rev-list rev-parse revert rm send-pack shortlog show show-ref sparse-checkout stash status submodule subtree switch symbolic-ref tag update-index "
        + "update-ref var verify-commit verify-tag version worktree write-tree").Split(' ').ToFrozenSet(StringComparer.Ordinal);

    private sealed partial class Reader
    {
        /// <summary>The repository that a git command works in: its folder, the options that place it elsewhere (<c>--git-dir</c>), and what <c>-c</c> sets for this command.</summary>
        private sealed record Repository(string Folder, List<string> Place, List<(string Key, string Value)> Given);

        // What a git config of this line set before a later command reads it.
        private readonly List<(string Key, string Value)> _configured = [];

        private string? GitReason(List<string> args, string folder, int depth, List<(string Key, string Value)>? given = null)
        {
            // git's own options before the subcommand; -C moves the folder the push is read in.
            var repository = new Repository(folder, [], [.. given ?? []]);
            var i = 0;
            for (; i < args.Count && args[i].StartsWith('-'); i++)
            {
                if (args[i].StartsWith("--git-dir=", StringComparison.Ordinal))
                {
                    repository.Place.Add(args[i]);
                }
                if (!GitValueOptions.Contains(args[i]) || i + 1 >= args.Count)
                {
                    continue;
                }
                var value = args[++i];
                switch (args[i - 1])
                {
                    case "-C":
                        repository = repository with { Folder = Resolve(repository.Folder, value) };
                        break;
                    case "--git-dir":
                        repository.Place.AddRange(["--git-dir", value]);
                        break;
                    case "-c":
                        repository.Given.Add(value.IndexOf('=') is >= 0 and var at ? (ConfigKey(value[..at]), value[(at + 1)..]) : (ConfigKey(value), "true"));
                        break;
                }
            }
            if (i >= args.Count)
            {
                return null;
            }
            var (verb, rest) = (args[i], args[(i + 1)..]);
            switch (verb)
            {
                case "push":
                    return PushReason(rest, repository);
                // What git push runs underneath: with no ref named it pushes every branch that both sides have.
                case "send-pack":
                    return PushReason(rest.Contains("--stdin") || Operands(rest, "--receive-pack", "--exec").Count != 1 ? rest : [.. rest, ":"], repository);
                case "subtree" when Operands(rest, "-P", "--prefix", "-b", "--branch", "-m", "--message", "--annotate", "--onto") is ["push", var remote, var to, ..]:
                    return SpecReason(to, repository, remote, []);
                case "submodule" when rest.IndexOf("foreach") is >= 0 and var each && depth < Deepest:
                    return Read(string.Join(' ', rest.Skip(each + 1).SkipWhile(a => a.StartsWith('-'))), repository.Folder, powershell: false, depth + 1);
                case "config":
                    if (Operands(rest, "-f", "--file", "--blob", "--type", "--default", "--comment", "--value").SkipWhile(w => w == "set").ToList() is [var key, var set, ..] && key.Contains('.'))
                    {
                        _configured.Add((ConfigKey(key), set));
                    }
                    return null;
            }
            if (GitCommands.Contains(verb) || depth >= Deepest || Last(repository, $"alias.{verb}") is not { Length: > 0 } meant)
            {
                return null;
            }
            // An alias that starts with ! is a shell's line, which gets the words after the alias too.
            return meant.StartsWith('!')
                ? Read($"{meant[1..]} {string.Join(' ', rest.Select(a => Flights.ShellLine.Quote(a, windows: false)))}", repository.Folder, powershell: false, depth + 1)
                : GitReason([.. Split(meant).SelectMany(part => part), .. rest], repository.Folder, depth + 1, repository.Given);
        }

        // The words that are neither an option nor the value of one of <valued>, whose value is the next word.
        private static List<string> Operands(List<string> args, params string[] valued) =>
            args.Where((a, i) => !a.StartsWith('-') && (i == 0 || !valued.Contains(args[i - 1]))).ToList();

        // Whether <word> is git's long option <option>, which may be cut short as long as it is no other's.
        private static bool IsOption(string word, string option) => word.Length > 3 && option.StartsWith(word, StringComparison.Ordinal);

        private string? PushReason(List<string> args, Repository repository)
        {
            var words = new List<string>();
            var tags = false;
            string? named = null;
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (IsOption(a, "--all") || IsOption(a, "--branches") || IsOption(a, "--mirror"))
                {
                    return Push($"`git push {a}` pushes every branch, the default one among them");
                }
                if (IsOption(a, "--tags"))
                {
                    tags = true;
                }
                else if (a is "-o" or "--push-option" or "--repo" or "--receive-pack" or "--exec" or "--recurse-submodules")
                {
                    i++;
                    named = a == "--repo" && i < args.Count ? args[i] : named;
                }
                else if (a.StartsWith("--repo=", StringComparison.Ordinal))
                {
                    named = a["--repo=".Length..];
                }
                else if (!a.StartsWith('-'))
                {
                    words.Add(a);
                }
            }
            var remote = words.Count > 0 ? words[0] : named;
            // A tag named by "tag <name>" is no branch.
            var specs = words.Skip(1).Where((w, i) => w != "tag" && (i == 0 || words[i] != "tag")).ToList();
            if (words.Count > 1)
            {
                foreach (var spec in specs)
                {
                    if (SpecReason(spec, repository, remote, specs) is { } why)
                    {
                        return why;
                    }
                }
                foreach (var spec in specs.Where(s => !s.Contains(':') && !s.Contains('*') && !IsHead(s)))
                {
                    if (Mapped(Full(spec), repository, remote ?? "origin").Select(mapped => Protected(mapped, repository, remote)).OfType<string>().FirstOrDefault() is { } name)
                    {
                        return Push($"git's configuration sends `{spec}` to `{name}`");
                    }
                }
                return null;
            }

            // A remote alone, or nothing: git pushes the current branch, but --tags then pushes the tags alone and moves no branch.
            if (tags)
            {
                return null;
            }
            var now = Branch(repository);
            if (now is { Length: > 0 } && Protected(now, repository, remote) is not null)
            {
                return Push($"this checkout is on `{now}`, which a plain `git push` pushes to");
            }
            return PlainReason(repository, now, remote);
        }

        /// <summary>
        /// Why a push that names no branch is refused from a checkout on <paramref name="now"/>, which is no default branch, by what git's configuration then has it push: the remote's own refspecs or its
        /// <c>mirror</c>, else <c>push.default</c>. git answers that in one question, and with no answer the push goes on.
        /// </summary>
        private string? PlainReason(Repository repository, string? now, string? remote)
        {
            remote ??= Last(repository, $"branch.{now}.pushremote") ?? Last(repository, "remote.pushdefault") ?? Last(repository, $"branch.{now}.remote") ?? "origin";
            if (Last(repository, $"remote.{remote}.mirror") is "true" or "yes" or "on" or "1")
            {
                return Push($"`{remote}` is set to mirror this repository, so a push to it pushes every branch");
            }
            var specs = All(repository, $"remote.{remote}.push");
            var by = $"remote.{remote}.push";
            if (specs.Count == 0)
            {
                by = "push.default";
                switch (Last(repository, by))
                {
                    case "matching":
                        specs = [":"];
                        break;
                    case "upstream" or "tracking" when Last(repository, $"branch.{now}.merge") is { } upstream:
                        specs = [upstream];
                        break;
                }
            }
            return specs.Select(spec => SpecReason(spec, repository, remote, specs, $"{by} in git's configuration, ")).OfType<string>().FirstOrDefault();
        }

        // What the refspec <spec> of <specs> pushes to, by its right side, when that is a default branch.
        private string? SpecReason(string spec, Repository repository, string? remote, List<string> specs, string by = "")
        {
            var bare = spec.TrimStart('+');
            // One that starts with ^ only leaves branches out of the others.
            if (bare.StartsWith('^'))
            {
                return null;
            }
            if (bare == ":")
            {
                return Push($"{by}`{spec}` pushes every branch that both sides have, the default one among them");
            }
            var to = bare[(bare.LastIndexOf(':') + 1)..];
            if (IsHead(to))
            {
                to = Branch(repository) ?? "";
            }
            return to.Length > 0 && Protected(to, repository, remote, specs) is { } name ? Push($"{by}`{spec}` pushes to `{name}`") : null;
        }

        // HEAD, in any case where the file system tells none apart, and @, git's short name for it.
        private static bool IsHead(string name) => name == "@" || name.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

        /// <summary>A branch's full name, from any of the names git takes for it: <c>main</c>, <c>heads/main</c>, <c>refs/heads/main</c>.</summary>
        private static string Full(string name) =>
            name.StartsWith("refs/", StringComparison.Ordinal) ? name
            : name.StartsWith("heads/", StringComparison.Ordinal) || name.StartsWith("tags/", StringComparison.Ordinal) ? "refs/" + name
            : "refs/heads/" + name;

        /// <summary>
        /// The default branch that <paramref name="target"/> is, or that it stands for when it is a pattern (<c>refs/heads/*</c>); null for any other. A branch that a <c>^</c> refspec of <paramref name="specs"/>
        /// leaves out is not one that a pattern pushes.
        /// </summary>
        private string? Protected(string target, Repository repository, string? remote = null, List<string>? specs = null)
        {
            var full = Full(target);
            return Defaults(repository, remote).FirstOrDefault(name => Stands(full, "refs/heads/" + name) is not null
                && !(full.Contains('*') && specs?.Any(s => s.StartsWith('^') && Stands(Full(s[1..]), "refs/heads/" + name) is not null) == true));
        }

        // What the * of <pattern> stands for in <name>, "" where the two are the same name; null when it does not stand for it.
        private static string? Stands(string pattern, string name)
        {
            if (pattern.IndexOf('*') is var star && star < 0)
            {
                return pattern == name ? "" : null;
            }
            var (head, tail) = (pattern[..star], pattern[(star + 1)..]);
            return name.Length >= head.Length + tail.Length && name.StartsWith(head, StringComparison.Ordinal) && name.EndsWith(tail, StringComparison.Ordinal) ? name[star..^tail.Length] : null;
        }

        // The default branches: main, master, and what the remotes say theirs is (origin's, and the one the push names).
        private IEnumerable<string> Defaults(Repository repository, string? remote)
        {
            yield return "main";
            yield return "master";
            foreach (var name in remote is null or "origin" || remote.IndexOfAny(['/', '\\', ':', '.', '$']) >= 0 ? ["origin"] : new[] { "origin", remote })
            {
                if (Ask(repository, "symbolic-ref", "--short", "-q", $"refs/remotes/{name}/HEAD") is { Length: > 0 } head)
                {
                    yield return head.StartsWith(name + "/", StringComparison.Ordinal) ? head[(name.Length + 1)..] : head;
                }
            }
        }

        private string? Branch(Repository repository) => Ask(repository, "symbolic-ref", "--short", "-q", "HEAD");

        // Where git's configuration sends <from> when the push names no destination for it: by the remote's refspecs, else to its upstream where push.default says so.
        private IEnumerable<string> Mapped(string from, Repository repository, string remote)
        {
            foreach (var spec in All(repository, $"remote.{remote}.push"))
            {
                if (spec.TrimStart('+').Split(':') is [var source, var to] && Stands(Full(source), from) is { } part)
                {
                    yield return to.Replace("*", part);
                }
            }
            if (from.StartsWith("refs/heads/", StringComparison.Ordinal) && Last(repository, "push.default") is "upstream" or "tracking" && Last(repository, $"branch.{from["refs/heads/".Length..]}.merge") is { } upstream)
            {
                yield return upstream;
            }
        }

        private string? Ask(Repository repository, params string[] args) => Ask(repository.Folder, [.. repository.Place, .. args]);

        private string? Last(Repository repository, string key) => All(repository, key) is [.., var value] ? value : null;

        // The values of a key: git's own configuration, then what this line set in it, then what -c gives.
        private List<string> All(Repository repository, string key)
        {
            var wanted = ConfigKey(key);
            var kept = (Ask(repository, AskConfig) ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split('\n', 2)).Select(e => (Key: ConfigKey(e[0]), Value: e.Length > 1 ? e[1] : "true"));
            return kept.Concat(_configured).Concat(repository.Given).Where(e => e.Key == wanted).Select(e => e.Value).ToList();
        }

        // A key as git compares it: only the part between the first and the last dot tells cases apart.
        private static string ConfigKey(string key)
        {
            key = key.Trim();
            var (first, last) = (key.IndexOf('.'), key.LastIndexOf('.'));
            return first < 0 || first == last ? key.ToLowerInvariant() : key[..first].ToLowerInvariant() + key[first..last] + key[last..].ToLowerInvariant();
        }
    }
}
