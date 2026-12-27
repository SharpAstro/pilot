namespace Pilot.Node.Flights;

/// <summary>
/// The remote's branches by their full names. Git takes <c>origin/main</c> for a tag or a local branch of that name where there is one, and only then for the remote's. <c>refs/remotes/origin/main</c> is the remote's branch
/// and nothing else.
/// </summary>
internal static class RemoteNames
{
    private const string Remotes = "refs/remotes/";
    private const string Origin = "origin/";

    // What these take beside their options are commits, and paths after a --.
    private static readonly HashSet<string> OfCommits = new(StringComparer.Ordinal)
    {
        "archive", "branch", "cat-file", "checkout", "cherry", "cherry-pick", "commit-tree", "diff", "diff-tree", "log", "ls-tree", "merge", "merge-base", "merge-tree", "rebase", "reset", "rev-list", "rev-parse", "show", "switch", "worktree",
    };

    // Options that take the next argument, which is no commit's name.
    private static readonly HashSet<string> TakesText = new(StringComparer.Ordinal) { "-m", "--message", "-F", "--file", "-S", "-G", "--grep", "--author" };

    /// <summary><paramref name="baseRef"/> (<c>origin/main</c>) by its full name; what is no short name of a branch of the remote stays as it is.</summary>
    public static string Full(string baseRef) => baseRef.StartsWith(Origin, StringComparison.Ordinal) ? Remotes + baseRef : baseRef;

    /// <summary>The branch that <paramref name="baseRef"/> names, short or in full: <c>main</c> for <c>origin/main</c>.</summary>
    public static string BranchOf(string baseRef)
    {
        var name = baseRef.StartsWith(Remotes, StringComparison.Ordinal) ? baseRef[Remotes.Length..] : baseRef;
        return name.StartsWith(Origin, StringComparison.Ordinal) ? name[Origin.Length..] : name;
    }

    /// <summary>The title git gives a merge of <paramref name="name"/> (<c>origin/main</c>) into <paramref name="branch"/>. It goes with the merge, as git would write what it was given to merge: the full name or a commit's id.</summary>
    public static string MergeTitle(string name, string branch) => $"Merge remote-tracking branch '{name}' into {branch}";

    /// <summary>
    /// What <c>git symbolic-ref --short</c> says a remote's HEAD points at, as the node writes it everywhere (<c>origin/main</c>). Git puts more of the full name before it as soon as something else has the short one.
    /// </summary>
    public static string Short(string named)
    {
        var name = named.Trim();
        foreach (var more in new[] { "refs/", "remotes/" })
        {
            name = name.StartsWith(more, StringComparison.Ordinal) ? name[more.Length..] : name;
        }
        return name;
    }

    /// <summary>
    /// <paramref name="args"/> of a git run with every branch of the remote in them named in full, alone, in a range (<c>origin/main...HEAD</c>), left out (<c>^origin/main</c>) or with a path (<c>origin/main:PILOT.md</c>).
    /// </summary>
    public static IReadOnlyList<string> InFull(IReadOnlyList<string> args)
    {
        var verb = VerbAt(args);
        if (verb < 0 || !OfCommits.Contains(args[verb]) || !args.Any(a => a.Contains(Origin, StringComparison.Ordinal)))
        {
            return args;
        }
        var full = args.ToArray();
        for (var i = verb + 1; i < full.Length && full[i] != "--"; i++)
        {
            if (TakesText.Contains(full[i]))
            {
                i++;
            }
            else if (!full[i].StartsWith('-'))
            {
                full[i] = Commits(full[i]);
            }
        }
        return full;
    }

    // One commit, or two with .. or ... between them. Only the first range of dots is one: a path after the second commit may hold more.
    private static string Commits(string arg)
    {
        var dots = arg.IndexOf("..", StringComparison.Ordinal);
        if (dots < 0)
        {
            return Commit(arg);
        }
        var after = dots + (arg.AsSpan(dots).StartsWith("...") ? 3 : 2);
        return Commit(arg[..dots]) + arg[dots..after] + Commit(arg[after..]);
    }

    private static string Commit(string name) => name.StartsWith('^') ? "^" + Full(name[1..]) : Full(name);

    // Where the verb stands, past git's own options (-c key=value, -C folder).
    private static int VerbAt(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-c" or "-C" or "--git-dir" or "--work-tree" or "--namespace")
            {
                i++;
            }
            else if (!args[i].StartsWith('-'))
            {
                return i;
            }
        }
        return -1;
    }
}
