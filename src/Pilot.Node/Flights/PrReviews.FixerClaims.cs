using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The most code names one look reads from a fixer's comments.</summary>
    internal const int MaxClaimedNames = 20;

    [GeneratedRegex("`([^`\\r\\n]+)`")]
    private static partial Regex BacktickSpan();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)*(\\(\\))?$")]
    private static partial Regex DottedIdentifier();

    /// <summary>
    /// The code names a comment gives in backticks: a span that is one identifier (a dotted <c>Type.Member</c> taken as its last part), at least 8
    /// characters with a lower-case letter and two upper-case ones, so a name (<c>StalledDwell</c>) and not a word, a keyword, a command or a path.
    /// Distinct, in the order given, at most <see cref="MaxClaimedNames"/>.
    /// </summary>
    internal static IReadOnlyList<string> ClaimedNames(string comment)
    {
        var names = new List<string>();
        foreach (Match span in BacktickSpan().Matches(comment))
        {
            var text = span.Groups[1].Value.Trim();
            if (!DottedIdentifier().IsMatch(text))
            {
                continue;
            }
            var name = text.EndsWith("()", StringComparison.Ordinal) ? text[..^2] : text;
            name = name[(name.LastIndexOf('.') + 1)..];
            if (name.Length >= 8 && name.Count(char.IsUpper) >= 2 && name.Any(char.IsLower) && !names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name);
                if (names.Count == MaxClaimedNames)
                {
                    break;
                }
            }
        }
        return names;
    }

    /// <summary>
    /// The names of <paramref name="names"/> found in neither the pushed head nor the reviewed head of the clone (so not a rename or a removal): what a
    /// fixer's comment claims and its push lacks. A git failure returns none: the look never holds a review.
    /// </summary>
    private async Task<IReadOnlyList<string>> MissingNamesAsync(string clone, string pushed, string reviewed, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        try
        {
            foreach (var name in names)
            {
                var inPushed = await git.RunAsync(["grep", "-l", "-F", "-e", name, pushed], clone, cancellationToken);
                if (inPushed.Ok)
                {
                    continue;
                }
                if (inPushed.ExitCode != 1)
                {
                    return [];
                }
                var inReviewed = await git.RunAsync(["grep", "-l", "-F", "-e", name, reviewed], clone, cancellationToken);
                if (inReviewed.Ok)
                {
                    continue;
                }
                if (inReviewed.ExitCode != 1)
                {
                    return [];
                }
                missing.Add(name);
            }
        }
        catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
        {
            return [];
        }
        return missing;
    }

    /// <summary>The text that resumes a fixer whose PR comment names code its pushed head lacks.</summary>
    private static string ClaimsText(IReadOnlyList<string> missing, string pushed) =>
        $"Your PR comment names {string.Join(", ", missing.Select(n => $"`{n}`"))}, but the head you pushed ({CommitRefs.Short(pushed)}) holds no {string.Join(", no ", missing)}. "
        + "If you said it is made, make it, build and test it through pilot run, push and correct your comment; if your comment did not call it made, end your turn.";

    /// <summary>
    /// The one look at an idle fixer's claims before its push is reviewed (pilot #1926): the names its comments (by gh's login, since the review was posted, less the node's own design-decision comment, which the same login posts)
    /// give in backticks, looked for in the pushed head. When some are in neither it and the reviewed head, the fixer is resumed once and true is
    /// returned, so no review starts yet. A conflict fixer, a second look, no comment or a failed read or git run is false.
    /// </summary>
    private async Task<bool> ResumeOverMissingClaimsAsync(PrRef pr, PrReviewRow review, SessionRow live, string pushed, CancellationToken cancellationToken)
    {
        if (live.State != SessionState.Idle || ResumeFixer is not { } resume || review.FixingConflict == true
            || review.FixerJob is not { } job || !string.Equals(live.Id, job, StringComparison.Ordinal)
            || string.Equals(review.FixerClaimsLookedJob, job, StringComparison.Ordinal))
        {
            return false;
        }
        // Marked on the row before the look, so a restart (or a second sweep) never looks again at this fixer: it is resumed over its claims at most once.
        if (Of(pr) is { } latest)
        {
            state.PutPrReview(latest with { FixerClaimsLookedJob = job });
        }
        IReadOnlyList<string> missing;
        try
        {
            var since = review.PostingAt ?? review.FinishedAt ?? review.StartedAt;
            var login = await github.LoginAsync(cancellationToken);
            var clone = TrackedClone(pr) ?? review.ClonePath;
            var comments = await github.PrCommentsAsync(clone, pr.Number, cancellationToken);
            var text = string.Join("\n", comments.Where(c => c.CreatedAt > since && string.Equals(c.Author, login, StringComparison.OrdinalIgnoreCase)
                && !c.Body.TrimStart().StartsWith(DesignDecisionMirror.BodyStart, StringComparison.Ordinal)).Select(c => c.Body));
            var names = ClaimedNames(text);
            if (names.Count == 0)
            {
                return false;
            }
            missing = await MissingNamesAsync(clone, pushed, review.Head, names, cancellationToken);
        }
        catch (FlightException)
        {
            return false;
        }
        if (missing.Count == 0)
        {
            return false;
        }
        string? refused;
        try
        {
            refused = await resume(job, ClaimsText(missing, pushed), cancellationToken);
        }
        catch (FlightException ex)
        {
            refused = ex.Message;
        }
        if (refused is null)
        {
            return true;
        }
        Error.WriteLine($"pr reviews: {pr}'s idle fixer could not be resumed over its comment's missing names: {refused}");
        return false;
    }
}
