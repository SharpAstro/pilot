using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>The closed PR reviews taken out of the state, kept in the review store (<see cref="IPrReviewRecords"/>: on disk in the node); null where the node keeps none (a test that drops no reviews).</summary>
    public IPrReviewRecords? PrReviewRecords { get; set; }

    /// <summary>
    /// The review of PR <paramref name="number"/> of <paramref name="repo"/>: live, else the one kept on disk after the node took it out of the state (#2280), else null.
    /// A kept one comes back into the state when it changes (<see cref="UpdatePrReview"/>, <see cref="PutPrReview"/>) or its PR is open again (<see cref="PutPullRequests"/>).
    /// </summary>
    public PrReviewRow? FindPrReview(string repo, int number)
    {
        var target = Verbs.PrTarget(repo, number);
        lock (_gate)
        {
            if (_prReviews.TryGetValue(target, out var live))
            {
                return live;
            }
        }
        if (PrReviewRecords?.Read(repo, number) is not { } kept)
        {
            return null;
        }
        // It may have come back, and changed, while the disk was read.
        lock (_gate)
        {
            return _prReviews.GetValueOrDefault(target) ?? kept;
        }
    }

    /// <summary>
    /// The closed reviews that may leave the live state, oldest first: closed before <paramref name="cutoff"/> and with nothing left that acts on them. A closed review
    /// is only one whose worktree went, so one stays while its PR is open or not known to be closed (it may still be queued, fixed or reviewed again), while it has a fixer, a claim, a second
    /// read or a fixer's left work to see to, and while a card about its PR is open or a session of it runs. So does the newest review of each repo: a repo
    /// that was only ever reviewed in is read on GitHub because the state holds a review of it (<see cref="PullRequestWatch.TrackedRepos"/>).
    /// </summary>
    public List<PrReviewRow> DroppablePrReviews(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var kept = KeptPrReviews();
            return [.. _prReviews.Where(r => IsOver(r.Value, cutoff) && !kept.Contains(r.Key)).Select(r => r.Value).OrderBy(r => r.ClosedAt)];
        }
    }

    // The PR targets whose review stays whatever its own row says. Under the lock.
    private HashSet<string> KeptPrReviews()
    {
        var kept = new HashSet<string>(_cards.Values.Where(c => c.State == CardState.Open).Select(c => c.Subject), StringComparer.OrdinalIgnoreCase);
        var running = _sessions.Values.Where(s => s.Pr is not null && s.State is not (SessionState.Ended or SessionState.Failed)).Select(s => s.Pr).ToHashSet();
        foreach (var repo in _prReviews.GroupBy(r => r.Value.Repo, StringComparer.OrdinalIgnoreCase))
        {
            kept.Add(repo.MaxBy(r => r.Value.StartedAt).Key);
            kept.UnionWith(repo.Where(r => running.Contains(r.Value.Number)).Select(r => r.Key));
        }
        return kept;
    }

    // Under the lock.
    private bool IsOver(PrReviewRow review, DateTimeOffset cutoff) =>
        review is
        {
            State: PrReviewState.Closed, ClosedAt: { } closed, Fixer: null, FixerDue: not true, FixClaim: null,
            FixLeftWorktree: null, FixLeftSuperseded: null, FixHeldKey: null, FixCarriedPatch: null,
        }
        && closed <= cutoff
        && !global::Pilot.Node.Flights.PrReviews.IsSecondReadOpen(review)
        && _pullRequests?.SaysNotOpen(review.Repo, review.Number, closed) == true;

    /// <summary>
    /// Takes the closed <paramref name="reviews"/> out of the live state through one journaled <see cref="PrReviewsRemovedEvent"/>: each is written to disk first, then the
    /// event goes out, so a crash between leaves files for reviews still live and nothing lost. One that changed since it was read, or is no longer droppable, is left.
    /// Returns how many went.
    /// </summary>
    public int RemovePrReviews(IReadOnlyCollection<PrReviewRow> reviews, DateTimeOffset cutoff)
    {
        var records = PrReviewRecords ?? throw new InvalidOperationException("this node keeps no PR review records");
        // Before the lock, which waits for no disk: a file of a review that then stays is only read once the review has gone, and is written again before that.
        records.Save(reviews);
        lock (_gate)
        {
            var kept = KeptPrReviews();
            string[] gone = [.. reviews.Select(r => (Target: Verbs.PrTarget(r.Repo, r.Number), Review: r))
                .Where(r => ReferenceEquals(_prReviews.GetValueOrDefault(r.Target), r.Review) && IsOver(r.Review, cutoff) && !kept.Contains(r.Target))
                .Select(r => r.Target)];
            if (gone.Length > 0)
            {
                Publish(new PrReviewsRemovedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Targets = gone });
            }
            return gone.Length;
        }
    }

    // A PR that is open again goes on from its old review: what walks the live reviews (the queue, the closed issues, a peer asking who holds the PR) meets it again,
    // but only from this node's next read of the repo. Until then a peer asking who holds the PR hears nothing of it (its load mirrors the live reviews only), and one
    // that reads the repo first may start a review without the old rounds. That window is accepted: it needs a PR reopened after its review left the state, and
    // answering peers from the kept records would take a new route on the wire.
    private void BringBackReviewsOf(PullRequestRow[] open)
    {
        foreach (var pr in open)
        {
            if (FindPrReview(pr.Repo, pr.Number) is not { } review)
            {
                continue;
            }
            lock (_gate)
            {
                if (!_prReviews.ContainsKey(Verbs.PrTarget(review.Repo, review.Number)))
                {
                    Publish(new PrReviewAddedEvent { Seq = _seq + 1, At = _time.GetUtcNow(), Review = review });
                }
            }
        }
    }
}
