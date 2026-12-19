using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class LegCommander
{
    /// <summary>
    /// Why a reviewer's pass is refused for its PR's CI, or null when the checks are not failing (#1351). Three flights' reviews passed heads
    /// that every CI run had failed, and their PRs read <c>pilot: passed</c>: a fixer's push it had not built (tianwen #2508), a Gui test no
    /// leg's check ran (PIL1190), and Slow tests only CI runs (PIL1410). A pass waits for green; changes name the failure. Checks still
    /// running or not read are no refusal: the merge waits for green CI by itself. A PR whose only failed checks are outside reviews that never
    /// reached a model is no refusal either (#1797, judged by <see cref="OutsideReviewOnlyAsync"/> for the head the review reads): the red check
    /// still holds the merge, and the node's rerun after the reset turns it green or fails it for real. The same holds for a PR whose only red is a
    /// network error in a setup step (#1992, <see cref="NetworkRerunStepAsync"/>, a decided verdict only, never <see cref="PendingStep"/>): its failed run is run again once. A person's pass-anyway of changes is theirs, and is not asked.
    /// </summary>
    private async Task<string?> RedCiAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.PullRequest is not { } number
            || await OffLockAsync(flight, () => github.ChecksSummaryAsync(flight.RepoPath, number, cancellationToken)) is not { Ci: ChoiceStatus.Failing } red)
        {
            return null;
        }
        if (flight.Review?.ReviewedHead is { Length: > 0 } head
            && await OffLockAsync(flight, () => OutsideReviewOnlyAsync(flight, number, head, cancellationToken)))
        {
            return null;
        }
        if (flight.Review?.ReviewedHead is { Length: > 0 } networkHead
            && await OffLockAsync(flight, () => NetworkRerunStepAsync(flight, number, networkHead, cancellationToken)) is { } networkStep
            && networkStep != PendingStep)
        {
            // A network error in a setup step is no refusal either (#1992): its failed run is run again once, and the red check still holds the merge.
            // Only a decided verdict waives the gate: a failure in a run still going (PendingStep) is not read yet and may be a real build or test
            // failure, so its pass stays refused as for any red check.
            return null;
        }
        var failed = red.FailedName is { Length: > 0 } name ? $"{name}{(red.FailedLink is { Length: > 0 } link ? $", {link}" : "")}" : "a check";
        return $"{flight.Code}'s PR #{number} has CI failing ({failed}): a pass waits for green CI. Give changes with the failure under `## Blocking`, " +
            "naming the failing test or step, or wait for the run that is meant to fix it";
    }
}
