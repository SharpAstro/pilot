using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A failed-checks review the node recorded for a head that has since been replaced by one with green checks: its queued fix round has
/// nothing to fix, so the flight goes to its review instead (pilot #2155, DOT243).
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The Handled card of a fix round dropped because a newer head of the PR passed its checks.</summary>
    public const string ReplacedHeadKind = "review-replaced-head";

    /// <summary>
    /// The sweep's step, before the waiting go-arounds are sent: from the state alone it picks the flights whose Changes review names a
    /// failed head that is no longer theirs, and only for those asks GitHub. Read from the report and the rows, so it holds for a round
    /// queued before this change and for one whose memory a restarted node lost. It starts no reviewer: with no review the flight's next
    /// step is its review, taken by the usual path.
    /// </summary>
    internal async Task DropRoundsOfReplacedHeadsAsync(CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => FailedHeadToJudge(f) is not null && !_calling.ContainsKey(f.Code)).ToList())
        {
            try
            {
                await DropRoundOfReplacedHeadAsync(flight, cancellationToken);
            }
            catch (FlightException ex)
            {
                await Error.WriteLineAsync($"review: {flight.Code}'s round for the failed checks of a replaced head was not judged: {ex.Message}");
            }
        }
    }

    // The failed head of a flight whose round may be dropped for its review, as the state alone says; null when it may not.
    private string? FailedHeadToJudge(FlightRow flight)
    {
        if (!SweepAdvances(flight) || flight is not { PullRequest: not null, Review: { State: ReviewState.Changes } review }
            || FailedHeadOf(review.Report) is not { } failed
            || state.Legs(flight.Code) is not { Length: > 0 } legs || legs.Any(l => l.State != LegState.Done)
            || Starting(flight.Code) || ReviewLoopHeld(flight)
            || PendingRound.Of(legs)?.PendingRound is { } waiting && !IsFailedChecksRound(waiting))
        {
            return null;
        }
        // The node's last push says more than GitHub's last look only when it is newer than the verdict on the failed head: an older one
        // differs from a head someone else pushed, which the look already names, and would ask GitHub on every sweep the round waits.
        var pushedSince = flight.GitHubHead is not { Length: > 0 } || (flight.PushedAt is { } pushed && review.FinishedAt is { } said && pushed > said);
        return new[] { flight.GitHubHead, pushedSince ? flight.PushedHead : null }.Any(head => head is { Length: > 0 } && !IsHead(head, failed)) ? failed : null;
    }

    // The node's own round for failed checks, and nothing else it sends as itself: an answered design question's round (AnsweredDesignAsync)
    // is sent as the node too, and dropping it would lose the answer.
    private static bool IsFailedChecksRound(PendingRound waiting) =>
        waiting is { Who: LegWatch.Who, PersonsWord: null } && FailedHeadOf(waiting.Args.FirstOrDefault()) is not null;

    private static bool IsHead(string head, string shortSha) => head.StartsWith(shortSha, StringComparison.OrdinalIgnoreCase);

    private async Task DropRoundOfReplacedHeadAsync(FlightRow seen, CancellationToken cancellationToken)
    {
        if (seen.PullRequest is not { } number || FailedHeadToJudge(seen) is not { } failed)
        {
            return;
        }
        var legs = LegsAsJudged(seen.Code);
        var waiting = PendingRound.Of(state.Legs(seen.Code))?.PendingRound;
        // The sweep holds no lock, so GitHub is asked plainly here.
        if (await github.PullRequestAsync(seen.RepoPath, seen.Branch, cancellationToken) is not { State: "OPEN" } pr || pr.Number != number
            || pr.Head.Length == 0 || IsHead(pr.Head, failed)
            || await github.ChecksSummaryAsync(seen.RepoPath, number, cancellationToken) is not { Ci: ChoiceStatus.Passing })
        {
            return;
        }
        // Not EnterAsync: that waits for a call out, without limit for a stuck one, and the sweep takes the flights one at a time. A flight
        // with any call out is left to the next sweep.
        await _one.WaitAsync(cancellationToken);
        if (_calling.ContainsKey(seen.Code))
        {
            _one.Release();
            return;
        }
        var call = Calling(seen.Code, "having a replaced head's fix round dropped");
        try
        {
            var roundNow = PendingRound.Of(state.Legs(seen.Code));
            var waitingNow = roundNow?.PendingRound;
            if (state.Flights().FirstOrDefault(f => f.Code == seen.Code) is not { } now || FailedHeadToJudge(now) != failed
                || now.Review?.Report != seen.Review?.Report || !LegsAsJudged(seen.Code).SequenceEqual(legs) || !ReferenceEquals(waitingNow, waiting))
            {
                return;
            }
            if (roundNow is not null)
            {
                ForgetRound(seen.Code, roundNow.Name);
            }
            // Queued is left as it is: the review's own start rewrites or clears it, so the flight keeps its place.
            state.UpdateFlight(seen.Code, f => f with { Review = null, FailedTests = null });
            var target = Verbs.FlightTarget(seen.Code);
            state.CloseCardsAbout(target, $"the checks of the newer head {CommitRefs.Short(pr.Head)} passed", ReviewChanges, CiBudgets.ChecksFailedKind);
            state.RaiseCard(CardBin.Handled, ReplacedHeadKind, target, $"{seen.Code}'s newer head passes its checks: no fix round, a review instead",
                $"The checks failed on {failed}, and the PR's head is now {CommitRefs.Short(pr.Head)}, whose checks passed: the node dropped the fix round for {failed} and reviews {CommitRefs.Short(pr.Head)} instead.",
                link: seen.PullRequestUrl, cause: $"{failed}>{pr.Head}");
        }
        finally
        {
            call.Dispose();
            _one.Release();
        }
    }

    private (string Name, LegState State, int GoArounds, DateTimeOffset? FinishedAt)[] LegsAsJudged(string code) =>
        [.. state.Legs(code).OrderBy(l => l.Order).Select(l => (l.Name, l.State, l.GoArounds, l.FinishedAt))];
}
