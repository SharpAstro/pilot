using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The fixer of the points a passing review left on a PR no flight owns (pilot #2021): it starts as soon as the verdict is posted, whatever the checks or the merge
/// state say, once per head by the node itself; only the merge waits for its push to be reviewed. Points that wait with no fixer past one sweep raise a For-you card.
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>The For-you card of a passed PR whose points no fixer has been on for more than one sweep; it names what holds them.</summary>
    public const string PointsWaitingKind = "pr-points-waiting";

    /// <summary>What a look at a passed review's points found.</summary>
    private enum PointsStep
    {
        /// <summary>No fixer makes them here: none left, or this PR gets no fixer by itself. The queue goes on as it would.</summary>
        None,

        /// <summary>A fixer is on them, or this look started one.</summary>
        Fixing,

        /// <summary>They are the node's to make, and no fixer is on them: the PR waits.</summary>
        Waiting,
    }

    private readonly ConcurrentDictionary<string, string> _heldPointsLogged = new(StringComparer.Ordinal);

    // By PR target: the head whose start did not go and why, for the waiting card to name.
    private readonly ConcurrentDictionary<string, (string Head, string Why)> _pointsStartFailed = new(StringComparer.Ordinal);

    // By PR target: the head whose points were first found waiting, and when.
    private readonly ConcurrentDictionary<string, (string Head, DateTimeOffset Since)> _pointsWaitingSince = new(StringComparer.Ordinal);

    // Reviews whose PR was read merged or closed while their points waited, by target and head, so it is not read again every sweep.
    private readonly ConcurrentDictionary<string, byte> _pointsGone = new(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="review"/> passed with points a fixer could be for: not a flight's, not set to no-auto-merge, no open design question, no earlier point not addressed.</summary>
    private bool LeftPointsToFix(PrReviewRow review) =>
        review.Verdict is "approve" or "comment" && !FlightOwns(review) && !NeverMergedByNode(review) && !IsSecondReadOpen(review)
        && (review.DesignAnswer is not null || !review.Findings.Any(IsDesign))
        && ReviewFollowUp.ToMake(review).Count > 0 && ReviewFollowUp.Read(review.Rounds).NotAddressed.Count == 0;

    /// <summary>Right after a passing verdict is posted: the fixer of its points.</summary>
    private async Task FixPointsAfterPostAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        if (LeftPointsToFix(review))
        {
            await PointsStepAsync(Of(pr) ?? review, null, mayStart: true, cancellationToken);
        }
    }

    // By PR target: the closed issues that keep a fixer off its points, and when they were read.
    private readonly ConcurrentDictionary<string, (int[] Issues, DateTimeOffset At)> _pointsClosedIssues = new(StringComparer.Ordinal);

    /// <summary>
    /// The closed issues of a PR that is for closing, not fixing (PIL1341), or null. Found closed, they are read from GitHub again every
    /// <see cref="ClosedIssueReadEvery"/> only, as the PR waits on its card for as long as nobody answers; Keep it open is read off the row at once.
    /// </summary>
    private async Task<int[]?> PointsClosedIssuesAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(review.Repo, review.Number);
        if (_pointsClosedIssues.TryGetValue(target, out var known) && time.GetUtcNow() - known.At < ClosedIssueReadEvery)
        {
            return AllKept(review, known.Issues) ? null : known.Issues;
        }
        if (await UnkeptClosedIssuesAsync(review, cancellationToken) is { } issues)
        {
            _pointsClosedIssues[target] = (issues, time.GetUtcNow());
            return issues;
        }
        _pointsClosedIssues.TryRemove(target, out _);
        return null;
    }

    /// <summary>
    /// Decides what happens about the points a passing review left, and starts their fixer when one may: once per head by the node itself
    /// (<see cref="PrReviewRow.PointsFixerHead"/>), so a fixer that ended without a push is not followed by another. A fork, an untracked repo, a no-auto-merge repo,
    /// another author's PR not chosen, an open design question, a held fix loop and a PR whose every issue is closed get none. A start that did not go is a card and
    /// a later sweep tries again. <paramref name="mayStart"/> is false outside the sweep's lock (a recheck): the sweep after it starts the fixer.
    /// </summary>
    private async Task<PointsStep> PointsStepAsync(PrReviewRow review, PullRequest? read, bool mayStart, CancellationToken cancellationToken)
    {
        if (!LeftPointsToFix(review))
        {
            return PointsStep.None;
        }
        var pr = PrRef.Of(review.Repo, review.Number);
        var subject = $"{review.Repo}#{review.Number}";
        var keys = string.Join(", ", ReviewFollowUp.ToMake(review).Select(i => i.Key));
        var current = Of(pr) ?? review;
        if (current.Fixer is { } on)
        {
            await SayHeldPointsAsync(subject, $"{current.Head}|{on}", $"pr reviews: {subject} is not queued while {on} makes the points its review left");
            return PointsStep.Fixing;
        }
        if (_queued.TryGetValue(Verbs.PrTarget(review.Repo, review.Number), out var waiting) && waiting.Fix)
        {
            return PointsStep.Waiting;
        }
        // A claimed head, or one its fixer ended on purpose, waits: a later sweep starts the fixer once that holds no more (pilot #2100).
        if (WhyNoFixerAtHead(current) is { } atHead)
        {
            await SayHeldPointsAsync(subject, $"{current.Head}|{atHead}", $"pr reviews: {subject} is not queued: its review left {keys} and no fixer starts: {atHead}");
            return PointsStep.Waiting;
        }
        if (string.Equals(current.PointsFixerHead, current.Head, StringComparison.OrdinalIgnoreCase))
        {
            await SayHeldPointsAsync(subject, $"{current.Head}|spent", $"pr reviews: {subject} is not queued: its review left {keys}, its fixer at {CommitRefs.Short(current.Head)} ended without a push, and no other starts by itself");
            return PointsStep.Waiting;
        }
        if (!await MakesPointsAsync(current, cancellationToken))
        {
            return PointsStep.None;
        }
        if (await PointsClosedIssuesAsync(current, cancellationToken) is { } closed)
        {
            await SayHeldPointsAsync(subject, $"{current.Head}|closed", $"pr reviews: {subject} is not queued: its review left {keys} and no fixer starts: every issue it closes ({IssueList(closed)}) is closed already");
            return PointsStep.Waiting;
        }
        if (read is null)
        {
            try
            {
                read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
            }
            catch (FlightException)
            {
                return PointsStep.Waiting;
            }
        }
        if (read.Fork)
        {
            return PointsStep.None;
        }
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            return PointsStep.Waiting;
        }
        if (!mayStart)
        {
            return PointsStep.Waiting;
        }
        try
        {
            var started = await StartFixerAsync(pr, current, cancellationToken);
            await Error.WriteLineAsync($"pr reviews: {subject}'s review left {keys}: {started}; it is queued once they are made and reviewed");
            if (Of(pr) is { Fixer: null } queued)
            {
                await SetLabelAsync(queued, cancellationToken);
                return PointsStep.Waiting;
            }
            _pointsStartFailed.TryRemove(subject, out _);
            return PointsStep.Fixing;
        }
        catch (NoFixerNeededException ex)
        {
            await SayNoFixerNeededAsync(ex);
            return PointsStep.Waiting;
        }
        catch (AnnouncedFlightException ex)
        {
            // The refusal raised its own card: logged, not rung twice.
            await Error.WriteLineAsync($"pr reviews: {subject}'s review left {keys} and no fixer started ({ex.Message})");
            await NotePointsStartFailedAsync(current, subject, ex.Message, cancellationToken);
            return PointsStep.Waiting;
        }
        catch (ReviewedHeadMovedException)
        {
            ReviewMovedHeadLater(pr);
            return PointsStep.Waiting;
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"pr reviews: {subject}'s review left {keys} and no fixer could start ({ex.Message}); a later sweep tries again");
            // Never a silent hold: the same card the changes path rings for the same failure, once.
            RaiseOnce(pr, current, CardBin.ForYou, FixFailedKind, Verbs.PrTarget(review.Repo, review.Number),
                $"{subject}: the fixer could not start: {LegCommander.OneLine(ex.Message)}", $"It was to make the points the review left.\n{ex.Message}",
                [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = Verbs.PrTarget(review.Repo, review.Number) }]);
            await NotePointsStartFailedAsync(current, subject, ex.Message, cancellationToken);
            return PointsStep.Waiting;
        }
    }

    // Said once per head and reason, not every sweep.
    private async Task SayHeldPointsAsync(string subject, string said, string line)
    {
        if (!_heldPointsLogged.TryGetValue(subject, out var was) || was != said)
        {
            _heldPointsLogged[subject] = said;
            await Error.WriteLineAsync(line);
        }
    }

    // The label is written again when a start does not go, once per head and failure.
    private async Task NotePointsStartFailedAsync(PrReviewRow review, string subject, string why, CancellationToken cancellationToken)
    {
        var failed = (review.Head, LegCommander.OneLine(why));
        if (_pointsStartFailed.TryGetValue(subject, out var was) && was == failed)
        {
            return;
        }
        _pointsStartFailed[subject] = failed;
        if (Of(PrRef.Of(review.Repo, review.Number)) is { } latest)
        {
            await SetLabelAsync(latest, cancellationToken);
        }
    }

    /// <summary>
    /// Raises the card of points no fixer has been on for more than one sweep, once per head, naming what holds them. None for a claim, a stated end or an authoring
    /// session that holds the branch, which are said already, nor beside an open fix-failed, fix-ended or closed-issue card. Points that no longer wait close it.
    /// </summary>
    private async Task FlagPointsWaitingAsync(CancellationToken cancellationToken)
    {
        if (Gate.Reboot?.Stands == true)
        {
            return;
        }
        foreach (var review in state.PrReviews().Where(r => r is { Verdict: "approve" or "comment", State: not PrReviewState.Reviewing }).ToArray())
        {
            var pr = PrRef.Of(review.Repo, review.Number);
            var target = Verbs.PrTarget(review.Repo, review.Number);
            var subject = $"{review.Repo}#{review.Number}";
            if (review.Fixer is not null || review.FixerDue == true || !LeftPointsToFix(review) || !await MakesPointsAsync(review, cancellationToken))
            {
                if (_pointsWaitingSince.TryRemove(target, out _))
                {
                    state.CloseCardsAbout(target, "the points no longer wait for a fixer", PointsWaitingKind);
                }
                continue;
            }
            var now = time.GetUtcNow();
            if (!_pointsWaitingSince.TryGetValue(target, out var seen) || seen.Head != review.Head)
            {
                _pointsWaitingSince[target] = (review.Head, now);
                continue;
            }
            if (now - seen.Since <= Interval || review.Raised.Contains(PointsWaitingKind) || WhyNoFixerAtHead(review) is not null
                || _pointsGone.ContainsKey($"{target}|{review.Head}")
                || state.Cards(openOnly: true).Any(c => c.Subject == target && c.Kind is FixFailedKind or FixEndedKind or ClosedIssueKind))
            {
                continue;
            }
            PullRequest read;
            try
            {
                read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
            }
            catch (FlightException)
            {
                continue;
            }
            if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
            {
                _pointsGone[$"{target}|{review.Head}"] = 0;
                continue;
            }
            if (read.Fork || !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase) || await AuthorHoldsBranchAsync(pr, read, cancellationToken))
            {
                continue;
            }
            var why = (await PointsHoldAsync(review, subject, cancellationToken))?.Why ?? "no fixer has started for them, and the node log says why";
            var keys = string.Join(", ", ReviewFollowUp.ToMake(review).Select(i => i.Key));
            RaiseOnce(pr, review, CardBin.ForYou, PointsWaitingKind, target, $"{subject}: the points its review left wait with no fixer",
                $"The review passed at {CommitRefs.Short(review.Head)} and left {keys}. No fixer has been on them for more than a sweep, so the PR is not queued or merged.\nWhat holds them: {why}.\n{FixLabel} starts a fixer.",
                [new CardChoice { Label = FixLabel, Verb = Verbs.FixPr, Target = target }],
                $"No fixer is making {subject}'s review points: {why}.");
        }
    }

    private async Task<bool> AuthorHoldsBranchAsync(PrRef pr, PullRequest read, CancellationToken cancellationToken)
    {
        if (read.HeadRef.Length == 0 || TrackedClone(pr) is not { } clone)
        {
            return false;
        }
        try
        {
            var own = Path.Combine(clone, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}");
            return await HolderOfBranchAsync(clone, own, read.HeadRef, cancellationToken) is { } holder && AuthoringSessionIn(holder) is not null;
        }
        catch (FlightException)
        {
            return false;
        }
    }

    /// <summary>What a recheck says of a PR held for the points its review left: which, what holds them, and what moves the PR on.</summary>
    private async Task<QueueHold> PointsQueueHoldAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var left = $"its review left {string.Join(", ", ReviewFollowUp.ToMake(review).Select(i => i.Key))} to make first";
        if (review.Fixer is { } on)
        {
            return new QueueHold($"{left}, and {on} is on it", "its push is reviewed, or its end leaves a card");
        }
        return await PointsHoldAsync(review, $"{review.Repo}#{review.Number}", cancellationToken) is { } hold
            ? hold with { Why = $"{left}, and no fixer is on it: {hold.Why}" }
            : new QueueHold($"{left}, and no fixer is on it yet", "the node starts one by itself within a sweep, and its push is reviewed");
    }

    // What holds the points, and what moves them on: a claim or a stated end, closed issues, a wait for a slot or a usage limit, the merge queue, a start that
    // failed, or a fixer that ended. Null when none of these does.
    private async Task<QueueHold?> PointsHoldAsync(PrReviewRow review, string subject, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var press = $"a push, which is reviewed afresh, or 'pilot review fix {subject}', which starts a fixer";
        const string byItself = "its fixer starts by itself once that is over, and its push is reviewed";
        if (WhyNoFixerAtHead(review) is { } atHead)
        {
            return new QueueHold(atHead, press);
        }
        if (_pointsClosedIssues.TryGetValue(target, out var closed) && !AllKept(review, closed.Issues))
        {
            return new QueueHold($"every issue it closes ({IssueList(closed.Issues)}) is closed already, so the PR is for closing, not fixing", "closing the PR, or 'Keep it open' on its card in pilot");
        }
        if (_queued.TryGetValue(target, out var queued) && queued.Fix && _queuedSaid.TryGetValue(target, out var said))
        {
            return new QueueHold(said, byItself);
        }
        if (Gate.CheckLimit(Models.Model(RoleModels.Worker)) is { } held)
        {
            return new QueueHold(held.Reboot ? Gate.HeldAnswer(held) : $"a usage limit holds it until {held.Resets:u}", byItself);
        }
        if (review.QueuedAt is not null || await IsQueuedAsync(review, cancellationToken))
        {
            return new QueueHold("it is in the merge queue, and GitHub takes no push to it until it lands or leaves the queue", "its landing, or its leaving the queue");
        }
        if (_pointsStartFailed.TryGetValue(subject, out var failed) && failed.Head == review.Head)
        {
            return new QueueHold($"its fixer could not start: {failed.Why}", "a later sweep tries again by itself");
        }
        return string.Equals(review.PointsFixerHead, review.Head, StringComparison.OrdinalIgnoreCase)
            ? new QueueHold("its fixer ended without a push, and the node starts no other at this head by itself", press)
            : null;
    }

    /// <summary>What a fixer's brief is told of the PR as it starts: whether GitHub reads it conflicting, and the check that failed; a failed read leaves the check out.</summary>
    private async Task<(bool BaseConflicts, (string Name, string? Link)? FailedCheck)> FixerStartFactsAsync(PullRequest read, string clone, CancellationToken cancellationToken)
    {
        var conflicts = string.Equals(read.Mergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase);
        try
        {
            return await github.ChecksSummaryAsync(clone, read.Number, cancellationToken) is { Ci: ChoiceStatus.Failing, FailedName: { } name } checks
                ? (conflicts, (name, checks.FailedLink))
                : (conflicts, null);
        }
        catch (FlightException)
        {
            return (conflicts, null);
        }
    }
}
