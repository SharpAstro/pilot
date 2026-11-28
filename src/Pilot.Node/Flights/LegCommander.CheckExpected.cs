using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>#1429: the merge's waits for a checks list GitHub did not answer, and for a required check it expects but has not seen.</summary>
public sealed partial class LegCommander
{
    /// <summary>What an armed merge says while every check shown is green and one GitHub requires has yet to be created.</summary>
    public const string AwaitingCheckLine = "merging when checks pass: a required check has yet to report";

    /// <summary>
    /// Checks still run, or GitHub did not say where they stand: not merged blind (the queue would refuse it for a required check it
    /// cannot see). The merge waits, and the armed path asks again at a later look.
    /// </summary>
    private async Task<(bool Merged, string? Made, string? Way)> ArmForChecksAsync(FlightRow flight, PullRequest pr, string method, ChecksSummary? checks, bool byAutopilot, CancellationToken cancellationToken)
    {
        if (checks is { IsUnread: true })
        {
            const string unread = "GitHub did not say where the checks stand; the node asks again";
            SetEntry(flight.Code, MergeEntryState.Checks, unread, cardNote: unread);
            return await ArmAsync(flight, pr, method, null, unread, byAutopilot, cancellationToken);
        }

        var pending = Math.Max((checks?.Total ?? 0) - (checks?.Done ?? 0), 0);
        SetEntry(flight.Code, MergeEntryState.Checks, $"waiting for checks ({pending} pending)", cardNote: $"waiting for checks ({pending} pending)");
        return await ArmAsync(flight, pr, method, checks, null, byAutopilot, cancellationToken);
    }

    /// <summary>
    /// GitHub's "Required status check X is expected": a fresh read (not the look's) says whether checks still run. Pending or unread
    /// arms and rings nothing; with none at all (null) or every check finished it is a passing refusal, asked again on PassingBackoff
    /// and rung at the third try.
    /// </summary>
    private async Task<(bool Merged, string? Made, string? Way)> CheckExpectedAsync(FlightRow flight, PullRequest pr, string method, LandOutcome outcome, bool byAutopilot, CancellationToken cancellationToken)
    {
        LookSnapshot.Current?.Drop(flight.RepoPath, pr.Number);
        var fresh = await OffLockAsync(flight, () => github.ChecksSummaryAsync(flight.RepoPath, pr.Number, cancellationToken));
        if (fresh is not null && (fresh.Status == ChoiceStatus.Pending || fresh.IsUnread))
        {
            return await ArmAsync(flight, pr, method, fresh, AwaitingCheckLine, byAutopilot, cancellationToken);
        }

        throw RefusalOf(pr.Number, outcome);
    }
}
