using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>The review of a flight: the reviewer, its verdicts, the rounds of changes and the review loop.</summary>
public sealed partial class LegCommander
{
    /// <summary>The leg name reserved for the flight's reviewer: <c>&lt;machine&gt;-&lt;flight&gt;-review</c>.</summary>
    public const string ReviewLeg = "review";

    /// <summary>The name a flight's planner flies under, which no leg may take.</summary>
    public const string PlanLeg = "plan";

    /// <summary>The card a planner's <c>planned</c> raises, offering the first leg.</summary>
    public const string PlannedKind = "planned";

    public const string ReviewChanges = "review-changes";

    public const string PrReady = "pr-ready";

    /// <summary>
    /// What a PR-ready card turns into when its armed merge fails on a check or a moved head: the same card, saying what failed,
    /// offering a go-around, a re-run of the checks and the merge again. Not sent back as changes by itself, as a PR-ready one
    /// whose checks fail is: the person chooses.
    /// </summary>
    public const string MergeFailed = "merge-failed";

    /// <summary>The card a leg's start raises when a sibling clone its build compiles against is behind its origin.</summary>
    public const string SiblingBehindKind = "sibling-behind";

    /// <summary>The Handled line a leg's start leaves for a sibling clone it pulled up to its origin.</summary>
    public const string SiblingPulledKind = "sibling-pulled";

    /// <summary>The Handled line a review start leaves when it was dropped because the flight changed meanwhile (retried), or answered legs planned meanwhile.</summary>
    public const string ReviewStartRetriedKind = "review-start-retried";

    private string ReviewerName(FlightRow flight) => $"{options.Machine.ToLowerInvariant()}-{flight.Code.ToLowerInvariant()}-{ReviewLeg}";

