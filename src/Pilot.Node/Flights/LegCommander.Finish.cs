using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// Finishing a leg: the rerun of the check, the push, a push that is blocked, the self-finish and the design answer.
/// </summary>
public sealed partial class LegCommander
{
    private async Task FinishAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var (flight, leg) = LegOf(command.Target);
        var args = command.Args ?? [];
        var outcome = args.Length > 0 ? args[0] : "";
        var report = string.Join(' ', args.Skip(1)).Trim();
        // A failed leg the controller marks done anyway: done, its failure kept in the report, so the flight goes on to its
        // next leg with no go-around to stage (TIA1737's S2, 2026-10-23, closed by a go-around that only finished it). Its
        // card said "Accept the read", and nobody knew what that did (SE1, 2026-10-25): the words now say what happens.
        // The command keeps its word, accepted.
        if (outcome is PushedWithLease or MergedWithOrigin)
        {
            await FinishPushBlockedAsync(command, flight, leg, outcome, args, cancellationToken);
            return;
        }
        if (outcome == "accepted")
        {
            // The go-around cap card's Accept also takes a leg that is flying or done as it stands: the person's word only.
            var capCardOpen = state.Cards(openOnly: true).Any(c => c.Kind == GoAroundCapKind && c.Subject == Verbs.LegTarget(flight.Code, leg.Name));
            if (leg.State != LegState.Failed && !(capCardOpen && leg.State is LegState.Flying or LegState.Done))
            {
                throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}: only a failed leg is marked done anyway");
            }
            if (IsWatchtower(command.Who) && command.PersonsWord is null || string.Equals(command.Who, leg.Worker, StringComparison.Ordinal))
            {
                throw new FlightException($"marking {flight.Code}/{leg.Name} done anyway is the controller's, not {command.Who}'s");
            }
            if (leg.State == LegState.Done)
            {
                state.CloseCardsAbout(Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name} accepted as it stands", GoAroundCapKind);
                return;
            }
            // Accepted on a failed leg too: its worker may still be live (a go-around staged, a worker that failed and lingers).
            await StopLegSessionsAsync(leg, cancellationToken);
            // Its reason is the session's own: its --why, else the words after the outcome (the node refuses an override with neither).
            var reason = command.Why?.Trim() is { Length: > 0 } why ? why : report;
            // The watchtower carrying the person's word says so: the leg was marked done at the person's word, not by the watchtower alone.
            var by = command.PersonsWord is not null ? $"the person (their word in {command.Who}'s chat)" : command.Who;
            var accepted = $"{(leg.State == LegState.Flying ? "accepted as it stands" : "failed, marked done anyway")} by {by}{(reason.Length > 0 ? $": {reason}" : "")}";
            state.PutLeg(leg with { State = LegState.Done, Report = leg.Report is { Length: > 0 } was ? $"{accepted}\n{was}" : accepted });
            state.CloseCardsAboutBy(command.Who, Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name} marked done anyway{(command.PersonsWord is not null ? " at the person's word" : "")}{(reason.Length > 0 ? $": {reason}" : "")}");
            return;
        }
        if (outcome == "verified")
        {
            await VerifyFinishAsync(flight, leg, report, command.Who, cancellationToken);
            // The leg is done now: a worker still live in its plane is ended, not left to trip the stop gate (#1392).
            await StopLegSessionsAsync(leg, cancellationToken);
            return;
        }
        if (outcome == RetiredOutcome)
        {
            // A leg stopped on the controller's or the owner's word is retired, not failed (#799 rule 4, row c3623): it ends done with its
            // report starting "retired:", a Handled line and no card, so there is no go-around or accept to choose, and the flight goes on.
            // Its worker says it (its brief tells it to) or the controller does for it; the reason is the words after the outcome.
            if (leg.State != LegState.Flying)
            {
                throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}, not flying: only a flying leg is retired");
            }
            if (report.Length == 0 && command.Why?.Trim() is not { Length: > 0 })
            {
                throw new FlightException($"retiring {flight.Code}/{leg.Name} needs a report saying whose word stopped it and why");
            }
            var why = command.Why?.Trim() is { Length: > 0 } given ? given : report;
            // Gated as accepted is, in the one way a check can: the leg's own worker may retire it only on a word it names, the controller's or
            // the owner's (or the person's), so a worker cannot end its own leg done with no check by calling it retired.
            if (string.Equals(command.Who, leg.Worker, StringComparison.Ordinal) && !RetiredWords.Any(w => why.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                throw new FlightException($"retiring {flight.Code}/{leg.Name} must name whose word stopped it (the controller's, the owner's or the person's): say who told you to stop, and why");
            }
            var retired = $"{RetiredOutcome}: {why}";
            await RecordDoneAsync(flight, leg with { Recheck = null }, retired, push: false, cancellationToken);
            state.RaiseCard(CardBin.Handled, RetiredKind, Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name} retired",
                $"stopped on the word of the controller or the owner, not failed: {why}. The flight goes on with its next leg.");
            await StopWorkerAfterFinishAsync(flight, leg, command, cancellationToken);
            return;
        }
        if (leg.State != LegState.Flying)
        {
            throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}, not flying");
        }

        switch (outcome)
        {
            case "done":
                // The failed tests the check passed over as not this flight's, with their issues, for the leg's report.
                string? notOurs = null;
                // A leg's work is its commits: a worker that ends with files not committed would leave them to the plane.
                if (await planes.UncommittedAsync(flight.Worktree, cancellationToken) is { } dirty)
                {
                    throw new FlightException($"{flight.Code}/{leg.Name}'s plane has {dirty}: commit real work, git restore a scratch edit to a tracked file, or delete an untracked scratch file you made, then finish");
                }
                if (leg.Checklist.Where(i => !i.Done).Select(i => i.Text).ToList() is { Count: > 0 } open)
                {
                    throw new FlightException($"{flight.Code}/{leg.Name} has steps not ticked: {string.Join("; ", open)}");
                }
                if (await UntouchedRefusalAsync(flight, leg, report, cancellationToken) is { } untouchedWhy) { throw new FlightException(untouchedWhy); }
                if (NotesLegRefusal(flight, leg, report) is { } notesWhy) { throw new FlightException(notesWhy); }
                if (DeferredRowsRefusal(flight, leg, report) is { } deferredWhy) { throw new FlightException(deferredWhy); }
                // A conflict worker that says it is done while a test merge of the base still conflicts has not resolved it: that counts as
                // failed and the next rung starts (PIL846), where the bring-up below would only refuse it and leave the same worker flying.
                if (await ConflictStillAsync(flight, leg, cancellationToken)
                    && await ConflictRoundEndedAsync(flight, leg, report.Length > 0 ? $"finished done, but merging the base still conflicts: {report}" : "finished done, but merging the base still conflicts", cancellationToken))
                {
                    break;
                }
                // The go-around's push comes next when it is the last leg. The plane is brought up to date with its base first, so the
                // check below runs on what is pushed; a conflict is undone and refused, the leg left flying for its worker to resolve.
                // A review that passed at an earlier head asks the same once the leg's commits moved the plane past it (a review-notes leg).
                // On the owner's hold (#771) a finish is let through so a running worker can report, but it brings nothing up to date and
                // changes nothing on GitHub: no base merge into the plane, no auto-merge disarmed. The leg is recorded done and the release's
                // next sweep (ReviewUnreadHeadAsync) merges the base, pushes and starts the review.
                var pushes = await ReviewBehindPlaneAsync(flight, cancellationToken)
                    && state.Legs(flight.Code).All(l => l.State == LegState.Done || l.Name == leg.Name)
                    && !IsOnHold(flight.Code);
                if (pushes)
                {
                    using (Calling(flight.Code, "being brought up to date"))
                    {
                        var seenLeg = leg;
                        // The base is merged at most once per go-around (#752): a later attempt of the same round skips it.
                        // A merge that conflicted was undone and refused, so it is not the round's: the next attempt tries again.
                        if (!_baseMerged.ContainsKey(RoundKey(flight, leg)))
                        {
                            await OffLockAsync(null, () => FetchAndMergeBaseAsync(flight, cancellationToken));
                            // Only the leg's current round is kept: an earlier round's key is never asked again (#809).
                            var round = RoundKey(flight, seenLeg);
                            foreach (var earlier in _baseMerged.Keys.Where(k => k != round && k.StartsWith($"{flight.Code}/{seenLeg.Name}/", StringComparison.Ordinal)))
                            {
                                _baseMerged.TryRemove(earlier, out _);
                            }
                            _baseMerged[round] = 0;
                        }
                        leg = UnchangedFinishing(flight.Code, seenLeg) is { } current
                            ? current
                            : throw new FlightException($"{flight.Code}/{seenLeg.Name} changed while it was brought up to date: nothing was recorded, look again and finish again");
                    }
                }
                {
                    var (checkedFlight, checkedLeg, run, late, reach) = await RerunCheckAsync(flight, leg, cancellationToken, asked: command.Who is { Length: > 0 } who ? (who, report) : null);
                    (flight, leg) = (checkedFlight, checkedLeg);
                    // A check that failed only on tests the flight's change does not touch passes, with them named (#752).
                    if (run is { Passed: false } && leg.Check is { } ranCheck)
                    {
                        (run, notOurs) = await UnrelatedAsync(flight, leg, ranCheck, run, cancellationToken);
                    }
                    // What the reach widening left to CI is said in the done leg's report, never silent (#1635).
                    if (reach is { Length: > 0 }) { notOurs = notOurs is null ? reach : $"{notOurs}\n{reach}"; }
                    // A run is there only when a check ran, so the check is too.
                    if (run is { Passed: false } && leg.Check is { } check)
                    {
                        // A restore that fails on a package a sibling is publishing is the leg's to wait out, not to fail.
                        if (await TryHoldAsync(flight, leg with { Recheck = null }, run.Tail, cancellationToken))
                        {
                            break;
                        }
                        var sibling = SiblingRestoreFailure.In(run.Tail, flight.Worktree);
                        var head = sibling is not null ? sibling.Text + "\n\n" : UnknownSwitch.In(run.Tail) is { } wrong ? wrong.Text + "\n\n" : "";
                        var pushNote = await PushEarlyAsync(flight, cancellationToken);
                        state.PutLeg(leg with
                        {
                            Report = $"{head}check `{check}` failed ({run.ExitCode}):\n{run.Tail}{pushNote}",
                            Recheck = late && leg.Recheck is { } lateRecheck ? lateRecheck with { Outcome = head + LegRecheck.FailedOutcome(check, run.ExitCode, run.Tail) } : null,
                        });
                        throw new FlightException($"{head}{flight.Code}/{leg.Name}'s check `{check}` failed ({run.ExitCode}); it stays flying. Last of its output:\n{run.Tail}");
                    }
                    leg = leg with { Recheck = null };
                    state.PutLeg(leg);
                }
                // GitHub's auto-merge is turned off before the leg is done, so a refusal leaves it flying for its worker to finish
                // again, not done with nothing pushed.
                if (pushes)
                {
                    using (Calling(flight.Code, "being pushed"))
                    {
                        await OffLockAsync(flight, () => EnsureNotArmedAsync(flight, cancellationToken));
                    }
                    if (UnchangedFinishing(flight.Code, leg) is null)
                    {
                        throw new FlightException($"{flight.Code}/{leg.Name} changed while GitHub was being asked: nothing was recorded, look again and finish again");
                    }
                }
                var said = report.Length > 0 ? report : leg.Report;
                if (leg.LeftOutTests is { Length: > 0 } leftOutLine) { notOurs = notOurs is null ? leftOutLine : $"{notOurs}\n{leftOutLine}"; }
                _conflictLadder.TryRemove(flight.Code, out _);
                await RecordDoneAsync(flight, leg, notOurs is null ? said : string.IsNullOrWhiteSpace(said) ? notOurs : $"{said}\n{notOurs}", push: true, cancellationToken);
                break;
            case "failed":
                // The worker reports the NU line verbatim (its brief says to); the node holds the leg when the package is being published.
                if (await TryHoldAsync(flight, leg, report, cancellationToken))
                {
                    break;
                }
                // A stale restore in a sibling clone is another plane's build, not the leg's: the first report naming one is refused
                // with the restore that fixes it, and a second rings as before.
                if (SiblingRestoreFailure.In(report, flight.Worktree) is { } stale && _siblingRefused.TryAdd($"{flight.Code}/{leg.Name}", 0))
                {
                    throw new FlightException($"{stale.Text}\nThen finish again; if it still fails, report it again and the node will take it as a failure.");
                }
                await RefuseStaleReportAsync(flight, leg, report, cancellationToken);
                // A conflict worker that failed is followed at once by the next rung of the ladder (PIL846), with no card between; past the
                // last rung only a report in the decision shape rings, and any other failure is the leg-failed card's below.
                if (await ConflictRoundEndedAsync(flight, leg, report, cancellationToken))
                {
                    break;
                }
                // A worker that fails a leg whose work is done and pushed has only lost its way at the end: the node finishes it. This is
                // decided on the plane as the worker left it: the early push below would put every plane at origin/<branch> first.
                var (selfFinished, notWhy) = await TrySelfFinishAsync(flight, leg, report, cancellationToken);
                if (selfFinished) { break; }
                // The work reaches the PR early: a failed finish pushes the plane's commits too (#752). Its outcome is no change.
                var failedPushNote = await PushEarlyAsync(flight, cancellationToken);
                if (failedPushNote.Length > 0)
                {
                    report = report.Length > 0 ? report + failedPushNote : failedPushNote.Trim();
                }
                // The attempt may have recorded on the leg (a corrected check): the failure keeps that.
                leg = state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) ?? leg;
                // A leg whose work is done and whose check passes, but whose branch needs a force push, is no failure: its own card.
                if (await RaisePushBlockedAsync(flight, leg, report, cancellationToken)) { break; }
                if (HoldIfHeldAlready(flight, leg, report)) { break; } // already Held on its connected --package follow-up: no leg-failed card
                // What failed is read from the check failure the last refused finish recorded on the leg (its report, until the worker's
                // overwrites it just below): the worker's own report is often only "all steps done" (pilot #844, c78).
                var failure = LegFailure.Read(leg.Report, report, flight.Worktree);
                var (outside, mainCommits) = await FailureContextAsync(flight, failure, cancellationToken);
                leg = state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) ?? leg;
                state.PutLeg(leg with { State = LegState.Failed, FinishedAt = time.GetUtcNow(), Report = report.Length > 0 ? report : "failed", Wait = null, HeldFinish = null, Recheck = null });
                var reason = failure.Cause;
                var name = $"{flight.Code}/{leg.Name}";
                var outsideWords = outside ? " The flight changed none of the failing files or their projects." : "";
                var mainWords = mainCommits.Count > 0
                    ? $" main has changed those files since the flight took it ({mainCommits.Count} commit{(mainCommits.Count == 1 ? "" : "s")}), so taking main may fix it."
                    : "";
                var mainDetail = mainCommits.Count > 0
                    ? $"main has changed the failing files since the flight took it; taking main may fix it:\n{string.Join('\n', mainCommits.Take(5))}{(mainCommits.Count > 5 ? $"\n...and {mainCommits.Count - 5} more" : "")}"
                    : null;
                // The Detail holds the worker's report and the notes about main, not the tail of the recorded check output: the summary and
                // the title name the cause, and the leg's report keeps the rest (pilot #844 review, round 3 note 3: left as it is).
                var detail = string.Join("\n\n", new[] { report, notWhy, mainDetail, Models.NextWorkerNote(leg) }.Where(s => !string.IsNullOrEmpty(s)));
                state.RaiseCard(CardBin.Ring, "leg-failed", Verbs.LegTarget(flight.Code, leg.Name),
                    // "files this leg did not change": what was compared is the failing files and their src/<Project>/ folders, not the leg's code as a whole.
                    $"{name}: {reason}{(outside ? ", in files this leg did not change" : "")}", detail.Length > 0 ? detail : null,
                    // The go-around still carries the whole report to the fresh worker; the buttons carry none of its words.
                    // No override that marks the failed leg done: that stays the CLI's, with a reason (#797, the owner: "the mark done
                    // anyway is the worst thing"). A flight with a --package follow-up is offered the hold for it first (PIL1552).
                    FailedChoices(state, flight, leg, $"the last worker stopped: {(report.Length > 0 ? report : "no reason given")}"),
                    // The panel draws a summary up to CardsView.SummaryChars (240) only, so it says what stopped, whether the flight changed
                    // the failing files and whether main has; the buttons already say what each leads to (#844 review).
                    // The cause is what gives way when a long name or many projects would pass 240 (the notes after it are the facts to keep).
                    summary: FailedSummary(name, reason, failure.CheckFailed, outsideWords + mainWords));
                // A conflict worker is followed by the next rung above (ConflictRoundEndedAsync); the leg-failed card is only for one that stopped
                // outside the ladder (not kept over a node restart) or past its last rung without a decision report. The conflict is no card of
                // its own, and the same base head is not put to a worker twice (ResolveConflictAsync).
                break;
            default:
                throw new FlightException("finish-leg takes done or failed, then a report");
        }

        await StopWorkerAfterFinishAsync(flight, leg, command, cancellationToken);
    }

    /// <summary>
    /// The leg-failed card's summary, never longer than the panel draws (<c>CardsView.SummaryChars</c>, 240): when the sentence is
    /// too long its cause is cut with an ellipsis, then the end of the leg's name (the card's title keeps the whole name), so the
    /// notes about the flight's files and main stay whole.
    /// </summary>
    internal static string FailedSummary(string name, string reason, bool checkFailed, string notes)
    {
        const int PanelChars = 240;
        // Past these a cause or a name is only an ellipsis: what is left of the sentence is cut instead.
        const int CauseFloor = 24, NameFloor = 16;
        string Build(string shownName, string cause) => $"The worker of {shownName} stopped{(checkFailed ? $" and {cause}" : $": {cause}")}.{notes}";
        static string Elide(string text, int length) => text[..(length - 3)].TrimEnd() + "...";
        var text = Build(name, reason);
        if (text.Length <= PanelChars)
        {
            return text;
        }
        var cause = reason;
        var shownName = name;
        var over = text.Length - PanelChars;
        var causeLength = Math.Max(Math.Min(reason.Length, CauseFloor), reason.Length - over);
        if (causeLength < reason.Length)
        {
            cause = Elide(reason, causeLength);
            over -= reason.Length - cause.Length;
        }
        if (over > 0)
        {
            var nameLength = Math.Max(Math.Min(name.Length, NameFloor), name.Length - over);
            if (nameLength < name.Length)
            {
                shownName = Elide(name, nameLength);
            }
        }
        text = Build(shownName, cause);
        return text.Length <= PanelChars ? text : text[..(PanelChars - 3)] + "...";
    }

    /// <summary>The outcome of finish-leg for a leg stopped on the controller's or the owner's word: done in the row, its report starting with this.</summary>
    public const string RetiredOutcome = "retired";

    /// <summary>The words by which a worker's retire names whose word stopped the leg: the controller, the owner or the person (any case).</summary>
    internal static readonly string[] RetiredWords = ["controller", "owner", "person"];

    /// <summary>The Handled line a retired leg leaves in place of a card.</summary>
    public const string RetiredKind = "leg-retired";

    // The (flight, leg, go-around) rounds whose base merge has run.
    private readonly ConcurrentDictionary<string, byte> _baseMerged = new(StringComparer.Ordinal);

    private static string RoundKey(FlightRow flight, LegRow leg) => $"{flight.Code}/{leg.Name}/{leg.GoArounds}";

    // The legs whose first failed report naming a sibling's stale restore was refused.
    private readonly ConcurrentDictionary<string, byte> _siblingRefused = new(StringComparer.Ordinal);

    /// <summary>The outcome of <c>finish-leg</c> that pushes a rebased branch over origin's with a lease on the sha the card named (the controller's).</summary>
    public const string PushedWithLease = "pushed-with-lease";

    /// <summary>The outcome of <c>finish-leg</c> that merges origin's branch into the plane and pushes plain (the controller's).</summary>
    public const string MergedWithOrigin = "merged-with-origin";

    /// <summary>The card a failed finish raises when the leg's work is done and its check passes but its branch needs a force push or a merge.</summary>
    public const string PushBlockedKind = "push-blocked";

    private static string Clip(string text) => LegFailure.Clip(text);

    /// <summary>
    /// Two facts about the files a failed check names (<paramref name="failure"/>), for the leg-failed card: whether the flight changed
    /// none of them or their projects (<c>git diff --name-only base...HEAD</c>), and the commits main has that the plane lacks for those
    /// files (<c>git log HEAD..origin/main</c>; <see cref="FlightRow.Base"/> is origin/main itself, so a range from it would never hold
    /// any). Nothing is fetched here; a git that fails says nothing.
    /// </summary>
    private async Task<(bool Outside, IReadOnlyList<string> MainCommits)> FailureContextAsync(FlightRow flight, LegFailure.Reading failure, CancellationToken cancellationToken)
    {
        if (failure.Files.Count == 0)
        {
            return (false, []);
        }
        try
        {
            var diff = await OffLockAsync(null, () => git.RunAsync(["diff", "--name-only", $"{flight.Base}...HEAD"], flight.Worktree, cancellationToken));
            var outside = diff.Ok && LegFailure.IsOutside(failure, diff.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var log = await OffLockAsync(null, () => git.RunAsync(["log", "--format=%h %s", "HEAD..origin/main", "--", .. failure.Files], flight.Worktree, cancellationToken));
            var commits = log.Ok ? log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            return (outside, commits);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, []);
        }
    }

    /// <summary>
    /// A leg finished failed whose plane is clean, steps ticked and check passing at its head, while origin/&lt;branch&gt; exists and is not an
    /// ancestor of that head (the plane was rebased off a pushed branch): it is not a failure, its card says what is blocked and offers the
    /// two ways up. Nothing is pushed here. False when the leg is not in that case, and the ordinary failed card is raised.
    /// </summary>
    private async Task<bool> RaisePushBlockedAsync(FlightRow flight, LegRow leg, string report, CancellationToken cancellationToken)
    {
        if (leg.Check is not { Length: > 0 } check || leg.Checklist.Any(i => !i.Done))
        {
            return false;
        }
        var seen = leg;
        var found = await OffLockAsync(null, async Task<(string Head, string Origin, CheckRun Run)?> () =>
        {
            if (await planes.UncommittedAsync(flight.Worktree, cancellationToken) is not null)
            {
                return null;
            }
            var tracking = $"refs/remotes/origin/{flight.Branch}";
            await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{flight.Branch}:{tracking}"], flight.Worktree, cancellationToken);
            var remote = await git.RunAsync(["rev-parse", "--verify", "--quiet", tracking], flight.Worktree, cancellationToken);
            var head = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
            if (!remote.Ok || !head.Ok || (await git.RunAsync(["merge-base", "--is-ancestor", tracking, "HEAD"], flight.Worktree, cancellationToken)).Ok)
            {
                return null;
            }
            return (head.Output.Trim(), remote.Output.Trim(), await checks.RunAsync(check, flight.Worktree, cancellationToken));
        });
        if (found is not { Run.Passed: true } blocked)
        {
            return false;
        }
        leg = UnchangedFinishing(flight.Code, seen) is { } current
            ? current
            : throw new FlightException($"{flight.Code}/{seen.Name} changed while its branch was looked at: nothing was recorded, look again and finish again");
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        state.PutLeg(leg with { State = LegState.Failed, FinishedAt = time.GetUtcNow(), Report = report.Length > 0 ? report : "branch needs a force push", Wait = null, HeldFinish = null });
        state.RaiseCard(CardBin.Ring, PushBlockedKind, target,
            $"{flight.Code}/{leg.Name} is done, but its branch was rebased and is not pushed",
            $"Check passed at {CommitRefs.Short(blocked.Head)}, origin/{flight.Branch} at {CommitRefs.Short(blocked.Origin)} is not an ancestor of it, so a plain push is refused. Nothing was pushed or overwritten.\nOverwriting is a push with lease; the other way merges origin/{flight.Branch} into the plane and pushes plain.{(report.Length > 0 ? $"\nThe worker said: {report}" : "")}",
            [
                new CardChoice { Label = "Overwrite origin's branch", Verb = Verbs.FinishLeg, Target = target, Args = [PushedWithLease, blocked.Origin] },
                new CardChoice { Label = "Merge origin's branch in", Verb = Verbs.FinishLeg, Target = target, Args = [MergedWithOrigin] },
            ],
            summary: $"{flight.Code}/{leg.Name} is done and its check passes, but its branch was rebased off origin's, so a plain push is refused. Overwriting replaces origin's only if it is still at {CommitRefs.Short(blocked.Origin)}; merging keeps origin's commits and pushes plain.");
        return true;
    }

    /// <summary>
    /// The two controller-only ways up for a leg whose card is <see cref="PushBlockedKind"/>: the rebased branch pushed with
    /// <c>--force-with-lease</c> naming the sha origin held when the card was raised, or origin's branch merged in and pushed plain (a
    /// conflict sends the leg round again with that named). Either reruns the check first and marks the leg done once it is up.
    /// </summary>
    private async Task FinishPushBlockedAsync(CommandRequest command, FlightRow flight, LegRow leg, string outcome, string[] args, CancellationToken cancellationToken)
    {
        if (leg.State != LegState.Failed)
        {
            throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}: only a failed leg whose branch is blocked is pushed this way");
        }
        if (IsWatchtower(command.Who) || string.Equals(command.Who, leg.Worker, StringComparison.Ordinal))
        {
            throw new FlightException($"pushing {flight.Code}/{leg.Name}'s branch past origin's is the controller's, not {command.Who}'s");
        }
        var leased = outcome == PushedWithLease
            ? args.Length > 1 && args[1].Length > 0 ? args[1] : throw new FlightException($"{PushedWithLease} names the sha origin/{flight.Branch} held when the card was raised")
            : null;
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        var seen = leg;
        string? conflict = null;
        string? problem;
        using (Calling(flight.Code, $"having {leg.Name}'s branch pushed"))
        {
            problem = await OffLockAsync(null, async Task<string?> () =>
            {
                var tracking = $"refs/remotes/origin/{flight.Branch}";
                if (leased is null)
                {
                    await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{flight.Branch}:{tracking}"], flight.Worktree, cancellationToken);
                    var merge = await PlaneSubmodules.AfterMoveAsync(git, flight.Worktree, await git.RunAsync(["merge", "--no-edit", tracking], flight.Worktree, cancellationToken), cancellationToken);
                    if (!merge.Ok)
                    {
                        await git.RunAsync(["merge", "--abort"], flight.Worktree, cancellationToken);
                        conflict = $"merging origin/{flight.Branch} into the plane conflicts ({merge.Why}): resolve it, keeping both sides' work, then finish again";
                        return null;
                    }
                }
                if (leg.Check is { Length: > 0 } check && await checks.RunAsync(check, flight.Worktree, cancellationToken) is { Passed: false } run)
                {
                    return $"{(UnknownSwitch.In(run.Tail) is { } wrongHere ? wrongHere.Text + "\n\n" : "")}{flight.Code}/{leg.Name}'s check `{check}` failed ({run.ExitCode}); nothing was pushed. Last of its output:\n{run.Tail}";
                }
                await EnsureNotArmedAsync(flight, cancellationToken);
                var push = await PushRecordedAsync(flight, leased is null ? ["push", "-u", "origin", flight.Branch] : ["push", "-u", $"--force-with-lease={flight.Branch}:{leased}", "origin", flight.Branch], cancellationToken);
                return push.Ok ? null : $"git could not push {flight.Branch}: {push.Why}";
            });
        }
        if (conflict is not null)
        {
            await GoAroundAsync(new CommandRequest { Verb = Verbs.GoAround, Target = command.Target, Args = [conflict], Who = command.Who }, cancellationToken);
            return;
        }
        if (problem is not null)
        {
            throw new FlightException(problem);
        }
        leg = UnchangedFinishing(flight.Code, seen) is { } current
            ? current
            : throw new FlightException($"{flight.Code}/{seen.Name} changed while its branch was pushed: it is up, look again and finish again");
        var done = leased is null ? $"origin/{flight.Branch} merged into the plane and pushed, check passing" : $"rebased branch pushed with lease over origin/{flight.Branch} at {CommitRefs.Short(leased)}, check passing";
        state.PutLeg(leg with { State = LegState.Done, FinishedAt = time.GetUtcNow(), Report = leg.Report is { Length: > 0 } was ? $"{done}\n{was}" : done });
        state.CloseCardsAbout(target, $"{flight.Code}/{leg.Name} pushed and done", PushBlockedKind, "leg-failed");
    }

    /// <summary>The Handled card for a leg the node finished itself after its worker said it failed.</summary>
    public const string SelfFinishedKind = "leg-self-finished";

    /// <summary>
    /// The Done-when, rerun: v1's rule, the one that kept a leg from being called done on a worker's word. Run without the lock: a
    /// check is a build and a test suite, and held under it every other flight's command queued behind it for its ten minutes, timed
    /// out, and its worker went idle and rang (DE1, 2026-10-28). The flight is this finish's meanwhile, so a worker's retry after a
    /// timeout is refused rather than running the same check again. A check planned before plan refused wrong paths is written to
    /// find them now, and kept so: else no go-around passes it. The run is null for a leg with no check.
    /// </summary>
    private async Task<(FlightRow Flight, LegRow Leg, CheckRun? Run, bool Late, string? Reach)> RerunCheckAsync(FlightRow flight, LegRow leg, CancellationToken cancellationToken, (string By, string Report)? asked = null)
    {
        if (leg.Check is not { Length: > 0 } check)
        {
            return (flight, leg, null, false, null);
        }
        if (CheckPaths.Corrected(check, flight.Worktree) is { } corrected)
        {
            leg = leg with { Check = corrected };
            state.PutLeg(leg);
            check = corrected;
        }
        // A leg planned before the invariant tests rode along gets them now, and keeps them.
        if (InvariantChecks.With(check) is var widened && widened != check)
        {
            leg = leg with { Check = widened };
            state.PutLeg(leg);
            check = widened;
        }
        // The test projects the flight's change reaches (#1635 item 1): their reading classes ride along, beside the invariants.
        var (reachCheck, reachNote) = await ReachAsync(flight, check, cancellationToken);
        if (reachCheck != check) { (leg, check) = (leg with { Check = reachCheck }, reachCheck); state.PutLeg(leg); }
        // A failed test an earlier round put on the wrong project's filter is dropped and placed again (#1767).
        // The tests left out of the check by the repair and by the fold below are collected together (#1767), then kept on the leg once.
        var leftOut = new List<string>();
        var (repaired, left) = InvariantChecks.Repaired(check, flight.Worktree);
        leftOut.AddRange(left);
        if (repaired != check) { (leg, check) = (leg with { Check = repaired }, repaired); state.PutLeg(leg); }
        // The tests a failed-checks round's run named ride along too, kept on the leg (#1168): its finish fails while one of them fails.
        if (flight.FailedTests is { Length: > 0 } failedTests)
        {
            var (named, notTaken) = InvariantChecks.WithTests(check, failedTests, flight.Worktree);
            leftOut.AddRange(notTaken);
            if (named != check)
            {
                (leg, check) = (leg with { Check = named }, named);
                state.PutLeg(leg);
            }
            flight = state.UpdateFlight(flight.Code, f => f with { FailedTests = null }) ?? flight;
        }
        // No project the check runs defines them (#1767): named, with the project that does, in the done leg's report, never put on another project's filter.
        // The sources are read off the lock, once for all of them.
        // A rerun leaving nothing out keeps what an earlier attempt left out (a first rerun consumes the inputs); a leg start and a go-around clear it.
        if (leftOut.Count > 0)
        {
            var fresh = await OffLockAsync(null, () => Task.Run(() => InvariantChecks.LeftOutLine(flight.Worktree, leftOut), cancellationToken));
            var leftOutLine = InvariantChecks.MergeLeftOut(leg.LeftOutTests, fresh);
            if (leg.LeftOutTests != leftOutLine) { state.PutLeg(leg = leg with { LeftOutTests = leftOutLine }); }
        }
        // Recorded on the leg while it runs, so pilot status, the GUI and the TUI show it, and cleared whichever way it ends.
        // A rerun whose answer may not have reached its worker (it outlasted the reply deadline, or a retry was refused meanwhile)
        // keeps its outcome on the leg for the leg watch to tell the worker, which was told to end its turn (pilot #487).
        var since = time.GetUtcNow();
        CheckRun run;
        LegRow seen;
        bool late;
        using (var call = Calling(flight.Code, $"rerunning {leg.Name}'s check since {since.ToLocalTime():HH:mm}",
            "pilot status shows it; end your turn: the node tells you the outcome", recheck: true))
        {
            // A finish a worker asked for keeps what it was asked (its report and who asked), so a node that restarts while this runs
            // can run that same finish itself and leave its worker with nothing to repeat (pilot #819).
            leg = leg with { Recheck = new LegRecheck { Check = check, Since = since, By = asked?.By, Report = asked?.Report } };
            state.PutLeg(leg);
            seen = leg;
            HoldForLeg(flight.Code, leg.Name, $"the {leg.Name} leg's check is rerunning since {since.ToLocalTime():HH:mm}");
            try
            {
                // PIL987: with max-jobs auto a long check, or one that would wait here, may run on CI when it has room; its result is the check's.
                // A check that stays here, or falls back, runs below as before and says why.
                // #224: a check the script review refuses (or cannot review) runs nowhere, CI included, and is not retried below: it is a failed check whose tail names the line.
                var reviewRefusal = await checks.RefusalAsync(check, flight.Worktree, flight.Code, leg.Name, cancellationToken);
                var onCi = reviewRefusal is null ? await OnCiAsync(flight, leg, check, cancellationToken) : null;
                // PIL987: the side and why, in the words the one function chose, kept on the rerun and the leg for every view; nothing under a fixed max-jobs.
                if (onCi is not null && CiChecks is { Auto: true })
                {
                    leg = leg with { CheckSide = onCi.Words, Recheck = leg.Recheck is { } rerun ? rerun with { Side = onCi.Words } : null };
                    state.PutLeg(leg);
                    seen = leg;
                }
                if (reviewRefusal is not null)
                {
                    run = reviewRefusal;
                }
                else if (onCi?.Run is { } ciRun)
                {
                    run = ciRun;
                }
                else
                {
                    run = await RerunStaleAsync(await OffLockAsync(null, () => checks.RunAsync(check, flight.Worktree, cancellationToken, flight.Code, leg.Name)), check, flight, leg, cancellationToken);
                    if (onCi?.Note is { } why)
                    {
                        run = run with { Tail = $"{why}\n{run.Tail}" };
                    }
                    if (run.StoppedSaturated)
                    {
                        // Stopped by its budget on a machine that was saturated for most of the run: run once more, as a fresh job.
                        var again = await OffLockAsync(null, () => checks.RunAsync(check, flight.Worktree, cancellationToken, flight.Code, leg.Name));
                        run = again.StoppedByBudget
                            ? again with { Tail = $"stopped by its budget twice; the machine was saturated the first time, so it was retried once\n{again.Tail}" }
                            : again;
                    }
                    else if (run.TestHostNeverLaunched)
                    {
                        // The test host never answered its launch (#861): one more try, as a fresh job, and at most one per recheck.
                        var again = await OffLockAsync(null, () => checks.RunAsync(check, flight.Worktree, cancellationToken, flight.Code, leg.Name));
                        run = again.TestHostNeverLaunched
                            ? again with { Tail = $"the test host never answered its launch, twice; the check was retried once\n{again.Tail}" }
                            : again;
                    }
                }
            }
            catch (OperationCanceledException) when (checks.NodeStopping)
            {
                // The node is stopping (an update, a restart), and the wait on the check's job was cancelled with it: the job is left
                // for the next node, which carries a queued one over or reattaches to a running one. So the recheck stays open (no
                // outcome, Since and Check kept) for NodeState's restart pass to word as carried or still running, instead of
                // recording the cancellation as the check having thrown ("could not be run (A task was canceled.)", pilot #819).
                HoldForLeg(flight.Code, leg.Name);
                throw;
            }
            catch (Exception ex)
            {
                HoldForLeg(flight.Code, leg.Name);
                EndRecheck(flight.Code, seen.Name, call.Refused || time.GetUtcNow() - since > ReplyDeadline()
                    ? LegRecheck.ThrewOutcome(check, ex.Message) : null);
                throw;
            }
            late = call.Refused || time.GetUtcNow() - since > ReplyDeadline();
            HoldForLeg(flight.Code, leg.Name);
        }
        if (UnchangedFinishing(flight.Code, seen) is not { } still)
        {
            EndRecheck(flight.Code, seen.Name, late ? LegRecheck.ChangedOutcome(check) : null);
            throw new FlightException($"{flight.Code}/{seen.Name} changed while its check ran: nothing was recorded, look again and finish again");
        }
        return (FlightOf(Verbs.FlightTarget(flight.Code)), still, run, late, reachNote);
    }

    /// <summary>
    /// Records the leg done and closes its cards. A go-around the review asked for, done: the fixed branch goes up (unless it is
    /// already there, <paramref name="push"/> off) and is reviewed afresh, by itself.
    /// </summary>
    private async Task RecordDoneAsync(FlightRow flight, LegRow leg, string? report, bool push, CancellationToken cancellationToken)
    {
        state.PutLeg(leg with { State = LegState.Done, FinishedAt = time.GetUtcNow(), Report = report, Wait = null, HeldFinish = null });
        // The leg-end mark's leak guard counts from here, not from when the finish began: the leg's own check can outlast it (#564).
        RefreshLegEndChecking(flight.Code);
        state.CloseCardsAbout(Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name} done");
        // The state its worker saved for a reboot (#916) is spent with the leg: the next leg's worker is not briefed from it.
        if (RebootFileOf(flight) is { } spent)
        {
            RebootPrep.MarkRead(spent.File);
        }
        // A leg of a holding flight that ends with nothing past the reviewed head leaves the hold as the watchtower's own.
        var behind = await ReviewBehindPlaneAsync(flight, cancellationToken);
        if (!behind)
        {
            await SettleHoldOfFinishedLegAsync(flight.Code, leg.Name, cancellationToken);
        }
        // On the owner's hold (#771) the fixed branch is neither pushed nor reviewed: the leg is recorded done and nothing follows.
        if (behind && state.Legs(flight.Code).All(l => l.State == LegState.Done) && OnHoldRefusal(flight) is null)
        {
            if (push)
            {
                // A go-around the review asked for, done: the fixed branch goes up and is reviewed afresh, by itself.
                await PushAndReviewAsync(flight, planeHead: null, cancellationToken, always: true, brought: true);
            }
            else
            {
                await StartReviewAsync(FlightOf(Verbs.FlightTarget(flight.Code)), cancellationToken, quiet: true);
            }
        }
    }

    /// <summary>
    /// A worker's "failed" on a leg whose work is done: every step ticked, the plane clean and at <c>origin/&lt;branch&gt;</c> after a
    /// fetch, and the leg's check passing at that head. Then the node finishes the leg itself and says so in a Handled card. Anything
    /// else is not this: false, with why the check failed when it was the check (for the leg-failed card to say).
    /// </summary>
    private async Task<(bool Finished, string? NotWhy)> TrySelfFinishAsync(FlightRow flight, LegRow leg, string report, CancellationToken cancellationToken)
    {
        try
        {
            var (finished, why, isCheck) = await FinishFromPushedAsync(flight, leg, report, null, cancellationToken);
            return (finished, isCheck ? why : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The worker's failed still rings: a refused call, a leg changed meanwhile or a runner that threw is a reason on its card,
            // not an answer of 500 that loses the report. A leg recorded done before the throw stays done.
            if (state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) is { State: LegState.Done })
            {
                return (true, null);
            }
            return (false, $"The node did not finish it itself: {ex.Message}");
        }
    }

    /// <summary>
    /// The verified outcome of finish-leg: anyone may ask, the node grants it only when the self-finish conditions hold for a failed
    /// leg, and otherwise refuses naming the one that did not. The node checking facts, not a person's choice (accepted is that).
    /// </summary>
    private async Task VerifyFinishAsync(FlightRow flight, LegRow leg, string report, string who, CancellationToken cancellationToken)
    {
        var name = $"{flight.Code}/{leg.Name}";
        if (leg.State != LegState.Failed)
        {
            throw new FlightException($"{name} is {leg.State.ToString().ToLowerInvariant()}: only a failed leg is verified done");
        }
        var (finished, why, isCheck) = await FinishFromPushedAsync(flight, leg, report, who, cancellationToken);
        if (!finished)
        {
            // The check usually outlasts the reply deadline, so the caller was told to end its turn: the card is where the reason stays.
            if (isCheck && why is not null)
            {
                NoteOnLegFailedCard(flight.Code, leg.Name, $"{who} asked the node to verify it, and it did not:\n{why}");
            }
            throw new FlightException($"{name} is not finished: {why}; it stays failed and its card stays open");
        }
    }

    /// <summary>Appends a note to the open leg-failed card's detail, keeping what it said (its worker's report, an earlier verify's tail).</summary>
    private void NoteOnLegFailedCard(string code, string leg, string note)
    {
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == "leg-failed" && c.Subject == Verbs.LegTarget(code, leg)) is not { } card)
        {
            return;
        }
        // One verify's note replaces the last one's, so a retried verify does not stack tails.
        var kept = card.Detail is { Length: > 0 } d && d.IndexOf("\n\n" + VerifyNoteMark, StringComparison.Ordinal) is var at and >= 0 ? d[..at] : card.Detail;
        var detail = string.IsNullOrEmpty(kept) ? $"{VerifyNoteMark}{note}" : $"{kept}\n\n{VerifyNoteMark}{note}";
        state.UpdateCard(card.Id, card.Title, detail, card.Choices, card.Link);
    }

    private const string VerifyNoteMark = "Verify refused: ";

    /// <summary>
    /// The conditions shared by a worker's "failed" and the verified outcome: every step ticked, the plane clean and at
    /// <c>origin/&lt;branch&gt;</c> after a fetch, and the check passing at that head. <paramref name="who"/> is null for the worker's own.
    /// </summary>
    private async Task<(bool Finished, string? Why, bool IsCheck)> FinishFromPushedAsync(FlightRow flight, LegRow leg, string report, string? who, CancellationToken cancellationToken)
    {
        if (leg.Check is not { Length: > 0 }) { return (false, "it has no check to rerun", false); }
        if (leg.Checklist.Any(i => !i.Done))
        {
            return (false, $"steps not ticked: {string.Join("; ", leg.Checklist.Where(i => !i.Done).Select(i => i.Text))}", false);
        }
        if (!Directory.Exists(flight.Worktree))
        {
            return (false, "its plane's folder does not exist", false);
        }
        if (await UntouchedRefusalAsync(flight, leg, report, cancellationToken) is { } untouchedWhy) { return (false, untouchedWhy, false); }
        string? notWhy = null;
        var head = await OffLockAsync(null, async Task<string?> () =>
        {
            try
            {
                if (await planes.UncommittedAsync(flight.Worktree, cancellationToken) is { } dirty)
                {
                    notWhy = $"its plane has {dirty}";
                    return null;
                }
                var tracking = $"refs/remotes/origin/{flight.Branch}";
                if (!(await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{flight.Branch}:{tracking}"], flight.Worktree, cancellationToken)).Ok)
                {
                    notWhy = $"origin/{flight.Branch} could not be fetched";
                    return null;
                }
                var plane = await git.RunAsync(["rev-parse", "--verify", "--quiet", "HEAD"], flight.Worktree, cancellationToken);
                var remote = await git.RunAsync(["rev-parse", "--verify", "--quiet", tracking], flight.Worktree, cancellationToken);
                if (plane.Ok && remote.Ok && plane.Output.Trim() == remote.Output.Trim() && plane.Output.Trim().Length > 0)
                {
                    return plane.Output.Trim();
                }
                notWhy = $"its plane's HEAD does not match origin/{flight.Branch}";
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                notWhy = $"its plane could not be read: {ex.Message}";
                return null;
            }
        });
        if (head is null)
        {
            return (false, notWhy, false);
        }
        if (UnchangedFinishing(flight.Code, leg) is not { } now)
        {
            return (false, "the leg changed while it was checked", false);
        }
        leg = now;
        var (checkedFlight, checkedLeg, run, _, _) = await RerunCheckAsync(FlightOf(Verbs.FlightTarget(flight.Code)), leg, cancellationToken);
        (flight, leg) = (checkedFlight, checkedLeg);
        EndRecheck(flight.Code, leg.Name, null);
        leg = leg with { Recheck = null };
        if (run is { Passed: false })
        {
            await OffLockAsync(null, () => InvestigateCheckAsync(flight, run.Tail, cancellationToken));
            return (false, $"{(UnknownSwitch.In(run.Tail) is { } wrongThere ? wrongThere.Text + "\n\n" : "")}The node did not finish it itself, though its plane matched origin/{flight.Branch} at {CommitRefs.Short(head)}: its check `{leg.Check}` failed ({run.ExitCode}). Last of its output:\n{run.Tail}", true);
        }
        // On the owner's hold (#771) a finish the node makes itself changes nothing on GitHub either, as a worker's finish (above).
        var pushes = await ReviewBehindPlaneAsync(flight, cancellationToken)
            && state.Legs(flight.Code).All(l => l.State == LegState.Done || l.Name == leg.Name)
            && !IsOnHold(flight.Code);
        if (pushes)
        {
            await OffLockAsync(flight, () => EnsureNotArmedAsync(flight, cancellationToken));
            if (UnchangedFinishing(flight.Code, leg) is null)
            {
                throw new FlightException($"{flight.Code}/{leg.Name} changed while GitHub was being asked: nothing was recorded, look again and finish again");
            }
        }
        var seen = $"finished by the node: its plane matched origin/{flight.Branch} at {CommitRefs.Short(head)} and its check passed";
        var asked = who is null ? "The worker said it failed" : $"Verified on {who}'s word, the leg had failed";
        var was = who is not null && leg.Report is { Length: > 0 } old ? $"\n{old}" : "";
        await RecordDoneAsync(flight, leg, (report.Length > 0 ? $"{seen}. {asked}: {report}" : seen) + was, push: false, cancellationToken);
        state.RaiseCard(CardBin.Handled, SelfFinishedKind, Verbs.LegTarget(flight.Code, leg.Name), $"{flight.Code}/{leg.Name} finished by the node",
            $"{(who is null ? "The worker reported it failed" : $"{who} asked the node to verify it, after it failed")}{(report.Length > 0 ? $": {report}" : "")}. Its checklist was ticked, its plane was clean and matched origin/{flight.Branch} at {CommitRefs.Short(head)}, and its check passed there, so the node finished {flight.Code}/{leg.Name} itself.");
        return (true, null, false);
    }

    /// <summary>
    /// Ends the running recheck of a leg, as the leg is now: its check ended, one way or another. With an <paramref name="outcome"/> the
    /// recheck stays on the leg for the leg watch to say to the worker; without, it is taken off (or the leg is gone and there is nothing to end).
    /// </summary>
    private void EndRecheck(string code, string name, string? outcome)
    {
        if (state.Legs(code).FirstOrDefault(l => l.Name == name) is { Recheck: not null } now)
        {
            state.PutLeg(now with { Recheck = outcome is null ? null : now.Recheck with { Outcome = outcome } });
        }
    }

    // The flights whose answered design question is sending a leg round now: that go-around may take a done leg, as the answer is the person's word.
    private readonly ConcurrentDictionary<string, byte> _answeredDesign = new(StringComparer.Ordinal);

    /// <summary>
    /// A PR review's design question on a flight's PR, answered: the flight's last leg goes round with <paramref name="why"/> (the
    /// question and its answer), even when it is done. It is the go-around command itself, so the cap on rounds, the held loop and
    /// the taking back of an armed merge all hold. Null when it went round; else why not.
    /// </summary>
    public async Task<string?> AnsweredDesignAsync(string code, string why, string? who, string? personsWord, CancellationToken cancellationToken)
    {
        if (state.Legs(code).OrderBy(l => l.Order).LastOrDefault() is not { } last)
        {
            return $"{code} has no leg to send round";
        }
        _answeredDesign[code] = 0;
        try
        {
            var result = await RunAsync(new CommandRequest
            {
                Verb = Verbs.GoAround,
                Target = Verbs.LegTarget(code, last.Name),
                Args = [why],
                Who = who is { Length: > 0 } ? who : "node",
                PersonsWord = personsWord,
            }, cancellationToken).ToEndAsync(cancellationToken);
            return result.Error;
        }
        finally
        {
            _answeredDesign.TryRemove(code, out _);
        }
    }
}
