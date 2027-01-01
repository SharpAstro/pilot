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
                foreach (var term in unmatched)
                {
                    if (await RemovalAsync(flight.Worktree, mergeBase, folders, term, cancellationToken) is not { } removal)
                    {
                        continue;
                    }
                    var changed = removal.Changed.Select(p => Path.Combine(flight.Worktree, p)).ToList();
                    gone[term.Text] = FilterTerms.ClassesHolding(project, changed, removal.Methods);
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
                    ? $"check term {term} was replaced by {string.Join(", ", classes.Select(c => $"FullyQualifiedName~{c}."))}: commit {commits[term]} of the base moved its tests there"
                    : $"check term {term} was dropped: commit {commits[term]} of the base removed its tests"));
                if (rewritten.NoneLeft)
                {
                    lines.Add($"no test the check named is left in {project.Name}, so it runs {(project.Files.Any(f => f.Invariant) ? "its invariant tests" : "a build of it")} instead");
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
            var diff = await git.RunAsync(["diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", $"{commit}^", commit], plane, cancellationToken);
            if (!diff.Ok)
            {
                return null;
            }
            var before = new List<(string Path, string Text)>();
            var after = new List<(string Path, string Text)>();
            var changed = new List<string>();
            var parts = diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 1 < parts.Length; i += 2)
            {
                var status = parts[i].Trim().Split(' ')[^1];
                var path = parts[i + 1];
                if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !folders.Any(f => f == "." || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (status != "A")
                {
                    var old = await git.RunAsync(["show", $"{commit}^:{path}"], plane, cancellationToken);
                    if (!old.Ok)
                    {
                        return null;
                    }
                    before.Add((path, old.Output));
                }
                if (status != "D")
                {
                    var now = await git.RunAsync(["show", $"{commit}:{path}"], plane, cancellationToken);
                    if (!now.Ok)
                    {
                        return null;
                    }
                    after.Add((path, now.Output));
                    changed.Add(path);
                }
            }
            if (FilterTerms.MethodsMatched(term, FilterTerms.FromTexts("after", after)).Count > 0)
            {
                return null;
            }
            var methods = FilterTerms.MethodsMatched(term, FilterTerms.FromTexts("before", before));
            if (methods.Count > 0)
            {
                return new Removal(commit, methods, changed);
            }
        }
        return null;
    }

    // The leg with the corrected check, and the lines kept for its done report: a retried finish no longer sees the term.
    private static LegRow WithGoneTerms(LegRow leg, string check, IReadOnlyCollection<string> lines) =>
        lines.Count == 0 ? leg : leg with
        {
            Check = check,
            GoneTerms = string.Join('\n', (leg.GoneTerms?.Split('\n') ?? []).Concat(lines).Distinct(StringComparer.Ordinal)),
        };
}
