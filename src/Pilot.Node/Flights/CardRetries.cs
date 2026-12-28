using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether something still tries what a card of the node's says failed (pilot #2220), from the rows the node holds: a fixer or review of the PR that runs,
/// is saved for a restart or waits for a slot, or a press of the card the node has not made yet; a push under way or due, or a later read of git not
/// made yet; a queue or a newer head after a merge queue removal; a session at work on a script the review refused. A card raised while it does is held
/// (<see cref="CardHeld.Retry"/>); <see cref="CardSettler"/> shows it, or closes it, when that is over.
/// </summary>
public sealed class CardRetries(NodeState state, PrReviews reviews)
{
    // A fixer's failure and its leftovers, and a review's, each about a PR.
    private static readonly HashSet<string> FixerKinds = new(StringComparer.Ordinal)
    {
        PrReviews.FixFailedKind, PrReviews.FixEndedKind, PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind,
    };

    private static readonly HashSet<string> ReviewKinds = new(StringComparer.Ordinal) { PrReviews.LostKind, PrReviews.WaitingKind, LegWatch.ReviewStalled };

    /// <summary>The words of a card held until a minute sweep has read git again and still finds the commits (<see cref="Confirm"/>).</summary>
    public const string ReadAgain = "git is read again at the next sweep";

    // A flight's commits not pushed, and a flight's merge the queue let go.
    private static readonly HashSet<string> FlightPushKinds = new(StringComparer.Ordinal) { StopGate.UnpushedKind, LegCommander.UnpushedHeadKind };
    private static readonly HashSet<string> FlightQueueKinds = new(StringComparer.Ordinal) { PrChecks.QueueDropped, PrChecks.MergeDropped };

    // A hand PR's merge the queue let go or refused.
    private static readonly HashSet<string> PrQueueKinds = new(StringComparer.Ordinal) { PrReviews.QueueDroppedKind, PrReviews.QueueRefusedKind };

    // A session's job the script review refused or could not review. A leg check's ring is about a flight and is not one: nothing tries it again.
    private static readonly HashSet<string> ScriptKinds = new(StringComparer.Ordinal) { CardKinds.ScriptRefused, CardKinds.ScriptUnreviewed };

    // The cards whose commits a sweep has found again since they were raised. In memory: a restarted node reads again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _confirmed = new(StringComparer.Ordinal);

    /// <summary>The flights' commander, asked what still pushes or merges a flight's branch; null looks at nothing of a flight.</summary>
    public Func<LegCommander?> Legs { get; init; } = () => null;

    /// <summary>A minute sweep read git after the card was raised and still found its commits: the read is no more a reason to hold it.</summary>
    public void Confirm(string cardId) => _confirmed[cardId] = 0;

    /// <summary>Forgets the reads of cards that are no longer open.</summary>
    public void Forget(IReadOnlySet<string> open)
    {
        foreach (var id in _confirmed.Keys.Where(id => !open.Contains(id)))
        {
            _confirmed.TryRemove(id, out _);
        }
    }

    /// <summary>Whether a card of this kind is held again when another try starts after it was shown: a merge queue's, whose fix goes on for long.</summary>
    public static bool HoldsAgain(string kind) => FlightQueueKinds.Contains(kind) || PrQueueKinds.Contains(kind);

    // What an approving verdict given after the card settles and a changes verdict does not: a fixer then starts and closes them.
    private static readonly HashSet<string> SettledByApproval = new(StringComparer.Ordinal) { PrReviews.FixFailedKind, PrReviews.FixEndedKind };

    // What any review's verdict given after the card settles. The other fixer kinds are closed where a fixer starts.
    private static readonly HashSet<string> SettledByVerdict = new(StringComparer.Ordinal)
    {
        PrReviews.FixHeadMovedKind, PrReviews.PushedUnreviewedKind, PrReviews.LostKind, PrReviews.WaitingKind, LegWatch.ReviewStalled,
    };

