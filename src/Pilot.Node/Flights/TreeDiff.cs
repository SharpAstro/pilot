namespace Pilot.Node.Flights;

/// <summary>A path that two commits hold differently: its mode and its object id in each, zeros where a commit does not have it.</summary>
internal sealed record TreeChange(string Path, string OldMode, string NewMode, string OldId, string NewId)
{
    private const string Absent = "000000";

    /// <summary>A plain file in whichever of the two commits has it: no link and no submodule.</summary>
    public bool PlainFile => (IsFile(OldMode) || OldMode == Absent) && (IsFile(NewMode) || NewMode == Absent);

    private static bool IsFile(string mode) => mode is "100644" or "100755";
}

/// <summary>
/// What differs between two commits, by the object ids and modes in their trees (<c>git diff-tree --raw -z</c>). A commit cannot change
/// this answer with what is in it: no attribute (<c>.gitattributes</c>), no name that git writes quoted, no detected rename and no
/// submodule setting makes a path look the same when it is not.
/// </summary>
internal static class TreeDiff
{
    /// <summary>The paths <paramref name="from"/> and <paramref name="to"/> (commits, or trees) hold differently; null when git cannot say.</summary>
    public static async Task<IReadOnlyList<TreeChange>?> BetweenAsync(IGit git, string plane, string from, string to, CancellationToken cancellationToken)
    {
        var run = await git.RunAsync(["diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", "--ignore-submodules=none", from, to], plane, cancellationToken);
        return run.Ok ? Parse(run.Output) : null;
    }

    /// <summary><c>:oldmode newmode oldid newid status NUL path NUL</c>, once a path; null when the text is anything else.</summary>
    internal static IReadOnlyList<TreeChange>? Parse(string output)
    {
        var parts = output.Split('\0');
        // A NUL ends every path, so the last part is empty and the ones before it come in pairs.
        if (parts[^1].Length > 0 || parts.Length % 2 == 0)
        {
            return null;
        }
        var changes = new List<TreeChange>(parts.Length / 2);
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (parts[i] is not [':', .. var said] || said.Split(' ') is not [{ Length: 6 } oldMode, { Length: 6 } newMode, var oldId, var newId, { Length: > 0 }] || parts[i + 1].Length == 0)
            {
                return null;
            }
            changes.Add(new TreeChange(parts[i + 1], oldMode, newMode, oldId, newId));
        }
        return changes;
    }

    /// <summary>
    /// What <paramref name="head"/> holds otherwise than git itself makes of <paramref name="read"/> and the base that head holds, the two merged:
    /// nothing where only the base came in, however the two were put together (a merge, a rebase, one commit laid on the base). Null when the two
    /// do not merge by themselves, or git cannot say (one before 2.38 makes no such merge). Nothing in the plane is touched.
    /// </summary>
    public static async Task<IReadOnlyList<TreeChange>?> PastTheBaseAsync(IGit git, string plane, string baseRef, string read, string head, CancellationToken cancellationToken)
    {
        if (await ForkAsync(git, plane, baseRef, head, cancellationToken) is not { } held
            || await git.RunAsync(["merge-tree", "--write-tree", "--no-messages", read, held], plane, cancellationToken) is not { Ok: true } merged)
        {
            return null;
        }
        return await BetweenAsync(git, plane, merged.Output.Trim(), head, cancellationToken);
    }

    /// <summary>What the base <paramref name="head"/> holds has changed since the one <paramref name="read"/> held; null when git cannot say.</summary>
    public static async Task<IReadOnlyList<TreeChange>?> BroughtAsync(IGit git, string plane, string baseRef, string read, string head, CancellationToken cancellationToken) =>
        await ForkAsync(git, plane, baseRef, read, cancellationToken) is { } from && await ForkAsync(git, plane, baseRef, head, cancellationToken) is { } to
            ? await BetweenAsync(git, plane, from, to, cancellationToken) : null;

    // The commit of the base that a head holds, where there is one such and no more.
    private static async Task<string?> ForkAsync(IGit git, string plane, string baseRef, string head, CancellationToken cancellationToken)
    {
        var bases = await git.RunAsync(["merge-base", "--all", baseRef, head], plane, cancellationToken);
        return bases.Ok && bases.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var fork] ? fork : null;
    }

    /// <summary>
    /// What a branch holds of its own at <paramref name="head"/>: what differs from the commit it left <paramref name="baseRef"/> at. Null when git
    /// cannot say, or when the two have more than one such commit, so that no single one says what is the branch's own.
    /// </summary>
    public static async Task<IReadOnlyList<TreeChange>?> OwnAsync(IGit git, string plane, string baseRef, string head, CancellationToken cancellationToken) =>
        await ForkAsync(git, plane, baseRef, head, cancellationToken) is { } fork ? await BetweenAsync(git, plane, fork, head, cancellationToken) : null;
}
