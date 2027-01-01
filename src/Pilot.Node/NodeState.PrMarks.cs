using Pilot.Contracts;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>
    /// The node wrote <paramref name="label"/> on PR <paramref name="number"/> of <paramref name="repo"/> for <paramref name="head"/> (pilot #2021): its review
    /// row keeps it, and the held PR row says it at once, before the watch reads GitHub again. A PR with no review row keeps nothing.
    /// </summary>
    public void NotePilotLabel(string repo, int number, string head, string label)
    {
        // Read before the lock, which waits for no disk.
        var found = FindPrReview(repo, number);
        lock (_gate)
        {
            var live = _prReviews.GetValueOrDefault(Verbs.PrTarget(repo, number));
            if ((live ?? found) is not { } held)
            {
                return;
            }
            var next = held with { MarkLabel = label, MarkHead = head };
            if (next != held)
            {
                Publish(live is null
                    ? new PrReviewAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next }
                    : new PrReviewChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next });
            }
            if (_pullRequests is { } prs && Marked(prs) is var marked && !ReferenceEquals(marked, prs))
            {
                Publish(new PullRequestsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = marked });
            }
        }
    }

    // Caller holds the gate. Each PR with its mark; the same row when none differs.
    private PullRequestsRow Marked(PullRequestsRow read)
    {
        PullRequestRow[]? next = null;
        for (var i = 0; i < read.PullRequests.Length; i++)
        {
            var pr = read.PullRequests[i];
            if (MarkOf(pr) is var mark && mark != pr.Mark)
            {
                next ??= [.. read.PullRequests];
                next[i] = pr with { Mark = mark };
            }
        }
        return next is null ? read : read with { PullRequests = next };
    }

    // The label this node wrote for the PR's head, else GitHub's. A flight's PR is marked by the flight, so its labels are the word.
    private string? MarkOf(PullRequestRow pr) =>
        pr is { Flight: null, HeadSha: { } head }
            && _prReviews.GetValueOrDefault(Verbs.PrTarget(pr.Repo, pr.Number)) is { MarkLabel: { } label, MarkHead: { } at }
            && string.Equals(at, head, StringComparison.OrdinalIgnoreCase)
            && PrMark.Of(label) is { } own
            ? own
            : PrMark.Of(pr.Labels);
}