    /// <summary>A fresh reviewer on the flight's branch, the last one stopped; any earlier verdict's cards close.</summary>
    /// <param name="quiet">The caller is no command to tell: a reviewer that cannot start turns the review to Changes, with a card, as OpenPr always did.</param>
    private async Task StartReviewAsync(FlightRow flight, CancellationToken cancellationToken, bool quiet = false, string? who = null)
    {
        string? reviewedHead = null;
        var legs = state.Legs(flight.Code);
        if (VerbPreconditions.StartReview(flight, legs) is { } refused)
        {
            throw new FlightException(refused.Why);
        }
        // A review loop held starts no reviewer for the node or the watchtower: that round is the watchtower's word or the person's.
        var loopHeld = ReviewLoopHeld(flight);
        if (loopHeld && !IsPerson(flight, who))
        {
            if (quiet)
            {
                return;
            }
            throw new FlightException(RoundRefusal(flight));
        }
        RefuseIfStarting(ReviewKey(flight.Code), $"{flight.Code}'s reviewer", coalesce: true);
        // The person's word at a held loop allows the round, recorded once the refusals above have passed.
        if (loopHeld)
        {
            AllowedByPerson(flight);
            flight = FlightOf(Verbs.FlightTarget(flight.Code));
        }
        if (await KeepPassAsync(flight, cancellationToken))
        {
            return;
        }
        // A spent 5-hour window holds the reviewer. The review is let go meanwhile, as a fresh one replaces it either way and an
        // old pass must not let the merge by a head nobody read: with its PR open and no review kept, the sweep starts it afresh.
        var heldBy = Gate.HoldBecause($"{Verbs.StartReview} {Verbs.FlightTarget(flight.Code)}", Models.StartLimitFor(flight.Repo), Models.WeekLimit, NextStepKind, Verbs.FlightTarget(flight.Code), $"{flight.Code} waits to start its reviewer", Models.WeekPaceFor(flight.Repo));
        var held = heldBy is not null;
        if (heldBy is not null)
        {
            SayHeld(heldBy);
        }
        // The marks and kept jobs of the reviewer replaced, let go once the replacement's row is in (or the start is held).
        ReviewerReplacement? replacement = null;
        if (flight.Review?.ReviewerJob is { } last)
        {
            // One still reviewing is replaced without its verdict.
            if (flight.Review.State == ReviewState.Reviewing)
            {
                GaveUp(flight.Code, state.Sessions().FirstOrDefault(s => s.Id == last), "reviewer given up without a verdict");
            }
            replacement = await ReplaceReviewerAsync(flight, last, cancellationToken);
        }
        // The Opus cap and the repo mode hold it the same way (queued on the flight, its review let go meanwhile); the reviewer being
        // replaced does not count against its own successor.
        var reviewModel = Models.ReviewerModel(ReviewDepth.Standard);
        var waiting = !held && AdmissionWaits(AdmissionRole.Reviewer, reviewModel, flight, null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ReviewerName(flight) });
        if (held || waiting)
        {
            NoReplacementComes(replacement);
            if (flight.Review is not null)
            {
                state.PutFlight(flight with { Review = null });
                state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), held ? "its review waits for the 5-hour window" : "its review waits for a slot", ReviewChanges, PrReady, MergeFailed, PrChecks.NodeMergeRefused, LegWatch.ReviewStalled);
            }
            return;
        }

        var reviewer = ReviewerName(flight);
        var subject = Verbs.FlightTarget(flight.Code);
        var before = flight.Review?.ReviewerJob;
        ReviewPlan? plan = null;
        var baseMergeOnly = false;
        string? model = null;
        var raced = false;
        Launching(ReviewKey(flight.Code), $"{reviewer}, to review {flight.Code}", subject,
            new CardChoice { Label = "Start the reviewer again", Verb = Verbs.StartReview, Target = subject },
            async entering =>
            {
                await planes.EnsureAsync(flight.RepoPath, flight.Worktree, flight.Branch, CancellationToken.None);
                var commits = await git.RunAsync(["log", "--oneline", $"{flight.Base}..HEAD"], flight.Worktree, CancellationToken.None);
                var stat = await git.RunAsync(["diff", "--stat", $"{flight.Base}...HEAD"], flight.Worktree, CancellationToken.None);
                var numstat = await git.RunAsync(["diff", "--numstat", $"{flight.Base}...HEAD"], flight.Worktree, CancellationToken.None);
                plan = ReviewPlan.Choose(state.Usage(), Models.IsPriority(flight.Repo), numstat.Ok ? ReviewPlan.ParseNumstat(numstat.Output) : null, time.GetUtcNow());
                var again = await ReReviewOfAsync(flight, CancellationToken.None);
                // A re-review reads only the range since the last reviewed head, so the whole PR's size must not buy it a deep fan-out.
                if (again is not null && plan.Depth == ReviewDepth.Deep)
                {
                    plan = new ReviewPlan(ReviewDepth.Standard, "a re-review reads only what changed since the last round");
                }
                var brief = Briefs.Review(flight, legs, new Briefs.PlaneState(commits.Ok ? commits.Output : "", stat.Ok ? stat.Output : ""), Briefs.Run(Cli, Socket), plan, options.Machine, again, await PilotMdOfAsync(flight), DesignRefOf(flight));
                // The head the reviewer reads, from the plane it reads: the pilot/review status goes on it, whatever the branch moves to.
                // GitHub can still report the head before a push for a moment, so it is only the fallback.
                var planeHead = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, CancellationToken.None);
                reviewedHead = planeHead.Ok && planeHead.Output.Trim() is { Length: > 0 } sha ? sha : await _marks.HeadAsync(flight, CancellationToken.None);
                // Only a base merge since the last review: no commit of the leg's own between the two heads (first parent only, or the base's commits the merge brought in count as own).
                if (flight.Review?.ReviewedHead is { Length: > 0 } was && reviewedHead is { Length: > 0 } now && was != now
                    && (await git.RunAsync(["merge-base", "--is-ancestor", was, now], flight.Worktree, CancellationToken.None)).Ok)
                {
                    var own = await git.RunAsync(["rev-list", "--first-parent", "--no-merges", "--count", $"{was}..{now}"], flight.Worktree, CancellationToken.None);
                    baseMergeOnly = own.Ok && own.Output.Trim() == "0";
                }
                // A re-review reads only what changed, on the leg's model; Opus is for the first review of a large diff (if the setting lets it).
                model = Models.ReviewerModelFor(plan.Depth, (flight.ReviewRounds?.Length ?? 0) + 1, legs.OrderBy(l => l.Order).LastOrDefault()?.Model);
                entering();
                return await workers.StartAsync(new WorkerStart(reviewer, flight.RepoPath, PlaneOf(flight), brief, model, Models.ReviewerEffort(plan.Depth), Reason: SessionStartReasons.FlightReview), CancellationToken.None);
            },
            job =>
            {
                // The flight as it is now: landed, or its review replaced meanwhile (a fresh start, a verdict), is no flight this
                // reviewer was started for.
                // Open legs that are only review-notes legs still Planned were planned while this start was out, off the old head's notes
                // (StartReview refuses a flight with legs not done): the fresh review answers them, so they do not fail the start.
                var open = state.OpenLegs(flight.Code);
                var onlyNotesLegs = open.Count > 0 && open.All(name => name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal)
                    && state.Legs(flight.Code).FirstOrDefault(l => l.Name == name) is { State: LegState.Planned });
                if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { State: not FlightState.Landed } now
                    || now.Review?.ReviewerJob != before || (open.Count > 0 && !onlyNotesLegs) || plan is null)
                {
                    // A race, not a launcher failure: the earlier review row stays, what the replaced reviewer held is let go, and the
                    // next look (ReviewUnreadHeadAsync, or Due) starts the reviewer again once the change has settled.
                    raced = true;
                    NoReplacementComes(replacement);
                    state.RaiseCard(CardBin.Handled, ReviewStartRetriedKind, subject, $"{flight.Code}'s review start is retried",
                        $"{flight.Code} changed while {reviewer} was being started, so that start was dropped; the earlier review stays as it was and the reviewer is started again once the change settles");
                    return $"{flight.Code} changed while {reviewer} was being started";
                }
                Unmark(replacement);
                // A fresh review of a head past the reviewed one is a push that ends a hold (a pass kept over a base that only came in
                // starts no reviewer and keeps it): the hold's leg, or flight pr, is who pushed.
                var endsHold = EndHoldPastReview(now, reviewedHead, now.Holding?.By is { } leg && leg != "node" ? $"the {leg} leg" : "a push");
                if (endsHold)
                {
                    now = FlightOf(Verbs.FlightTarget(flight.Code));
                }
                state.PutFlight(now with
                {
                    Review = new ReviewRow
                    {
                        State = ReviewState.Reviewing, Reviewer = reviewer, ReviewerJob = job, StartedAt = time.GetUtcNow(), Depth = plan.Depth, DepthWhy = plan.Why, Model = model,
                        GoAround = legs.Sum(l => l.GoArounds), ReviewedHead = reviewedHead,
                    },
                });
                state.CloseCardsAbout(subject, "a fresh review started", ReviewChanges, ReviewLoopKind, PrReady, MergeFailed, PrChecks.NodeMergeRefused, LegWatch.ReviewStalled);
                // The hold's end came first; the notes legs planned off the old head go as the node, the fresh review answering their notes.
                foreach (var notesLeg in open)
                {
                    Remove(new CommandRequest
                    {
                        Verb = Verbs.RemoveLeg, Target = Verbs.LegTarget(flight.Code, notesLeg), Who = "node",
                        Args = [$"the fresh review of {CommitRefs.Short(reviewedHead ?? "the plane's head")} answers its notes"],
                    });
                }
                if (open.Count > 0)
                {
                    state.RaiseCard(CardBin.Handled, ReviewStartRetriedKind, subject, $"{flight.Code}'s review answers the notes of {string.Join(", ", open)}",
                        $"{reviewer} reads {CommitRefs.Short(reviewedHead ?? "the plane's head")}, which holds the fixes of those notes, so the leg planned meanwhile was removed");
                }
                if (baseMergeOnly)
                {
                    Ledger?.Mark(new WasteMark(WasteKinds.BaseMergeReview, flight.Code, null, null, null, 0, "head changed only by a base merge", time.GetUtcNow()));
                }
                return null;
            },
            after: async () =>
            {
                await MarkReadyForReviewAsync(flight);
                await _marks.ApplyAsync(flight.Code, CancellationToken.None);
            },
            quietFailure: quiet ? why => { if (raced) { return Task.CompletedTask; } ReviewNotStarted(flight.Code, $"the reviewer did not start: {why}"); return Task.CompletedTask; } : null,
            model: reviewModel);
    }

    /// <summary>The last round and what changed since its head, when that head is still in the plane; null reads the whole diff.</summary>
    private async Task<Briefs.ReReview?> ReReviewOfAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.ReviewRounds?.LastOrDefault() is not { Head: { Length: > 0 } head } last
            || !(await git.RunAsync(["rev-parse", "--verify", "--quiet", $"{head}^{{commit}}"], flight.Worktree, cancellationToken)).Ok)
        {
            return null;
        }
        var commits = await git.RunAsync(["log", "--oneline", $"{head}..HEAD"], flight.Worktree, cancellationToken);
        var stat = await git.RunAsync(["diff", "--stat", $"{head}..HEAD"], flight.Worktree, cancellationToken);
        return commits.Ok && stat.Ok ? new Briefs.ReReview(last, new Briefs.PlaneState(commits.Output, stat.Output)) { Rounds = flight.ReviewRounds ?? [last] } : null;
    }

    /// <summary>
    /// A flight whose review passed at an earlier head and whose new head has the same own diff against the base (only the base
    /// merged in between) keeps the pass: no reviewer starts, the marks move to the new head and a Handled line says so.
    /// </summary>
    private async Task<bool> KeepPassAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.Review is not { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } old } passed || flight.PullRequest is null)
        {
            return false;
        }
        await planes.EnsureAsync(flight.RepoPath, flight.Worktree, flight.Branch, cancellationToken);
        var headNow = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
        if (!headNow.Ok || headNow.Output.Trim() is not { Length: > 0 } head || string.Equals(head, old, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var before = await OwnDiffIdAsync(flight, old, cancellationToken);
        if (before is null || before != await OwnDiffIdAsync(flight, head, cancellationToken))
        {
            return false;
        }
        if (state.Flights().FirstOrDefault(f => f.Code == flight.Code) is not { Review: { State: ReviewState.Passed } } now)
        {
            return false;
        }
        // The kept round moves to the new head too, so the next re-review ranges past the base that came in, not over it.
        var rounds = now.ReviewRounds is [.. var earlier, { Verdict: ReviewState.Passed } keptRound] ? [.. earlier, keptRound with { Head = head }] : now.ReviewRounds;
        state.PutFlight(now with { Review = now.Review with { ReviewedHead = head, StatusState = null, MarksWhy = null }, ReviewRounds = rounds });
        var short8 = (string s) => CommitRefs.Short(s);
        state.RaiseCard(CardBin.Handled, "review-kept", Verbs.FlightTarget(flight.Code),
            $"{flight.Code}'s passed review still stands",
            $"Review kept at {short8(head)}; it passed at {short8(old)} and the PR's own diff is the same (only the base came in), so no reviewer started");
        // No fresh review follows, so the hold (if the leg made one its own) is the watchtower's again.
        HoldForWatchtower(flight.Code, null);
        await _marks.ApplyAsync(flight.Code, cancellationToken);
        return true;
    }

    /// <summary>The patch-id of the PR's own diff at <paramref name="head"/>: the base...head diff without its index lines and hunk positions; null when git cannot say or the diff is empty.</summary>
    private async Task<string?> OwnDiffIdAsync(FlightRow flight, string head, CancellationToken cancellationToken)
    {
        var diff = await git.RunAsync(["diff", "--no-color", "--no-ext-diff", $"{flight.Base}...{head}"], flight.Worktree, cancellationToken);
        if (!diff.Ok || diff.Output.Trim().Length == 0)
        {
            return null;
        }
        var kept = diff.Output.Split('\n').Where(l => !l.StartsWith("index ", StringComparison.Ordinal)).Select(l => l.StartsWith("@@", StringComparison.Ordinal) ? "@@" : l.TrimEnd('\r'));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', kept))));
    }

    /// <summary>A reviewer that could not start costs the flight its review, not its merge: the card says so and the controller decides.</summary>
    private void ReviewNotStarted(string code, string why)
    {
        var row = FlightOf(Verbs.FlightTarget(code));
        state.PutFlight(row with { Review = new ReviewRow { State = ReviewState.Changes, Reviewer = ReviewerName(row), Report = why, StartedAt = time.GetUtcNow(), FinishedAt = time.GetUtcNow() } });
        RaiseReviewChanges(FlightOf(Verbs.FlightTarget(code)), why, SendBackReason.ReviewNotStarted);
    }

    /// <summary>
    /// The new Blocking findings (unmarked by must-block) whose named files and lines all lie outside the diff since the last round's head:
    /// what the fix round did not touch. Empty when the diff cannot be read, so nothing is moved and the finding blocks.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> UntouchedNewFindingsAsync(FlightRow flight, ReviewRow review, IReadOnlyList<string> candidates, CancellationToken cancellationToken)
    {
        var open = candidates.Where(c => !ReviewPoints.IsMustBlock(c)).ToList();
        if (open.Count == 0 || flight.ReviewRounds?.LastOrDefault() is not { Head: { Length: > 0 } since })
        {
            return [];
        }
        var to = review.ReviewedHead is { Length: > 0 } reviewed ? reviewed : "HEAD";
        var diff = await git.RunAsync(["diff", "--no-color", "--no-ext-diff", $"{since}..{to}"], flight.Worktree, cancellationToken);
        if (!diff.Ok)
        {
            return [];
        }
        var lines = ReviewDiffLines.Parse(diff.Output);
        return [.. open.Where(lines.IsOutside)];
    }

    private async Task ReviewAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        var args = command.Args ?? [];
        var verdict = args.Length > 0 ? args[0] : "";
        var report = string.Join(' ', args.Skip(1)).Trim();
        if (verdict is not ("pass" or "changes"))
        {
            throw new FlightException("review takes pass or changes, then a report");
        }
        if (flight.Review is not { } review)
        {
            throw new FlightException($"{flight.Code} has no review; flight pr starts one");
        }
        var fromReviewer = string.Equals(command.Who, review.Reviewer, StringComparison.Ordinal);
        if (fromReviewer && review.State != ReviewState.Reviewing)
        {
            throw new FlightException($"{flight.Code}'s review is {review.State.ToString().ToLowerInvariant()} already");
        }
        // Anyone else passes only a review that asked for changes: the controller's "ready anyway".
        if (!fromReviewer && !(verdict == "pass" && review.State == ReviewState.Changes))
        {
            throw new FlightException($"only {review.Reviewer} gives {flight.Code}'s verdict; the controller may only pass one that asked for changes");
        }
        // The node refuses the watchtower's override before it gets here (NodeCommands, PIL1229); this stays for a direct caller: past the cap the card is theirs.
        if (!fromReviewer && IsWatchtower(command.Who) && command.PersonsWord is null && state.Legs(flight.Code).OrderBy(l => l.Order).LastOrDefault() is { ReviewGoArounds: >= MaxReviewGoArounds } capped)
        {
            throw new FlightException(
                $"{flight.Code}/{capped.Name} has gone around {capped.ReviewGoArounds} times on its review's findings: passing it over them is the person's call. Leave the card open for them");
        }
        if (report.Length == 0)
        {
            throw new FlightException("a verdict needs its report: what was checked, or the changes asked for");
        }
        var blocksOnAnswers = false;
        var findings = ReviewFindings.Read(report);
        // A re-review answers the list first (pilot #1107): refused before anything is recorded or sent to GitHub, so the reviewer is asked again.
        var earlier = fromReviewer ? ReviewPoints.Number(flight.ReviewRounds ?? []) : [];
        ReviewPointAnswer[]? answers = null;
        string[]? left = null;
        if (earlier.Count > 0)
        {
            if (ReviewPoints.Refusal(earlier, report, ReviewFollowUp.SiblingsOf(flight.RepoPath)) is { } unsettled)
            {
                throw new FlightException(unsettled);
            }
            var blockedBy = ReviewPoints.AnyNotAddressed(earlier, report);
            if (verdict == "pass" && blockedBy)
            {
                throw new FlightException("a pass cannot leave an earlier point not addressed: give changes, with it under `## Blocking`, or answer it with one of the four ends: addressed (with where), not work, node's own, or deferred (with a reason)");
            }
            answers = [.. ReviewPoints.ParseAnswers(report).Select(ReviewPoints.ToStored)];
            // A new blocking finding in text the fix did not touch, and not marked must-block, is left for the follow-up and blocks nothing.
            if (verdict == "changes" && await UntouchedNewFindingsAsync(flight, review, ReviewPoints.NewBlocking(findings), cancellationToken) is { Count: > 0 } outside)
            {
                left = [.. outside];
                report = ReviewPoints.MoveLeft(report, outside);
                findings = ReviewFindings.Read(report);
                if (!findings.HasBlocking && !blockedBy)
                {
                    verdict = "pass";
                }
            }
            blocksOnAnswers = blockedBy;
        }
        if (verdict == "changes" && !findings.HasBlocking && !blocksOnAnswers)
        {
            throw new FlightException("changes needs at least one finding under `## Blocking`; with only not blocking findings (nits, suggestions) give `review pass` with them under `## Not blocking`: a pass with notes");
        }
        var notes = verdict == "pass" && fromReviewer && findings.NotBlocking.Count > 0 ? findings.NotBlocking : null;

        // On GitHub before the verdict is kept: a gh that fails leaves the review as it was, for the reviewer to say again,
        // never a pass whose PR is still a draft, or changes whose PR can still be merged with the fixes pending.
        // GitHub is asked with the lock let go (PIL338): the flight is this verdict's meanwhile, and the verdict is kept only if the
        // flight is found as it was.
        using var call = Calling(flight.Code, "being given its verdict");
        if (flight.PullRequest is { } number)
        {
            await OffLockAsync(flight, () => github.SetDraftAsync(flight.RepoPath, number, draft: verdict == "changes", cancellationToken));
        }

        var now = time.GetUtcNow();
        var fixUntouched = verdict == "changes" ? await FixUntouchedAsync(flight, cancellationToken) : null;
        var kept = fromReviewer ? report : $"{report}{ReviewPoints.Tail(command.Who)}{review.Report})";
        Record(flight.Code, f => f with
        {
            Review = f.Review is { } held ? held with { State = verdict == "pass" ? ReviewState.Passed : ReviewState.Changes, Report = kept, FinishedAt = now } : null,
            // Notes put the flight in a holding pattern; a pass or changes without notes ends any hold.
            Holding = notes is not null
                ? new FlightHolding { Reason = HoldingReason, Since = now, By = "node" }
                : null,
            ReviewRounds = f.Review is { } judged
                ? [.. f.ReviewRounds ?? [], new ReviewRound
                {
                    Round = (f.ReviewRounds?.Length ?? 0) + 1, Head = judged.ReviewedHead, Verdict = verdict == "pass" ? ReviewState.Passed : ReviewState.Changes,
                    Findings = kept, PassedBy = fromReviewer ? null : command.Who, Answers = answers, LeftPoints = left, FixUntouched = fixUntouched, Depth = judged.Depth, Model = judged.Model ?? Models.ReviewerModel(judged.Depth ?? ReviewDepth.Standard),
                }]
                : f.ReviewRounds,
        });
        // On the PR now the verdict is kept: a mark GitHub refuses is a card, never a verdict lost.
        await OffLockAsync(null, () => _marks.ApplyAsync(flight.Code, cancellationToken));
        flight = FlightOf(command.Target);
        // A flagged flight's human checks are filed as issues for the controller, with the lock let go as the marks are: a refusal
        // is a Handled card, never a verdict lost or delayed. Only the reviewer's own report names them.
        if (fromReviewer && flight.HumanVerification && findings.HumanVerification.Count > 0)
        {
            var human = findings.HumanVerification;
            var seen = flight;
            await OffLockAsync(null, () => FileHumanChecksAsync(seen, human, cancellationToken));
            flight = FlightOf(command.Target);
        }
        if (verdict == "pass")
        {
            state.CloseCardsAboutBy(fromReviewer ? "node" : command.Who, Verbs.FlightTarget(flight.Code),
                !fromReviewer && command.Why?.Trim() is { Length: > 0 } passWhy ? $"passed anyway by {command.Who}: {passWhy}" : "passed",
                ReviewChanges, ReviewLoopKind, LegWatch.ReviewStalled);
            var reviewed = review.Depth is { } depth ? ReviewPlan.Phrase(depth, review.DepthWhy) : "Reviewed";
            // The verdict is kept already: a card that could not be raised (gh failing, the node stopping) is the sweep's to restore,
            // never a reason to throw the pass away (PIL682, 2026-11-03: a restart mid-verdict left a passed flight with no merge card).
            try
            {
                await RaisePrReadyAsync(flight, kept, notes is null ? reviewed : $"{reviewed}, passed with {notes.Count} {(notes.Count == 1 ? "note" : "notes")}", cancellationToken);
            }
            catch (Exception ex) when (ex is FlightException or OperationCanceledException)
            {
                await Error.WriteLineAsync($"review: {flight.Code}'s PR-ready card was not raised, the next look restores it: {ex.Message}");
            }
            if (notes is not null)
            {
                // The verdict is kept and given to GitHub: the flight is let go (Dispose is safe twice), as plan-leg refuses a flight with a call out.
                call.Dispose();
                // Every note needs an end (pilot #1226): a later round's notes (#918) are no longer filed as they are, they go to a
                // review-notes leg like the first round's, and each ends made, not work, the node's own or deferred with a reason.
                // Not a return: the reviewer is still done with below (review of #935).
                // A flight past its cap of review-notes legs (each re-review raising new notes, the PIL909 pattern) rings the owner instead of planning
                // another (#1243 R1.7).
                if (ReviewNotesLegsTaken(flight) >= MaxReviewNotesLegs)
                {
                    RaiseReviewNotesCap(FlightOf(command.Target), notes);
                }
                else
                {
                var fixer = await PlanReviewNotesLegAsync(flight, notes, cancellationToken);
                if (fixer is not null)
                {
                    // The hold waits on the leg that makes the notes, never on a watchtower that may not be running (PIL815).
                    HoldForLeg(flight.Code, fixer);
                    RaiseReviewNotes(FlightOf(command.Target), notes, fixer);
                }
                else if (UnmadeNotesOf(FlightOf(command.Target)) is { Count: > 0 } unmade)
                {
                    // No leg could be planned (a node that does not advance): the notes ring as notes-unmade.
                    await PlanOrRingForNotesAsync(FlightOf(command.Target), unmade, "no review-notes leg could be planned", cancellationToken);
                }
                }
            }
        }
        else if (ReviewLoopHeld(flight))
        {
            RaiseReviewLoop(flight);
        }
        else
        {
            // The node sends the last leg round itself, as the card's button would (PIL1229, Decision 2); the card is the fallback.
            call.Dispose();
            if (!await TrySendFindingsRoundAsync(flight, report, cancellationToken))
            {
                RaiseReviewChanges(FlightOf(command.Target), report);
            }
        }

        // A reviewer that gave its verdict is done with, after a grace to end its turn, as a worker that finished its own leg.
        if (fromReviewer && review.ReviewerJob is { } job)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(SelfFinishGrace, time, CancellationToken.None);
                DropQueuedJobsOf(job, "its reviewer was done");
                await StopQuietly(job, CancellationToken.None);
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// A PR review's approve of a flight's PR, taken as the flight's own verdict (PIL483): at the head the flight's PR has now, the
    /// flight's review passes, even one that asked for changes, its PR is marked ready and its PR-ready card raised. A head the
    /// PR has moved past, a landed flight or a flight with no review is left as it is. Null when taken; else why not.
    /// </summary>
    public async Task<string?> TakePrVerdictAsync(string code, string head, string verdict, string report, CancellationToken cancellationToken)
    {
        if (verdict != "approve")
        {
            return $"only an approve passes {code}'s review";
        }
        var call = await EnterAsync(code, "being given a PR review's verdict", cancellationToken);
        try
        {
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: not FlightState.Landed, Review: { } review } flight)
            {
                return $"{code} is landed or has no review";
            }
            if (review.State == ReviewState.Passed)
            {
                return null;
            }
            var current = await OffLockAsync(flight, () => github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken));
            if (current is not { State: "OPEN" } || !string.Equals(current.Head, head, StringComparison.OrdinalIgnoreCase))
            {
                return $"{code}'s PR is not open at {CommitRefs.Short(head)}";
            }
            flight = FlightOf(Verbs.FlightTarget(code));
            if (flight.PullRequest is { } number)
            {
                await OffLockAsync(flight, () => github.SetDraftAsync(flight.RepoPath, number, draft: false, cancellationToken));
            }
            var kept = $"{report} (approved by a PR review at {CommitRefs.Short(head)})";
            Record(code, f => f with { Review = f.Review is { } held ? held with { State = ReviewState.Passed, Report = kept, FinishedAt = time.GetUtcNow(), ReviewedHead = head } : null });
            await OffLockAsync(null, () => _marks.ApplyAsync(code, cancellationToken));
            flight = FlightOf(Verbs.FlightTarget(code));
            state.CloseCardsAbout(Verbs.FlightTarget(code), "passed by a PR review", ReviewChanges, LegWatch.ReviewStalled);
            await RaisePrReadyAsync(flight, kept, review.Depth is { } depth ? ReviewPlan.Phrase(depth, review.DepthWhy) : "Reviewed", cancellationToken);
            return null;
        }
        catch (FlightException ex)
        {
            return ex.Message;
        }
        finally
        {
            call.Dispose();
            _one.Release();
        }
    }

    /// <summary>
    /// A passed review taken as asking for <paramref name="changes"/>: the PR goes back to draft, which GitHub will not merge, and
    /// the flight's review turns to Changes, so the leg's finish pushes and reviews afresh. A new go-around's changes are its own
    /// COMMENT review, so the one that passed is not the last word on the PR. Called under the commander's lock with the flight
    /// taken (<see cref="Calling"/>), and lets the lock go for GitHub; a flight found changed is refused, and nothing is recorded.
    /// </summary>
    private async Task TurnToChangesAsync(FlightRow flight, string changes, CancellationToken cancellationToken)
    {
        var number = flight.PullRequest!.Value;
        await OffLockAsync(flight, () => github.SetDraftAsync(flight.RepoPath, number, draft: true, cancellationToken));
        RecordReviewChanges(flight.Code, changes);
        await OffLockAsync(null, () => _marks.ApplyAsync(flight.Code, cancellationToken));
    }

    private async Task<string?> SendBackAsync(string code, Func<int, string> changesFor, string closing, CancellationToken cancellationToken, SendBackReason reason = SendBackReason.Findings)
    {
        // The flight is this send-back's while GitHub is asked, as a rebase's: one under way on it is waited for, without the lock.
        var call = await EnterAsync(code, "being sent back for changes", cancellationToken);
        try
        {
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, Review: { State: ReviewState.Passed }, PullRequest: { } number } flight)
            {
                return $"{code} is not a flying flight with a passed review";
            }
            RefuseIfOnHold(code);
            var changes = changesFor(number);
            await TurnToChangesAsync(flight, changes, cancellationToken);
            state.CloseCardsAbout(Verbs.FlightTarget(code), closing, PrReady, MergeFailed, PrChecks.NodeMergeRefused);
            RaiseReviewChanges(FlightOf(Verbs.FlightTarget(code)), changes, reason);
            return null;
        }
        catch (FlightException ex)
        {
            return ex.Message;
        }
        finally
        {
            call.Dispose();
            _one.Release();
        }
    }

    /// <summary>Every leg done, reviewed, the PR open: the merge is the controller's, a gate before an irreversible step.</summary>
    private async Task RaisePrReadyAsync(FlightRow flight, string review, string reviewed, CancellationToken cancellationToken)
    {
        if (HoldsForNotes(flight))
        {
            return;
        }
        // The points the reviews left are filed before the merge is offered (PIL1107). A failure is said, not thrown: the merge itself is held until it is filed.
        try
        {
            await EnsureFollowUpAsync(flight, null, cancellationToken);
            flight = FlightOf(Verbs.FlightTarget(flight.Code));
        }
        catch (MergeBlockedException ex)
        {
            await Error.WriteLineAsync($"review: {flight.Code}'s follow-up issue was not filed before its PR-ready card: {ex.Message}");
        }
        var pr = await OffLockAsync(null, () => github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken)) ?? throw new FlightException($"{flight.Branch} has no PR");
        RaiseMergeCard(flight, pr.Number, pr.Head, pr.Url, review, reviewed);
    }

    /// <summary>The Handled card kind that says a passed flight's PR-ready card was restored by the sweep.</summary>
    public const string PrReadyRestoredKind = "pr-ready-restored";

    /// <summary>
    /// A flight whose review passed at <paramref name="head"/>, every leg done and its PR open, but with no merge card (the node
    /// went away between the stored verdict and the card, PIL682): its PR-ready card is raised as the verdict would have, and a flight
    /// holding for unmade notes gets its notes' leg (or ring) and no card (#1400). A flight whose PR-ready card for that head was closed (dismissed,
    /// answered, merged into a queue) is left alone. True when a card was raised.
    /// </summary>
    internal async Task<bool> RestorePrReadyAsync(string code, string head, CancellationToken cancellationToken)
    {
        var call = await EnterAsync(code, "having its PR-ready card restored", cancellationToken);
        try
        {
            var subject = Verbs.FlightTarget(code);
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, PullRequest: not null, Review: { State: ReviewState.Passed, ReviewedHead: { } reviewed } review, MergeWhenGreen: null } flight
                || !string.Equals(reviewed, head, StringComparison.OrdinalIgnoreCase)
                || !PrReadyWanted(flight, head, out var waited))
            {
                return false;
            }
            if (await ReviewDueAsync(flight, cancellationToken))
            {
                // The fresh review of the moved head is due (#1410): no card for the old head.
                return false;
            }
            var report = flight.ReviewRounds is { Length: > 0 } rounds && !string.IsNullOrWhiteSpace(rounds[^1].Findings) ? rounds[^1].Findings : review.Report ?? "passed";
            var notes = flight.Holding is not null ? ReviewFindings.Read(report).NotBlocking : [];
            var phrase = review.Depth is { } depth ? ReviewPlan.Phrase(depth, review.DepthWhy) : "Reviewed";
            // A holding flight with unmade notes gets no card (#1400): RaisePrReadyAsync raises nothing for it, and no restored line is said.
            var holds = HoldsForNotes(flight);
            await RaisePrReadyAsync(flight, report, notes.Count > 0 ? $"{phrase}, passed with {notes.Count} {(notes.Count == 1 ? "note" : "notes")}" : phrase, cancellationToken);
            if (flight.Holding is not null && notes.Count > 0 && !state.Cards(openOnly: true).Any(c => c.Subject == subject && c.Kind == ReviewNotesKind))
            {
                // The notes' end is the node's own leg, or a notes-unmade ring: never a For-you card (pilot #1271).
                call.Dispose();
                if (UnmadeNotesOf(FlightOf(subject)) is { Count: > 0 } unmade)
                {
                    await PlanOrRingForNotesAsync(FlightOf(subject), unmade, "its review passed with notes and the node restarted before they had an end", cancellationToken);
                }
            }
            if (holds)
            {
                return false;
            }
            RaiseRestoredLine(subject, code, waited.Count > 0);
            return true;
        }
        finally
        {
            call.Dispose();
            _one.Release();
        }
    }

    /// <summary>Whether a command comes from this node's watchtower, which the person's own words are not.</summary>
    private bool IsWatchtower(string? who) =>
        string.Equals(who, $"{options.Machine.ToLowerInvariant()}-watchtower", StringComparison.Ordinal);

    /// <summary>How many times the watchtower may send a done leg round on its review's findings before the card is the person's.</summary>
    public const int MaxReviewGoArounds = LegRow.MaxReviewGoArounds;

    /// <summary>
    /// A pass with notes whose review-notes leg the node planned: a Handled line saying where the notes go (the PR's label reads changes
    /// from here, and a "passed" title beside it contradicts it). Notes nobody makes are never a For-you card: they ring as notes-unmade
    /// or review-notes-cap (pilot #1271).
    /// </summary>
    private void RaiseReviewNotes(FlightRow flight, IReadOnlyList<string> notes, string fixerLeg)
    {
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), "its review passed again", ReviewNotesKind);
        state.RaiseCard(CardBin.Handled, ReviewNotesKind, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s review notes go to its {fixerLeg} leg",
            $"PR #{flight.PullRequest}, head {(flight.Review?.ReviewedHead is { } head ? CommitRefs.Short(head) : "unknown")}. Notes: {string.Join("; ", notes)} "
                + $"The node planned {flight.Code}/{fixerLeg} to make them; it starts as any planned leg and the review runs again on its result.",
            link: flight.PullRequestUrl, summary: CardSummaries.ReviewNotes(flight.Code, notes, fixerLeg),
            // The title is the same for every pass with notes: the head reviewed and the notes are the cause (#853).
            cause: $"{flight.Review?.ReviewedHead}:{string.Join('\n', notes)}");
    }

    /// <summary>The name a review-notes leg is planned under: <c>review-notes</c>, then <c>review-notes-2</c> and on for a later round.</summary>
    public const string ReviewNotesLeg = "review-notes";

    /// <summary>How many review-notes legs a flight is given: past them a pass with notes rings the owner instead of planning another (#1243 R1.7).</summary>
    public const int MaxReviewNotesLegs = 3;

    /// <summary>The card a flight past <see cref="MaxReviewNotesLegs"/> raises for a pass with notes.</summary>
    public const string ReviewNotesCapKind = "review-notes-cap";

    private int ReviewNotesLegsTaken(FlightRow flight) => state.Legs(flight.Code).Count(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal));

    // The ring for a flight whose re-reviews keep raising notes: no further leg is planned, the owner decides whether the notes are made, left or the flight lands.
    private void RaiseReviewNotesCap(FlightRow flight, IReadOnlyList<string> notes)
    {
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), "its review passed again", ReviewNotesKind);
        var max = MaxReviewNotesLegs.ToString(CultureInfo.InvariantCulture);
        var card = state.RaiseCard(CardBin.Ring, ReviewNotesCapKind, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s review keeps raising notes after {max} review-notes legs",
            $"PR #{flight.PullRequest}. Its re-reviews raised new notes after each of {max} review-notes legs, so the node plans no more. Notes: {string.Join("; ", notes)}. "
                + $"Plan one more by hand (pilot leg plan {flight.Code} ...), or clear the hold to land it with the notes unmade (pilot flight clear {flight.Code} <why>).",
            link: flight.PullRequestUrl,
            summary: $"{flight.Code} passed review with notes again after {max} review-notes legs; the node plans no more. Plan one by hand, or clear the hold and land it.",
            cause: $"{flight.Review?.ReviewedHead}:{string.Join('\n', notes)}");
        state.UpdateChoices(card.Id,
        [
            new CardChoice { Label = "Clear the hold, notes unmade", Verb = Verbs.Clear, Target = Verbs.FlightTarget(flight.Code), Args = ["the owner's word, given on the review-notes-cap card"] },
            new CardChoice { Label = "Leave it for now", Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Args = ["the owner plans the next leg by hand"] },
        ]);
    }

    /// <summary>
    /// A pass with notes plans a review-notes leg by the same path as leg plan: one checklist item per note and a
    /// commit step, the check of the flight's last leg so the rerun covers the same build. The sweep starts it as any planned leg.
    /// Planned while the review is Passed and a PR is open: plan-leg has no guard against either (more work on a flight whose merge
    /// is armed takes the merge back), so nothing is bypassed. No second leg is planned while one is planned or flying.
    /// Returns the leg's name, or null when none was planned (the node does not advance, or past <see cref="MaxReviewNotesLegs"/>).
    /// </summary>
    private async Task<string?> PlanReviewNotesLegAsync(FlightRow flight, IReadOnlyList<string> notes, CancellationToken cancellationToken)
    {
        // Advances is on for every real node: planning the leg is pilot's normal behaviour (#1271).
        if (!Models.Advances)
        {
            return null;
        }
        var legs = state.Legs(flight.Code);
        if (legs.FirstOrDefault(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal) && l.State is LegState.Planned or LegState.Flying) is { } onWay)
        {
            return onWay.Name;
        }
        var taken = legs.Count(l => l.Name.StartsWith(ReviewNotesLeg, StringComparison.Ordinal));
        // The cap holds on every path that plans one, the hold's grace and release included, not only a verdict's: PIL1252 reached
        // review-notes-12 with the cap at 3, each extra leg planned by the hold after the cap had rung. Past it the owner plans by hand.
        if (taken >= MaxReviewNotesLegs)
        {
            return null;
        }
        var name = taken == 0 ? ReviewNotesLeg : $"{ReviewNotesLeg}-{taken + 1}";
        var clean = notes.Select(n => n.Trim().TrimStart('-', '*', ' ').ReplaceLineEndings(" ")).Where(n => n.Length > 0).ToList();
        var args = new List<string>
        {
            $"name={name}",
            // Make them, not defer them: "larger than the flight" turned most notes into follow-up issues nobody picked up (65 open in pilot
            // on 2026-11-21; the owner: "I want the fixer to just fix things instead of saying these 4 things need to be done later").
            "goal=make every one of the review's not-blocking notes in this flight",
            $"done-when=Each of the review's not-blocking notes is made in a commit: {string.Join("; ", clean)}. A note waits only when its change belongs in another repo or is a decision only the owner can make; size is no reason, so a test, a rename, a comment, a doc line or a refactor is made here. A note that waits is reported in the leg's report under ## Earlier points as deferred, with its reason (another repo, or the owner's decision), and needs no commit. The check passes.",
        };
        if (legs.OrderBy(l => l.Order).LastOrDefault(l => l.Check is not null)?.Check is { } check)
        {
            args.Add($"check={check}");
        }
        args.AddRange(clean.Select(n => $"item={n}"));
        args.Add("item=Commit the changes with a message that names the notes");
        try
        {
            await PlanAsync(new CommandRequest { Verb = Verbs.PlanLeg, Target = Verbs.FlightTarget(flight.Code), Who = "node", Args = [.. args] }, cancellationToken);
            return name;
        }
        catch (FlightException ex)
        {
            await Error.WriteLineAsync($"review: {flight.Code}'s review-notes leg was not planned, the watchtower is told instead: {ex.Message}");
            return null;
        }
    }

    // The sentence an earlier release put on a holding flight's PR-ready card. Nothing adds it now (a holding flight gets no such card, #1400);
    // ReleaseNotesMadeAsync only strips it from a leftover card still in the store after an update.
    private const string HeldDetailTail = " The merge is held until each note is made, not work, the node's own, or deferred with a reason: a review-notes leg makes them, and only the owner's word clears the hold.";

    /// <summary>The Ring card kind of a holding flight the watchtower has not cleared in time, or whose watchtower is not live.</summary>
    public const string HoldingTimeoutKind = "holding-timeout";

    /// <summary>The third merge argument of the holding-timeout card's Merge as it is: the person's word that the hold ends with the merge.</summary>
    public const string MergeAsIs = "as-is";

    /// <summary>The card kind of a pass with notes, for the watchtower to make the small ones.</summary>
    public const string ReviewNotesKind = "review-notes";

    /// <summary>The card kind of a review loop held for making no progress, for the watchtower to settle.</summary>
    public const string ReviewLoopKind = "review-loop";

    /// <summary>The rounds whose verdict asked for changes: a pass spends none of the rounds a loop may take.</summary>
    internal static int ChangesRounds(FlightRow flight) => ReviewConvergence.ChangesRounds(flight.ReviewRounds);

    /// <summary>
    /// Why a flight's review loop is held (pilot #1371), or null: <see cref="ReviewConvergence"/> over the stored rounds, and the
    /// reviewer's own latest verdict still asks for changes. A review the node turned back to Changes after a pass (a red check, a
    /// merge taken back) ends on a passed round and is not held.
    /// </summary>
    internal static ReviewConvergence.Hold? ReviewLoopHold(FlightRow flight) =>
        flight.Review is { State: ReviewState.Changes } && flight.ReviewRounds is [.., { Verdict: ReviewState.Changes } last]
            ? ReviewConvergence.Decide(flight.ReviewRounds, flight.ReviewRoundsAllowed, last.FixUntouched)
            : null;

    internal static bool ReviewLoopHeld(FlightRow flight) => ReviewLoopHold(flight) is not null;

    /// <summary>
    /// Whether a sender may start a held round or allow one: the person, as the node, the lookout of legs, the watchtower and the
    /// flight's own reviewer and workers may not.
    /// </summary>
    private bool IsPerson(FlightRow flight, string? who) =>
        !string.IsNullOrWhiteSpace(who) && who != "node" && who != LegWatch.Who && !IsWatchtower(who)
        && !string.Equals(who, ReviewerName(flight), StringComparison.Ordinal)
        && !state.Legs(flight.Code).Any(l => string.Equals(who, WorkerName(flight, l), StringComparison.Ordinal));

    /// <summary>The person's own go-around or start-review at a held loop is their word for one more round: recorded, and the loop card closed.</summary>
    private void AllowedByPerson(FlightRow flight)
    {
        var rounds = ChangesRounds(flight);
        Record(flight.Code, f => f with { ReviewRoundsAllowed = rounds + 1 });
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), "the person allowed one more round", ReviewLoopKind);
    }

    private static string RoundRefusal(FlightRow flight) =>
        $"{flight.Code}'s review loop is held ({ReviewLoopHold(flight)?.Detail ?? "it makes no progress"}): another round is the watchtower's call (`allow-round`), or the person's";

    /// <summary>
    /// The watchtower's word, or the person's, that a held review loop may have exactly one more round. The person's word sends the
    /// round itself: the last leg goes around with the review's findings and the person's why. It used to raise only the "Fix the
    /// review's findings" card, which rang for a second press while the person's allow-round said ok (TIA2054, 2026-11-11). The
    /// watchtower's word raises that card, as before, for the watchtower to send.
    /// </summary>
    private async Task AllowRoundAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        var person = IsPerson(flight, command.Who);
        if (!IsWatchtower(command.Who) && !person)
        {
            throw new FlightException("only the watchtower or the person may allow another review round");
        }
        if (!ReviewLoopHeld(flight))
        {
            throw new FlightException($"{flight.Code}'s review is not held: nothing to allow");
        }
        var rounds = ChangesRounds(flight);
        Record(flight.Code, f => f with { ReviewRoundsAllowed = rounds + 1 });
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"{command.Who} allowed one more round", ReviewLoopKind);
        var findings = flight.Review!.Report ?? "";
        if (person && state.Legs(flight.Code).OrderBy(l => l.Order).LastOrDefault() is { } last)
        {
            var why = string.Join(' ', command.Args ?? []).Trim();
            var brief = $"the review asked for changes: {findings}" + (why.Length > 0 ? $"\n\nThe person allowed this round: {why}" : "");
            await GoAroundAsync(command with { Verb = Verbs.GoAround, Target = Verbs.LegTarget(flight.Code, last.Name), Args = [brief] }, cancellationToken);
            return;
        }
        RaiseReviewChanges(FlightOf(command.Target), findings);
    }

    /// <summary>
    /// A review that still asks for changes and makes no progress (<see cref="ReviewConvergence"/>): the node sends no leg round and starts no reviewer. The watchtower
    /// gets each round's findings, and passes with notes, settles the disagreement in the plane, rings the person, or allows one more round.
    /// </summary>
    private void RaiseReviewLoop(FlightRow flight)
    {
        var rounds = flight.ReviewRounds ?? [];
        var hold = ReviewLoopHold(flight);
        var detail = new System.Text.StringBuilder();
        if (hold is not null)
        {
            detail.AppendLine($"Held because {hold.Detail}.").AppendLine();
        }
        foreach (var round in rounds)
        {
            detail.AppendLine($"Round {round.Round} ({round.Verdict.ToString().ToLowerInvariant()}{(round.Head is { Length: > 0 } head ? $", head {CommitRefs.Short(head)}" : "")}):");
            detail.AppendLine(round.Findings);
        }
        var target = Verbs.FlightTarget(flight.Code);
        state.CloseCardsAbout(target, "its review loop was held again", ReviewLoopKind);
        // The rounds the PR has had in all, and every point in three groups (pilot #1107), read from the stored answers.
        detail.AppendLine().AppendLine($"Points after {ReviewRing.Rounds(rounds)}:").Append(ReviewRing.Points(rounds));
        // Rings the person at once (PIL1229): Pass with notes is an override, theirs; the watchtower may only allow one more round.
        state.RaiseCard(CardBin.Ring, ReviewLoopKind, target, $"{flight.Code} review held: {hold?.Title ?? "no progress"}",
            detail.ToString().TrimEnd(),
            [
                new CardChoice { Label = "Pass with notes", Verb = Verbs.Review, Target = target, Args = ["pass", "passed with the findings noted: repeated or not blocking"] },
                new CardChoice { Label = "Allow one more round", Verb = Verbs.AllowRound, Target = target, Args = ["the watchtower allowed it"] },
            ], link: flight.PullRequestUrl,
            summary: $"The review of {flight.Code} (PR #{flight.PullRequest}) is held because {hold?.Detail ?? "it makes no progress"}. It has had {ReviewRing.Rounds(rounds)} in all. Points: {ReviewRing.Counts(rounds)}. No round starts until it is passed with notes or one more is allowed. Passing it over the findings is the person's; the watchtower may give it a further round when the points left are small, saying so in the press.");
    }
}
