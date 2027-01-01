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

    // How many later moves of the tests a term named are followed.
    private const int MovesFollowed = 5;

    // A commit after which tests are no longer where they were: their method names, and the whole test project before and after it.
    private sealed record Removal(string Commit, HashSet<string> Methods, FilterTerms.Project Before, FilterTerms.Project After);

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
                if (await AsItWasAsync(git, project, flight.Worktree, mergeBase, "HEAD", folders, cancellationToken) is not { } atBase)
                {
                    return (check, []);
                }
                var past = new BasePast(git, flight.Worktree, mergeBase, folders, atBase, cancellationToken);
                foreach (var term in unmatched)
                {
                    // A term the base still matches is the flight's own doing, whatever an older commit removed (#1157).
                    if (FilterTerms.MethodsMatched(term, atBase).Count > 0)
                    {
                        continue;
                    }
                    // Nor is one whose tests cannot be followed to the base dropped: they may still run there, under a name nobody would be told.
                    if (await past.RemovalAsync(term) is not { } removal || await past.MovedToAsync(removal) is not var (classes, later))
                    {
                        continue;
                    }
                    if (later)
                    {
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
                    : $"check term {term} was dropped: commit {commits[term]} of the base " + (elsewhere.Contains(term)
                        ? "moved its tests, and a later one removed them"
                        : "removed its tests")));
                // The classes the node widened the check with are not ones it named.
                var named = CheckReach.PlannedTerms(target.Segment);
                if (named.Count == 0)
                {
                    continue;
                }
                if (rewritten.NoneLeft)
                {
                    lines.Add($"no test the check named is left in {project.Name}, so it runs {(project.Files.Any(f => f.Invariant) ? "its invariant tests" : "a build of it")} instead");
                }
                else if (named.All(t => gone.TryGetValue(t.Text, out var classes) && classes.Count == 0))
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

    // The project at the commit, read from the same project at a later one: the files that differ between the two get the text they had. Null when git fails.
    private static async Task<FilterTerms.Project?> AsItWasAsync(IGit git, FilterTerms.Project project, string plane, string commit, string later, List<string> folders, CancellationToken cancellationToken)
    {
        // The whole file as context, so one call gives every old text.
        var diff = await git.RunAsync(["-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--no-renames", "--src-prefix=a/", "--dst-prefix=b/",
            "-U1000000", commit, later, "--", .. folders.Select(f => f == "." ? "*.cs" : f + "/*.cs")], plane, cancellationToken);
        return diff.Ok && FilterTerms.OldSides(diff.Output) is { } then
            ? FilterTerms.AsItWas(project, [.. then.Select(f => (Path.Combine(plane, f.Path), f.Text))])
            : null;
    }

    // The history one test project has in the base the plane holds: where the tests a term named went, commit by commit.
    private sealed class BasePast(IGit git, string plane, string mergeBase, List<string> folders, FilterTerms.Project atBase, CancellationToken cancellationToken)
    {
        private readonly Dictionary<string, FilterTerms.Project?> _at = new(StringComparer.Ordinal);

        private async Task<FilterTerms.Project?> AtAsync(string commit)
        {
            if (!_at.TryGetValue(commit, out var project))
            {
                _at[commit] = project = await AsItWasAsync(git, atBase, plane, commit, mergeBase, folders, cancellationToken);
            }
            return project;
        }

        /// <summary>
        /// The commit that left the term, which the base does not match, without a test. It is looked for among those that change how often the term's
        /// last name occurs: one of them, or, after one that leaves it matching (a namespace renamed in place, a class emptied), a later one.
        /// </summary>
        public async Task<Removal?> RemovalAsync(FilterTerms.Term term)
        {
            if (FilterTerms.LastName(term) is not { } name)
            {
                return null;
            }
            var log = await git.RunAsync(["log", "--no-renames", "--format=%H", $"--max-count={RemovalCommits}", $"-S{name}", mergeBase, "--", .. folders], plane, cancellationToken);
            foreach (var commit in log.Ok ? Lines(log.Output) : [])
            {
                if (await AtAsync(commit) is not { } after)
                {
                    return null;
                }
                if (FilterTerms.MethodsMatched(term, after).Count > 0)
                {
                    return await LossAsync(commit, p => FilterTerms.MethodsMatched(term, p), 1);
                }
                if (await AtAsync($"{commit}^") is not { } before)
                {
                    return null;
                }
                if (FilterTerms.MethodsMatched(term, before) is { Count: > 0 } methods)
                {
                    return new Removal(commit, methods, before, after);
                }
            }
            return null;
        }

        /// <summary>
        /// The classes the base has the removed tests in now, none when they are gone. Only a class that gained one of them where it was lost counts, never
        /// one that merely has a test of the same name, and each is followed to the base. Later says one was moved or removed again since. Null when one
        /// cannot be followed.
        /// </summary>
        public async Task<(List<string> Classes, bool Later)?> MovedToAsync(Removal removal)
        {
            var classes = new SortedSet<string>(StringComparer.Ordinal);
            var moves = new Queue<(string Class, HashSet<string> Methods, string Since)>();
            void Follow(Removal from)
            {
                foreach (var (name, gained) in FilterTerms.Gained(from.Before, from.After, from.Methods))
                {
                    moves.Enqueue((name, gained, from.Commit));
                }
            }
            HashSet<string> Held(FilterTerms.Project project, string name, IReadOnlySet<string> methods) => FilterTerms.Holding(project, methods).GetValueOrDefault(name) ?? [];
            Follow(removal);
            var followed = 0;
            while (moves.TryDequeue(out var move))
            {
                var here = Held(atBase, move.Class, move.Methods);
                if (here.Count > 0)
                {
                    classes.Add(move.Class);
                }
                var gone = move.Methods.Except(here).ToHashSet(StringComparer.Ordinal);
                if (gone.Count == 0)
                {
                    continue;
                }
                if (followed++ == MovesFollowed || await LossAsync(move.Since, p => Held(p, move.Class, gone), gone.Count) is not { } next)
                {
                    return null;
                }
                Follow(next);
                gone.ExceptWith(next.Methods);
                if (gone.Count > 0)
                {
                    moves.Enqueue((move.Class, gone, next.Commit));
                }
            }
            return ([.. classes], followed > 0);
        }

        // The commit past since that left fewer than least of the tests, of which the commit at since holds that many and the base fewer. Looked for from
        // the base back in growing steps, then halved, as it is most often among the newest and each look reads the files changed since.
        private async Task<Removal?> LossAsync(string since, Func<FilterTerms.Project, HashSet<string>> tests, int least)
        {
            var log = await git.RunAsync(["log", "--first-parent", "--format=%H", $"{since}..{mergeBase}", "--", .. folders], plane, cancellationToken);
            var commits = log.Ok ? Lines(log.Output) : [];
            if (commits.Length == 0)
            {
                return null;
            }
            var (without, with) = (0, 1);
            while (with < commits.Length)
            {
                if (await AtAsync(commits[with]) is not { } project)
                {
                    return null;
                }
                if (tests(project).Count >= least)
                {
                    break;
                }
                (without, with) = (with, with * 2);
            }
            with = Math.Min(with, commits.Length);
            while (with - without > 1)
            {
                var middle = (with + without) / 2;
                if (await AtAsync(commits[middle]) is not { } project)
                {
                    return null;
                }
                (without, with) = tests(project).Count >= least ? (without, middle) : (middle, with);
            }
            if (await AtAsync($"{commits[without]}^") is not { } before || await AtAsync(commits[without]) is not { } after || tests(before).Count < least)
            {
                return null;
            }
            return new Removal(commits[without], tests(before).Except(tests(after)).ToHashSet(StringComparer.Ordinal), before, after);
        }

        private static string[] Lines(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // The leg with the corrected check, and the lines kept for its done report: a retried finish no longer sees the term.
    private static LegRow WithGoneTerms(LegRow leg, string check, IReadOnlyCollection<string> lines) =>
        lines.Count == 0 ? leg : leg with
        {
            Check = check,
            GoneTerms = string.Join('\n', (leg.GoneTerms?.Split('\n') ?? []).Concat(lines).Distinct(StringComparer.Ordinal)),
        };
}
