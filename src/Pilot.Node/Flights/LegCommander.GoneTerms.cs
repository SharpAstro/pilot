using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A check term that matches no test any more because a commit of the base removed or renamed what it names (pilot #2288): the term is replaced
/// by the classes its tests moved to, or dropped, and the done report says so. A term no base commit removed stays and is refused as ever (#1157).
/// </summary>
public sealed partial class LegCommander
{
    // How many commits that change how often the name occurs are looked at for one term.
    private const int RemovalCommits = 20;

    private sealed record Removal(string Commit, HashSet<string> Methods, List<string> Changed);

    /// <summary>
    /// The check without the terms the base removed, and what to say of each. Git and files only, no state, so it runs off the lock; a git
    /// that fails or a source that cannot be read changes nothing. No git at all while every term matches.
    /// </summary>
    private async Task<(string Check, List<string> Lines)> WithoutGoneTermsAsync(FlightRow flight, string doneWhen, string check, CancellationToken cancellationToken)
    {
        try
        {
            var declared = FilterTerms.DeclaredIn(doneWhen);
            var result = check;
            var lines = new List<string>();
            var cursor = 0;
            string? mergeBase = null;
            foreach (var target in FilterTerms.Targets(check, flight.Worktree))
            {
                var at = result.IndexOf(target.Segment, cursor, StringComparison.Ordinal);
                if (at < 0)
                {
                    continue;
                }
                cursor = at + target.Segment.Length;
                if (target.Terms.Count == 0 || FilterTerms.Load(target.Projects, flight.Worktree) is not { } project)
                {
                    continue;
                }
                var unmatched = target.Terms
                    .Where(t => !FilterTerms.Matches(t, project) && !declared.Any(d => FilterTerms.DeclaredMatches(t, d)))
                    .DistinctBy(t => t.Text, StringComparer.Ordinal).ToList();
                if (unmatched.Count == 0)
                {
                    continue;
                }
                if (mergeBase is null)
                {
                    var found = await git.RunAsync(["merge-base", flight.Base.Length > 0 ? flight.Base : "origin/main", "HEAD"], flight.Worktree, cancellationToken);
                    if (!found.Ok)
                    {
                        return (check, []);
                    }
                    mergeBase = found.Output.Trim();
                }
                var folders = target.Projects.Select(f => Path.GetRelativePath(flight.Worktree, f).Replace('\\', '/')).ToList();
                var gone = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var commits = new Dictionary<string, string>(StringComparer.Ordinal);
                var elsewhere = new HashSet<string>(StringComparer.Ordinal);
                // The project as the base the plane holds has it: the plane's sources with what the flight changed put back.
                if (await ChangesAsync(flight.Worktree, mergeBase, "HEAD", folders, cancellationToken) is not { } own)
                {
                    return (check, []);
                }
                var atBase = FilterTerms.AtBase(project, own.Paths.Select(p => Path.Combine(flight.Worktree, p)), own.Before);
                foreach (var term in unmatched)
                {
                    // A term the base still matches is the flight's own doing, whatever an older commit removed (#1157).
                    if (FilterTerms.MethodsMatched(term, atBase).Count > 0)
                    {
                        continue;
                    }
                    if (await RemovalAsync(flight.Worktree, mergeBase, folders, term, cancellationToken) is not { } removal)
                    {
                        continue;
                    }
                    var changed = removal.Changed.Select(p => Path.Combine(flight.Worktree, p)).ToList();
                    var classes = FilterTerms.ClassesHolding(project, changed, removal.Methods);
                    // Folded and then renamed by a later commit: a class that holds every one of the tests is where they are now.
                    if (classes.Count == 0 && FilterTerms.ClassesHoldingAll(project, removal.Methods) is { Count: > 0 } found)
                    {
                        classes = found;
                        elsewhere.Add(term.Text);
                    }
                    gone[term.Text] = classes;
                    commits[term.Text] = CommitRefs.Short(removal.Commit);
                }
                if (gone.Count == 0)
                {
                    continue;
                }
                var rewritten = FilterTerms.Without(target.Segment, gone, project.Files.Any(f => f.Invariant));
                if (rewritten.Segment == target.Segment)
                {
                    continue;
                }
                result = string.Concat(result.AsSpan(0, at), rewritten.Segment, result.AsSpan(at + target.Segment.Length));
                cursor = at + rewritten.Segment.Length;
                lines.AddRange(rewritten.Changed.Select(term => gone[term] is { Count: > 0 } classes
                    ? $"check term {term} was replaced by {string.Join(", ", classes.Select(c => $"FullyQualifiedName~{c}."))}: " + (elsewhere.Contains(term)
                        ? $"commit {commits[term]} of the base removed it, and its tests are declared there now"
                        : $"commit {commits[term]} of the base moved its tests there")
                    : $"check term {term} was dropped: commit {commits[term]} of the base removed its tests"));
                if (rewritten.NoneLeft)
                {
                    lines.Add($"no test the check named is left in {project.Name}, so it runs {(project.Files.Any(f => f.Invariant) ? "its invariant tests" : "a build of it")} instead");
                }
                // The classes the node widened the check with are not ones it named.
                else if (CheckReach.WithoutReach(target.Segment) is var named && FilterTerms.Targets(named, flight.Worktree) is [{ Terms: { Count: > 0 } mine }]
                    && mine.All(t => gone.TryGetValue(t.Text, out var classes) && classes.Count == 0))
                {
                    lines.Add($"no test the check named is left in {project.Name}, so it runs only what the node added to it");
                }
            }
            return (result, lines);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (check, []);
        }
    }

    // The newest commit of the merge base's history, changing how often the term's name occurs, after which the term matches no test of what
    // it changed and before which it did. A commit that leaves it matching ends the search: nothing newer removed it.
    private async Task<Removal?> RemovalAsync(string plane, string mergeBase, List<string> folders, FilterTerms.Term term, CancellationToken cancellationToken)
    {
        if (FilterTerms.LastName(term) is not { } name)
        {
            return null;
        }
        var log = await git.RunAsync(["log", "--no-renames", "--format=%H", $"--max-count={RemovalCommits}", $"-S{name}", mergeBase, "--", .. folders], plane, cancellationToken);
        if (!log.Ok)
        {
            return null;
        }
        foreach (var commit in log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (await ChangesAsync(plane, $"{commit}^", commit, folders, cancellationToken) is not { } changes)
            {
                return null;
            }
            if (FilterTerms.MethodsMatched(term, FilterTerms.FromTexts("after", changes.After)).Count > 0)
            {
                return null;
            }
            var methods = FilterTerms.MethodsMatched(term, FilterTerms.FromTexts("before", changes.Before));
            if (methods.Count > 0)
            {
                return new Removal(commit, methods, [.. changes.After.Select(f => f.Path)]);
            }
        }
        return null;
    }

    private sealed record Changes(List<string> Paths, List<(string Path, string Text)> Before, List<(string Path, string Text)> After);

    // The sources under the folders that differ between two commits, each as it was and as it is; null when git fails.
    private async Task<Changes?> ChangesAsync(string plane, string from, string to, List<string> folders, CancellationToken cancellationToken)
    {
        var diff = await git.RunAsync(["diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", from, to], plane, cancellationToken);
        if (!diff.Ok)
        {
            return null;
        }
        var changes = new Changes([], [], []);
        var parts = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            var status = parts[i].Trim().Split(' ')[^1];
            var path = parts[i + 1];
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !folders.Any(f => f == "." || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            changes.Paths.Add(path);
            if (status != "A")
            {
                var old = await git.RunAsync(["show", $"{from}:{path}"], plane, cancellationToken);
                if (!old.Ok)
                {
                    return null;
                }
                changes.Before.Add((path, old.Output));
            }
            if (status != "D")
            {
                var now = await git.RunAsync(["show", $"{to}:{path}"], plane, cancellationToken);
                if (!now.Ok)
                {
                    return null;
                }
                changes.After.Add((path, now.Output));
            }
        }
        return changes;
    }

    // The leg with the corrected check, and the lines kept for its done report: a retried finish no longer sees the term.
    private static LegRow WithGoneTerms(LegRow leg, string check, IReadOnlyCollection<string> lines) =>
        lines.Count == 0 ? leg : leg with
        {
            Check = check,
            GoneTerms = string.Join('\n', (leg.GoneTerms?.Split('\n') ?? []).Concat(lines).Distinct(StringComparer.Ordinal)),
        };
}
