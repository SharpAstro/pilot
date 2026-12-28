using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    // A start the node made on its own, not needed: no card, one line. A command's own refusal is logged by the command.
    private Task SayNoFixerNeededAsync(NoFixerNeededException ex) => Error.WriteLineAsync($"pr reviews: no fixer started: {ex.Message}");

    /// <summary>
    /// Why the node must not start a review of this PR's push now, or null when one may: the PR is open and its head, as GitHub reads it
    /// now, has no review yet (a review row on that head, or one still reviewing, is a review). While GitHub still shows the head the
    /// earlier review was of, the push has not shown yet, so the answer is a reason and a later look asks again.
    /// </summary>
    public async Task<string?> WhyNoReviewAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            return $"{pr} is {read.State.ToLowerInvariant()}, not open";
        }
        if (read.Head.Length == 0)
        {
            return "GitHub did not say the PR's head";
        }
        return Of(pr) is { State: not PrReviewState.Closed } review && string.Equals(review.Head, read.Head, StringComparison.OrdinalIgnoreCase)
            ? $"a review already {(review.State == PrReviewState.Reviewing ? "runs" : "stands")} at {CommitRefs.Short(review.Head)}, the head GitHub reads now"
            : null;
    }
}
