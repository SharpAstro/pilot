using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    private bool _recovered;

    /// <summary>
    /// The first sweep after the node starts looks once at every PR review still Reviewing whose reviewer session is absent or
    /// over (a restart ends the sessions it did not outlive, and the row it left says reviewing with no reviewer): each is
    /// started afresh at once, as review-pr does, and a Handled line says so. One that cannot be started takes back what it set
    /// on GitHub (its pending status, its reviewing label) and says on a For-you card that it was lost, with Review again as
    /// its choice. Left to <see cref="LegWatch"/>'s ladder alone it waited out the grace, whose counts a restart also forgets
    /// (SE1's review of tianwen#1930, 2026-10-30, had neither reviewer nor recovery five minutes on).
    /// </summary>
    private async Task RecoverLostReviewsAsync(CancellationToken cancellationToken)
    {
        // While a reboot request stands nothing starts (#916): the first sweep after it recovers what the request, or the reboot, left without a reviewer.
        if (_recovered || Gate.Reboot?.Stands == true)
        {
            return;
        }
        _recovered = true;
        var sessions = state.Sessions();
        foreach (var review in state.PrReviews().Where(r => r is { State: PrReviewState.Reviewing, ReviewerJob: not null }))
        {
            var seen = sessions.FirstOrDefault(s => s.Id == review.ReviewerJob);
            if (seen is { Gone: false, State: not (SessionState.Ended or SessionState.Failed) })
            {
                continue;
            }
            var subject = Verbs.PrTarget(review.Repo, review.Number);
            var pr = PrRef.Parse(subject) ?? throw new InvalidOperationException($"{subject} is no PR target");
            var lost = seen is null ? $"its session {review.ReviewerJob} is gone" : $"its session {review.ReviewerJob} {(seen.Gone ? "has no process" : seen.State.ToString().ToLowerInvariant())}";
            try
            {
                var made = await StartAsync(pr, cancellationToken);
                state.RaiseCard(CardBin.Handled, RestartedKind, subject, $"{pr}'s review started afresh after a node restart", $"{lost}; {made}", link: review.Url);
                await Error.WriteLineAsync($"pr reviews: {pr} was reviewing with no reviewer after a restart ({lost}): {made}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var why = ex is FlightException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
                await Error.WriteLineAsync($"pr reviews: {pr} was reviewing with no reviewer after a restart ({lost}), and could not be started afresh: {why}");
                await TakeBackAsync(review, pr, lost, why, cancellationToken);
            }
        }
    }

    private bool _cutLooked;

    /// <summary>The reviews whose post a restart cut off and that are not settled yet, by PR target: a rate limited look stays here for a later sweep.</summary>
    private readonly HashSet<string> _cutPosts = new(StringComparer.Ordinal);

    /// <summary>How far before its own mark a post may be dated and still be the one this node made (clock skew between the node and GitHub).</summary>
    private static readonly TimeSpan PostSkew = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The first sweep after the node starts settles every review whose post a restart cut off: PostingAt set, PostedId never written
    /// (Console.Lib#120's review, 2026-12-03: the call reached GitHub and the node's own update restart cancelled it before the answer
    /// was kept, and nothing looked at the row after). GitHub is looked at for a review by gh's login at the row's head, submitted
    /// at or after PostingAt less a minute: found, it is recorded as the post and what the cut verdict did not do is done (the
    /// posted line, the card closed, a fixer for a changes verdict), and the sweep's end rule ends the review; not found, GitHub
    /// never had it, so PostingAt is cleared and the post is retried once; GitHub unable to say gives the not-answered card, with no
    /// Post choice, as the verdict path raises it. A rate limit leaves the row for a later sweep.
    /// </summary>
    private async Task RecoverCutPostsAsync(CancellationToken cancellationToken)
    {
        if (!_cutLooked)
        {
            _cutLooked = true;
            foreach (var cut in state.PrReviews().Where(r => r is { State: PrReviewState.Reviewed, PostingAt: not null, PostedId: null }))
            {
                _cutPosts.Add(Verbs.PrTarget(cut.Repo, cut.Number));
            }
        }
        foreach (var subject in _cutPosts.ToArray())
        {
            var pr = PrRef.Parse(subject);
            if (pr is null || Of(pr) is not { State: PrReviewState.Reviewed, PostingAt: { } postingAt, PostedId: null } review)
            {
                _cutPosts.Remove(subject);
                continue;
            }
            IReadOnlyList<ReviewOnPr>? listed;
            string? login;
            string? unable = null;
            try
            {
                login = await github.LoginAsync(cancellationToken);
                listed = login is { Length: > 0 } ? await github.ReviewsOfAsync(pr.Repo, pr.Number, cancellationToken) : null;
                if (listed is null)
                {
                    unable = login is { Length: > 0 } ? "GitHub cannot list the reviews of the PR" : "gh says it is signed in as no one";
                }
            }
            catch (RateLimitedException)
            {
                continue;
            }
            catch (FlightException ex) when (GhBudget.IsRefusal(ex.Message))
            {
                continue;
            }
            catch (FlightException ex)
            {
                (login, listed, unable) = (null, null, ex.Message);
            }
            if (unable is not null || listed is null || login is null)
            {
                _cutPosts.Remove(subject);
                await RaiseUnansweredAsync(pr, review, subject, unable ?? "GitHub did not list the reviews of the PR");
                continue;
            }
            var floor = postingAt - PostSkew;
            var found = listed.Where(r => string.Equals(r.Login, login, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(r.CommitId, review.Head, StringComparison.OrdinalIgnoreCase) && r.SubmittedAt >= floor)
                .OrderByDescending(r => r.SubmittedAt).FirstOrDefault();
            if (found is null)
            {
                // GitHub never got it: tried once more, by the sweep's post of a review whose post waited.
                _cutPosts.Remove(subject);
                var now = time.GetUtcNow();
                state.UpdatePrReview(review, row => row with { PostingAt = null, PostRetryAt = now });
                await Error.WriteLineAsync($"pr reviews: {pr}'s post was cut off before it reached GitHub (a restart), so it is posted again");
                continue;
            }
            await SettleFoundPostAsync(pr, review, subject, found, login, cancellationToken);
        }
    }

    private async Task SettleFoundPostAsync(PrRef pr, PrReviewRow review, string subject, ReviewOnPr found, string login, CancellationToken cancellationToken)
    {
        var recorded = state.UpdatePrReview(review, row => row with { PostedId = found.Id, PostedState = found.State, PostedUrl = found.Url });
        if (recorded is null)
        {
            return;
        }
        _cutPosts.Remove(subject);
        state.RaiseCard(CardBin.Handled, PostedKind, subject, $"{pr}: pilot's review posted, {review.Verdict}",
            $"It went out as the node restarted and was found on GitHub: review {found.Id}, {found.State}, under {login}. {found.Url}", link: found.Url);
        if (review.Card is { } card)
        {
            var outcome = $"{PostLabel}: review {found.Id}, {found.State}, under {login}, found after a restart";
            state.CloseCard(card, outcome, "node");
            state.NoteOutcome(card, outcome, found.Url);
        }
        await Error.WriteLineAsync($"pr reviews: {pr}'s post was cut off by a restart and is on GitHub as review {found.Id}");
        // What the cut verdict did not get to: a changes verdict's fixer.
        await FixAfterPostAsync(pr, cancellationToken);
        try
        {
            var (status, description) = StatusOf(review);
            await SetStatusAsync(review, status, description, found.Url, cancellationToken);
            await SetLabelAsync(review, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Error.WriteLineAsync($"pr reviews: marking {pr}'s recovered post on GitHub failed: {ex.Message}");
        }
    }

    /// <summary>The ready card of a review whose post went out and may be on the PR: no Post choice, as a post is never made twice.</summary>
    private async Task RaiseUnansweredAsync(PrRef pr, PrReviewRow review, string subject, string why)
    {
        if (review.Card is { } existing && state.Cards(openOnly: true).Any(c => c.Id == existing))
        {
            return;
        }
        var card = state.RaiseCard(CardBin.ForYou, ReadyKind, subject,
            $"{pr}: review ready, {review.Verdict}{(review.Title is { Length: > 0 } title ? $" ({title})" : "")}",
            $"Not posted by the node: its post went to GitHub at {review.PostingAt:u} and a restart cut off the answer, and {why}, so it may be there: look on {review.Url}; it is not posted again.\nThe draft: {review.Draft}\n{review.Report}",
            [], link: review.Url);
        state.UpdatePrReview(review, row => row with { Card = card.Id });
        await Error.WriteLineAsync($"pr reviews: {pr}'s post was cut off by a restart and GitHub could not say whether it arrived: {why}");
    }

    /// <summary>Ends a review lost in a restart that would not start again: its marks on GitHub taken back, and a For-you card that says why.</summary>
    private async Task TakeBackAsync(PrReviewRow review, PrRef pr, string lost, string why, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        if (Of(pr) is { State: not PrReviewState.Closed } open)
        {
            await EndAsync(open, "the review was lost in a restart", cancellationToken);
        }
        // The status is a mark that cannot be deleted, only replaced: an error says the review is not running, where pending said it was.
        await SetStatusAsync(review, "error", "the review was lost in a node restart", review.Url, cancellationToken);
        if (!FlightOwns(review))
        {
            try
            {
                await github.RemoveLabelAsync(review.ClonePath, review.Number, PilotMarks.Reviewing, cancellationToken);
                state.ClearPilotLabel(review.Repo, review.Number, PilotMarks.Reviewing);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                state.RaiseCard(CardBin.Handled, PrMarks.RefusedKind, subject, $"GitHub refused taking the {PilotMarks.Reviewing} label off {review.Repo}#{review.Number}: {LegCommander.OneLine(ex.Message)}",
                    $"{ex.Message}. The review itself stands.", link: review.Url);
            }
        }
        state.RaiseCard(CardBin.ForYou, LostKind, subject, $"{pr}: the review was lost in a restart and did not start again",
            $"{lost}, and starting it again failed: {why}",
            [new CardChoice { Label = "Start the review again", Verb = Verbs.ReviewPr, Target = subject }], link: review.Url,
            summary: $"Start the review of {pr} afresh: it was running when the node restarted and could not be started again ({LegCommander.OneLine(why)}).");
    }

    /// <summary>
    /// Every review whose verdict card has closed (dismissed, or answered) ends: its reviewer stopped if it still runs, its
    /// worktree removed. What the sweep does every <see cref="Interval"/>, and the node at once after a card is closed.
    /// </summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            await RecoverLostReviewsAsync(cancellationToken);
            await RecoverCutPostsAsync(cancellationToken);
            await StartSavedFixersAsync(cancellationToken);
            // The reviews and fixers admission holds start by themselves once a slot frees, in the order they asked.
            // While a reboot request stands nothing starts; what it saved waits in the queue for the request to be done.
            foreach (var (pr, fix, heldConflict) in Gate.Reboot is { Stands: true } ? [] : _queued.Values.ToArray())
            {
                try
                {
                    if (fix)
                    {
                        if (Of(pr) is { FixerDue: true })
                        {
                            // Saved for a reboot and waiting for a slot: StartSavedFixersAsync asks for it.
                            continue;
                        }
                        if (Of(pr) is { Fixer: null } waiting)
                        {
                            await StartFixerAsync(pr, waiting, cancellationToken, conflict: heldConflict);
                        }
                        else
                        {
                            _queued.TryRemove(Verbs.PrTarget(pr.Repo, pr.Number), out _);
                        }
                    }
                    else
                    {
                        await StartAsync(pr, cancellationToken);
                    }
                }
                catch (ReviewedHeadMovedException)
                {
                    // The fixer that waited was pinned at the reviewed head: its push-past head is reviewed in its place (pilot #2298).
                    _queued.TryRemove(Verbs.PrTarget(pr.Repo, pr.Number), out _);
                    ReviewMovedHeadLater(pr);
                }
                catch (AnnouncedFlightException ex)
                {
                    if (ex is NoFixerNeededException none)
                    {
                        await SayNoFixerNeededAsync(none);
                    }
                    // The refusal raised its own card: the wait ends with it.
                    _queued.TryRemove(Verbs.PrTarget(pr.Repo, pr.Number), out _);
                }
                catch (FlightException ex)
                {
                    _queued.TryRemove(Verbs.PrTarget(pr.Repo, pr.Number), out _);
                    // A second read of a design question that waited for a slot rings the one design card, not this one as well (pilot #1855).
                    if (await SecondReadStartFailedAsync(pr, ex, cancellationToken))
                    {
                        continue;
                    }
                    var what = fix ? "fixer" : "review";
                    state.RaiseCard(CardBin.ForYou, WaitingKind, Verbs.PrTarget(pr.Repo, pr.Number), $"{pr}: the {what} that waited did not start", ex.Message,
                        [new CardChoice { Label = $"Start the {what} again", Verb = fix ? Verbs.FixPr : Verbs.ReviewPr, Target = Verbs.PrTarget(pr.Repo, pr.Number) }],
                        summary: $"Start the {what} of {pr} again: it waited for a free slot and then did not start ({LegCommander.OneLine(ex.Message)}).");
                }
            }
            await AnswerSecondReadsEarlyAsync(cancellationToken);
            await StartSecondReadsAsync(cancellationToken);
            await EndDueClaimsAsync(cancellationToken);
            await AdoptResumedFixersAsync(cancellationToken);
            foreach (var fixing in state.PrReviews().Where(r => r.Fixer is not null))
            {
                await TendFixerAsync(fixing, cancellationToken);
            }
            await ReadUnpushedCardsAsync(cancellationToken);
            foreach (var merged in state.PrReviews().Where(r => r.Fixer is null).ToArray())
            {
                await FollowUpMergedWithoutFixerAsync(merged, cancellationToken);
            }
            await PostAfterRateLimitAsync(cancellationToken);
            await FlagClosedIssuePullRequestsAsync(cancellationToken);
            await SettleDesignCardsAsync(cancellationToken);
            await CloseCardsOfOvertakenReviewsAsync(cancellationToken);
            // After the overtaken cards are closed: a card of a merged or closed PR is settled for that, not released as a fix loop that now converges.
            await RepairCappedRoundsAsync(cancellationToken);
            var closed = state.Cards().Where(c => c.State == CardState.Closed).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            // A review the node posted itself has no card to close: posted, it is over all the same.
            foreach (var review in state.PrReviews().Where(r => r is { State: PrReviewState.Reviewed } && (r.Card is { } card && closed.Contains(card) || r.PostedId is not null)))
            {
                if (_graced.ContainsKey(Verbs.PrTarget(review.Repo, review.Number)))
                {
                    continue;
                }
                await EndAsync(review, "its card closed", cancellationToken);
            }
            // Also a review whose card closed: the queue watch goes on until the review is decided.
            foreach (var review in state.PrReviews().Where(r => r is { Verdict: "approve" or "comment", QueuedAt: null, State: not PrReviewState.Reviewing } && PausedReady(r)))
            {
                // The paused note ends when the sweep asks again: a hold that returns with no note must not leave the old one standing.
                var again = review;
                if (review.QueueNote is not null && review.QueueNote.StartsWith(PausedNotePrefix, StringComparison.Ordinal))
                {
                    again = state.UpdatePrReview(review, row => row with { QueueNote = null }) ?? review with { QueueNote = null };
                }
                StampWaitLook(again);
                await QueueWhenGreenAsync(again, cancellationToken, mayStart: true);
            }
            // A decided review whose PR the watch lists at another head is looked at again.
            await ReopenMovedAsync(cancellationToken);
            // And one the node queued that GitHub's merge queue let go unmerged (#1565).
            await WatchQueuedHandPrsAsync(cancellationToken);
            await StartMovedHeadReviewsAsync(cancellationToken);
            await FlagPointsWaitingAsync(cancellationToken);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Starts the second read of a design question (pilot #1855) for each review that left one open (<see cref="PrReviewRow.DesignReads"/> 1) once it has
    /// ended. Never from the verdict's own call: <see cref="StartAsync"/> ends the earlier review and stops its reviewer, which must first have had its
    /// answer and its <see cref="SelfFinishGrace"/>. Admission's wait holds it as any review. A read that cannot start is given up: the question rings
    /// as it did before, since a wait on it would hold the owner's decision back for good.
    /// </summary>
    private async Task StartSecondReadsAsync(CancellationToken cancellationToken)
    {
        foreach (var due in state.PrReviews().Where(r => r is { DesignReads: 1, State: PrReviewState.Closed, Fixer: null, DesignAnswer: null }).ToArray())
        {
            var subject = Verbs.PrTarget(due.Repo, due.Number);
            if (PrRef.Parse(subject) is not { } pr || _queued.ContainsKey(subject))
            {
                continue;
            }
            if (FlightOwns(pr))
            {
                // A flight took the PR over meanwhile: its review is the flight's, so the first review's question rings as a flight's PR does.
                await Error.WriteLineAsync($"pr reviews: {pr} is a flight's PR now, so its design question gets no second read and rings as asked");
                state.UpdatePrReview(due, row => row with { DesignReads = 2 });
                await FixAfterPostAsync(pr, cancellationToken);
                continue;
            }
            try
            {
                var made = await StartAsync(pr, cancellationToken);
                await Error.WriteLineAsync($"pr reviews: {pr}'s design question gets a second read: {made}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Anything else (a worktree that could not be made, a session that would not start) is a failed start too: it rings, and the sweep goes on.
                await SecondReadStartFailedAsync(pr, ex as FlightException ?? new FlightException($"{ex.GetType().Name}: {ex.Message}"), cancellationToken);
            }
        }
    }

    /// <summary>
    /// A start of the second read of a design question that failed (the sweep's own, or admission's after a wait): true when the PR is one whose review
    /// has such a read due, so the caller raises nothing of its own. A wait that passes by itself (a rate limit, GitHub unreachable) keeps the read due and
    /// the next sweep asks again; a PR no longer open clears it and rings nothing; anything else gives the read up and rings the first review's question once,
    /// saying the read could not start and why (a PR a flight took over meanwhile rings as a flight's PR does).
    /// </summary>
    private async Task<bool> SecondReadStartFailedAsync(PrRef pr, FlightException ex, CancellationToken cancellationToken)
    {
        if (Of(pr) is not { DesignReads: 1, DesignAnswer: null } due)
        {
            return false;
        }
        if (ex is RateLimitedException || GhBudget.IsRefusal(ex.Message) || GitHubReach.IsUnreachable(ex.Message))
        {
            await Error.WriteLineAsync($"pr reviews: {pr}'s second read of its design question waits ({LegCommander.OneLine(ex.Message)}); the next sweep asks again");
            return true;
        }
        if (ex is PrNotOpenException)
        {
            await Error.WriteLineAsync($"pr reviews: {pr}'s second read of its design question is dropped: {ex.Message}");
            state.UpdatePrReview(due, row => row with { DesignReads = null });
            return true;
        }
        await Error.WriteLineAsync($"pr reviews: {pr}'s second read of its design question could not start ({ex.Message}), so it rings as asked");
        _secondReadFailed[Verbs.PrTarget(pr.Repo, pr.Number)] = LegCommander.OneLine(ex.Message);
        try
        {
            state.UpdatePrReview(due, row => row with { DesignReads = 2 });
            await FixAfterPostAsync(pr, cancellationToken);
        }
        finally
        {
            _secondReadFailed.TryRemove(Verbs.PrTarget(pr.Repo, pr.Number), out _);
        }
        return true;
    }

    /// <summary>Why the second read of a PR could not start, for the sweep call that rings its question: the design card's detail says so.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _secondReadFailed = new(StringComparer.Ordinal);

    /// <summary>
    /// A design question answered while its second read is due or running (pilot #1855): a comment on the PR that <see cref="AnswerCommentAsync"/> reads.
    /// The answer wins: the read is dropped, and a running reviewer ended before the fixer starts, so a fixer and a reviewer never work on one question.
    /// </summary>
    private async Task AnswerSecondReadsEarlyAsync(CancellationToken cancellationToken)
    {
        foreach (var open in state.PrReviews().Where(IsSecondReadOpen).ToArray())
        {
            var subject = Verbs.PrTarget(open.Repo, open.Number);
            if (PrRef.Parse(subject) is not { } pr || FlightOwns(pr))
            {
                continue;
            }
            try
            {
                if (await AnswerCommentAsync(pr, open, cancellationToken) is not { Length: > 0 } comment)
                {
                    continue;
                }
                var review = await DropSecondReadAsync(pr, open, cancellationToken);
                await ActOnCommentAnswerAsync(pr, review, comment, cancellationToken);
            }
            catch (FlightException)
            {
                // GitHub not answering settles nothing: the next sweep looks again.
            }
        }
    }

    /// <summary>A second read of a design question is due (the first review left it open) or running.</summary>
    internal static bool IsSecondReadOpen(PrReviewRow review) =>
        review.DesignAnswer is null && (review.DesignReads == 1 || review is { DesignReads: 2, State: PrReviewState.Reviewing });

    /// <summary>
    /// Drops the second read of a question that was answered: a running reviewer is ended first, and the row goes on as the first review left it (its
    /// questions as findings), no read due. The row to answer with.
    /// </summary>
    private async Task<PrReviewRow> DropSecondReadAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        var reading = review.State == PrReviewState.Reviewing;
        if (reading)
        {
            await EndAsync(review, "the design question was answered before its second read ended", cancellationToken);
            review = Of(pr) ?? review;
        }
        var dropped = AsFirstReview(review) with { DesignReads = null };
        state.PutPrReview(dropped);
        if (reading)
        {
            // Its start wrote 'pilot: reviewing', and nothing reads the PR now: the first review's verdict is the word again.
            await SetLabelAsync(dropped, cancellationToken);
            dropped = Of(pr) ?? dropped;
        }
        // A second read still waiting for a slot is taken off admission's list with its waiting line, or it would start once the slot frees and ask again.
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        if (_queued.TryGetValue(target, out var queued) && !queued.Fix)
        {
            _queued.TryRemove(target, out _);
            if (_queuedSaid.TryRemove(target, out _))
            {
                state.CloseCardsAbout(target, "the design question was answered before its second read started", WaitingKind);
            }
        }
        return dropped;
    }

    /// <summary>
    /// The row as the first review left it. A second read's row starts with no verdict, report or findings, so those come back from the last stored
    /// round (the first review's): its verdict, its report before the findings' heading and every finding, so a fixer is briefed with the defects as well
    /// as the question. A row that has a verdict is returned as it is.
    /// </summary>
    internal static PrReviewRow AsFirstReview(PrReviewRow review)
    {
        if (review.Verdict is not null || review.Rounds is not { Length: > 0 } rounds)
        {
            return review;
        }
        var last = rounds.MaxBy(r => r.Round) ?? rounds[^1];
        var text = last.Findings;
        var cut = new[] { "\n\n## Blocking\n", "\n\n## Not blocking\n" }.Select(h => text.LastIndexOf(h, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        var report = (cut >= 0 ? text[..cut] : text).Trim();
        var findings = ReviewPoints.Number([last]).Select(p => PrFinding.Parse(p.Text)).OfType<PrFinding>().ToArray();
        return review with { Verdict = last.Verdict == ReviewState.Changes ? "changes" : "comment", Report = report, Findings = findings };
    }

    /// <summary>
    /// Releases an open pr-fix-capped card on a PR the rule of #1371 does not hold, whether the old flat cap of 3 raised it (pilot #1936) or
    /// the rule has since stopped holding it (pilot #2112): a row with no
    /// fixer that <see cref="FixHold"/> lets go on. The card closes with the reason and the fixer starts, once per card. A row the rule holds
    /// keeps its card. The #1734 give-back in TendFixerAsync stays: with no count, a round given back matters only to an unused allowance.
    /// </summary>
    private async Task RepairCappedRoundsAsync(CancellationToken cancellationToken)
    {
        // No filter on PrReviewState: Closed means the review ended (a node-posted one is ended once its card closed), not that the PR is
        // merged or closed. A merged or closed PR has no open pr-fix-capped card here, since CloseCardsOfOvertakenReviewsAsync ran just before.
        var candidates = state.PrReviews().Where(r => r.Fixer is null && r.Verdict == "changes").ToArray();
        if (candidates.Length == 0)
        {
            return;
        }
        var cappedSubjects = state.Cards(openOnly: true).Where(c => c.Kind == FixCappedKind).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var row in candidates.Where(r => FixHold(r) is null))
        {
            var subject = Verbs.PrTarget(row.Repo, row.Number);
            if (!cappedSubjects.Contains(subject))
            {
                continue;
            }
            state.PutPrReview(row with { Raised = [.. row.Raised.Where(k => k != FixCappedKind)] });
            state.CloseCardsAbout(subject, "the rule of #1371 does not hold this loop: its points still converge, so the fixer goes on", FixCappedKind);
            await FixAfterPostAsync(PrRef.Of(row.Repo, row.Number), cancellationToken);
        }
    }

    /// <summary>Ends a review: its reviewer stopped, its worktree removed, its open cards closed. A worktree held open is said on a card and tried again.</summary>
    private async Task EndAsync(PrReviewRow review, string why, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        if (review.ReviewerJob is { } job)
        {
            await StopQuietly(job, cancellationToken);
        }
        string? held;
        try
        {
            held = await planes.RemoveAsync(review.ClonePath, review.Worktree, cancellationToken, force: true);
        }
        catch (FlightException ex)
        {
            held = ex.Message;
        }
        // A Handled line is born closed, so "said once" is looked for among every card since the verdict, not the open ones.
        var since = review.FinishedAt ?? review.StartedAt;
        var saidHeld = state.Cards().Any(c => c.Subject == subject && c.Kind == LeftKind && c.At >= since);
        if (held is not null && planes.Queue is { } queue)
        {
            // A folder a process holds is for the next start, not for a card tried again every sweep: the review ends anyway.
            queue.Add(review.Worktree, RemovalQueue.ReviewKind, $"{review.Repo}#{review.Number}", held);
        }
        else if (held is not null)
        {
            // Not the person's: something still has the folder open (a reviewer's process ending, an editor), and the sweep tries
            // again every Interval until it goes. A For-you card raised at every sweep rang the person in a loop (pilot#269's
            // review, SE1 2026-10-26); one Handled line says it, once.
            if (!saidHeld)
            {
                state.RaiseCard(CardBin.Handled, LeftKind, subject, $"{review.Repo}#{review.Number}'s review worktree is still held", $"{held}; the node removes it when it is let go.");
            }
            return;
        }
        if (saidHeld)
        {
            state.RaiseCard(CardBin.Handled, LeftKind, subject, $"{review.Repo}#{review.Number}'s review worktree is removed, let go at last");
        }
        var closedAt = time.GetUtcNow();
        state.UpdatePrReview(review, row => row with { State = PrReviewState.Closed, ClosedAt = closedAt, FixCarriedPatch = null, FixCarriedPatchBase = null });
        // The Merge card of a reviewed PR outlives the verdict card; a fresh review of the PR is the one thing that retires it.
        state.CloseCardsThatWentThrough(subject, why, [ReadyKind, LegWatch.ReviewStalled, PrMarks.RefusedKind, LeftKind, .. why == FreshReviewReason || why.StartsWith(LegCommander.SupersededOutcome, StringComparison.Ordinal) ? new[] { MergeKind, QueueRefusedKind } : []]);
        if (held is not null)
        {
            state.RaiseCard(CardBin.Handled, LeftKind, subject, $"{review.Repo}#{review.Number}'s review ended", $"left {review.Worktree} for the next start: a process holds it");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stopping);
                await SweepAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A sweep that failed once is tried again: a worktree left for good is what this is here to prevent.
                await Error.WriteLineAsync($"pr reviews: one sweep failed, sweeping again: {ex.Message}");
            }
        }
    }

    /// <summary>Takes the queued jobs of the given session ids off the queue, told (owners, why); null where there is no job runner (#327).</summary>
    public Func<IReadOnlyCollection<string>, string, int>? DropJobs { get; set; }

    private async Task StopQuietly(string job, CancellationToken cancellationToken)
    {
        // A reviewer or fixer being stopped leaves no queued job of its own behind, and nobody is woken for it.
        if (DropJobs is not null)
        {
            var ids = new List<string> { job };
            if (state.Sessions().FirstOrDefault(s => s.Id == job || s.SessionId == job) is { } row)
            {
                ids.AddRange([row.Id, row.SessionId, .. row.EarlierSessionIds ?? []]);
            }
            DropJobs([.. ids.Where(i => !string.IsNullOrEmpty(i)).Distinct(StringComparer.Ordinal)], "its worker ended");
        }
        // A fixer resumed as a copy runs as another job than its row id (pilot #1564): stop both, each in its own try.
        await Sessions.SessionJobs.StopQuietlyAsync(workers, state.Sessions(), job, SessionEndReasons.PrRoundEnded, "pr reviews", cancellationToken);
    }
}