    /// <summary>Whether a card of this kind about this subject is one whose retries are looked at.</summary>
    public static bool Watches(string kind, string subject) =>
        subject.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal)
            ? FixerKinds.Contains(kind) || ReviewKinds.Contains(kind) || PrQueueKinds.Contains(kind) || kind == PrReviews.FixerWorkHeldKind
            : subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
                ? FlightPushKinds.Contains(kind) || FlightQueueKinds.Contains(kind)
                : subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) && ScriptKinds.Contains(kind);

    /// <summary>What still tries, in a few words, for a card of this kind and subject; null when nothing does. <paramref name="card"/> is the card already raised, if one is.</summary>
    /// <param name="unpushed">Given with a raise, a PR's card that names commits not on origin: it waits for a later read of git.</param>
    public string? Trying(string kind, string subject, string? detail, IReadOnlyList<CardChoice>? choices, CardRow? card = null, bool unpushed = false)
    {
        if (!Watches(kind, subject))
        {
            return null;
        }
        if (ScriptKinds.Contains(kind))
        {
            return AtWork(subject);
        }
        var readsAgain = FlightPushKinds.Contains(kind) || (card is null ? unpushed : card.Held?.Why == ReadAgain);
        if (readsAgain && (card is null || !_confirmed.ContainsKey(card.Id)))
        {
            return ReadAgain;
        }
        if (subject.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            var code = subject[Verbs.FlightTargetPrefix.Length..].Split('/')[0];
            return FlightPushKinds.Contains(kind) ? Legs()?.PushStillDue(code) : Legs()?.MergeStillTried(code);
        }
        if (PrRef.Parse(subject) is not { } pr)
        {
            return null;
        }
        var now = reviews.RetryStateOf(pr);
        if (now.Pushing)
        {
            return "its commits are being pushed";
        }
        if (PrQueueKinds.Contains(kind) && card is not null && now.Review?.QueuedAt > card.At)
        {
            return "the PR is queued again";
        }
        if (now.FixerWorks)
        {
            return "a fixer works on the PR";
        }
        if (now.Review?.FixerDue == true)
        {
            return "its fixer is saved for a restart";
        }
        if (now.Queued)
        {
            return "a start waits for a free slot";
        }
        // The review a stall card is about is the one running, so only a review started after the card is another try.
        if (now.Review is { State: PrReviewState.Reviewing } running && (kind != LegWatch.ReviewStalled || card is not null && running.StartedAt > card.At))
        {
            return "a review of the PR runs";
        }
        if (state.NodePresses?.Invoke(kind, subject, detail, choices) == true && (card is null || state.NodeLooked?.Invoke(card.Id) != true))
        {
            return "the node is about to press it";
        }
        return null;
    }

    // The session that handed a refused script over fixes it and hands it over again while it is at work.
    private string? AtWork(string subject)
    {
        var key = subject[Verbs.SessionTargetPrefix.Length..].Split('/')[0];
        return state.Sessions().Any(s => s.State == SessionState.Working && (s.Id == key || string.Equals(s.Name, key, StringComparison.Ordinal)))
            ? "its session is at work and hands the script over again"
            : null;
    }

    /// <summary>The fact that settled a held card: a review of its PR gave its verdict since. Null when none did.</summary>
    public string? Settled(CardRow card)
    {
        var approvalOnly = SettledByApproval.Contains(card.Kind);
        if (!approvalOnly && !SettledByVerdict.Contains(card.Kind) || PrRef.Parse(card.Subject) is not { } pr)
        {
            return null;
        }
        return reviews.RetryStateOf(pr).Review is { State: not PrReviewState.Reviewing, Verdict: { } verdict, FinishedAt: { } finished } && finished > card.At
            && (!approvalOnly || verdict == "approve")
            ? $"the review of {pr} gave its verdict ({verdict})"
            : null;
    }
}

public sealed partial class PrReviews
{
    /// <summary>What the node holds of a PR's tries: its row, whether a fixer of it still works, and whether a start waits for a slot.</summary>
    internal (PrReviewRow? Review, bool FixerWorks, bool Queued, bool Pushing) RetryStateOf(PrRef pr)
    {
        var review = Of(pr);
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        return (review, review is not null && LiveFixersOf(review).Any(s => !FixerFinished(s)), _queued.ContainsKey(target), _pushing.ContainsKey(target));
    }
}
