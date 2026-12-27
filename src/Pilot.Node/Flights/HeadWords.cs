namespace Pilot.Node.Flights;

/// <summary>How a PR's head relates to the head that was reviewed.</summary>
public enum HeadRelation
{
    /// <summary>The head is the reviewed one: nothing to say, no card, no notification.</summary>
    Identical,
    /// <summary>The base was merged in since the review and the flight's files are unchanged.</summary>
    UpToDateWithBase,
    /// <summary>The head holds commits the review did not read.</summary>
    Newer,
    /// <summary>The head cannot be compared with the reviewed one (a commit is missing, or git failed).</summary>
    Unknown,
}

/// <summary>
/// A head described in words (#691): the relation leads, the shas follow as information (the card links them through
/// <see cref="CommitRefs.Named"/>). <see cref="CodeUnchanged"/> says the branch's own code is what the review read, so a head
/// that moved only by its base or by documentation (<see cref="IsDocumentation"/>) is re-pinned instead of asking for a
/// re-review.
/// </summary>
public sealed record HeadWords(HeadRelation Relation, string Words, string Shas, bool CodeUnchanged)
{
    /// <summary>Words first, shas after: <c>up to date with master: master merged in since review, code unchanged (bc3236650 · reviewed 1a149a13c)</c>.</summary>
    public string Text => Shas.Length > 0 ? $"{Words} ({Shas})" : Words;

    /// <summary>Whether the head may take over the review's pass without a new review.</summary>
    public bool Repinnable => Relation is HeadRelation.Identical or HeadRelation.UpToDateWithBase || Relation == HeadRelation.Newer && CodeUnchanged;

    private const int MostSubjects = 3;
    private const int SubjectLength = 40;

    /// <summary>
    /// Relates <paramref name="head"/> to <paramref name="reviewed"/> and <paramref name="baseName"/> (read as <paramref name="baseRef"/>,
    /// e.g. <c>origin/master</c>) from git in <paramref name="plane"/>. Never throws for a git failure: that is <see cref="HeadRelation.Unknown"/>.
    /// </summary>
    public static async Task<HeadWords> DescribeAsync(IGit git, string plane, string baseName, string baseRef, string reviewed, string head, CancellationToken cancellationToken)
    {
        var shas = $"{CommitRefs.Short(head)} · reviewed {CommitRefs.Short(reviewed)}";
        if (string.Equals(reviewed, head, StringComparison.OrdinalIgnoreCase) || head.StartsWith(reviewed, StringComparison.OrdinalIgnoreCase) || reviewed.StartsWith(head, StringComparison.OrdinalIgnoreCase))
        {
            return new HeadWords(HeadRelation.Identical, "identical to what was reviewed", CommitRefs.Short(head), true);
        }
        foreach (var sha in new[] { reviewed, head })
        {
            if (!(await git.RunAsync(["cat-file", "-e", $"{sha}^{{commit}}"], plane, cancellationToken)).Ok)
            {
                return new HeadWords(HeadRelation.Unknown, "not comparable with the review (a commit is not in the plane)", shas, false);
            }
        }
        var unchanged = await CodeUnchangedAsync(git, plane, baseRef, reviewed, head, cancellationToken);
        var baseTip = await git.RunAsync(["rev-parse", baseRef], plane, cancellationToken);
        var baseIn = baseTip.Ok && (await git.RunAsync(["merge-base", "--is-ancestor", baseTip.Output.Trim(), head], plane, cancellationToken)).Ok;
        var newer = await git.RunAsync(["log", "--format=%P\t%s", $"{reviewed}..{head}", "--not", baseRef], plane, cancellationToken);
        var lines = newer.Ok ? newer.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        var subjects = lines.Select(l => l[(l.IndexOf('\t') + 1)..]).ToArray();
        var onlyMerges = lines.All(l => l[..Math.Max(l.IndexOf('\t'), 0)].Contains(' ', StringComparison.Ordinal));
        if (unchanged && baseIn && subjects.Length > 0 && onlyMerges)
        {
            return new HeadWords(HeadRelation.UpToDateWithBase, $"up to date with {baseName}: {baseName} merged in since review, code unchanged", shas, true);
        }
        if (unchanged && baseIn && subjects.Length == 0)
        {
            // The reviewed head is not an ancestor (a rebase onto the base): the base is in and the files are the same.
            return new HeadWords(HeadRelation.UpToDateWithBase, $"up to date with {baseName}: {baseName} merged in since review, code unchanged", shas, true);
        }
        var count = subjects.Length;
        var shown = string.Join("; ", subjects.Take(MostSubjects).Select(Brief));
        var more = count > MostSubjects ? $"; and {count - MostSubjects} more" : "";
        var words = count == 0
            ? "newer than the review: rebuilt on the base"
            : $"newer than the review: {count} commit{(count == 1 ? "" : "s")} ({shown}{more})";
        return new HeadWords(HeadRelation.Newer, words, shas, unchanged);
    }

