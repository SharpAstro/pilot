using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// Draft follows the verdict for a PR outside a flight (PIL483): ready from the start of a review, a draft only on
    /// changes. A flight's PR is skipped, its draft is the flight path's. GitHub refusing it is a For-you card, as a label is.
    /// </summary>
    private async Task SetDraftAsync(PrReviewRow review, bool draft, CancellationToken cancellationToken)
    {
        if (FlightOwns(review))
        {
            return;
        }
        try
        {
            await github.SetDraftAsync(review.ClonePath, review.Number, draft, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            state.RaiseCard(CardBin.Handled, PrMarks.RefusedKind, Verbs.PrTarget(review.Repo, review.Number),
                $"GitHub refused to mark {review.Repo}#{review.Number} {(draft ? "a draft" : "ready")}: {LegCommander.OneLine(ex.Message)}", $"{ex.Message}. The review itself stands.", link: review.Url);
        }
    }

    /// <summary>
    /// Sets the <see cref="PilotMarks.StatusContext"/> status on the head the review read (#222), as a flight's review does on
    /// its PR. GitHub refusing it is a For-you card, never a failed review: the status is a mark, the review stands without it.
    /// </summary>
    private async Task SetStatusAsync(PrReviewRow review, string status, string description, string? link, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        try
        {
            await github.SetCommitStatusAsync(review.ClonePath, review.Head, status, description, link, cancellationToken);
            // A refusal an earlier write left is over once one goes through.
            state.CloseCardsAbout(subject, "set on GitHub", PrMarks.RefusedKind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            state.CloseCardsAbout(subject, "refused again", PrMarks.RefusedKind);
            state.RaiseCard(CardBin.Handled, PrMarks.RefusedKind, subject, $"GitHub refused the {PilotMarks.StatusContext} status on {review.Repo}#{review.Number}: {LegCommander.OneLine(ex.Message)}",
                $"{ex.Message}. The review itself stands.", link: review.Url);
        }
    }

    /// <summary>
    /// Sets the <c>pilot:</c> label the review calls for on the PR (<see cref="LabelOfAsync"/>). Refused, it is a For-you card as the status is,
    /// never a failed review.
    /// </summary>
    private async Task SetLabelAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        // A flight's PR keeps the flight's label (passed, conflicts, queued): PrMarks writes it only when its own changes, so
        // one set here would stand over it unrepaired.
        if (FlightOwns(review))
        {
            return;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        var label = PilotMarks.Passed;
        try
        {
            label = await LabelOfAsync(review, cancellationToken);
            await WriteLabelAsync(review.ClonePath, review.Repo, review.Number, review.Head, label, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            state.RaiseCard(CardBin.Handled, PrMarks.RefusedKind, subject, $"GitHub refused the {label} label on {review.Repo}#{review.Number}: {LegCommander.OneLine(ex.Message)}",
                $"{ex.Message}. The review itself stands.", link: review.Url);
        }
    }

    /// <summary>
    /// The one place a PR's <c>pilot:</c> label is written outside a flight's marks: GitHub first, then the review row keeps it with the head it is for, so the
    /// node's PR rows say it at once (pilot #2021). A refusal throws and nothing is kept.
    /// </summary>
    internal async Task WriteLabelAsync(string clonePath, string repo, int number, string head, string label, CancellationToken cancellationToken)
    {
        await github.SetPilotLabelAsync(clonePath, number, label, cancellationToken);
        state.NotePilotLabel(repo, number, head, label);
    }

    /// <summary>Writes the label <see cref="LabelOfAsync"/> reads off the row once a fixer that pushed nothing has ended, so a PR with no fixer and none to come does not stay <c>pilot: fixing</c>.</summary>
    private async Task RelabelAfterFixerAsync(PrRef pr, CancellationToken cancellationToken)
    {
        if (Of(pr) is { } latest)
        {
            await SetLabelAsync(latest, cancellationToken);
        }
    }

    /// <summary>
    /// The one rule for the <c>pilot:</c> label of a PR no flight owns: reviewing while it is read; changes; and for a pass,
    /// <see cref="PilotMarks.Fixing"/> while a fixer is on it, <see cref="PilotMarks.Points"/> while the node has points to make that no fixer is on (it waits for a
    /// slot or a usage limit, a start failed, a head is claimed, its fixer ended without a push), else passed. tianwen#2788 read passed for the ten minutes
    /// its CI ran after a pass that left N2.1, so a session queued it by hand as the node started the fixer, and it merged without the fix (pilot #2021).
    /// </summary>
    internal async Task<string> LabelOfAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        if (review.State == PrReviewState.Reviewing)
        {
            return PilotMarks.Reviewing;
        }
        if (review.Verdict == "changes")
        {
            return PilotMarks.Changes;
        }
        if (review.Fixer is not null)
        {
            return PilotMarks.Fixing;
        }
        return await PointsToMakeAsync(review, cancellationToken) ? PilotMarks.Points : PilotMarks.Passed;
    }

    /// <summary>
    /// Whether the review still has points a fixer is to make. A repo the node never merges by itself gets its Merge card with the points still open:
    /// no fixer comes until the person presses it.
    /// </summary>
    private async Task<bool> PointsToMakeAsync(PrReviewRow review, CancellationToken cancellationToken) =>
        !NeverMergedByNode(review) && ReviewFollowUp.ToMake(review).Count > 0 && await MakesPointsAsync(review, cancellationToken);

    /// <summary>Whether a fixer started on this row is one for the points a pass left: not a changes verdict, and points to make.</summary>
    private static bool MakesPointsWords(PrReviewRow review) => review.Verdict != "changes" && ReviewFollowUp.ToMake(review).Count > 0;

    /// <summary>Whether a fixer makes the points a passing review left: the repo is one the node tracks (StartFixerAsync refuses any other), the PR's fix loop is not held, and is the owner's or was fixed before.</summary>
    private async Task<bool> MakesPointsAsync(PrReviewRow review, CancellationToken cancellationToken) =>
        PrRef.Parse($"{review.Repo}#{review.Number}") is { } pr && TrackedClone(pr) is not null
        && (review.FixRound ?? 0) is var rounds && FixHold(review) is null && (rounds > 0 || Own(review, await github.LoginAsync(cancellationToken)));

    /// <summary>Whether the reviewed PR's repo is set to no-auto-merge, by its clone's folder or its name.</summary>
    private bool NeverMergedByNode(PrReviewRow review) =>
        Models.NoAutoMerge(Path.GetFileName(review.ClonePath.TrimEnd('\\', '/'))) || Models.NoAutoMerge(review.Repo[(review.Repo.IndexOf('/') + 1)..]);

    /// <summary>Whether the reviewed PR is a flight's: its PR, on the same repo.</summary>
    private bool FlightOwns(PrReviewRow review) => PrRef.Parse($"{review.Repo}#{review.Number}") is { } pr && FlightOwner(pr) is not null;

    /// <summary>
    /// The flight of this node that owns <paramref name="pr"/>, or null: its PR on the same repo, or a PR whose head ref is the
    /// flight's branch in a repo the flight flies from. A landed flight's PR is no longer kept by it: a later review labels it as
    /// any PR's.
    /// </summary>
    public FlightRow? FlightOwner(PrRef pr, string headRef = "", bool fork = false) =>
        state.Flights().FirstOrDefault(f => f.State != FlightState.Landed
            && (f.PullRequest == pr.Number && f.PullRequestUrl is { } url && url.Contains($"/{pr.Repo}/pull/{pr.Number}", StringComparison.OrdinalIgnoreCase)
                || headRef.Length > 0 && !fork && string.Equals(headRef, f.Branch, StringComparison.Ordinal) && FliesFrom(f, pr)));

    private bool FliesFrom(FlightRow flight, PrRef pr) =>
        repos.Repos().Any(r => string.Equals(r.GitHub, pr.Repo, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(flight.RepoPath)), StringComparison.OrdinalIgnoreCase));

    /// <summary>The status a verdict leaves: approve and comment block nothing, changes fail; the description says which, at the head it read.</summary>
    internal static (string State, string Description) StatusOf(PrReviewRow review)
    {
        // A design question the first review left open is read once more before it rings (pilot #1855): not yet a failure.
        if (review is { DesignReads: 1, DesignAnswer: null })
        {
            return ("pending", "a second read of its design question is due");
        }
        return review.Verdict == "changes"
            ? ("failure", Clip($"{VerdictSaid(review)}: {PrMarks.FirstFinding(review.Report)}"))
            : ("success", Clip(VerdictSaid(review)));
    }

    private static string Clip(string text) => text.Length <= 140 ? text : text[..139] + "…";

    /// <summary>The clone of a repo the node tracks (one RepoCatalog lists under the repo roots, never the clone cache), or null.</summary>
    private string? TrackedClone(PrRef pr) =>
        repos.CloneOf(pr.Repo);

    /// <summary>Whether a flight's PR is this one: a flight's own review and fix are the flight's.</summary>
    private bool FlightOwns(PrRef pr) => FlightOf(pr) is not null;

    /// <summary>The flight whose PR this is, by its recorded PR or the node's ownership rules; null when none.</summary>
    private FlightRow? FlightOf(PrRef pr) =>
        state.Flights().FirstOrDefault(f => f.PullRequestUrl is { } url && PrRef.Parse(url) is { } owned
            && string.Equals(owned.Repo, pr.Repo, StringComparison.OrdinalIgnoreCase) && owned.Number == pr.Number) ?? FlightOwner(pr);
}
