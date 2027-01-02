using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// Whether a fixer's push changed none of the files its round's blocking findings name (pilot #1936), as a flight's fix round is read
    /// (<c>LegCommander.FixUntouchedAsync</c>): the commits between the head the findings were made at and the pushed head, read in
    /// <paramref name="tree"/> where both heads are. True when none touched a named file (a named type or the test file of a named file counts
    /// as touching, <see cref="ReviewFindings.Touches"/>). Null when it cannot say: a conflict fixer's push (an answer to the base, not to the findings),
    /// a last round that did not ask for changes or was made at another head, no named file, no folder, or git failing, so nothing holds on a guess.
    /// </summary>
    private async Task<bool?> FixPushUntouchedAsync(PrReviewRow review, string? tree, string pushedHead, CancellationToken cancellationToken)
    {
        if (review.FixingConflict == true || tree is not { Length: > 0 } || !Planes.IsCheckout(tree) || pushedHead.Length == 0
            || review.Rounds?.OrderBy(r => r.Round).LastOrDefault() is not { Verdict: ReviewState.Changes, Head: { Length: > 0 } before } round
            || !string.Equals(before, review.Head, StringComparison.OrdinalIgnoreCase)
            || string.Equals(before, pushedHead, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var findings = ReviewFindings.Read(round.Findings);
        if (findings.BlockingFiles.Count == 0)
        {
            return null;
        }
        var changed = await git.RunAsync(["log", "--first-parent", "--no-merges", "--name-only", "--format=", $"{before}..{pushedHead}"], tree, cancellationToken);
        return changed.Ok ? !findings.Touches(changed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : null;
    }

    /// <summary>
    /// What follows a fixer's end when its round pushed <paramref name="head"/>: what the push touched is recorded, the push is counted and one fresh
    /// review starts at that head. <paramref name="review"/> is the row as it was before the end.
    /// </summary>
    private async Task ReviewFixersPushAsync(PrRef pr, PrReviewRow review, bool? untouched, string head, CancellationToken cancellationToken)
    {
        RecordFixUntouched(pr, untouched, head);
        // Counted once the fixer is ended (the row no longer names it), so a folder held open and tried again next sweep is not counted twice (pilot #1734).
        if (review.FixingConflict != true && review.FixerAdopted != true && Of(pr) is { FixPushes: { } pushedSoFar } pushedRow)
        {
            state.PutPrReview(pushedRow with { FixPushes = pushedSoFar + 1 });
        }
        try
        {
            await StartAsync(pr, cancellationToken);
        }
        catch (FlightException ex)
        {
            state.RaiseCard(CardBin.ForYou, PushedUnreviewedKind, Verbs.PrTarget(review.Repo, review.Number), $"{pr}: the fixer pushed, but its review could not start: {LegCommander.OneLine(ex.Message)}", $"{ex.Message}\nThe push stands; the review has not started on it.",
                [new CardChoice { Label = "Review the fixer's push", Verb = Verbs.ReviewPr, Target = Verbs.PrTarget(review.Repo, review.Number) }], link: review.Url);
        }
    }

    /// <summary>Records on the row what <see cref="FixPushUntouchedAsync"/> read, with the head it is about, for the review of that head to carry to its round.</summary>
    private void RecordFixUntouched(PrRef pr, bool? untouched, string pushedHead)
    {
        if (Of(pr) is { } latest)
        {
            state.PutPrReview(latest with { FixUntouched = untouched, FixUntouchedHead = untouched is null ? null : pushedHead });
        }
    }
}