    /// <summary>The words for a head behind its base: <c>behind master by 3 commits</c>; null when it is not behind (or git failed).</summary>
    public static async Task<string?> BehindAsync(IGit git, string plane, string baseName, string baseRef, string head, CancellationToken cancellationToken)
    {
        var count = await git.RunAsync(["rev-list", "--count", $"{head}..{baseRef}"], plane, cancellationToken);
        return count.Ok && int.TryParse(count.Output.Trim(), out var n) && n > 0
            ? $"behind {baseName} by {n} commit{(n == 1 ? "" : "s")}"
            : null;
    }

    private static string Brief(string subject) => subject.Length <= SubjectLength ? subject : subject[..SubjectLength].TrimEnd() + "...";

    /// <summary>
    /// Whether <paramref name="head"/> is what git itself makes of <paramref name="reviewed"/> and the base it holds (<see cref="TreeDiff.PastTheBaseAsync"/>),
    /// but for documentation, which may differ as it likes. Any other file is that very file or the head is read again, for a blank too: a line's end or an
    /// indentation can be code, and so can what a merge commit holds beyond the two sides it joins. A base that touched a file of the branch's own is read
    /// again as well, though git puts the two together by itself: each was read alone.
    /// </summary>
    private static async Task<bool> CodeUnchangedAsync(IGit git, string plane, string baseRef, string reviewed, string head, CancellationToken cancellationToken) =>
        await TreeDiff.PastTheBaseAsync(git, plane, baseRef, reviewed, head, cancellationToken) is { } past && past.All(c => c.PlainFile && IsDocumentation(c.Path))
        && await BaseKeptOffAsync(git, plane, baseRef, reviewed, head, cancellationToken);

    /// <summary>
    /// The same with no documentation aside: nothing but the base came in with <paramref name="head"/>, and it touched no file of the branch's own. A pass goes with
    /// such a head whoever made it, so no reviewer starts for it.
    /// </summary>
    internal static async Task<bool> OnlyTheBaseCameInAsync(IGit git, string plane, string baseRef, string reviewed, string head, CancellationToken cancellationToken) =>
        await TreeDiff.PastTheBaseAsync(git, plane, baseRef, reviewed, head, cancellationToken) is { Count: 0 }
        && await BaseKeptOffAsync(git, plane, baseRef, reviewed, head, cancellationToken);

    // Whether what the base brought since the head read leaves every file of the branch's own alone, documentation aside.
    private static async Task<bool> BaseKeptOffAsync(IGit git, string plane, string baseRef, string reviewed, string head, CancellationToken cancellationToken)
    {
        if (await TreeDiff.OwnAsync(git, plane, baseRef, reviewed, cancellationToken) is not { } own
            || await TreeDiff.BroughtAsync(git, plane, baseRef, reviewed, head, cancellationToken) is not { } brought)
        {
            return false;
        }
        var files = own.Select(c => c.Path).Where(p => !IsDocumentation(p)).ToHashSet(StringComparer.Ordinal);
        return !brought.Any(c => files.Contains(c.Path));
    }

    // The texts that a session takes its orders from, by name.
    private static readonly string[] Instructions = ["CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "GEMINI.md", "SKILL.md", PilotMd.FileName];

    // The folders whose texts are such, wherever they are: a plugin's and a .claude folder's.
    private static readonly string[] InstructionFolders = ["skills", "agents", "commands", "prompts", "rules"];

    /// <summary>
    /// A text for people: Markdown, but for what a session is told to follow (its instruction files, skills, agents and commands, and
    /// anything in a dot folder such as <c>.claude</c> or <c>.github</c>), which steers what is done next and so counts as code.
    /// </summary>
    internal static bool IsDocumentation(string path)
    {
        var parts = path.Split('/');
        return path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            && !Instructions.Contains(parts[^1], StringComparer.OrdinalIgnoreCase)
            && !parts[..^1].Any(folder => folder.StartsWith('.') || InstructionFolders.Contains(folder, StringComparer.OrdinalIgnoreCase));
    }
}
