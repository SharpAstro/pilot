namespace Pilot.Contracts;

/// <summary>
/// The words of a <c>pilot:</c> label that say where pilot's work on a PR stands (<see cref="PullRequestRow.Mark"/>). The node's label writer decides which one
/// a PR carries; these are the words without the <see cref="LabelPrefix"/>. The labels a person puts on (priority, hold, recheck and the like) are none of them.
/// </summary>
public static class PrMark
{
    public const string LabelPrefix = "pilot: ";

    public const string Reviewing = PullRequestReview.Reviewing;

    public const string Changes = PullRequestReview.Changes;

    public const string Passed = PullRequestReview.Passed;

    public const string Fixing = "fixing";

    public const string Points = "points";

    public const string Addressed = "addressed";

    public const string Conflicts = "conflicts";

    public const string Queued = "queued";

    // Should a PR carry several (the swap leaves one), the one that holds it back wins.
    private static readonly string[] Words = [Reviewing, Fixing, Points, Changes, Addressed, Passed, Conflicts, Queued];

    /// <summary>The mark's word <paramref name="label"/> carries, or null when it is no status label of pilot's.</summary>
    public static string? Of(string? label) =>
        label is not null && label.StartsWith(LabelPrefix, StringComparison.Ordinal) && Words.Contains(label[LabelPrefix.Length..]) ? label[LabelPrefix.Length..] : null;

    /// <summary>The mark among a PR's labels, or null when it carries none.</summary>
    public static string? Of(IEnumerable<string> labels)
    {
        var found = labels.Select(Of).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return Words.FirstOrDefault(found.Contains);
    }

    /// <summary>
    /// The mark among a PR's labels as GitHub gave them, held to what the <c>pilot/review</c> status of its head says (<paramref name="review"/>, the
    /// <see cref="PullRequestReview"/> word, null for none there). A label stays on a PR when a push moves its head, so <see cref="Passed"/> is the word only where
    /// the head's own status passed, and an earlier verdict's label on a head that is being read is <see cref="Reviewing"/>.
    /// </summary>
    public static string? OfLabels(IEnumerable<string> labels, string? review) => (Of(labels), review) switch
    {
        (Passed or Changes, PullRequestReview.Reviewing) => Reviewing,
        (Passed, not PullRequestReview.Passed) => null,
        (var mark, _) => mark,
    };

    /// <summary>Whether a PR marked <paramref name="mark"/> is not ready to merge: a review is running or to come, or it left something to change.</summary>
    public static bool Holds(string? mark) => mark is Reviewing or Changes or Fixing or Points or Addressed;

    /// <summary>What a PR marked <paramref name="mark"/> waits for; null for no mark that says anything of pilot's review.</summary>
    public static string? Waits(string? mark) => mark switch
    {
        Reviewing => "Pilot is reading this commit; its verdict comes next",
        Changes => "Pilot's review asks for changes: they are made and reviewed before it merges",
        Fixing => "A fixer is making the review's changes or notes; its push is reviewed before it merges",
        Points => "The review passed and left points no fixer is on yet: they are made, by a fixer or by you, before it merges",
        Addressed => "The changes asked for were made; no review has read them yet",
        Passed => "Pilot's review passed on its reviewed head",
        _ => null,
    };
}

/// <summary>
/// What a client shows for a PR row, from GitHub's merge state and pilot's <see cref="PullRequestRow.Mark"/> together: the one rule the list, the counts, the sort
/// order, the page's cells and its actions read. A PR GitHub calls ready that pilot has marked as not done is shown as what it waits for, never as Ready.
/// </summary>
/// <param name="Kind">The kind to colour, count and rank by: <see cref="PullRequestRow.Kind"/>, or for a held Ready the kind it is worded as.</param>
/// <param name="State">The words of the state column and list.</param>
/// <param name="Review">What the review column says (<see cref="PrMark"/> or <see cref="PullRequestReview"/> words), null for none.</param>
/// <param name="NeedsMe">Whether it waits on the person.</param>
/// <param name="Held">Whether pilot's mark holds it back from merging, whatever GitHub says.</param>
public sealed record PullRequestShown(PullRequestKind Kind, string State, string? Review, bool NeedsMe, bool Held)
{
    public bool Ready => Kind == PullRequestKind.Ready;

    public int Rank => PullRequestStates.Rank(Kind);

    public static PullRequestShown Of(PullRequestRow pr)
    {
        var mark = pr.Mark;
        var held = PrMark.Holds(mark);
        // Queued and conflicts say where it stands, not what the review found: the review column keeps the review's own answer.
        var review = held || mark == PrMark.Passed ? mark : pr.Review;
        if (!held || pr.Kind != PullRequestKind.Ready)
        {
            return new PullRequestShown(pr.Kind, pr.Label, review, pr.NeedsMe, held);
        }
        var (kind, state, needsMe) = mark switch
        {
            PrMark.Changes => (PullRequestKind.ChangesRequested, "Changes requested", true),
            PrMark.Reviewing => (PullRequestKind.AwaitingCheck, "Reviewing", false),
            PrMark.Fixing => (PullRequestKind.AwaitingCheck, "Fixing", false),
            PrMark.Points => (PullRequestKind.AwaitingCheck, "Points left", false),
            _ => (PullRequestKind.AwaitingCheck, "Awaiting review", false),
        };
        return new PullRequestShown(kind, state, review, needsMe, true);
    }
}
