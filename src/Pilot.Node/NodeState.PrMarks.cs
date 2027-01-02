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
            PutMark(live is null, held, label, head);
            if (_pullRequests is { } prs)
            {
                PutMarked(prs, prs);
            }
        }
    }

    /// <summary>
    /// The node took <paramref name="label"/> off PR <paramref name="number"/> of <paramref name="repo"/>: its review row no longer keeps it, and the held PR row
    /// loses it at once, from the labels GitHub gave with it too, which were read before. Another label the row keeps stands.
    /// </summary>
    public void ClearPilotLabel(string repo, int number, string label)
    {
        var found = FindPrReview(repo, number);
        lock (_gate)
        {
            var live = _prReviews.GetValueOrDefault(Verbs.PrTarget(repo, number));
            if ((live ?? found) is { } held && held.MarkLabel == label)
            {
                PutMark(live is null, held, null, null);
            }
            if (_pullRequests is { } prs)
            {
                var without = prs;
                if (prs.PullRequests.Any(Carries))
                {
                    without = prs with { PullRequests = [.. prs.PullRequests.Select(p => Carries(p) ? p with { Labels = [.. p.Labels.Where(l => l != label)] } : p)] };
                }
                PutMarked(prs, without);
            }
        }

        bool Carries(PullRequestRow pr) => pr.Number == number && SameRepo(pr.Repo, repo) && pr.Labels.Contains(label);
    }

    // Caller holds the gate.
    private void PutMark(bool added, PrReviewRow held, string? label, string? head)
    {
        var next = held with { MarkLabel = label, MarkHead = head };
        if (next != held)
        {
            Publish(added
                ? new PrReviewAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next }
                : new PrReviewChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = next });
        }
    }

    // Caller holds the gate. Publishes the PR rows with their marks when that differs from what is held.
    private void PutMarked(PullRequestsRow held, PullRequestsRow next)
    {
        if (Marked(next) is var marked && !ReferenceEquals(marked, held))
        {
            Publish(new PullRequestsChangedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Row = marked });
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

    // The label this node wrote for the PR's head, else GitHub's as far as the head's own status bears it out (PrMark.OfLabels), as a label stays on past
    // the head it was written for. A flight's PR is marked by the flight, so its labels are the word.
    private string? MarkOf(PullRequestRow pr) =>
        pr is { Flight: null, HeadSha: { } head }
            && _prReviews.GetValueOrDefault(Verbs.PrTarget(pr.Repo, pr.Number)) is { MarkLabel: { } label, MarkHead: { } at }
            && string.Equals(at, head, StringComparison.OrdinalIgnoreCase)
            && PrMark.Of(label) is { } own
            ? own
            : PrMark.OfLabels(pr.Labels, pr.Review);
}
