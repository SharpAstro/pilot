using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// A changes verdict on a PR now posted (#290). On the controller's own PR in a repo the node tracks, with no flight owning
    /// it, one fixer starts on the PR's branch; on anyone else's, a For-you card offers Fix it. A finding marked as a design
    /// question rings instead and starts none, and an untracked repo gets nothing. A fixer already on is never joined by a second.
    /// A fixer that could not start is a For-you card, not a failed post.
    /// </summary>
    /// <remarks>
    /// A question of design whose every question has exactly one option that reaches the criteria (the reviewer's <c>misses: none</c>) does
    /// not ring: the node takes that option, as <see cref="DecideDesignAsync"/> says. It rings only when no option reaches them, two or more
    /// do, or the reviewer did not say what the options miss.
    /// An earlier review's design card still ringing is cleared by this review, which a newer review does not close at its start: it is
    /// settled when this review decides an option itself (the notice names the option and the reason), settled when this review no longer
    /// asks a question of design, and closed for this review's own ring when it asks one that still has no reaching option, so a question rings once.
    /// </remarks>
    private async Task FixAfterPostAsync(PrRef pr, CancellationToken cancellationToken)
    {
        if (Of(pr) is not { Fixer: null } review)
        {
            return;
        }
        // A flight's PR has its own legs to make changes, but a question of design the criteria do not settle is the person's: it
        // rings here, and the answer sends the flight's last leg round (review fix).
        var flight = FlightOf(pr);
        var subject = Verbs.PrTarget(pr.Repo, pr.Number);
        var asksDesign = review.Findings.Any(IsDesign);
        if (!asksDesign)
        {
            // No design finding raised a card from this review, so one still open is an earlier review's: the question is not asked again.
            SettleDesign(pr.Repo, pr.Number, $"a later review no longer asks it ({CommitRefs.Short(review.Head)})", review.Url,
                closing: $"The card stopped ringing: the later review of {pr} at {CommitRefs.Short(review.Head)} asks no question of design, so nothing is left to answer.");
        }
        if (flight is not null && !asksDesign || review.Verdict != "changes" && !asksDesign)
        {
            return;
        }
        // The second read's verdict is about to decide or ring: a comment made since the first review's post, while the read ran (or the node was
        // down), answers the question first (pilot #1855). Never decided against, never rung over.
        if (asksDesign && review is { DesignReads: 2, DesignAnswer: null } && flight is null)
        {
            try
            {
                if (await AnswerCommentAsync(pr, review, cancellationToken) is { Length: > 0 } comment)
                {
                    await ActOnCommentAnswerAsync(pr, review, comment, cancellationToken);
                    return;
                }
            }
            catch (FlightException)
            {
                // GitHub not answering settles nothing here: the verdict goes on, and the settling sweep looks at the conversation again.
            }
        }
        var questions = asksDesign ? review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>().ToList() : [];
        var decided = DesignQuestion.Decide(questions);
        if (asksDesign && decided is null && !review.Raised.Contains(DesignKind))
        {
            // Still no option that reaches the criteria: this review rings for it (a design card, or the ring that says why no fixer
            // starts), so the earlier review's card closes for it. One ring per open question, never two.
            state.CloseCardsAbout(subject, $"a newer review asks it again at {CommitRefs.Short(review.Head)}", DesignKind);
        }
        if (flight is null && TrackedClone(pr) is null)
        {
            // Nobody can fix it here, and the post's Handled line says only that it went out: the owner is rung with the findings.
            if (decided is not null)
            {
                SettleDecided(pr, review, decided, "no fixer starts in a repo the node does not track; the ring for that says the decided answer");
            }
            RaiseNoFixer(pr, review, subject, $"{pr.Repo} is not a repo the node tracks, so it makes no changes there"
                + (decided is null ? "" : $". The only option of its design question that reaches the criteria is: {decided.Answer}"));
            return;
        }
        // A PR whose every issue is closed is for closing, not fixing: the sweep's closed-issue card says so (PIL1341). Checked before a design
        // question is decided, so the post path says what the recheck says.
        // A flight's PR is left to the flight (its design question still rings below); the sweep raises no closed-issue card for one.
        if (flight is null && await UnkeptClosedIssuesAsync(review, cancellationToken) is not null)
        {
            return;
        }
        if (asksDesign)
        {
            if (decided is not null)
            {
                await DecideDesignAsync(pr, review, flight, subject, decided, cancellationToken);
                return;
            }
            if (await HoldForSecondReadAsync(pr, review, flight, cancellationToken))
            {
                return;
            }
            var design = DesignDetail(questions);
            var choices = DesignChoices(subject, questions);
            var rings = DesignRings(questions);
            var reads = SecondReadWords(pr, review);
            if (flight is not null)
            {
                RaiseOnce(pr, review, CardBin.Ring, DesignKind, subject, $"{pr} ({flight.Code}'s PR): the review asks a question of design",
                    $"{design}{rings}\nNo fixer started: {flight.Code}'s own legs make changes. review fix {pr} <answer> sends its last leg round with the answer, as the card's Answer does.",
                    choices, DesignSummary(questions));
                return;
            }
            RaiseOnce(pr, review, CardBin.Ring, DesignKind, subject, $"{pr}: the review asks a question of design", $"{design}{rings}{reads}\nNo fixer started: this is the author's to decide. An option or Answer in your own words posts the answer on the PR and starts the fixer.",
                choices, DesignSummary(questions));
            return;
        }
        var rounds = review.FixRound ?? 0;
        if (rounds >= FixCap(review))
        {
            RaiseCapped(pr, review, subject, null);
            return;
        }
        // A PR the controller already chose Fix it on goes on by itself, whoever owns it.
        var own = rounds > 0 || Own(review, await github.LoginAsync(cancellationToken));
        if (!own)
        {
            RaiseOnce(pr, review, CardBin.ForYou, FixOfferKind, subject, $"{pr}: the review asked for changes, and it is {review.Author ?? "someone else"}'s PR",
                $"{(review.Report ?? "").Trim()}\nFix it starts a session on the PR's branch that makes them.",
                [new CardChoice { Label = FixLabel, Verb = Verbs.FixPr, Target = subject }]);
            return;
        }
        try
        {
            await StartFixerAsync(pr, review, cancellationToken);
        }
        catch (FlightException ex) when (ex is not AnnouncedFlightException)
        {
            // Retry is the same Fix it: once what stopped it is cleared (a branch checked out elsewhere), it starts the fixer.
            RaiseOnce(pr, review, CardBin.ForYou, FixFailedKind, subject, $"{pr}: the fixer could not start: {LegCommander.OneLine(ex.Message)}", ex.Message,
                [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = subject }]);
        }
        catch (AnnouncedFlightException)
        {
            // The refusal raised its own card: nothing more to say.
        }
    }

    /// <summary>The most fix rounds a PR gets: the cap, or what 'Allow one more fix round' raised it to.</summary>
    private static int FixCap(PrReviewRow review) => Math.Max(MaxFixRounds, review.FixRoundsAllowed ?? 0);

    /// <summary>
    /// The ring after the cap on fix rounds (pilot #1107): the title says how many review rounds the PR has had in all, the detail lists
    /// every point in three groups (addressed with where, left with a reason, not addressed), then the last review. 'Allow one more fix round'
    /// starts exactly one more fixer; the cap rings again after it.
    /// </summary>
    private void RaiseCapped(PrRef pr, PrReviewRow review, string subject, string? said)
    {
        var rounds = review.FixRound ?? 0;
        var all = ReviewRing.Rounds(review.Rounds);
        var used = review.FixPushes is { } pushes ? $"{pushes} of its {rounds} fix rounds pushed" : $"{rounds} fix rounds are used";
        var detail = $"{used} and the review still asks for changes, so no more fixers start: this is yours.\n"
            + (said is null ? "" : $"{said}\n")
            + $"Points after {all}:\n{ReviewRing.Points(review.Rounds)}\n\nThe last review:\n{(review.Report ?? "").Trim()}\n{string.Join('\n', review.Findings.Select(f => f.ToString()))}";
        RaiseOnce(pr, review, CardBin.Ring, FixCappedKind, subject, $"{pr}: changes still asked after {all}",
            detail.TrimEnd(), [new CardChoice { Label = "Allow one more fix round", Verb = Verbs.AllowRound, Target = subject, Args = ["the person allowed one more fix round"] }],
            $"{pr} has had {all} of review and {used}, and still asks for changes. Points: {ReviewRing.Counts(review.Rounds)}.");
    }

    /// <summary>
    /// 'Allow one more fix round' on a PR held at the cap: raises the cap by exactly one over the rounds it has had, closes the ring and
    /// starts the one fixer. The cap rings again once that round is pushed and the review still asks for changes.
    /// </summary>
    private async Task<string> AllowFixRoundAsync(PrRef pr, CancellationToken cancellationToken)
    {
        if (Of(pr) is not { } review)
        {
            throw new FlightException($"no review of {pr} here: nothing to allow");
        }
        var rounds = review.FixRound ?? 0;
        if (review.Fixer is not null || review.Verdict != "changes" || rounds < FixCap(review))
        {
            throw new FlightException($"{pr} is not held at its cap of {FixCap(review)} fix rounds: nothing to allow");
        }
        review = review with { FixRoundsAllowed = rounds + 1, Raised = [.. review.Raised.Where(k => k != FixCappedKind)] };
        state.PutPrReview(review);
        return await StartFixerAsync(pr, review, cancellationToken);
    }

    /// <summary>The name the node answers under when it takes the option that reaches the criteria.</summary>
    public const string NodeDecides = "the pilot node";

    /// <summary>
    /// The criteria settled a design question, so the node takes the option that reaches them (the PR's issue ACs, its description, the repo
    /// docs it touches) and goes on as an answered question does: the answer is stored, a flight's last leg goes round with it or the fixer
    /// starts on a PR no flight owns, and the decision is recorded and posted (<see cref="DesignDecisionMirror"/>) with the options' misses
    /// as its reason. No design card rings. Where a fixer may not start by itself (a PR that is someone else's and Fix it was not chosen on,
    /// the cap on rounds) the card for that reason says the decided answer, and the design card does not ring either. A start the node
    /// could not make is a For-you card whose choice makes it again with the stored answer.
    /// </summary>
    private async Task DecideDesignAsync(PrRef pr, PrReviewRow review, FlightRow? flight, string subject, DesignDecided decided, CancellationToken cancellationToken)
    {
        var said = $"The review's design question has exactly one option that reaches the criteria, so the node takes it: {decided.Answer}\n{decided.Reason}";
        if (flight is null)
        {
            var rounds = review.FixRound ?? 0;
            if (rounds >= FixCap(review))
            {
                SettleDecided(pr, review, decided, "no fixer starts, as the rounds of fixes are used up; the ring for that says the decided answer");
                RaiseCapped(pr, review, subject, said);
                return;
            }
            if (rounds == 0 && !Own(review, await github.LoginAsync(cancellationToken)))
            {
                SettleDecided(pr, review, decided, "it is someone else's PR, so the Fix it card carries the decided answer");
                // The answer is the choice's own words, as a design option's button carries its: Fix it posts it and starts the fixer.
                RaiseOnce(pr, review, CardBin.ForYou, FixOfferKind, subject, $"{pr}: the review asked for changes, and it is {review.Author ?? "someone else"}'s PR",
                    $"{said}\n{(review.Report ?? "").Trim()}\nFix it starts a session on the PR's branch that makes them, with that answer.",
                    [new CardChoice { Label = FixLabel, Verb = Verbs.FixPr, Target = subject, Args = [decided.Answer] }]);
                return;
            }
        }
        try
        {
            await ActOnAnswerAsync(pr, review, decided.Answer, NodeDecides, null, false, null, cancellationToken, decision: decided);
        }
        catch (AnnouncedFlightException)
        {
            // The refusal raised its own card (the authoring session holds the branch); the answer stays stored for the next start.
            SettleDecided(pr, review, decided, "the start was refused, and the card for that says why");
        }
        catch (FlightException ex)
        {
            // The answer stays stored (DesignAnswer): the choice starts the fixer or sends the leg round with it, without asking again.
            SettleDecided(pr, review, decided, "the start did not go, and the card for that starts it again with the decided answer");
            var what = flight is null ? $"the fixer could not start on {pr}" : $"{flight.Code}'s last leg could not be sent round for {pr}";
            RaiseOnce(pr, review, CardBin.ForYou, FixFailedKind, subject, $"{pr}: {what}: {LegCommander.OneLine(ex.Message)}", $"{said}\n{ex.Message}",
                [new CardChoice { Label = flight is null ? "Start the fixer again" : "Redo the last leg", Verb = Verbs.FixPr, Target = subject }]);
        }
    }

    /// <summary>
    /// The node decided a design question a ring of an earlier review still holds, but no fix starts for it here (a PR that is not the
    /// owner's, the cap on rounds, a repo the node does not track, a start that failed): the earlier card is settled, naming the
    /// option the node took and why, and the card that says what is left rings in its place. False when no design card is open.
    /// </summary>
    private bool SettleDecided(PrRef pr, PrReviewRow review, DesignDecided decided, string next) =>
        SettleDesign(pr.Repo, pr.Number, $"a later review decided it with {Clean(decided.Answer, 80)}", review.Url,
            chose: new DesignChoice(decided.Answer, decided.Reason, NodeDecides), closing: $"The card stopped ringing: {next}.");

    /// <summary>Why a design question rings in words, one line each for the questions whose options the reviewer judged against the criteria; empty when none did.</summary>
    private static string DesignRings(IReadOnlyList<DesignQuestion> questions)
    {
        var why = questions.Where(q => q.WhyRings is not null)
            .Select(q => q.WhyRings is { } rings ? (questions.Count == 1 ? rings : $"{q.Finding.Path}:{q.Finding.Line} {rings}") : null).OfType<string>().ToList();
        return why.Count == 0 ? "" : $"\nIt rings because {string.Join("; ", why)}.";
    }

    /// <summary>Why the node must not press Fix it on a PR now: the account usage limit, else <see cref="WhyNoFixerAsync"/>.</summary>
    public async Task<string?> WhyNodeNoFixerAsync(PrRef pr, CancellationToken cancellationToken)
    {
        // The node's own press (pr-fix-ended): no Fix it while the account is on its usage limit, since the fixer would only pause (pilot #1439).
        if (Gate.CheckLimit(Models.Model(RoleModels.Worker)) is { } held)
        {
            return $"a usage limit holds it until {held.Resets:u}";
        }
        return Of(pr) is { } review ? await WhyNoFixerAsync(pr, review, cancellationToken) : "no review is known here";
    }

    /// <summary>
    /// Why a fixer must not start on its own for this review, or null when one may: the guards <see cref="FixAfterPostAsync"/> keeps
    /// (an untracked repo, a flight's PR, a design question, the cap on rounds, a PR that is not the controller's own and has not
    /// been chosen Fix it on). A recheck asks this before it starts a fixer, so it starts none the post deliberately did not.
    /// </summary>
    public async Task<string?> WhyNoFixerAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        if (TrackedClone(pr) is null)
        {
            return $"{pr.Repo} is not a repo the node tracks";
        }
        if (FlightOwns(pr))
        {
            return "a flight owns it, so its own legs fix it";
        }
        if (await UnkeptClosedIssuesAsync(review, cancellationToken) is { } closed)
        {
            return $"every issue it closes ({IssueList(closed)}) is closed already, so the PR is for closing, not fixing";
        }
        if (review.DesignAnswer is null && review.Findings.Any(IsDesign))
        {
            return "its review asks a question of design, which is the author's to decide";
        }
        var rounds = review.FixRound ?? 0;
        if (rounds >= FixCap(review))
        {
            return $"its {rounds} fix rounds are used{(review.FixPushes is { } pushed ? $" ({pushed} pushed)" : "")} and it still asks for changes, so no more start";
        }
        if (rounds == 0 && !Own(review, await github.LoginAsync(cancellationToken)))
        {
            return $"it is {review.Author ?? "someone else"}'s PR, and Fix it has not been chosen";
        }
        // Its authoring session holds the branch in a worktree: it answers the review itself (tianwen#2490).
        try
        {
            var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
            var clone = TrackedClone(pr) ?? throw new FlightException($"{pr} is not cloned on this machine");
            if (read.HeadRef.Length > 0
                && await HolderOfBranchAsync(clone, Path.Combine(clone, ".claude", "worktrees", $"fix-{Slug(pr.Name)}-{pr.Number}"), read.HeadRef, cancellationToken) is { } holder
                && AuthoringSessionIn(holder) is { } author)
            {
                return AuthorHoldsReason(author, holder, read.HeadRef);
            }
        }
        catch (FlightException)
        {
            // GitHub not answering is not a reason of its own; the start asks again.
        }
        return null;
    }

    /// <summary>
    /// Why the node must not start a review of this PR's push now, or null when one may: the PR is open and its head, as GitHub reads it
    /// now, has no review yet (a review row on that head, or one still reviewing, is a review). While GitHub still shows the head the
    /// earlier review was of, the push has not shown yet, so the answer is a reason and a later look asks again.
    /// </summary>
    public async Task<string?> WhyNoReviewAsync(PrRef pr, CancellationToken cancellationToken)
    {
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            return $"{pr} is {read.State.ToLowerInvariant()}, not open";
        }
        if (read.Head.Length == 0)
        {
            return "GitHub did not say the PR's head";
        }
        return Of(pr) is { State: not PrReviewState.Closed } review && string.Equals(review.Head, read.Head, StringComparison.OrdinalIgnoreCase)
            ? $"a review already {(review.State == PrReviewState.Reviewing ? "runs" : "stands")} at {CommitRefs.Short(review.Head)}, the head GitHub reads now"
            : null;
    }

    /// <summary>
    /// The Fix it choice: the same fixer, started on the controller's word on a PR that is not their own. A PR this node holds no
    /// review of (the Pull requests page's Review word is the pilot/review status, which another node may have set, or the review
    /// was lost) gets pilot's review first; its findings are fixed when it asks for changes, by the way a posted verdict goes.
    /// </summary>
    private async Task<string> FixAsync(PrRef pr, CommandRequest command, CancellationToken cancellationToken)
    {
        if (Of(pr) is not { } review)
        {
            var started = await StartAsync(pr, cancellationToken);
            return $"no review of {pr} here, so a review was started first ({started}); its findings are fixed when it asks for changes";
        }
        // An answer given while the second read of the question is due or running wins (pilot #1855): the read is dropped, a running reviewer ended
        // first, and the answer goes the way any answer to the question goes.
        if (IsSecondReadOpen(review) && !FlightOwns(pr))
        {
            var early = string.Join(' ', command.Args ?? []).Trim();
            var answered = early.Length > 0 ? early : await AnswerCommentAsync(pr, review, cancellationToken);
            if (answered is { Length: > 0 })
            {
                // The answer is checked as the first review's question would be, before anything is dropped or stopped: a refused answer
                // (a tag the review offers no option for, the watchtower's on another author's PR) leaves the read due or running, and stores nothing.
                var first = AsFirstReview(review);
                if (early.Length > 0 && first.Findings.Any(IsDesign))
                {
                    answered = DesignQuestion.ExpandTags([.. first.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>()], early);
                }
                if (command.Autopilot && await WhyNoFixerAsync(pr, first with { DesignAnswer = answered }, cancellationToken) is { } refused)
                {
                    throw new FlightException($"not started by the node: {refused}; that is the person's to choose");
                }
                review = await DropSecondReadAsync(pr, review, cancellationToken);
            }
        }
        var asksDesign = review.Findings.Any(IsDesign);
        // A passing review that left points a fixer makes (EnsureFollowUpAsync starts one) is fixed too: the card of a failed or ended start presses this.
        var conflictWait = !asksDesign && review.Verdict != "changes" && InConflictWait(review);
        if (conflictWait)
        {
            // A passed review in the conflict wait: the fixer that merges the base in and resolves the conflict (pilot #1776). The press is the person's word, so it is not held by the once-per-head rule.
            return await StartFixerAsync(pr, review, cancellationToken, conflict: true);
        }
        if (review.Verdict != "changes" && !asksDesign && ReviewFollowUp.ToMake(review).Count == 0)
        {
            throw new FlightException($"{pr}'s review did not ask for changes and left no points to make, so there is nothing to fix");
        }
        var words = string.Join(' ', command.Args ?? []).Trim();
        string? given = null;
        if (asksDesign && words.Length > 0)
        {
            // Own words that are only the card's tags (1A 2B) are each question's option, as a button's answer reads; tags that leave a
            // question unanswered are refused here, with the card still open, so no answer drops a question.
            words = DesignQuestion.ExpandTags([.. review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>()], words);
        }
        if (asksDesign)
        {
            given = words.Length > 0 ? words : review.DesignAnswer is { Length: > 0 } stored ? stored : await AnswerCommentAsync(pr, review, cancellationToken);
            if (given is not { Length: > 0 })
            {
                throw new FlightException($"{pr}'s review asks a question of design and it has no answer yet: answer it on the PR, or give the answer with review fix {pr} <answer>");
            }
            return await ActOnAnswerAsync(pr, review, given, command.Who, command.PersonsWord, command.Autopilot, words, cancellationToken, command);
        }
        // The watchtower's fixer keeps the guards the node's own fixer keeps (the review of #470): no fourth round, no
        // design question, and no push to another author's PR until the person has chosen Fix it. Those stay the person's.
        if (command.Autopilot && await WhyNoFixerAsync(pr, review, cancellationToken) is { } why)
        {
            throw new FlightException($"not started by the node: {why}; that is the person's to choose");
        }
        return await StartFixerAsync(pr, review, cancellationToken);
    }

    /// <summary>
    /// Acts on the answer to a review's design question, whether the card's Answer gave it or the PR's conversation did: the answer
    /// is stored as DesignAnswer, then a flight's last leg goes round with it, or the fixer starts on a PR no flight owns. The words
    /// the person gave (<paramref name="postWords"/>) are posted on the PR once the act was not refused; an answer that is already a
    /// comment there posts nothing. An answer the node took itself (<paramref name="decision"/>, the option that reaches the criteria) is
    /// recorded as the node's decision and posted by <see cref="DesignDecisionMirror"/>, once the act was not refused, as a person's is.
    /// </summary>
    private async Task<string> ActOnAnswerAsync(PrRef pr, PrReviewRow review, string given, string? who, string? personsWord, bool autopilot, string? postWords, CancellationToken cancellationToken, CommandRequest? command = null, DesignDecided? decision = null)
    {
        review = review with { DesignAnswer = given };
        // Stored as soon as it is known: a fixer held for an Opus slot starts later from the stored row, and must find it.
        state.PutPrReview(review);
        // What the settled notice names, whichever way the answer came: the choice and why (the node's reason, or who answered and how).
        var chose = new DesignChoice(given, AnswerReason(decision, who, autopilot), who);
        var answer = $"Answer to the review's question of design (given by {who}):\n\n{postWords}";
        if (FlightOf(pr) is { } flight)
        {
            if (SendFlightRound is not { } send)
            {
                throw new FlightException($"{flight.Code} owns {pr}: its own legs fix it");
            }
            if (command is null && !string.IsNullOrEmpty(postWords))
            {
                await github.CommentIssueAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, answer, cancellationToken);
            }
            var questions = string.Join('\n', review.Findings.Where(IsDesign).Select(f => f.ToString()));
            var round = $"The review of {pr} asked a question of design:\n{questions}\nThe answer (by {who}):\n{given}\nMake the changes the answer calls for.";
            // The round's text names who answered, but the sender is the node when it decided: only a person's word passes the go-around cap, a held
            // review loop and the review cap (LegCommander.IsPerson), and a decision of the node's own is not that.
            var sender = decision is not null ? LegWatch.Who : who;
            if (await send(flight.Code, round, sender, personsWord, cancellationToken) is { } refused)
            {
                throw new FlightException(refused);
            }
            state.PutPrReview(review);
            if (command is not null)
            {
                await RecordDesignAsync(pr, flight, review, command, given, postWords ?? "", cancellationToken);
            }
            else if (decision is not null)
            {
                await RecordDesignAsync(pr, flight, review, given, who, DecisionByKinds.Node, decision.Reason, cancellationToken);
            }
            SettleDesign(pr.Repo, pr.Number, AnsweredCause(chose, $"{flight.Code}'s last leg went round with it"), review.Url, $"{flight.Code}'s last leg was sent round with the answer", chose);
            return $"sent {flight.Code}'s last leg round with the answer to {pr}'s question of design";
        }
        if (autopilot && await WhyNoFixerAsync(pr, review, cancellationToken) is { } why)
        {
            throw new FlightException($"not started by the node: {why}; that is the person's to choose");
        }
        // A PR already in the merge queue is taken out first: the fixer's push would otherwise land the queued head without the fix.
        var dequeued = false;
        if (review.Fixer is null && await github.MergeQueueAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, cancellationToken) is { State: "OPEN", Queued: true })
        {
            await github.DequeueAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, cancellationToken);
            dequeued = true;
            review = review with { QueuedAt = null };
            state.PutPrReview(review);
        }
        string fixerStart;
        try
        {
            fixerStart = await StartFixerAsync(pr, review, cancellationToken, chose);
        }
        catch (FlightException ex) when (command is not null && ex is not AnnouncedFlightException)
        {
            // The answer stays stored (DesignAnswer), and the card's choice starts the fixer with it, without asking again.
            var subject = Verbs.PrTarget(pr.Repo, pr.Number);
            RaiseOnce(pr, review, CardBin.ForYou, FixFailedKind, subject, $"{pr}: the fixer could not start: {LegCommander.OneLine(ex.Message)}", ex.Message,
                [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = subject }]);
            throw;
        }
        if (dequeued)
        {
            state.RaiseCard(CardBin.Handled, FixStartedKind, Verbs.PrTarget(pr.Repo, pr.Number),
                $"{pr} was taken out of the merge queue so the fix can be pushed", "The answer to its design question started a fixer; its push is reviewed afresh and queued when green.", link: review.Url);
        }
        if (command is null && !string.IsNullOrEmpty(postWords))
        {
            // Posted once the start was not refused, so a retry does not post them twice.
            await github.CommentIssueAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, answer, cancellationToken);
        }
        if (command is not null)
        {
            // Recorded once the start was not refused, so a retry does not record the answer twice.
            await RecordDesignAsync(pr, null, review, command, given, postWords ?? "", cancellationToken);
        }
        else if (decision is not null)
        {
            await RecordDesignAsync(pr, null, review, given, who, DecisionByKinds.Node, decision.Reason, cancellationToken);
        }
        return fixerStart;
    }

    // A question of design answered, once: the findings asked, the options the design card offered (its choices that are not the free
    // Answer), the option picked or the free text, and the words as the reason. On a flight's PR the flight is the subject. A card of
    // several questions has one button for all their recommended answers, so its options are the reviewer's, each question's by its choice.
    private Task RecordDesignAsync(PrRef pr, FlightRow? flight, PrReviewRow review, CommandRequest command, string? given, string words, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var questions = review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>().ToList();
        var options = questions.Count > 1 ? DesignQuestion.OptionLabels(questions) : state.Cards().Where(c => c.Kind == DesignKind && c.Subject == target)
            // The option's words are the answer its button sends: the label is only its letter (Pick option A).
            .SelectMany(c => c.Choices).Where(c => c.AsksFor is null).Select(c => c.Args.FirstOrDefault() ?? c.Label).Distinct().ToArray();
        var byKind = command.Autopilot ? DecisionByKinds.NodeRules
            : command.PersonsWord is not null || Standing.Of(command, state, "").Kind == StandingKind.Person ? DecisionByKinds.Person
            : DecisionByKinds.Node;
        return PostDesignDecisionAsync(pr, flight, review, given, command.Who, byKind, words.Length > 0 ? words : "the author's answer on the PR", options, cancellationToken);
    }

    // The same record with no command behind it: the node took the option that reaches the criteria, so nothing was pressed or typed.
    // With no design card to read the options off, they are the reviewer's own, each question's options by their choice.
    private Task RecordDesignAsync(PrRef pr, FlightRow? flight, PrReviewRow review, string? given, string? by, string byKind, string reason, CancellationToken cancellationToken) =>
        PostDesignDecisionAsync(pr, flight, review, given, by, byKind, reason,
            DesignQuestion.OptionLabels(review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>()), cancellationToken);

    private async Task PostDesignDecisionAsync(PrRef pr, FlightRow? flight, PrReviewRow review, string? given, string? by, string byKind, string reason, string[] options, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var answer = (given ?? "").Trim();
        var decision = state.RecordDecision(flight is null ? target : Verbs.FlightTarget(flight.Code), DecisionKinds.Design,
            string.Join('\n', review.Findings.Where(IsDesign).Select(f => f.ToString())), options, answer.Length > 0 ? answer : "answered",
            by ?? "", byKind, reason);
        // Off the state lock; a comment that cannot be posted is a card, never a failed answer.
        await new DesignDecisionMirror(state, github).PostAsync(decision, pr, flight, TrackedClone(pr) ?? review.ClonePath, cancellationToken);
    }

    /// <summary>
    /// The answer a PR's conversation gives a review's design question: the newest comment by the PR's author or gh's login made
    /// after the review was posted (or finished), or null.
    /// </summary>
    private async Task<string?> AnswerCommentAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        // A question held for a second read is answered by a comment since the FIRST review's post, not the second read's own start or post (pilot #1855).
        var since = review.DesignAskedAt ?? review.PostingAt ?? review.FinishedAt ?? review.StartedAt;
        var login = await github.LoginAsync(cancellationToken);
        var comments = await github.PrCommentsAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, cancellationToken);
        return comments
            .Where(c => c.CreatedAt > since && c.Body.Trim().Length > 0
                && (string.Equals(c.Author, review.Author, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Author, login, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => c.Body.Trim())
            .FirstOrDefault();
    }

    /// <summary>
    /// Starts the one fixer of a PR: its branch fetched, a worktree <c>&lt;clone&gt;/.claude/worktrees/fix-&lt;repo&gt;-&lt;n&gt;</c> on it,
    /// a session briefed with the review. Refused for a repo the node does not track, a PR a flight owns, one that is not
    /// open, and one that has a fixer already. The design question it answers is settled with <paramref name="chose"/> (the choice and why),
    /// or with the stored answer as its recorded decision has it when the start was held for a slot and comes later. A <paramref name="conflict"/> fixer
    /// (pilot #1776) merges the base into a passed PR's branch and resolves the conflict: it spends no fix round and counts no push, so the cap does not stop it.
    /// </summary>
    private async Task<string> StartFixerAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken, DesignChoice? chose = null, bool conflict = false)
    {
        // The row as it is now, not as the caller read it: two paths of one sweep (an ended fixer's restart and the left points') each held a row read
        // before the other started its fixer, so both started one (tianwen#2435 had three fixers for one answer; pilot #1247).
        if ((Of(pr) ?? review).Fixer is { } on)
        {
            throw new FlightException($"{pr} has {on} fixing it already");
        }
        var clone = TrackedClone(pr) ?? throw new FlightException($"{pr.Repo} is not a repo the node tracks, so it makes no changes there");
        if (FlightOwns(pr))
        {
            throw new FlightException($"a flight owns {pr}: its own legs fix it");
        }
        if (WaitsForSlot(pr, fix: true, Models.Model(RoleModels.Worker), conflict: conflict))
        {
            return $"queued: the fixer of {pr} waits for a free Opus slot";
        }
        var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
        if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr} is {read.State.ToLowerInvariant()}, not open");
        }
        // A PR in the merge queue takes no push (GH006), so no fixer starts on it. Announced: the refusal is logged, never a pr-fix-failed card (pilot #1488).
        if (await IsQueuedAsync(review, cancellationToken))
        {
            throw new AnnouncedFlightException($"no fixer started: {QueuedWhy(pr)}");
        }
        var branch = read.HeadRef.Length > 0 ? read.HeadRef : throw new FlightException($"gh did not say {pr}'s branch");
        // The review was of review.Head: a fixer on a head the review did not read answers findings that may no longer hold (tianwen#2480/#2483).
        if (read.Head.Length > 0 && review.Head.Length > 0 && !string.Equals(read.Head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"{pr}'s head is {CommitRefs.Short(read.Head)} now, not {CommitRefs.Short(review.Head)} its review read: a review of the new head comes first");
        }
        // One fixer per PR, judged from the session store and not only from the row (tianwen#2490 had four).
        if (LiveFixersOf(Of(pr) ?? review) is { Count: > 0 } liveFixers)
        {
            throw new FlightException($"{pr} has {liveFixers[0].Name} fixing it already");
        }

        var fetch = await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], clone, cancellationToken);
        if (!fetch.Ok)
        {
            throw new FlightException($"git could not fetch {pr}'s branch {branch} into {clone} (a PR from a fork has none there): {fetch.Why}");
        }
        if (!(await git.RunAsync(["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"], clone, cancellationToken)).Ok)
        {
            var made = await git.RunAsync(["branch", "--track", branch, $"origin/{branch}"], clone, cancellationToken);
            if (!made.Ok)
            {
                throw new FlightException($"git could not make the branch {branch} in {clone}: {made.Why}");
            }
        }

        var name = Slug(pr.Name);
        var plane = $"fix-{name}-{pr.Number}";
        var worktree = Path.Combine(clone, ".claude", "worktrees", plane);
        var borrowed = false;
        // The folder an earlier fixer left work in, when it is not this plane's own folder (a borrowed holder): continued in, never added over or
        // removed (pilot #1439).
        if (review.FixLeftWorktree is { } leftIn && !SamePath(leftIn, worktree) && Directory.Exists(leftIn))
        {
            worktree = leftIn;
            plane = Path.GetFileName(Path.TrimEndingDirectorySeparator(leftIn));
            borrowed = true;
        }
        var detached = false;
        string? resumedWork = null;
        var holder = await HolderOfBranchAsync(clone, worktree, branch, cancellationToken);
        // A kept fix worktree an earlier fixer left work in (commits not on the PR, or files) is continued in, never removed or re-made.
        var kept = read.Head.Length > 0 && await planes.WorktreesAsync(clone, cancellationToken) is { } listed
            ? listed.FirstOrDefault(w => !w.Prunable && SamePath(w.Path, worktree))
            : null;
        var (keptWork, unread) = kept is null ? (null, null) : await ReadWorkPastAsync(worktree, read.Head, cancellationToken);
        if (unread is not null)
        {
            // A kept worktree git could not read may hold work, and every path below re-makes or removes it, so none is taken. The
            // pr-fix-failed card (or the command's error) names the folder; its retry is Fix it, once git can read the folder again.
            throw new FlightException($"no fixer started: the kept fixer worktree {worktree} could not be read ({unread}), so it may hold work and is left as it is; Fix it again once git can read it");
        }
        if (kept is not null && keptWork is { } work)
        {
            if (!(await git.RunAsync(["merge-base", "--is-ancestor", read.Head, "HEAD"], worktree, cancellationToken)).Ok)
            {
                var why = $"{pr}'s head is {CommitRefs.Short(read.Head)} now and {worktree} does not have it; its work ({work.Line}) stays there";
                state.RaiseCard(CardBin.ForYou, FixHeadMovedKind, Verbs.PrTarget(pr.Repo, pr.Number),
                    $"{pr}: no fixer started, the head moved past the kept fixer worktree",
                    $"No fixer started: {why}. Nothing in it was touched. Bring the PR head into that worktree by hand (git fetch origin, then git merge origin/{branch} there), then Fix it or Push its commits.", link: review.Url);
                throw new AnnouncedFlightException($"no fixer started: {why}");
            }
            if (borrowed && AuthoringSessionIn(worktree) is { } liveAuthor)
            {
                // A borrowed folder is someone's plane: a session working in it now is not the earlier fixer, so no second fixer is started beside it.
                var why = await AuthorHoldsAsync(pr, review, liveAuthor, worktree, branch, cancellationToken);
                throw new AnnouncedFlightException($"no fixer started: {why}");
            }
            if (holder is not null && AuthoringSessionIn(holder) is { } resumeAuthor)
            {
                var why = await AuthorHoldsAsync(pr, review, resumeAuthor, holder, branch, cancellationToken);
                throw new AnnouncedFlightException($"no fixer started: {why}");
            }
            resumedWork = work.Line;
            if (holder is not null || kept.Branch is not null && kept.Branch != branch)
            {
                detached = true;
            }
            else if (kept.Branch is null)
            {
                // Detached at the work: the branch moves to it only as a fast-forward, never a reset.
                var ff = (await git.RunAsync(["merge-base", "--is-ancestor", $"refs/heads/{branch}", "HEAD"], worktree, cancellationToken)).Ok
                    && (await git.RunAsync(["branch", "-f", branch, "HEAD"], worktree, cancellationToken)).Ok
                    && (await git.RunAsync(["switch", branch], worktree, cancellationToken)).Ok;
                detached = !ff;
            }
        }
        else if (holder is not null)
        {
            if (AuthoringSessionIn(holder) is { } author)
            {
                var why = await AuthorHoldsAsync(pr, review, author, holder, branch, cancellationToken);
                throw new AnnouncedFlightException($"no fixer started: {why}");
            }
            var notBorrowed = await WhyNotBorrowAsync(clone, holder, branch, cancellationToken);
            if (notBorrowed is null)
            {
                worktree = holder;
                plane = Path.GetFileName(holder);
                borrowed = true;
            }
            else
            {
                try
                {
                    await planes.DetachAsync(clone, worktree, $"refs/remotes/origin/{branch}", cancellationToken);
                }
                catch (FlightException ex)
                {
                    throw new FlightException($"{branch} is checked out in {holder}, which was not used because {notBorrowed}, and a detached worktree could not be made: {ex.Message}");
                }
                detached = true;
            }
        }
        else if (!borrowed)
        {
            await planes.EnsureAsync(clone, worktree, branch, cancellationToken);
        }

        // A borrowed worktree is someone else's and a resumed one holds an earlier fixer's work: both stay when no fixer starts in them.
        async Task RemoveMadeAsync()
        {
            if (!borrowed && resumedWork is null)
            {
                await planes.RemoveAsync(clone, worktree, cancellationToken, force: true);
            }
        }
        // Read again now the worktree is there: the fetch and the checkout take tens of seconds on a big repo, and a PR queued by hand meanwhile
        // merged while its fixer worked (tianwen#2788: queued 11:01:50Z, its fixer up at 11:02:15Z, merged 11:09:18Z without the fix).
        if (await IsQueuedAsync(review, cancellationToken))
        {
            await RemoveMadeAsync();
            throw new AnnouncedFlightException($"no fixer started: {QueuedWhy(pr)}");
        }

        var fixer = $"{options.Machine.ToLowerInvariant()}-fix-{name}-{pr.Number}";
        var fixing = review with
        {
            Fixer = fixer, FixWorktree = worktree,
            FixRound = conflict ? review.FixRound : (review.FixRound ?? 0) + 1,
            FixPushes = conflict ? review.FixPushes : review.FixPushes ?? (review.FixRound is null or 0 ? 0 : null),
            FixingConflict = conflict ? true : null, ConflictTriedHead = conflict ? read.Head : review.ConflictTriedHead,
            FixWorktreeBorrowed = borrowed ? true : null, FixDetached = detached ? true : null, FixResumedWork = resumedWork, FixLeftWorktree = null, FixHeldCard = null, FixHeldKey = null,
            // An earlier fixer's patch (pilot #1513) goes into this fixer's brief and is cleared with it, so no later fixer is told of it again.
            FixCarriedPatch = (Of(pr) ?? review) is { FixCarriedPatch: { } carried } && File.Exists(carried) ? carried : null,
            FixCarriedPatchBase = (Of(pr) ?? review).FixCarriedPatchBase,
        };
        string job;
        var counting = new object();
        Slots.Begin("fix-pr:" + fixer, counting, fixer, null, AdmissionRole.Fixer, Models.Model(RoleModels.Worker));
        try
        {
            job = await workers.StartAsync(new WorkerStart(fixer, clone, plane, Briefs.FixPr(fixing, branch, CiShape.Of(worktree)),
                Models.Model(RoleModels.Worker), Models.Effort(RoleModels.Worker), Reason: SessionStartReasons.PrFix, Pr: pr.Number), cancellationToken);
        }
        catch (FlightException)
        {
            await RemoveMadeAsync();
            throw;
        }
        finally
        {
            Slots.End("fix-pr:" + fixer, counting);
        }
        // The conflict fixer's wait card (it could not resolve it) rings again if this one ends without a push too.
        var started = fixing with { FixerJob = job, FixCarriedPatch = null, FixCarriedPatchBase = null, Raised = conflict ? [.. fixing.Raised.Where(k => k != WaitKind)] : fixing.Raised };
        state.PutPrReview(started);
        if (review.Verdict != "changes")
        {
            // Written whatever the pre-start row reads: a failed login read it passed, and nothing else rewrites the label while the fixer works
            // (tianwen#2788). Passed until a person chose Fix it on it (another author's PR): it changes again before it merges.
            await SetLabelAsync(started, cancellationToken);
        }
        var answered = chose ?? StoredChoice(review);
        SettleDesign(pr.Repo, pr.Number, AnsweredCause(answered, "the fixer started on it"), review.Url, $"{fixer} is making the changes the answer calls for", answered);
        state.CloseCardsAbout(Verbs.PrTarget(pr.Repo, pr.Number), "a fixer started", FixOfferKind, NoFixerKind, DesignKind, FixCappedKind, FixFailedKind, FixEndedKind, conflict ? WaitKind : FixEndedKind);
        state.RaiseCard(CardBin.Handled, FixStartedKind, Verbs.PrTarget(pr.Repo, pr.Number),
            conflict ? $"Started {fixer} on {pr}'s branch to resolve its conflict with {read.Base}" : $"Started {fixer} on {pr}'s branch",
            conflict ? $"The review passed, but {read.Base} and the branch conflict. It merges {read.Base} in and resolves the conflict, on branch {branch} in {worktree}; its push is reviewed afresh and queued."
                : $"It makes the changes the review asked for, on branch {branch} in {worktree}.", link: review.Url);
        return $"started {fixer} at {CommitRefs.Short(read.Head)}";
    }

    // Another worktree of the clone (not the fix plane's own folder) that has the branch checked out, or null.
    private async Task<string?> HolderOfBranchAsync(string clone, string fixPlane, string branch, CancellationToken cancellationToken)
    {
        if (await planes.WorktreesAsync(clone, cancellationToken) is not { } listed)
        {
            return null;
        }
        return listed.FirstOrDefault(w => !w.Prunable && w.Branch == branch && !SamePath(w.Path, fixPlane)) is { } w2 ? Path.GetFullPath(w2.Path) : null;
    }

    // A live session that is not a fixer and works in the worktree: the PR's authoring session, which answers a review itself.
    private SessionRow? AuthoringSessionIn(string holder) =>
        state.Sessions().FirstOrDefault(s => s.State != SessionState.Ended && s.State != SessionState.Failed && !s.Archived && !s.Gone
            && !AdmissionGate.IsFixer(s) && s.Cwd is { Length: > 0 } cwd && SamePath(cwd, holder));

    private static string AuthorHoldsReason(SessionRow author, string holder, string branch) =>
        $"the session {author.Name} works in {holder}, which holds {branch}, so it answers the review itself and a second fixer would push beside it";

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // A holder is borrowed when it is clean, at origin/<branch>, directly under <clone>/.claude/worktrees, and no live session is in it.
    // Null when the holder may be borrowed; else why not.
    private async Task<string?> WhyNotBorrowAsync(string clone, string holder, string branch, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(holder)));
        if (parent is null || !SamePath(parent, Path.Combine(clone, ".claude", "worktrees")))
        {
            return "it lies outside <clone>/.claude/worktrees";
        }
        if (state.Sessions().Any(s => s.State != SessionState.Ended && s.Cwd is { Length: > 0 } cwd && SamePath(cwd, holder)))
        {
            return "a live session works in it";
        }
        if (await planes.IsDirtyAsync(holder, cancellationToken) != false)
        {
            return "it holds uncommitted changes";
        }
        var head = await git.RunAsync(["rev-parse", "HEAD"], holder, cancellationToken);
        var tip = await git.RunAsync(["rev-parse", $"refs/remotes/origin/{branch}"], clone, cancellationToken);
        return head.Ok && tip.Ok && string.Equals(head.Output.Trim(), tip.Output.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null : "it is not at origin's head of the branch";
    }

    /// <summary>
    /// Merges the base of <paramref name="pr"/> into its branch (<c>git merge --no-edit</c>) in a throwaway worktree of the clone pilot
    /// holds and pushes it plainly, a fast-forward of the head read; a recheck of the controller's own PR (#286). Never a rebase and
    /// never a force push, as with a flight's branch (#395). Null when it is pushed; else why not, and whether the merge conflicted
    /// (aborted, nothing pushed).
    /// </summary>
    public async Task<(bool Conflicts, string Why)?> MergeBaseIntoOwnBranchAsync(PrRef pr, PullRequest read, CancellationToken cancellationToken)
    {
        var clone = TrackedClone(pr);
        if (clone is null)
        {
            return (false, $"{pr.Repo} is not a repo the node tracks");
        }
        if (read.HeadRef.Length == 0 || read.Base.Length == 0 || read.Fork)
        {
            return (false, read.Fork ? "its branch is on a fork" : "gh did not say its branch and base");
        }
        if (Of(pr) is { Fixer: not null })
        {
            return (false, "a fixer is working on its branch");
        }
        var branch = read.HeadRef;
        var worktree = Path.Combine(clone, ".claude", "worktrees", $"update-{Slug(pr.Name)}-{pr.Number}");
        try
        {
            var fetch = await git.RunAsync(["fetch", "--quiet", "origin", read.Base, $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], clone, cancellationToken);
            if (!fetch.Ok)
            {
                return (false, $"git could not fetch {branch} and {read.Base}: {fetch.Why}");
            }
            var tip = await git.RunAsync(["rev-parse", $"refs/remotes/origin/{branch}"], clone, cancellationToken);
            if (!tip.Ok || !string.Equals(tip.Output.Trim(), read.Head, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"{branch} is not at the head read from GitHub ({CommitRefs.Short(read.Head)}), so it is left alone");
            }
            worktree = await planes.PinAsync(clone, worktree, read.Head, cancellationToken);
            var merge = await git.RunAsync(["merge", "--no-edit", $"origin/{read.Base}"], worktree, cancellationToken);
            if (!merge.Ok)
            {
                // Only unmerged files make a conflict a fixer can resolve; another refusal (no identity, a hook) starts none.
                var unmerged = await git.RunAsync(["diff", "--name-only", "--diff-filter=U"], worktree, cancellationToken);
                await git.RunAsync(["merge", "--abort"], worktree, cancellationToken);
                var conflicts = unmerged.Ok && unmerged.Output.Trim().Length > 0;
                return (conflicts, $"merging {read.Base} into {branch} {(conflicts ? "conflicts" : "was refused by git")} ({merge.Why})");
            }
            // A plain push: the merge sits on the head read, so it is a fast-forward, refused if the branch moved since.
            var push = await git.RunAsync(["push", "origin", $"HEAD:refs/heads/{branch}"], worktree, cancellationToken);
            return push.Ok ? null : (false, $"git could not push {branch}: {push.Why}");
        }
        catch (FlightException ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            await planes.RemoveAsync(clone, worktree, cancellationToken, force: true);
        }
    }
}
