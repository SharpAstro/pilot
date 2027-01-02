using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The Handled line a queued review leaves.</summary>
    public const string QueuedKind = "pr-review-queued";

    /// <summary>The card of a reviewed PR whose base has no merge queue: its Merge choice is a flight's.</summary>
    public const string MergeKind = "pr-review-merge";

    /// <summary>The card said when GitHub refused to queue a reviewed PR.</summary>
    public const string QueueRefusedKind = "pr-review-queue-refused";

    /// <summary>
    /// A reviewed PR whose verdict is approve or comment goes in its base's merge queue at the reviewed head once its checks
    /// are green (#279). Pending checks and a draft wait for the next sweep; anything else decides the review once and for all.
    /// A review with a design: finding holds the queue until its answer has been carried out: unanswered, or with its fixer on or
    /// waiting for a slot, it is left with no note for a later sweep; a fixer's push is reviewed afresh at its new head. A fixer that
    /// ended without a push leaves the PR unqueued with the Merge card for the person. Returns why the PR is held for its fixer (a live fixer, or
    /// fixer work the PR lacks, pilot #1291) or for the points its review left (pilot #2021), and what moves it on, so a recheck can say so; null otherwise.
    /// </summary>
    private async Task<QueueHold?> DecideQueueAsync(PrReviewRow review, bool mayStart, CancellationToken cancellationToken)
    {
        // The node's own queueing of a hand PR is an outward step: it waits while a reboot request stands (#916); a later sweep decides it.
        if (Gate.Reboot?.Stands == true)
        {
            return null;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        PullRequest read;
        try
        {
            read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
        }
        catch (RateLimitedException limited)
        {
            SayPaused(review, limited.ResetAt, merging: false);
            return null;
        }
        catch (FlightException)
        {
            return null;
        }
        var at = CommitRefs.Short(review.Head);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            state.UpdatePrReview(review, row => row with { QueueNote = $"the PR is {read.State.ToLowerInvariant()}" });
            return null;
        }
        if (read.Draft)
        {
            return new QueueHold("it is a draft", "marking it ready for review");
        }
        // The second read of a design question (pilot #1855), due or running, holds the queue as the question does: nothing lands before it is settled.
        if (IsSecondReadOpen(Of(PrRef.Of(review.Repo, review.Number)) ?? review))
        {
            return null;
        }
        // A question of design holds the queue until its answer has been carried out: a fixer's push moves the head, and the fresh
        // review of that head decides the queue as any review does. No note, so a later sweep looks again.
        if (review.Findings.Any(IsDesign))
        {
            var target = Verbs.PrTarget(review.Repo, review.Number);
            if (review.DesignAnswer is null || review.Fixer is not null || _queued.ContainsKey(target))
            {
                return null;
            }
            if (string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase))
            {
                if (review.FixRound is > 0)
                {
                    var stated = WhyNoFixerAtHead(review);
                    var why = stated ?? "the answer to its design question was given and its fixer ended without a push";
                    state.UpdatePrReview(review, row => row with { QueueNote = why });
                    // The same card the fixer-ended path raises (a fix-missing card, or the close card), never a Merge one; raised once per kind and subject.
                    // A fixer that ended on purpose, or a claimed head, says why in the note, and nothing rings (pilot #2100).
                    if (stated is null)
                    {
                        RaiseDesignFixMissingCard(review, subject, $"{review.Repo}#{review.Number}");
                    }
                }
                return null;
            }
        }
        if (!string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase) || !SameBase(review, read))
        {
            return await MovedHeadAsync(review, read, mayStart, cancellationToken);
        }
        // No merge while the PR's fixer is live or its worktree holds work the PR lacks (pilot #1291): no note, a later sweep looks again.
        if (!FlightOwns(review) && await FixerHoldAsync(review, read, cancellationToken) is { } held)
        {
            return new QueueHold(held, "it is queued once that no longer holds");
        }
        // Points a passing review left are made first, whatever the checks and the merge state say (pilot #2021); the merge waits for the fixer's push to be reviewed.
        // No note while they are waited for: a later sweep looks again. A conflict is still taken in while no fixer is on the points.
        if (!FlightOwns(review) && await PointsStepAsync(review, read, mayStart, cancellationToken) is var points and not PointsStep.None)
        {
            if (points == PointsStep.Waiting && NoteConflict(review, read) && mayStart)
            {
                await TakeBaseInAsync(review, read, cancellationToken);
            }
            return await PointsQueueHoldAsync(Of(PrRef.Of(review.Repo, review.Number)) ?? review, cancellationToken);
        }
        // A conflicting PR waits for a push, before its checks are read: GitHub often runs no CI on one, so a wait for green would never end and say nothing.
        if (!FlightOwns(review) && NoteConflict(review, read))
        {
            // The node takes the base in itself for the controller's own PR (pilot #1776); outside the sweep (a recheck) the sweep after it does.
            if (mayStart)
            {
                await TakeBaseInAsync(review, read, cancellationToken);
            }
            return null;
        }
        var checks = await github.ChecksSummaryAsync(review.ClonePath, review.Number, cancellationToken);
        if (checks?.Status == ChoiceStatus.Failing)
        {
            // A failing test the PR does not touch is an investigation, once a head (a flight's PR is looked into by its flight's checks).
            // A first one is run again once, and the PR is looked at again by a later sweep for the result: no note until then.
            if (!FlightOwns(review) && await LookAtFailedAsync(review, cancellationToken))
            {
                return null;
            }
            state.UpdatePrReview(review, row => row with { QueueNote = $"its checks fail{(checks.FailedName is { } name ? $" ({name})" : "")}" });
            return null;
        }
        if (checks?.Status != ChoiceStatus.Passing)
        {
            return null;
        }
        // A repo set to no-auto-merge is never merged by the node by itself, and no PR from a fork is: the person's card, as a flight's merge is.
        if (read.Fork || NeverMergedByNode(review))
        {
            var why = read.Fork ? "it comes from a fork" : $"{review.Repo} is set to no-auto-merge";
            state.UpdatePrReview(review, row => row with { QueueNote = why });
            state.RaiseCard(CardBin.ForYou, MergeKind, subject, $"{review.Repo}#{review.Number} is reviewed and green, ready to merge",
                $"Reviewed {review.Verdict} at {at}, checks green. The node does not merge {(read.Fork ? "a PR from a fork" : "this repo")} by itself: merge it when you are ready.",
                [new CardChoice { Label = "Merge the PR", Verb = Verbs.Merge, Target = subject, Args = [review.Head] }], link: review.Url,
                summary: $"Merge it when you are ready: {why}, so the node leaves it to you.");
            return null;
        }
        // Nothing lands open (pilot #1107): the points its reviews left are made by a fixer (or put on the PR as one comment when none can be) before the
        // queue or the node's own merge. A flight's PR has its own legs; a hold (a fixer working, or none able to start) leaves no note, so a later sweep goes on.
        if (!FlightOwns(review))
        {
            if (await EnsureFollowUpAsync(review, mayStart, cancellationToken) is not { } filed)
            {
                return null;
            }
            review = filed;
        }
        MergeQueueState? queueRead;
        try
        {
            queueRead = await github.MergeQueueOrLimitAsync(review.ClonePath, review.Number, cancellationToken);
        }
        catch (RateLimitedException limited)
        {
            // A queue base (or one REST could not say) with GraphQL refused (#1464): the enqueue is GraphQL's, so the sweep after the reset asks again.
            // A flight's own review is only looked at again then (its merge is PrChecks'); a hand PR is merged by the node.
            SayPaused(review, limited.ResetAt, merging: !FlightOwns(review));
            return null;
        }
        if (queueRead is null)
        {
            // A base with no queue is merged by the repo's method, as a flight's PR is; a flight's own PR keeps the person's Merge card.
            if (await LandPassedHandPrAsync(review, read, cancellationToken))
            {
                return null;
            }
            state.UpdatePrReview(review, row => row with { QueueNote = $"{read.Base} has no merge queue" });
            state.RaiseCard(CardBin.ForYou, MergeKind, subject, $"{review.Repo}#{review.Number} is reviewed and green, ready to merge",
                $"Reviewed {review.Verdict} at {at}, checks green. Merge it when you are ready.",
                [new CardChoice { Label = "Merge the PR", Verb = Verbs.Merge, Target = subject, Args = [review.Head] }], link: review.Url,
                summary: $"Merge it when you are ready: {read.Base} has no merge queue, so the node leaves it to you.");
            return null;
        }
        var outcome = await LegCommander.LandPrAsync(github, review.ClonePath, review.Number, review.Head, Models.MergeMethod, cancellationToken);
        if (outcome.Kind == LandKind.RetryLater)
        {
            // GitHub did not answer: no note and no card, so the next sweep asks again.
            return null;
        }
        if (outcome.Kind == LandKind.Refused)
        {
            if (outcome.Answer != MergeAnswerKind.RateLimited && !FlightOwns(review) && WaitOnRefusal(review, read.Base, outcome))
            {
                if (mayStart && outcome.Answer is MergeAnswerKind.Conflicts or MergeAnswerKind.Behind)
                {
                    await TakeBaseInAsync(review, read, cancellationToken);
                }
                return null;
            }
            var said = outcome.Said ?? "GitHub refused";
            state.UpdatePrReview(review, row => row with { QueueNote = $"GitHub refused to queue it: {said}" });
            state.CloseHeldCards(subject, QueueRefusedKind);
            state.RaiseCard(CardBin.ForYou, QueueRefusedKind, subject, $"GitHub refused to queue {review.Repo}#{review.Number}: {LegCommander.OneLine(said)}", said,
                [new CardChoice { Label = $"Try queueing {review.Repo}#{review.Number} again", Note = $"at {CommitRefs.Short(review.Head)}", Verb = Verbs.Merge, Target = subject, Args = [review.Head] }], link: review.Url);
            return null;
        }
        var queuedAt = time.GetUtcNow();
        state.UpdatePrReview(review, row => row with { QueuedAt = queuedAt });
        state.RaiseCard(CardBin.Handled, QueuedKind, subject, $"Queued {review.Repo}#{review.Number} in {read.Base}'s merge queue at {at}",
            $"Reviewed {review.Verdict}, checks green.", link: review.Url);
        return null;
    }

    /// <summary>The Merge choice of a reviewed PR's card: the PR joins its base's merge queue, or merges, at the head the card named.</summary>
    private async Task MergeAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        // The node's or the autopilot's merge waits while a reboot request stands (#916); the person's own press goes.
        if (Gate.Reboot?.Refusal is { } rebooting && command.PersonsWord is null && !Sessions.ClaudeCliDelivery.IsOwner(command.Who))
        {
            throw new FlightException(rebooting);
        }
        if (Of(pr) is not { } review)
        {
            throw new FlightException($"{pr} has no review; review-pr starts one");
        }
        var head = (command.Args ?? []).FirstOrDefault()?.Trim() ?? "";
        if (head.Length < 7)
        {
            throw new FlightException("merge needs the head commit you reviewed (7 characters at least)");
        }
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr} is {read.State.ToLowerInvariant()}, not open");
        }
        if (!read.Head.StartsWith(head, StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr}'s head is newer than the review ({CommitRefs.Short(read.Head)} · reviewed {CommitRefs.Short(head)}): review it again");
        }
        if (!SameBase(review, read))
        {
            throw new FlightException($"{pr} {OtherBaseWords(review, read)}: review it again");
        }
        // The node and every session merge what a review passed and read; the person may merge past what their review asked for.
        if (!Standing.IsThePersons(command)
            && (read.Fork || review is not { State: not PrReviewState.Reviewing, Verdict: "approve" or "comment" } || !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase)))
        {
            throw new FlightException($"{pr} has no passed review at {CommitRefs.Short(read.Head)}, and only the person merges one without: from its card in pilot's window, or on GitHub");
        }
        if (!FlightOwns(review) && await FixerHoldAsync(review, read, cancellationToken) is { } held)
        {
            throw new FlightException($"{pr} is not merged yet: {held}");
        }
        // The card's Merge is a merge too: the points left are made first (pilot #1107). It keeps the hold the sweep keeps: a fixer is started on them
        // (or is on them) and the PR merges once its push is reviewed; the owner's decision, 2026-11-22.
        if (!FlightOwns(review))
        {
            review = await EnsureFollowUpAsync(review, mayStart: true, cancellationToken)
                ?? throw new FlightException(WhyNoFixerAtHead(Of(pr) ?? review) is { } heldOff
                    ? $"{pr} is not merged yet: its review left points that are made first, and no fixer starts by itself: {heldOff}. A push is reviewed afresh, or pilot review fix {review.Repo}#{review.Number} has them made"
                    : $"{pr} is not merged yet: its review left points that are made first. A fixer was started on them or is making them now, and the PR merges once its push is reviewed; or no fixer could start, its fixer ended without a push (pilot review fix {review.Repo}#{review.Number} starts another), or an earlier point is not addressed (see the node log and the PR's cards)");
        }
        var outcome = await LegCommander.LandPrAsync(github, review.ClonePath, pr.Number, read.Head, Models.MergeMethod, cancellationToken);
        if (outcome.Kind == LandKind.RetryLater)
        {
            throw new FlightException($"GitHub did not answer the merge ({outcome.Said ?? "no answer"}): press Merge again");
        }
        if (!outcome.Done)
        {
            throw new FlightException(outcome.Said ?? "GitHub refused the merge");
        }
        var queued = outcome.Kind == LandKind.Queued;
        var queuedAt = time.GetUtcNow();
        state.UpdatePrReview(review, row => row with { QueuedAt = queuedAt, WaitingFor = null, WaitingSince = null });
        state.CloseCardsAbout(Verbs.PrTarget(pr.Repo, pr.Number), $"{pr} was queued", [WaitKind]);
        state.RaiseCard(CardBin.Handled, QueuedKind, Verbs.PrTarget(pr.Repo, pr.Number),
            queued ? $"Queued {pr} in {read.Base}'s merge queue" : $"Merged {pr}", $"{command.Who} chose Merge at {CommitRefs.Short(head)}.", link: review.Url);
        if (outcome.Kind == LandKind.Merged)
        {
            await EndGonePrAsync(review, "merged", cancellationToken);
        }
    }

    // A hand PR's failed checks looked into. True when its failed jobs were run again, or are being waited on after that, so a later sweep
    // reads the result; the same failure coming again names the PR on the tower's alert (listed, never held).
    private async Task<bool> LookAtFailedAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        var site = new FailureSite(review.Repo, review.ClonePath, review.Number, null, review.Head, FailureWhere.Ci, review.Url);
        if (Alerts is not { } alerts)
        {
            if (Investigations is not null && _investigated.Add($"{review.Repo}#{review.Number} {review.Head}"))
            {
                await Investigations.LookAtRunAsync(site, mergeGroup: false, cancellationToken);
            }
            return false;
        }
        var decision = await alerts.LookAtRunAsync(site, mergeGroup: false, cancellationToken);
        if (decision.Answer == FailureAnswer.Retrying)
        {
            return true;
        }
        if (decision is not { Answer: FailureAnswer.Retry, Finding: { } finding })
        {
            return false;
        }
        int runs;
        try
        {
            runs = await github.RerunFailedChecksAsync(review.ClonePath, review.Number, cancellationToken);
        }
        catch (FlightException)
        {
            runs = 0;
        }
        if (runs == 0)
        {
            return false;
        }
        alerts.MarkRetried(site, finding);
        alerts.SayRetried(site, finding, $"{runs} failed {(runs == 1 ? "run" : "runs")} running again");
        return true;
    }
}
