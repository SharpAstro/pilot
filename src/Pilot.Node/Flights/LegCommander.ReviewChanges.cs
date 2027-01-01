using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The card that sends a done flight back after its review: the findings to fix, the checks that failed, or a reviewer that did not start.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// Why a done leg is sent back: what its card is worded for (the review's findings, failed checks, or a reviewer that did not start).
    /// A conflict is not sent back as one of these: a worker is told it, or the last leg goes round on it (<see cref="ResolveConflictAsync"/>).
    /// </summary>
    private enum SendBackReason
    {
        Findings,
        ChecksFailed,
        ReviewNotStarted,
    }

    // headThatFailed: for failed checks, the head whose checks failed; a branch that has moved past it sends nothing (pilot #2155).
    private async Task<string?> SendBackAsync(string code, Func<int, string> changesFor, string closing, CancellationToken cancellationToken, SendBackReason reason = SendBackReason.Findings, string? headThatFailed = null)
    {
        // The flight is this send-back's while GitHub is asked, as a rebase's: one under way on it is waited for, without the lock.
        var call = await EnterAsync(code, "being sent back for changes", cancellationToken);
        try
        {
            // Failed checks send a flight back whatever its review says but reading (PIL270); findings and the rest only a passed one.
            var checksFailed = reason == SendBackReason.ChecksFailed;
            var (flight, refusal) = SendBackRefusal(code, checksFailed);
            if (flight is not { PullRequest: { } number })
            {
                return refusal;
            }
            if (headThatFailed is not null)
            {
                // The finish's push, waited for above, may have replaced the head (DOT243). Origin is asked, not FlightRow.PushedHead: a head a
                // person pushed is not in it. No flight is passed to OffLockAsync: a change meanwhile is re-read below, not refused and rung.
                var (remote, _) = await OffLockAsync(null, () => RemoteHeadAsync(flight.RepoPath, $"refs/heads/{flight.Branch}", cancellationToken));
                var (now, moved) = SendBackRefusal(code, checksFailed);
                if (now is not { PullRequest: { } stillNumber })
                {
                    return moved;
                }
                (flight, number) = (now, stillNumber);
                if (remote is not null && !string.Equals(remote, headThatFailed, StringComparison.OrdinalIgnoreCase))
                {
                    return ChecksHeadReplaced;
                }
            }
            var changes = changesFor(number);
            await TurnToChangesAsync(flight, changes, cancellationToken);
            state.CloseCardsAbout(Verbs.FlightTarget(code), closing, PrReady, MergeFailed, PrChecks.NodeMergeRefused);
            if (checksFailed)
            {
                call.Dispose();
                await SendChecksFailedRoundAsync(code, changes, cancellationToken);
                return null;
            }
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

    // The flight as it can be sent back, or why it cannot; called under the lock.
    private (FlightRow? Flight, string? Refusal) SendBackRefusal(string code, bool checksFailed)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Flying, PullRequest: not null } flight
            || (checksFailed ? flight.Review?.State == ReviewState.Reviewing : flight.Review?.State != ReviewState.Passed))
        {
            return (null, checksFailed ? $"{code} is not a flying flight with a PR whose review is not reading" : $"{code} is not a flying flight with a passed review");
        }
        RefuseIfOnHold(code);
        // A round or a review being started, or a leg no longer done: sends nothing and raises nothing (pilot #1897).
        return checksFailed && RoundBeingStarted(code) ? (null, ChecksNotSent) : (flight, null);
    }

    /// <summary>The Handled card of a findings round the node sent itself, written once its worker starts.</summary>
    public const string NodeFixRoundKind = "review-fix-round";

    /// <summary>The Handled card of a findings round the node sent that admission holds (#1521): it waits for the repo, and starts on the sweep.</summary>
    public const string NodeFixRoundWaitingKind = "review-fix-round-waiting";

    /// <summary>
    /// Sends the flight's last leg round on the review's findings as the card's "Fix the review's findings" press would, as the node
    /// (<see cref="LegWatch.Who"/>), and says so in a Handled line: that it started, or that admission holds it until the sweep sends it
    /// (then the started line, or the card when that send is refused, follows from <see cref="SendWaitingGoAroundsAsync"/>). False, with
    /// nothing sent, when the leg is at its review go-around cap, the flight is on hold or the go-around is refused; the caller then raises the card.
    /// </summary>
    private async Task<bool> TrySendFindingsRoundAsync(FlightRow flight, string changes, CancellationToken cancellationToken, bool checksFailed = false)
    {
        if (OnHoldRefusal(flight) is not null
            || state.Legs(flight.Code).OrderBy(l => l.Order).LastOrDefault() is not { State: LegState.Done, ReviewGoArounds: < MaxReviewGoArounds } last)
        {
            return false;
        }
        var command = new CommandRequest
        {
            Verb = Verbs.GoAround, Target = Verbs.LegTarget(flight.Code, last.Name), Args = [checksFailed ? changes : $"the review asked for changes: {changes}"], Who = LegWatch.Who,
        };
        string? waits;
        try
        {
            waits = await GoAroundAsync(command, cancellationToken, findings: changes);
        }
        catch (FlightException)
        {
            return false;
        }
        if (waits is not null)
        {
            state.RaiseCard(CardBin.Handled, NodeFixRoundWaitingKind, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s findings: a fix round waits",
                $"The node sends {last.Name} round with the review's findings as the brief once it may start ({waits}); the sweep sends it, and says so when its worker starts. Findings:\n{changes}");
            return true;
        }
        SayFindingsRoundStarted(flight, last, changes);
        return true;
    }

    /// <summary>
    /// Failed checks sent a flight back (PIL270): the node sends the last leg round itself, once a head. A findings round already waiting for
    /// admission takes the failing lines into its brief, with no second round beside it; the ring is for a leg at its cap, a flight on hold or a
    /// refused round. Called under the commander's lock with the flight's call already let go.
    /// </summary>
    private async Task SendChecksFailedRoundAsync(string code, string changes, CancellationToken cancellationToken)
    {
        var now = FlightOf(Verbs.FlightTarget(code));
        if (PendingRound.Of(state.Legs(code)) is { PendingRound: { Findings: { } findings } round } waiting)
        {
            state.PutLeg(waiting with { PendingRound = round with { Args = [.. round.Args, changes], Findings = $"{findings}\n{changes}" } });
            return;
        }
        if (!await TrySendFindingsRoundAsync(now, changes, cancellationToken, checksFailed: true))
        {
            RaiseReviewChanges(now, changes, SendBackReason.ChecksFailed);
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
        var number = flight.PullRequest ?? throw new FlightException($"{flight.Code} has no PR");
        await OffLockAsync(flight, () => github.SetDraftAsync(flight.RepoPath, number, draft: true, cancellationToken));
        RecordReviewChanges(flight.Code, changes);
        await OffLockAsync(null, () => _marks.ApplyAsync(flight.Code, cancellationToken));
    }

    /// <summary>The Handled line of a findings round sent to start, <paramref name="last"/> the leg as it was read before the send.</summary>
    private void SayFindingsRoundStarted(FlightRow flight, LegRow last, string changes) =>
        state.RaiseCard(CardBin.Handled, NodeFixRoundKind, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s findings: the node started a fix round",
            $"The node had a fresh worker go around {last.Name} with the review's findings as the brief, round {last.ReviewGoArounds + 1} of at most {MaxReviewGoArounds}, as pressing \"Fix the review's findings\" would. Findings:\n{changes}");

    private void RaiseReviewChanges(FlightRow flight, string changes, SendBackReason reason = SendBackReason.Findings, string? note = null)
    {
        // The card is the person's to press: the node brings no fix by itself from here.
        EndFixDue(flight.Code);
        var last = state.Legs(flight.Code).OrderBy(l => l.Order).LastOrDefault();
        var leg = last is null ? flight.Code : $"{flight.Code}/{last.Name}";
        // Each card says what happened, not a review's findings it did not have (the review of #453): a check that failed and a
        // reviewer that never started raise this card too.
        // The title says what happened; what was found (the first line of it, and the rest) is the detail's, where it is read whole.
        var title = reason switch
        {
            SendBackReason.ChecksFailed => $"{flight.Code}'s PR fails its checks",
            SendBackReason.ReviewNotStarted => $"{flight.Code}'s review did not start",
            _ => $"{flight.Code}'s review found things to fix",
        };
        var said = reason switch
        {
            SendBackReason.ChecksFailed => $"The PR of {leg} fails its checks.",
            SendBackReason.ReviewNotStarted => $"The reviewer of {leg} did not start, so nothing was reviewed.",
            _ => $"The review of {leg} found things to fix.",
        };
        // The buttons say only what they do, in two to five words. No override that lands the PR with findings unfixed, checks failing
        // or no review: that stays the CLI's (review pass ready anyway, with a reason), never a card's (#797).
        var words = reason switch
        {
            SendBackReason.ChecksFailed => "Fix the failing checks",
            SendBackReason.ReviewNotStarted => "Start the review again",
            _ => "Fix the review's findings",
        };
        // Said on the card's detail once the watchtower may no longer answer it, so the person sees why it waits on them. Not in
        // the go-around's args, which become the next worker's brief: that worker is told what the review asked, not who decides.
        var detail = changes.Trim().Length > 0 ? changes : "nothing was written down, see the PR's review";
        // Not for a review that did not start: nothing is sent round from that card, so there is no round to decide on.
        if (last is { ReviewGoArounds: >= MaxReviewGoArounds } && reason != SendBackReason.ReviewNotStarted)
        {
            // The findings first: a card shows its first lines, and this note there hid the problem it was about (PIL294's #357, 2026-10-27).
            detail = $"{changes}\n{last.Name} has been sent back {last.ReviewGoArounds} times: this is yours to decide (another round, or change what is asked).";
        }
        if (note is not null)
        {
            // First, as a card shows its first lines; not in the go-around's args, which are the next worker's brief.
            detail = $"{note}\n{detail}";
        }
        var choices = new List<CardChoice>();
        if (reason == SendBackReason.ReviewNotStarted)
        {
            // Nothing was found, so nothing is sent round: the review is started again.
            choices.Add(new CardChoice { Label = words, Verb = Verbs.StartReview, Target = Verbs.FlightTarget(flight.Code) });
        }
        else if (last is not null)
        {
            // Not "Redo leg": the worker fixes what was found on the leg's work as it stands; nothing is thrown away (the owner, 2026-10-29).
            choices.Add(new CardChoice { Label = words, Verb = Verbs.GoAround, Target = Verbs.LegTarget(flight.Code, last.Name), Args = [reason == SendBackReason.Findings ? $"the review asked for changes: {changes}" : changes] });
        }
        // What the next worker runs on is the detail's, never the button's.
        if (last is not null && reason != SendBackReason.ReviewNotStarted && Models.NextWorkerNote(last) is { } nextWorker)
        {
            detail = $"{detail}\n{nextWorker}";
        }
        state.RaiseCard(CardBin.Ring, ReviewChanges, Verbs.FlightTarget(flight.Code), title, detail, choices, link: flight.PullRequestUrl,
            // What to do first, then why (#797): the words differ from the buttons', which say it again.
            summary: reason == SendBackReason.ReviewNotStarted
                ? $"Run the review of {flight.Code} again. {said}"
                : last is null
                    ? $"Fix the PR of {flight.Code} by hand: it has no leg to give the work to. {said}"
                    : $"Have a worker on {last.Name} put it right on top of the leg's work. {said}",
            // Each round on a new head, or after a further send-back, is a new cause even when the first line of the findings reads the
            // same (#853); the title no longer carries that first line, so the cause names it itself.
            cause: $"{title}: {changes.Split('\n', 2)[0].Trim()}|{flight.Review?.ReviewedHead}|{last?.ReviewGoArounds}|{last?.GoArounds}{(note is null ? "" : $"|{note}")}");
    }
}
